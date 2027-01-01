using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Quiddre
{
    /// <summary>一个要被收进工程目录的素材。</summary>
    public class CollectOne
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string From { get; set; }
        public string To { get; set; }
        public long Bytes { get; set; }
        /// <summary>copy / move / skip（已经在工程 media 里、或目标已有一份一模一样的）。</summary>
        public string Action { get; set; }
    }

    /// <summary>一次收纳的计划。只描述要干什么，不动工程也不动盘。</summary>
    public class CollectPlan
    {
        public int Total { get; set; }
        public long Bytes { get; set; }
        public List<CollectOne> Items { get; } = new List<CollectOne>();
        public List<CollectOne> Already { get; } = new List<CollectOne>();
        public List<MissingOne> Missing { get; } = new List<MissingOne>();
        /// <summary>真接进工程的件数与落盘字节数（Run 之后才有）。</summary>
        public int Done { get; set; }
        public long MovedBytes { get; set; }
    }

    /// <summary>
    /// 素材收纳：把工程用到的素材收进工程目录的 media/ 里，路径改成工程内的相对位置。
    /// 收完之后整个工程目录直接拷到另一台电脑就能打开——素材找回（2.5.0）是"丢了以后找回来"，
    /// 这里是"一开始就别让它丢"。桌面版按钮、网页版按钮、接口都走这一套。
    /// </summary>
    public static class MediaCollect
    {
        /// <summary>
        /// 看看要收什么：已经在 media/ 里的跳过；media/ 里已经有一份同名同大小的也算已在；
        /// 原文件不在了的进 Missing（收不了，先找回再说）。文件名撞了就加 -2、-3。
        /// </summary>
        public static CollectPlan Scan(ProjectContext ctx)
        {
            var plan = new CollectPlan();
            if (ctx?.Materials == null) return plan;
            var mediaDir = SafeFullPath(ctx.MediaDir);
            foreach (var m in ctx.Materials)
            {
                if (string.IsNullOrWhiteSpace(m.Path)) continue;
                if (m.Missing)
                {
                    plan.Missing.Add(new MissingOne { Id = m.Id, Name = m.Name, Path = m.Path, Size = m.SizeBytes });
                    continue;
                }
                var src = SafeFullPath(m.Path);
                if (src == null) continue;
                if (mediaDir != null && src.StartsWith(mediaDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    plan.Already.Add(new CollectOne { Id = m.Id, Name = m.Name, From = src, To = src, Action = "skip", Bytes = m.SizeBytes });
                    continue;
                }
                long len = 0;
                try { len = new FileInfo(src).Length; } catch { }
                var dest = UniqueTarget(ctx.MediaDir, Path.GetFileName(src), len);
                plan.Items.Add(new CollectOne
                {
                    Id = m.Id,
                    Name = m.Name,
                    From = src,
                    To = dest.Path,
                    Bytes = len,
                    Action = dest.Existed ? "skip" : "copy"
                });
            }
            plan.Total = plan.Items.Count;
            plan.Bytes = plan.Items.Where(i => i.Action != "skip").Sum(i => i.Bytes);
            return plan;
        }

        /// <summary>照计划落盘：复制（或移动）到 media/，改素材路径，清掉跟着旧路径的代理，存工程。</summary>
        public static int Run(ProjectContext ctx, CollectPlan plan, bool move, bool reProbe = true)
        {
            if (ctx == null || plan == null || plan.Items.Count == 0) return 0;
            Directory.CreateDirectory(ctx.MediaDir);
            int done = 0;
            long bytes = 0;
            foreach (var it in plan.Items)
            {
                var item = ctx.Materials.FirstOrDefault(x => x.Id == it.Id);
                if (item == null) continue;
                try
                {
                    if (it.Action == "skip")
                    {
                        // media/ 里已经有一样的一份，直接把工程指过去，不再复制
                        if (!File.Exists(it.To)) continue;
                    }
                    else
                    {
                        if (!File.Exists(it.From)) continue;
                        if (string.Equals(SafeFullPath(it.From), SafeFullPath(it.To), StringComparison.OrdinalIgnoreCase)) continue;
                        if (move)
                        {
                            try { File.Move(it.From, it.To); }
                            catch (IOException) { File.Copy(it.From, it.To, true); TryDelete(it.From); }
                        }
                        else
                        {
                            File.Copy(it.From, it.To, true);
                        }
                        bytes += it.Bytes;
                    }
                    item.Path = it.To;
                    item.SizeBytes = new FileInfo(it.To).Length;
                    if (!item.HasProxy) { item.ProxyPath = null; item.ProxyHeight = 0; }
                    if (reProbe && string.IsNullOrWhiteSpace(item.Thumb)) ReThumb(ctx, item);
                    done++;
                }
                catch { /* 单个文件失败不影响其它件，最后按 done 报数 */ }
            }
            plan.Done = done;
            plan.MovedBytes = bytes;
            if (done > 0) ctx.Save();
            return done;
        }

        static void ReThumb(ProjectContext ctx, MediaItem item)
        {
            try
            {
                var thumb = Path.Combine(ctx.ThumbDir, Guid.NewGuid().ToString("N") + ".jpg");
                var probe = Ffmpeg.ProbeMedia(item.Path, thumb);
                if (probe != null && !string.IsNullOrWhiteSpace(probe.Thumb) && File.Exists(probe.Thumb)) item.Thumb = probe.Thumb;
            }
            catch { }
        }

        class Dest { public string Path; public bool Existed; }

        /// <summary>media/ 里的落地名：同名同大小就复用，同名不同大小就加 -2、-3。</summary>
        static Dest UniqueTarget(string mediaDir, string name, long size)
        {
            try
            {
                var baseName = Path.GetFileNameWithoutExtension(name);
                var ext = Path.GetExtension(name);
                for (int i = 1; i < 999; i++)
                {
                    var candidate = Path.Combine(mediaDir, i == 1 ? name : $"{baseName}-{i}{ext}");
                    if (!File.Exists(candidate)) return new Dest { Path = candidate, Existed = false };
                    try { if (new FileInfo(candidate).Length == size) return new Dest { Path = candidate, Existed = true }; } catch { }
                }
                return new Dest { Path = Path.Combine(mediaDir, Guid.NewGuid().ToString("N") + ext), Existed = false };
            }
            catch
            {
                return new Dest { Path = Path.Combine(mediaDir, name), Existed = false };
            }
        }

        static void TryDelete(string p) { try { File.Delete(p); } catch { } }

        static string SafeFullPath(string p)
        {
            try { return string.IsNullOrWhiteSpace(p) ? null : Path.GetFullPath(p); } catch { return null; }
        }
    }
}
