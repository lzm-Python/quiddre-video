using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Quiddre
{
    /// <summary>自检发现的一条可清理项。</summary>
    public class AuditItem
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Path { get; set; }
        /// <summary>真正能省下来的字节；文件不在工程 media/ 里的记 0（只清列表，不省盘）。</summary>
        public long Bytes { get; set; }
        /// <summary>unused（时间线没用）/ dup（和另一份一模一样）/ orphan（media/ 里没人认的散file）。</summary>
        public string Kind { get; set; }
        public string Note { get; set; }
    }

    /// <summary>一次自检的结果。只描述，不动工程也不动盘。</summary>
    public class AuditPlan
    {
        public int Unused { get; set; }
        public int Dup { get; set; }
        public int Orphan { get; set; }
        public long UnusedBytes { get; set; }
        public long DupBytes { get; set; }
        public long OrphanBytes { get; set; }
        public List<AuditItem> Items { get; set; } = new List<AuditItem>();

        /// <summary>清完能省多少（只算真的会从盘上删掉的）。</summary>
        public long FreedBytes => UnusedBytes + DupBytes + OrphanBytes;
        public int Count => Items.Count;
        public bool Clean => Items.Count == 0;
    }

    public class AuditResult
    {
        /// <summary>从素材表里摘掉几条。</summary>
        public int Removed { get; set; }
        /// <summary>从盘上删掉几个文件。</summary>
        public int FilesDeleted { get; set; }
        public long FreedBytes { get; set; }
    }

    /// <summary>
    /// 2.5.2 工程自检与瘦身：找出「时间线没用到」「和另一份一模一样」「media/ 里没人认」的素材，
    /// 列清单给人看，确认后再删。删文件只删工程自己 media/ 里的，外部路径一概不动。
    /// </summary>
    public static class MediaAudit
    {
        static readonly JsonSerializerOptions Opts = new JsonSerializerOptions
        {
            Converters = { new JsonStringEnumConverter() }
        };

        public static AuditPlan Scan(ProjectContext ctx)
        {
            var plan = new AuditPlan();
            if (ctx == null || ctx.Materials == null) return plan;

            var used = UsedMaterialIds(ctx);

            // 1) 重复素材：大小相同 + 首尾指纹相同；留下的那份优先「有在用」，其次「在 media 里」
            //    先算重复，再做「没用到」——同一条素材只报一次，重复比「没用到」更说明问题。
            var cands = ctx.Materials.Where(m => m.SizeBytes > 0 && !string.IsNullOrWhiteSpace(m.Path)).ToList();
            var prints = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var m in cands)
            {
                var h = Fingerprint(m.Path, m.SizeBytes);
                if (h != null) prints[m.Id] = h;
            }
            var handled = new HashSet<string>();
            var dupIds = new HashSet<string>();
            foreach (var m in cands)
            {
                if (handled.Contains(m.Id) || !prints.TryGetValue(m.Id, out var h)) continue;
                var same = cands.Where(o => !handled.Contains(o.Id) && o.SizeBytes == m.SizeBytes
                                            && prints.TryGetValue(o.Id, out var h2) && h2 == h).ToList();
                if (same.Count < 2) continue;
                foreach (var s in same) handled.Add(s.Id);
                var keep = same
                    .OrderByDescending(o => used.Contains(o.Id))
                    .ThenByDescending(o => InsideMedia(ctx, o.Path))
                    .ThenBy(o => (o.Path ?? "").Length)
                    .First();
                foreach (var o in same)
                {
                    if (o.Id == keep.Id) continue;
                    dupIds.Add(o.Id);
                    bool inMedia = InsideMedia(ctx, o.Path);
                    long b = FileBytes(o.Path);
                    plan.Items.Add(new AuditItem
                    {
                        Id = o.Id, Name = o.Name, Path = o.Path,
                        Bytes = inMedia ? b : 0,
                        Kind = "dup",
                        Note = $"和「{keep.Name}」一模一样，保留那一份{(inMedia ? "" : "；副本在工程外，只清列表")}"
                    });
                    plan.Dup++;
                    if (inMedia) plan.DupBytes += b;
                }
            }

            // 2) 时间线一条都没用到的素材（已按重复列过的不再重复列）
            foreach (var m in ctx.Materials.ToList())
            {
                if (!string.IsNullOrWhiteSpace(m.Id) && used.Contains(m.Id)) continue;
                if (dupIds.Contains(m.Id)) continue;
                bool inMedia = InsideMedia(ctx, m.Path);
                long b = FileBytes(m.Path);
                if (b <= 0) b = m.SizeBytes;
                plan.Items.Add(new AuditItem
                {
                    Id = m.Id, Name = m.Name, Path = m.Path,
                    Bytes = inMedia ? b : 0,
                    Kind = "unused",
                    Note = inMedia ? "时间线没用，文件在 media/" : "时间线没用（文件不在 media/，只清列表）"
                });
                plan.Unused++;
                if (inMedia) plan.UnusedBytes += b;
            }

            // 3) media/ 里没人认的文件
            var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var m in ctx.Materials)
            {
                var f = FullPath(m.Path);
                if (f != null) referenced.Add(f);
            }
            var mediaRoot = FullPath(ctx.MediaDir);
            if (mediaRoot != null && Directory.Exists(mediaRoot))
            {
                IEnumerable<string> files;
                try { files = Directory.EnumerateFiles(mediaRoot, "*", SearchOption.AllDirectories); }
                catch { files = new string[0]; }
                foreach (var f in files)
                {
                    var full = FullPath(f);
                    if (full == null || referenced.Contains(full)) continue;
                    long b = 0;
                    try { b = new FileInfo(full).Length; } catch { }
                    plan.Items.Add(new AuditItem
                    {
                        Id = null, Name = Path.GetFileName(full), Path = full,
                        Bytes = b, Kind = "orphan", Note = "media/ 里没有素材认它"
                    });
                    plan.Orphan++;
                    plan.OrphanBytes += b;
                }
            }
            return plan;
        }

        /// <summary>
        /// 按选择执行清理。unused / dup 只摘素材表并删掉 media/ 里的对应文件；
        /// orphan 只删 media/ 里没人认的文件。外部路径一律不碰。
        /// </summary>
        public static AuditResult Run(ProjectContext ctx, AuditPlan plan, bool unused, bool dup, bool orphan)
        {
            var res = new AuditResult();
            if (ctx == null || plan == null) return res;

            var dropIds = new HashSet<string>();
            if (unused) foreach (var it in plan.Items.Where(i => i.Kind == "unused" && !string.IsNullOrWhiteSpace(i.Id))) dropIds.Add(it.Id);
            if (dup) foreach (var it in plan.Items.Where(i => i.Kind == "dup" && !string.IsNullOrWhiteSpace(i.Id))) dropIds.Add(it.Id);

            if (dropIds.Count > 0)
            {
                // 再核一遍：执行这一刻还在被时间线用着的，坚决不摘（扫描到执行的空档里可能刚放上时间线）
                var usedNow = UsedMaterialIds(ctx);
                foreach (var m in ctx.Materials.Where(m => dropIds.Contains(m.Id)).ToList())
                {
                    if (usedNow.Contains(m.Id)) continue;
                    if (InsideMedia(ctx, m.Path))
                    {
                        long freed;
                        if (TryDelete(m.Path, out freed)) { res.FilesDeleted++; res.FreedBytes += freed; }
                    }
                    ctx.Materials.Remove(m);
                    res.Removed++;
                }
                if (res.Removed > 0) ctx.ArchiveStructDirty = true;
            }

            if (orphan)
            {
                var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var m in ctx.Materials)
                {
                    var f = FullPath(m.Path);
                    if (f != null) referenced.Add(f);
                }
                foreach (var it in plan.Items.Where(i => i.Kind == "orphan"))
                {
                    var full = FullPath(it.Path);
                    if (full == null || !InsideMedia(ctx, full) || referenced.Contains(full)) continue;
                    long freed;
                    if (TryDelete(full, out freed)) { res.FilesDeleted++; res.FreedBytes += freed; }
                }
                PruneEmptyDirs(ctx);
            }

            ctx.Save();
            return res;
        }

        // ---------------- 内部 ----------------

        /// <summary>把所有时间线（主时间线 + 每条子时间线）里出现过的素材 id 收齐。</summary>
        static HashSet<string> UsedMaterialIds(ProjectContext ctx)
        {
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var docs = new List<TimelineDoc>();

            var main = ctx.LoadTimeline(ProjectContext.MainTimelineId) ?? ctx.Timeline;
            if (main != null) docs.Add(main);

            var dir = Path.Combine(ctx.Root ?? "", "timelines");
            if (Directory.Exists(dir))
            {
                foreach (var f in Directory.EnumerateFiles(dir, "*.json"))
                {
                    var nm = Path.GetFileName(f);
                    if (string.Equals(nm, "_seqnames.json", StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.Equals(nm, "timeline-01.json", StringComparison.OrdinalIgnoreCase)) continue;
                    try
                    {
                        var doc = JsonSerializer.Deserialize<TimelineDoc>(File.ReadAllText(f), Opts);
                        if (doc != null) docs.Add(doc);
                    }
                    catch { }
                }
            }
            foreach (var doc in docs)
            {
                foreach (var tr in doc.Tracks ?? new List<Track>())
                    foreach (var c in tr.Clips ?? new List<Clip>())
                        if (!string.IsNullOrWhiteSpace(c.MaterialId)) used.Add(c.MaterialId);
            }
            return used;
        }

        /// <summary>按「大小 + 首 64KB + 末 64KB」算指纹，够判重又不用整文件读一遍。</summary>
        static string Fingerprint(string path, long size)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
                const int chunk = 64 * 1024;
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var md5 = MD5.Create())
                {
                    var buf = new byte[chunk];
                    int n = fs.Read(buf, 0, chunk);
                    if (n > 0) md5.TransformBlock(buf, 0, n, null, 0);
                    if (fs.Length > chunk)
                    {
                        long back = Math.Max(chunk, fs.Length - chunk);
                        fs.Seek(back, SeekOrigin.Begin);
                        n = fs.Read(buf, 0, chunk);
                        if (n > 0) md5.TransformBlock(buf, 0, n, null, 0);
                    }
                    md5.TransformFinalBlock(new byte[0], 0, 0);
                    return size.ToString() + "-" + BitConverter.ToString(md5.Hash).Replace("-", "");
                }
            }
            catch { return null; }
        }

        static long FileBytes(string path)
        {
            try { return string.IsNullOrWhiteSpace(path) ? 0 : new FileInfo(path).Length; }
            catch { return 0; }
        }

        static string FullPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            try { return Path.GetFullPath(path); } catch { return null; }
        }

        static bool InsideMedia(ProjectContext ctx, string path)
        {
            var root = FullPath(ctx?.MediaDir);
            var full = FullPath(path);
            if (root == null || full == null) return false;
            return full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }

        static bool TryDelete(string path, out long freed)
        {
            freed = 0;
            try
            {
                var fi = new FileInfo(path);
                if (!fi.Exists) return false;
                long len = fi.Length;
                fi.Delete();
                freed = len;
                return true;
            }
            catch { return false; }
        }

        /// <summary>删完之后 media/ 下的空目录顺手清掉（不删 media/ 本身）。</summary>
        static void PruneEmptyDirs(ProjectContext ctx)
        {
            var root = FullPath(ctx?.MediaDir);
            if (root == null || !Directory.Exists(root)) return;
            try
            {
                foreach (var d in Directory.GetDirectories(root, "*", SearchOption.AllDirectories)
                                           .OrderByDescending(x => x.Length))
                {
                    try { if (!Directory.EnumerateFileSystemEntries(d).Any()) Directory.Delete(d); } catch { }
                }
            }
            catch { }
        }
    }
}
