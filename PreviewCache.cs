using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Quiddre
{
    /// <summary>
    /// 预览分段缓存。
    ///
    /// 以前是整条时间线一次渲染成一个 mp4：改一个片段、挪一下位置就得整条重渲，
    /// 一分钟的工程要等十几秒到几十秒，期间 CPU 被打满，播放就跟着卡、跟着跳。
    ///
    /// 现在按固定 6 秒切段，每段单独渲染、单独缓存。段的文件名由「这一段里出现的片段参数」
    /// 算出来，所以改一个片段只会让覆盖它的那一两段失效，其余段直接复用。
    /// 全部段就绪后用一个 concat 拼成整条 mp4（几十毫秒），播放端仍然只认一个文件。
    /// </summary>
    public static class PreviewCache
    {
        public const double SegSeconds = 6.0;

        /// <summary>同时渲染几段。留一半核心给播放和界面，段再多也不跟播放抢。</summary>
        public static int Parallelism => Math.Max(1, Math.Min(3, Environment.ProcessorCount / 2));

        public static string SegDir(ProjectContext ctx) => Path.Combine(ctx.PreviewDir, "seg");

        /// <summary>段长对齐到整帧，避免拼接处出现半帧的时间戳跳变。</summary>
        public static double SegLen(double fps)
        {
            var f = fps > 0.1 ? fps : 30;
            var frames = Math.Max(15, (int)Math.Round(SegSeconds * f));
            return frames / f;
        }

        public static int SegCount(double len, double segLen)
            => Math.Max(1, (int)Math.Ceiling(len / segLen - 1e-6));

        /// <summary>
        /// 一段的身份：分辨率 + 工程帧率/底色 + 段号 + 落在这一段里的所有片段（整份 JSON，含关键帧、蒙版、抠像）
        /// + 素材路径与修改时间。任何一个参数变了这一段的 key 就变，其余段不受影响。
        /// </summary>
        static string SegKey(ProjectContext ctx, int index, double t0, double t1, int w, int h)
        {
            var sb = new StringBuilder();
            sb.Append(w).Append('x').Append(h).Append('|')
              .Append(ctx.Timeline.Fps.ToString("0.###", CultureInfo.InvariantCulture)).Append('|')
              .Append(ctx.Timeline.Background).Append('|').Append(index).Append('|');
            foreach (var track in ctx.Timeline.Tracks)
            {
                sb.Append('T').Append((int)track.Type)
                  .Append(track.Hidden ? "H" : "").Append(track.Muted ? "M" : "").Append(';');
                foreach (var clip in track.Clips.OrderBy(c => c.Id, StringComparer.Ordinal))
                {
                    if (clip.End <= t0 + 0.001 || clip.Start >= t1 - 0.001) continue;
                    sb.Append(JsonSerializer.Serialize(clip)).Append(';');
                    // 复合片段：片段自己的 JSON 不会因子时间线改动而变化，得把子时间线的内容哈希也算进来，
                    // 不然改了里面那一层，主时间线的预览段 key 不变，播放的还是老画面。
                    if (clip.Kind == ClipKind.Sequence && !string.IsNullOrWhiteSpace(clip.SeqId))
                        sb.Append("seq:").Append(SeqRenderer.HashOf(ctx, clip.SeqId)).Append(';');
                    var mat = ctx.FindMaterial(clip.MaterialId);
                    if (mat != null)
                    {
                        sb.Append(mat.Path).Append('|');
                        try { sb.Append(File.GetLastWriteTimeUtc(mat.Path).Ticks); } catch { }
                        sb.Append('|');
                        if (!string.IsNullOrWhiteSpace(mat.ProxyPath)) sb.Append(mat.ProxyPath);
                    }
                    sb.Append('#');
                }
            }
            var hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
            return hash.Substring(0, 16);
        }

        /// <summary>算出整条时间线应该由哪些段文件组成（不含是否已存在）。</summary>
        public static List<string> Plan(ProjectContext ctx, int w, int h, double len)
        {
            var fps = ctx.Timeline.Fps > 0.1 ? ctx.Timeline.Fps : 30;
            var segLen = SegLen(fps);
            var n = SegCount(len, segLen);
            var dir = SegDir(ctx);
            var list = new List<string>(n);
            for (int i = 0; i < n; i++)
            {
                var t0 = i * segLen;
                var t1 = Math.Min(len, t0 + segLen);
                list.Add(Path.Combine(dir, $"s{i:000}_{SegKey(ctx, i, t0, t1, w, h)}.mp4"));
            }
            return list;
        }

        /// <summary>把所有缺少的段补齐。progress 给 0~1，返回是否全部成功。</summary>
        public static Task<bool> EnsureAll(ProjectContext ctx, int w, int h, double len,
            Action<double> progress, CancellationToken ct, int parallel = 0, int yieldMs = 0,
            Func<bool> playing = null)
            => EnsureRange(ctx, w, h, len, 0, -1, progress, ct, parallel, yieldMs, playing);

        /// <summary>
        /// 只补 [fromSeg, toSeg) 这些段（toSeg 小于 0 表示到末尾）。
        /// 播放前先把最前面几段渲出来就能开播，后面的边播边补，
        /// 长工程第一次打开不用再干等整条渲完。
        /// </summary>
        public static async Task<bool> EnsureRange(ProjectContext ctx, int w, int h, double len,
            int fromSeg, int toSeg, Action<double> progress, CancellationToken ct, int parallel = 0,
            int yieldMs = 0, Func<bool> playing = null)
        {
            var fps = ctx.Timeline.Fps > 0.1 ? ctx.Timeline.Fps : 30;
            var segLen = SegLen(fps);
            var files = Plan(ctx, w, h, len);
            var n = files.Count;
            Directory.CreateDirectory(SegDir(ctx));

            if (toSeg < 0 || toSeg > n) toSeg = n;
            fromSeg = Math.Max(0, Math.Min(n, fromSeg));

            // 复合片段得先有自己的中间文件，不然渲段时它会被当成缺失素材跳过（画面变黑）
            var seqs = ctx.Timeline?.Tracks?.SelectMany(t => t.Clips)
                .Where(c => c.Kind == ClipKind.Sequence && !string.IsNullOrWhiteSpace(c.SeqId))
                .Select(c => c.SeqId).Distinct().ToList() ?? new List<string>();
            if (seqs.Count > 0)
            {
                foreach (var sid in seqs)
                {
                    if (ct.IsCancellationRequested) return false;
                    if (SeqRenderer.Existing(ctx, sid) == null)
                        await SeqRenderer.Ensure(ctx, sid, ct).ConfigureAwait(false);
                }
            }

            var todo = new List<int>();
            for (int i = fromSeg; i < toSeg; i++)
            {
                var f = files[i];
                if (!(File.Exists(f) && new FileInfo(f).Length > 512)) todo.Add(i);
            }
            if (todo.Count == 0) return true;

            var done = 0;
            var total = todo.Count;
            var ok = true;
            var fails = new System.Collections.Concurrent.ConcurrentBag<string>();
            var workers = parallel > 0 ? Math.Max(1, Math.Min(parallel, Parallelism)) : Parallelism;
            var gate = new SemaphoreSlim(workers, workers);
            var tasks = todo.Select(async i =>
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    ct.ThrowIfCancellationRequested();
                    var t0 = i * segLen;
                    var t1 = Math.Min(len, t0 + segLen);
                    var path = files[i];
                    // 临时文件必须还是 .mp4 结尾：ffmpeg 靠扩展名选封装格式，
                    // 写成 xxx.mp4.part 会直接报 "Unable to find a suitable output format"。
                    var tmp = path + ".part.mp4";
                    TryDelete(tmp);
                    var plan = GraphBuilder.Build(ctx, t0, t1, w, h, true, tmp, ctx.CacheDir);
                    var tail = new StringBuilder();
                    Action<string> onLog = line => { lock (tail) { if (tail.Length < 6000) tail.AppendLine(line); } };
                    var rc = await Ffmpeg.RunAsync(plan.Args, ctx.CacheDir, t1 - t0, onLog, null, ct, true, idle: true)
                        .ConfigureAwait(false);
                    // 边播边渲时每段之间让一下：写入落盘与解码缓冲的突发被摊平，
                    // 播放端就不会在某个固定位置卡一下
                    if (yieldMs > 0 && (playing == null || playing()))
                    {
                        try { await Task.Delay(yieldMs, ct).ConfigureAwait(false); } catch { }
                    }
                    if (rc == 0 && File.Exists(tmp) && new FileInfo(tmp).Length > 512)
                    {
                        TryDelete(path);
                        try { File.Move(tmp, path); }
                        catch { TryDelete(tmp); }
                    }
                    else
                    {
                        fails.Add($"[seg{i}] rc={rc} size={(File.Exists(tmp) ? new FileInfo(tmp).Length.ToString() : "none")}\nargs: {string.Join(" ", plan.Args)}\n{tail}");
                        TryDelete(tmp);
                        ok = false;
                    }
                }
                catch (OperationCanceledException) { ok = false; }
                catch { ok = false; }
                finally
                {
                    var d = Interlocked.Increment(ref done);
                    try { progress?.Invoke((double)d / Math.Max(1, total)); } catch { }
                    gate.Release();
                }
            }).ToList();
            await Task.WhenAll(tasks).ConfigureAwait(false);
            gate.Dispose();
            // 有段失败就把现场留下来，下次不用再靠猜
            try
            {
                if (!fails.IsEmpty)
                {
                    Directory.CreateDirectory(ctx.PreviewDir);
                    File.WriteAllText(Path.Combine(ctx.PreviewDir, "_seg.log"),
                        string.Join("\n\n", fails));
                }
            }
            catch { }
            return ok;
        }

        /// <summary>把段拼成一条 mp4。已经是同参数编码，直接 stream copy，不做二次转码。</summary>
        public static async Task<bool> Concat(ProjectContext ctx, IList<string> files, string outFile)
        {
            if (files == null || files.Count == 0) return false;
            Directory.CreateDirectory(ctx.TmpDir);
            var list = Path.Combine(ctx.TmpDir, "segs_" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".txt");
            var sb = new StringBuilder();
            foreach (var f in files)
                sb.Append("file '").Append(f.Replace("\\", "/").Replace("'", "'\\''")).Append("'\n");
            File.WriteAllText(list, sb.ToString(), new UTF8Encoding(false));

            var tmp = outFile + ".part.mp4";
            TryDelete(tmp);
            var rc = await Ffmpeg.RunAsync(new[]
            {
                "-hide_banner", "-y", "-f", "concat", "-safe", "0", "-i", list,
                "-c", "copy", "-movflags", "+faststart", tmp
            }, ctx.CacheDir, 0, null, null, CancellationToken.None, true).ConfigureAwait(false);
            TryDelete(list);
            if (rc != 0 || !File.Exists(tmp) || new FileInfo(tmp).Length < 512)
            {
                TryDelete(tmp);
                return false;
            }
            TryDelete(outFile);
            try { File.Move(tmp, outFile); }
            catch { TryDelete(tmp); return false; }
            return true;
        }

        /// <summary>清掉很久没用的段文件：换工程、改结构都会产生孤儿段，不清理会一直涨。</summary>
        public static void Trim(ProjectContext ctx, int keepHours = 72)
        {
            try
            {
                var dir = SegDir(ctx);
                if (!Directory.Exists(dir)) return;
                var cut = DateTime.Now.AddHours(-keepHours);
                foreach (var f in new DirectoryInfo(dir).GetFiles("*.mp4"))
                    if (f.LastWriteTime < cut) TryDelete(f.FullName);
            }
            catch { }
        }

        static void TryDelete(string p)
        {
            try { if (File.Exists(p)) File.Delete(p); } catch { }
        }
    }
}

