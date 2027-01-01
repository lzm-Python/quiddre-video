using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Quiddre
{
    /// <summary>一条能确定下来的重连：旧路径丢了，在扫描到的文件夹里找到了同名（且大小对得上）的那一份。</summary>
    public class RelinkHit
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string OldPath { get; set; }
        public string NewPath { get; set; }
        public long OldSize { get; set; }
        public long NewSize { get; set; }
        /// <summary>大小对上了才算是硬证据；只靠文件名凑的标 false，界面上要说清。</summary>
        public bool SizeMatched { get; set; }
    }

    /// <summary>一次扫描的结果。只描述能干什么，不动工程——要改得再调 Apply。</summary>
    public class RelinkPlan
    {
        public int Missing { get; set; }
        public int Scanned { get; set; }
        public List<RelinkHit> Hits { get; } = new List<RelinkHit>();
        public List<AmbiguousHit> Ambiguous { get; } = new List<AmbiguousHit>();
        public List<MissingOne> NotFound { get; } = new List<MissingOne>();
    }

    public class AmbiguousHit
    {
        public string Name { get; set; }
        public string OldPath { get; set; }
        public List<string> Candidates { get; set; } = new List<string>();
    }

    public class MissingOne
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Path { get; set; }
        public long Size { get; set; }
    }

    /// <summary>
    /// 素材找回：素材挪了位置、换了盘、被整目录改名以后，工程里记的绝对路径就废了。
    /// 这里按「文件名 + 文件大小」在两个以上候选里挑，挑不出唯一一份就报歧义，绝不瞎认。
    /// 桌面版右键批量重定位、网页版「找回素材」、打开工程时的自动扫描都走这一套。
    /// </summary>
    public static class MediaRelink
    {
        public static readonly string[] Exts =
        {
            ".mp4", ".mov", ".mkv", ".avi", ".webm", ".m4v", ".wmv", ".flv", ".ts", ".mpg", ".mpeg",
            ".png", ".jpg", ".jpeg", ".bmp", ".webp", ".gif",
            ".mp3", ".wav", ".m4a", ".aac", ".flac", ".ogg", ".wma"
        };

        /// <summary>扫这些文件夹（递归），给每个缺失素材找候选。folders 里去重、去空、去不存在的。</summary>
        public static RelinkPlan Scan(ProjectContext ctx, IEnumerable<string> folders)
        {
            var plan = new RelinkPlan();
            if (ctx?.Materials == null) return plan;
            var missing = ctx.Materials.Where(m => m.Missing).ToList();
            plan.Missing = missing.Count;
            if (missing.Count == 0) return plan;

            var dirs = (folders ?? Enumerable.Empty<string>())
                .Where(d => !string.IsNullOrWhiteSpace(d))
                .Select(d => { try { return Path.GetFullPath(d); } catch { return null; } })
                .Where(d => d != null && Directory.Exists(d))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            // 外层目录已经递归过了，套在里面的目录再扫一遍纯属白磨盘
            var outer = new List<string>();
            foreach (var d in dirs.OrderBy(x => x.Length))
            {
                if (outer.Any(o => d.Equals(o, StringComparison.OrdinalIgnoreCase) ||
                                   d.StartsWith(o.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
                    continue;
                outer.Add(d);
            }
            dirs = outer;

            // 文件名（小写）→ 候选文件。工程自己的 cache 目录里全是缩略图和预览，扫它没意义
            var index = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var cacheRoot = SafeFullPath(ctx.CacheDir);
            // 目录可能互相包含（工程目录和它的上一层一起扫时就会重叠），同一个文件只记一次，
            // 否则一份文件被数成两份候选，明明只有一个却报"同名多份"。
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var dir in dirs)
            {
                IEnumerable<string> files;
                try { files = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories); }
                catch { continue; }
                foreach (var f in files)
                {
                    try
                    {
                        if (!Exts.Contains(Path.GetExtension(f).ToLowerInvariant())) continue;
                        var full = Path.GetFullPath(f);
                        if (cacheRoot != null && full.StartsWith(cacheRoot, StringComparison.OrdinalIgnoreCase)) continue;
                        if (!seen.Add(full)) continue;
                        var key = Path.GetFileName(f);
                        if (!index.TryGetValue(key, out var list)) index[key] = list = new List<string>();
                        list.Add(full);
                        plan.Scanned++;
                    }
                    catch { }
                }
            }

            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var m in missing)
            {
                var name = Path.GetFileName(m.Path ?? "");
                if (string.IsNullOrWhiteSpace(name) || !index.TryGetValue(name, out var cands) || cands.Count == 0)
                {
                    plan.NotFound.Add(new MissingOne { Id = m.Id, Name = m.Name, Path = m.Path, Size = m.SizeBytes });
                    continue;
                }
                var free = cands.Where(c => !used.Contains(c)).ToList();
                if (free.Count == 0) free = cands;

                string pick = null;
                bool sizeOk = false;
                if (m.SizeBytes > 0)
                {
                    var bySize = free.Where(c => SameSize(c, m.SizeBytes)).ToList();
                    if (bySize.Count == 1) { pick = bySize[0]; sizeOk = true; }
                    else if (bySize.Count > 1)
                    {
                        // 2.5.1：一张片子在硬盘上被拷了好几份、大小都一样时，工程自己 media/ 里那份最可靠
                        // （那是「收纳素材」收进来的，本来就是这片），先认它。
                        var own = bySize.Where(c => InsideOwnMedia(ctx, c)).ToList();
                        if (own.Count == 1) { pick = own[0]; sizeOk = true; }
                        else
                        {
                            plan.Ambiguous.Add(new AmbiguousHit { Name = name, OldPath = m.Path, Candidates = bySize });
                            continue;
                        }
                    }
                }
                if (pick == null && free.Count == 1) { pick = free[0]; }
                if (pick == null && free.Count > 1)
                {
                    var own2 = free.Where(c => InsideOwnMedia(ctx, c)).ToList();
                    if (own2.Count == 1) pick = own2[0];
                    else
                    {
                        plan.Ambiguous.Add(new AmbiguousHit { Name = name, OldPath = m.Path, Candidates = free });
                        continue;
                    }
                }
                if (pick == null)
                {
                    plan.NotFound.Add(new MissingOne { Id = m.Id, Name = m.Name, Path = m.Path, Size = m.SizeBytes });
                    continue;
                }

                used.Add(pick);
                long newSize = 0;
                try { newSize = new FileInfo(pick).Length; } catch { }
                plan.Hits.Add(new RelinkHit
                {
                    Id = m.Id,
                    Name = m.Name,
                    OldPath = m.Path,
                    NewPath = pick,
                    OldSize = m.SizeBytes,
                    NewSize = newSize,
                    SizeMatched = sizeOk
                });
            }
            return plan;
        }

        /// <summary>把计划落到工程上：改路径、补大小、重探一遍取时长宽高、代理丢了就清掉。返回改了几个。</summary>
        public static int Apply(ProjectContext ctx, RelinkPlan plan, bool reProbe = true)
        {
            if (ctx == null || plan == null || plan.Hits.Count == 0) return 0;
            int n = 0;
            foreach (var hit in plan.Hits)
            {
                var item = ctx.Materials.FirstOrDefault(x => x.Id == hit.Id);
                if (item == null) continue;
                if (!File.Exists(hit.NewPath)) continue;
                item.Path = hit.NewPath;
                item.SizeBytes = hit.NewSize;
                if (string.IsNullOrWhiteSpace(item.Name)) item.Name = Path.GetFileName(hit.NewPath);
                // 代理文件是跟着原片算的，原片换了这份代理也就没意义了
                if (!item.HasProxy) { item.ProxyPath = null; item.ProxyHeight = 0; }
                if (reProbe)
                {
                    try
                    {
                        var thumb = Path.Combine(ctx.ThumbDir, Guid.NewGuid().ToString("N") + ".jpg");
                        var probe = Ffmpeg.ProbeMedia(hit.NewPath, thumb);
                        if (probe != null)
                        {
                            if (probe.Duration > 0) item.Duration = probe.Duration;
                            if (probe.Width > 0) { item.Width = probe.Width; item.Height = probe.Height; }
                            if (probe.Fps > 0) item.Fps = probe.Fps;
                            item.HasVideo = probe.HasVideo;
                            item.HasAudio = probe.HasAudio;
                            if (!string.IsNullOrWhiteSpace(probe.Thumb) && File.Exists(probe.Thumb)) item.Thumb = probe.Thumb;
                        }
                    }
                    catch { /* 探不动就只改路径，时长沿用原来的数 */ }
                }
                n++;
            }
            if (n > 0) ctx.Save();
            return n;
        }

        /// <summary>
        /// 打开工程时的自动扫描：只看工程目录、工程所在目录的上一层、以及原素材所在的那几个目录。
        /// 范围小是有意的——全盘搜索会卡住界面，找不到就让用户自己去点批量重定位。
        /// </summary>
        public static RelinkPlan ScanNearby(ProjectContext ctx)
        {
            var dirs = new List<string>();
            try
            {
                if (!string.IsNullOrWhiteSpace(ctx?.Root))
                {
                    dirs.Add(ctx.Root);
                    var parent = Path.GetDirectoryName(Path.GetFullPath(ctx.Root).TrimEnd(Path.DirectorySeparatorChar));
                    if (!string.IsNullOrWhiteSpace(parent)) dirs.Add(parent);
                }
                foreach (var m in ctx?.Materials ?? new List<MediaItem>())
                {
                    if (string.IsNullOrWhiteSpace(m.Path)) continue;
                    var d = Path.GetDirectoryName(m.Path);
                    if (!string.IsNullOrWhiteSpace(d)) dirs.Add(d);
                }
            }
            catch { }
            return Scan(ctx, dirs);
        }

        static bool SameSize(string path, long size)
        {
            try { return new FileInfo(path).Length == size; } catch { return false; }
        }

        /// <summary>这份候选是不是就落在工程自己的 media/ 里（收纳进来的素材）。</summary>
        static bool InsideOwnMedia(ProjectContext ctx, string path)
        {
            var root = SafeFullPath(ctx?.MediaDir);
            if (root == null || string.IsNullOrWhiteSpace(path)) return false;
            var full = SafeFullPath(path);
            return full != null && full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }

        static string SafeFullPath(string p)
        {
            try { return string.IsNullOrWhiteSpace(p) ? null : Path.GetFullPath(p); } catch { return null; }
        }
    }
}
