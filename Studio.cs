using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Quiddre
{
    /// <summary>
    /// 预览缓存。思路照搬达芬奇和 Final Cut：先把整条时间线按低清晰度预渲一遍，
    /// 播放读这个文件，剪辑停顿几秒后自动重渲。实时合成一旦跟不上，
    /// 浏览器就会卡住然后跳时间——这是低配机器的通病，靠缓存绕过去，不是靠优化代码硬扛。
    /// </summary>
    public static class CachePipeline
    {
        public class Info
        {
            public string State { get; set; } = "stale";
            public double Progress { get; set; }
            public string File { get; set; }
            public string Fingerprint { get; set; }
            public double Length { get; set; }
            public string Error { get; set; }
            public int Height { get; set; }
            public DateTime? BuiltAt { get; set; }
        }

        static readonly object L = new object();
        static Info _s = new Info();

        static string Sha1(string s)
        {
            using var sha = SHA1.Create();
            var b = sha.ComputeHash(Encoding.UTF8.GetBytes(s ?? ""));
            var sb = new StringBuilder();
            for (int i = 0; i < 8; i++) sb.Append(b[i].ToString("x2"));
            return sb.ToString();
        }

        static string N(double v) => v.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);

        /// <summary>
        /// 时间线指纹。只拼影响画面的字段，光把整个 JSON 序列化也行，但那样改个名字就白渲一次。
        /// </summary>
        public static string Fingerprint(ProjectContext ctx, int height)
        {
            var sb = new StringBuilder();
            var doc = ctx.Timeline;
            sb.Append(height).Append('|').Append(doc.Width).Append('x').Append(doc.Height).Append(':')
              .Append(N(doc.Fps)).Append(':').Append(doc.Background).Append('|');
            foreach (var t in doc.Tracks)
            {
                sb.Append((int)t.Type).Append(t.Hidden ? '1' : '0').Append(t.Muted ? '1' : '0');
                foreach (var c in t.Clips.OrderBy(x => x.Start).ThenBy(x => x.Id))
                {
                    // 复合片段里改了东西，片段自己的字段一个都没变，得把子时间线内容哈希也拼进来，
                    // 否则整条预览缓存不会失效，播放的还是改动前的画面。
                    if (c.Kind == ClipKind.Sequence && !string.IsNullOrWhiteSpace(c.SeqId))
                        sb.Append("sq").Append(SeqRenderer.HashOf(ctx, c.SeqId)).Append(';');
                    sb.Append(c.Id).Append(',').Append(c.MaterialId).Append(',').Append((int)c.Kind).Append(',')
                      .Append(N(c.Start)).Append(',').Append(N(c.In)).Append(',').Append(N(c.Duration)).Append(',')
                      .Append(N(c.Speed)).Append(',').Append(N(c.Volume)).Append(',').Append(c.Muted ? 1 : 0).Append(',')
                      .Append(N(c.Opacity)).Append(',').Append(N(c.X)).Append(',').Append(N(c.Y)).Append(',')
                      .Append(N(c.Scale)).Append(',').Append(N(c.Rotation)).Append(',')
                      .Append(N(c.FadeIn)).Append(',').Append(N(c.FadeOut)).Append(',')
                      .Append(N(c.AudioFadeIn)).Append(',').Append(N(c.AudioFadeOut)).Append(',')
                      .Append(c.Reverse ? 1 : 0).Append(c.FlipH ? 1 : 0).Append(c.FlipV ? 1 : 0)
                      .Append(c.Blend ?? "").Append(',').Append(c.Denoise ? 1 : 0).Append(',').Append(N(c.Pitch)).Append(',');

                    var tr = c.TransitionOr();
                    sb.Append((int)tr.Type).Append(':').Append(N(tr.Duration)).Append(';');

                    var co = c.ColorOr();
                    sb.Append((int)co.Preset).Append(':').Append(N(co.Brightness)).Append(':').Append(N(co.Contrast))
                      .Append(':').Append(N(co.Saturation)).Append(':').Append(N(co.Temperature))
                      .Append(':').Append(N(co.Highlight)).Append(':').Append(N(co.Shadow))
                      .Append(':').Append(N(co.Sharpen)).Append(':').Append(N(co.Vignette)).Append(';');

                    var tx = c.Text;
                    if (tx != null)
                        sb.Append(tx.Content).Append(tx.FontSize).Append(tx.Color).Append(tx.X).Append(tx.Y)
                          .Append(tx.Border).Append(tx.BorderColor).Append(tx.BgColor).Append(tx.BgPad)
                          .Append(tx.Bold ? 1 : 0).Append(tx.Shadow ? 1 : 0);
                    sb.Append(';');

                    if (c.Effects != null)
                        foreach (var e in c.Effects) sb.Append(e.Type).Append(N(e.Amount)).Append('|');

                    var dl = c.Delogo;
                    if (dl != null)
                        sb.Append(dl.Enabled ? 1 : 0).Append(N(dl.X)).Append(N(dl.Y)).Append(N(dl.W)).Append(N(dl.H));
                    sb.Append('#'); 
                }
            }
            foreach (var m in ctx.Materials.OrderBy(x => x.Id))
                sb.Append(m.Id).Append(m.Path).Append(m.Width).Append(m.Height).Append(N(m.Duration));
            return Sha1(sb.ToString());
        }

        static string FileFor(ProjectContext ctx, string fp, int height)
            => Path.Combine(ctx.CacheDir, "preview", "c_" + height + "p_" + fp + ".mp4");

        static object Snapshot(Info s) => new
        {
            state = s.State,
            progress = Math.Round(s.Progress, 1),
            file = s.File,
            url = string.IsNullOrWhiteSpace(s.File) ? null : "/api/file?path=" + Uri.EscapeDataString(s.File),
            fingerprint = s.Fingerprint,
            length = Math.Round(s.Length, 3),
            height = s.Height,
            error = s.Error,
            builtAt = s.BuiltAt?.ToString("s")
        };

        public static object Get(ProjectContext ctx, int height)
        {
            if (height <= 0) height = 480;
            lock (L)
            {
                string fp;
                try { fp = Fingerprint(ctx, height); } catch { return Snapshot(_s); }

                if (_s.Fingerprint == fp && _s.State == "building")
                {
                    _s.Length = ctx.Timeline.Length;
                    return Snapshot(_s);
                }
                if (_s.Fingerprint == fp && _s.State == "ready" && !string.IsNullOrWhiteSpace(_s.File) && File.Exists(_s.File))
                    return Snapshot(_s);

                var f = FileFor(ctx, fp, height);
                if (File.Exists(f) && new FileInfo(f).Length > 2048)
                {
                    _s = new Info
                    {
                        State = "ready", Progress = 100, File = f, Fingerprint = fp, Height = height,
                        Length = ctx.Timeline.Length, BuiltAt = File.GetLastWriteTime(f)
                    };
                    return Snapshot(_s);
                }

                _s = new Info { State = "stale", Progress = 0, Fingerprint = fp, Height = height, Length = ctx.Timeline.Length };
                return Snapshot(_s);
            }
        }

        public static object Start(ProjectContext ctx, int height)
        {
            if (height <= 0) height = 480;
            string fp;
            try { fp = Fingerprint(ctx, height); } catch (Exception ex) { return new { state = "error", error = ex.Message }; }

            lock (L)
            {
                if (_s.State == "building" && _s.Fingerprint == fp) return Snapshot(_s);
                _s = new Info { State = "building", Progress = 0, Fingerprint = fp, Height = height, Length = ctx.Timeline.Length };
            }

            var snap = ctx;
            Task.Run(() =>
            {
                try
                {
                    var total = snap.Timeline.Length;
                    if (total <= 0.05)
                    {
                        lock (L) { _s.State = "stale"; _s.Error = "时间线是空的"; }
                        return;
                    }
                    int h = Math.Max(120, Math.Min(1080, height));
                    if (h % 2 == 1) h++;
                    int w = (int)Math.Round(h * (double)snap.Timeline.Width / Math.Max(1, snap.Timeline.Height) / 2) * 2;
                    if (w < 64) w = 64;

                    var dir = Path.Combine(snap.CacheDir, "preview");
                    Directory.CreateDirectory(dir);
                    var file = FileFor(snap, fp, height);
                    var tmp = file + ".part.mp4";
                    try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }

                    // 复合片段必须先有自己的中间 mp4，不然这一段会被当成缺失素材跳过，渲出来是黑的
                    SeqRenderer.EnsureAll(snap, null, CancellationToken.None).GetAwaiter().GetResult();

                    var plan = GraphBuilder.Build(snap, 0, total, w, h, true, tmp, snap.CacheDir);
                    var rc = Ffmpeg.RunAsync(plan.Args, snap.CacheDir, plan.Duration, null,
                        p => { lock (L) { _s.Progress = Math.Round(Math.Max(0, Math.Min(1, p)) * 100, 1); } },
                        CancellationToken.None).GetAwaiter().GetResult();

                    if (rc == 0 && File.Exists(tmp) && new FileInfo(tmp).Length > 2048)
                    {
                        try { if (File.Exists(file)) File.Delete(file); } catch { }
                        File.Move(tmp, file);
                        lock (L)
                        {
                            _s.State = "ready"; _s.Progress = 100; _s.File = file;
                            _s.BuiltAt = DateTime.Now; _s.Error = null;
                        }
                        TrimOld(dir, file);
                    }
                    else
                    {
                        lock (L) { _s.State = "error"; _s.Error = "渲染失败，退出码 " + rc; }
                        try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                    }
                }
                catch (Exception ex)
                {
                    lock (L) { _s.State = "error"; _s.Error = ex.Message; }
                }
            });

            lock (L) return Snapshot(_s);
        }

        /// <summary>只留最新的三份，别把硬盘塞满。</summary>
        static void TrimOld(string dir, string keep)
        {
            try
            {
                var files = Directory.GetFiles(dir, "c_*.mp4")
                    .Where(f => !string.Equals(f, keep, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(File.GetLastWriteTime).ToList();
                foreach (var f in files.Skip(2))
                {
                    try { File.Delete(f); } catch { }
                }
            }
            catch { }
        }

        public static void Clear(ProjectContext ctx)
        {
            lock (L) { _s = new Info(); }
            try
            {
                var dir = Path.Combine(ctx.CacheDir, "preview");
                if (Directory.Exists(dir))
                    foreach (var f in Directory.GetFiles(dir, "*.mp4")) { try { File.Delete(f); } catch { } }
            }
            catch { }
        }

        public static string DefaultHeight(ProjectContext ctx)
            => Settings.Current.CacheHeight > 0 ? Settings.Current.CacheHeight.ToString() : "480";
    }

    /// <summary>代理媒体。原片 4K 的话，网页里每拖一下都要解一帧 4K，什么 CPU 都顶不住。
    /// 导一份 480p 出来专门给预览用，导出还是走原片。</summary>
    public static class ProxyStore
    {
        static readonly HashSet<string> Running = new HashSet<string>();
        static readonly object L = new object();

        public static string Dir(ProjectContext ctx) => Path.Combine(ctx.CacheDir, "proxy");

        public static bool IsRunning(string materialId)
        {
            lock (L) return Running.Contains(materialId ?? "");
        }

        public static void Build(ProjectContext ctx, MediaItem m, int height = 480)
        {
            if (m == null) throw new ArgumentException("没有这个素材");
            if (string.IsNullOrWhiteSpace(m.Path) || !File.Exists(m.Path))
                throw new ArgumentException("素材文件不在原位置，先把文件找回来");
            if (!m.HasVideo)
                throw new ArgumentException("这个素材没有画面，不需要代理");

            lock (L)
            {
                if (Running.Contains(m.Id)) return;
                Running.Add(m.Id);
            }

            var dir = Dir(ctx);
            Directory.CreateDirectory(dir);
            var outFile = Path.Combine(dir, m.Id + "_" + height + "p.mp4");
            var path = m.Path;
            var total = m.Duration > 0 ? m.Duration : 0;

            Task.Run(() =>
            {
                try
                {
                    var args = new List<string>
                    {
                        "-hide_banner", "-y", "-i", path,
                        "-vf", $"scale=-2:{height}",
                        "-c:v", "libx264", "-preset", "veryfast", "-crf", "26",
                        "-c:a", "aac", "-b:a", "96k",
                        "-movflags", "+faststart", outFile
                    };
                    var rc = Ffmpeg.RunAsync(args, dir, total, null, null, CancellationToken.None).GetAwaiter().GetResult();
                    if (rc == 0 && File.Exists(outFile))
                    {
                        m.ProxyPath = outFile;
                        m.ProxyHeight = height;
                        ctx.Save();
                    }
                }
                catch { }
                finally
                {
                    lock (L) Running.Remove(m.Id);
                }
            });
        }

        public static object State(ProjectContext ctx, string materialId)
        {
            var m = ctx.FindMaterial(materialId);
            if (m == null) return new { ok = false, error = "没找到素材" };
            return new
            {
                ok = true,
                id = m.Id,
                building = IsRunning(m.Id),
                ready = m.HasProxy,
                height = m.ProxyHeight,
                proxy = m.ProxyPath,
                url = m.HasProxy ? "/api/file?path=" + Uri.EscapeDataString(m.ProxyPath) : null
            };
        }
    }

    /// <summary>效果清单。前后端共用这一份，别在 JS 里再抄一遍名字。</summary>
    public static class EffectCatalog
    {
        public class Item
        {
            public string Key { get; set; }
            public string Name { get; set; }
            public string Desc { get; set; }
        }

        public static readonly Item[] All =
        {
            new Item { Key = "blur",     Name = "模糊",   Desc = "整体柔化，回忆、梦境开场用" },
            new Item { Key = "glow",     Name = "辉光",   Desc = "高光外扩，人像和夜景提气" },
            new Item { Key = "sharpen",  Name = "锐化",   Desc = "拉细节，救被压糊的素材" },
            new Item { Key = "noise",    Name = "噪点",   Desc = "加胶片颗粒，掩盖低码率色块" },
            new Item { Key = "oldfilm",  Name = "老电影", Desc = "褪色加颗粒，一秒回到八十年代" },
            new Item { Key = "vignette", Name = "暗角",   Desc = "四周压暗，视线收到中间" },
            new Item { Key = "dream",    Name = "梦幻",   Desc = "轻糊加提亮加饱和，短视频常用" },
            new Item { Key = "tint",     Name = "暖调",   Desc = "整体偏暖，食物和夕阳片好看" },
        };
    }
}
