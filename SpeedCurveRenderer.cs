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
    /// 曲线变速。
    ///
    /// ffmpeg 的 setpts 只能写一条表达式，表达不了"速度随时间曲线变化"这种积分关系
    /// （速度积分才是时间映射），硬写会变成一串解不开的式子。
    /// 所以这里走剪映同样的思路：把曲线切成若干段，每段速度恒定，逐段变速后拼回一条文件，
    /// 这条文件当成新素材参与后面的正常渲染，蒙版、调色、转场全都照旧。
    ///
    /// 文件按「素材 + 入点 + 曲线」做 hash 缓存，改别的东西不会重新生成。
    /// 生成是后台任务，不阻塞界面；生成完之前的预览仍然按原来的固定速度走。
    /// </summary>
    public static class SpeedCurveRenderer
    {
        static string Dir(ProjectContext ctx) => Path.Combine(ctx.CacheDir, "speed");

        public static string Key(MediaItem mat, Clip clip)
        {
            var sb = new StringBuilder();
            sb.Append(mat?.Path ?? "").Append('|');
            try { if (mat != null) sb.Append(File.GetLastWriteTimeUtc(mat.Path).Ticks); } catch { }
            sb.Append('|').Append(clip.In.ToString("0.###", CultureInfo.InvariantCulture)).Append('|');
            sb.Append(clip.Duration.ToString("0.###", CultureInfo.InvariantCulture)).Append('|');
            sb.Append(JsonSerializer.Serialize(clip.SpeedCurve ?? new List<SpeedPoint>()));
            return Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(sb.ToString()))).Substring(0, 16);
        }

        public static string FileFor(ProjectContext ctx, MediaItem mat, Clip clip)
            => Path.Combine(Dir(ctx), Key(mat, clip) + ".mp4");

        /// <summary>只查缓存，不做任何渲染。GraphBuilder 在构建滤镜图时调它。</summary>
        public static bool TryGet(ProjectContext ctx, MediaItem mat, Clip clip, out string file)
        {
            file = null;
            if (mat == null || !clip.HasSpeedCurve) return false;
            var f = FileFor(ctx, mat, clip);
            if (!File.Exists(f) || new FileInfo(f).Length < 1024) return false;
            file = f;
            return true;
        }

        static string Atempo(double s)
        {
            // atempo 单次只吃 0.5~2.0，超出的拆成多级
            var parts = new List<string>();
            var v = s;
            while (v < 0.5) { parts.Add("atempo=0.5"); v /= 0.5; }
            while (v > 2.0) { parts.Add("atempo=2.0"); v /= 2.0; }
            parts.Add("atempo=" + v.ToString("0.####", CultureInfo.InvariantCulture));
            return string.Join(",", parts);
        }

        /// <summary>生成变速中间文件。已经在生成或已存在就直接返回路径。</summary>
        public static async Task<string> Build(ProjectContext ctx, MediaItem mat, Clip clip, double fps, CancellationToken ct)
        {
            if (mat == null || !clip.HasSpeedCurve) return null;
            var final = FileFor(ctx, mat, clip);
            if (File.Exists(final) && new FileInfo(final).Length > 1024) return final;
            if (!File.Exists(mat.Path)) return null;

            var pts = (clip.SpeedCurve ?? new List<SpeedPoint>())
                .Where(p => p != null)
                .OrderBy(p => p.T).ToList();
            if (pts.Count < 2) return null;
            if (pts[0].T > 0.001) pts.Insert(0, new SpeedPoint { T = 0, Speed = pts[0].Speed });

            var total = Math.Max(0.05, clip.Duration);
            var segs = new List<(double srcStart, double srcDur, double outDur, double speed)>();
            var src = clip.In;
            var outp = 0.0;
            for (int i = 0; i < pts.Count - 1; i++)
            {
                var t0 = Math.Max(0, pts[i].T);
                var t1 = Math.Min(total, pts[i + 1].T);
                if (t1 - t0 < 0.04) continue;
                var s = Math.Max(0.1, Math.Min(10, pts[i].Speed <= 0 ? 1 : pts[i].Speed));
                var od = t1 - t0;
                var sd = od * s;
                segs.Add((src, sd, od, s));
                src += sd;
                outp += od;
            }
            if (segs.Count == 0 || outp < 0.05) return null;

            var dir = Dir(ctx);
            Directory.CreateDirectory(dir);
            var tag = Key(mat, clip);
            var parts = new List<string>();
            // 变速失败排查口：把 ffmpeg 的 stderr 落到 cache/speed/_speed.log，
            // 出问题时能直接看到是哪一步、哪条参数挂的，不用再猜。
            var logFile = Path.Combine(dir, "_speed.log");
            void Log(string s) { try { File.AppendAllText(logFile, s + "\n"); } catch { } }
            try { File.AppendAllText(logFile, "=== build " + tag + " " + DateTime.Now.ToString("HH:mm:ss") + " ===\n"); } catch { }
            try
            {
                for (int i = 0; i < segs.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var sg = segs[i];
                    var part = Path.Combine(dir, $"{tag}_p{i}.mp4");
                    parts.Add(part);
                    if (File.Exists(part) && new FileInfo(part).Length > 512) continue;

                    var a = new List<string>
                    {
                        "-hide_banner", "-y",
                        "-ss", sg.srcStart.ToString("0.###", CultureInfo.InvariantCulture),
                        "-t", (sg.srcDur + 0.05).ToString("0.###", CultureInfo.InvariantCulture),
                        "-i", mat.Path
                    };
                    var setpts = $"setpts=(PTS-{ (0.0).ToString("0.###", CultureInfo.InvariantCulture) })/{sg.speed.ToString("0.####", CultureInfo.InvariantCulture)},fps={fps.ToString("0.###", CultureInfo.InvariantCulture)}";
                    if (mat.HasAudio)
                    {
                        a.AddRange(new[] { "-filter_complex",
                            $"[0:v]{setpts}[v];[0:a]{Atempo(sg.speed)}[a]" });
                        a.AddRange(new[] { "-map", "[v]", "-map", "[a]" });
                        a.AddRange(new[] { "-c:a", "aac", "-b:a", "160k" });
                    }
                    else
                    {
                        a.AddRange(new[] { "-vf", setpts });
                    }
                    a.AddRange(new[] {
                        "-c:v", "libx264", "-preset", "veryfast", "-crf", "18",
                        "-pix_fmt", "yuv420p", "-t", sg.outDur.ToString("0.###", CultureInfo.InvariantCulture),
                        "-movflags", "+faststart", "-y", part
                    });
                    Log("seg" + i + " args: " + string.Join(" ", a));
                    var rc = await Ffmpeg.RunAsync(a, dir, 0, Log, null, ct, true).ConfigureAwait(false);
                    Log("seg" + i + " rc=" + rc + " size=" + (File.Exists(part) ? new FileInfo(part).Length.ToString() : "none"));
                    if (rc != 0 || !File.Exists(part) || new FileInfo(part).Length < 512)
                        return null;
                }

                // 拼成一条
                var listFile = Path.Combine(dir, tag + "_list.txt");
                var sb = new StringBuilder();
                foreach (var p in parts)
                    sb.Append("file '").Append(p.Replace("\\", "/").Replace("'", "'\\''")).Append("'\n");
                File.WriteAllText(listFile, sb.ToString(), new UTF8Encoding(false));

                var tmp = final + ".part.mp4";
                var rc2 = await Ffmpeg.RunAsync(new[]
                {
                    "-hide_banner", "-y", "-f", "concat", "-safe", "0", "-i", listFile,
                    "-c", "copy", "-movflags", "+faststart", tmp
                }, dir, 0, Log, null, ct, true).ConfigureAwait(false);
                try { File.Delete(listFile); } catch { }
                Log("concat rc=" + rc2 + " size=" + (File.Exists(tmp) ? new FileInfo(tmp).Length.ToString() : "none"));
                if (rc2 != 0 || !File.Exists(tmp) || new FileInfo(tmp).Length < 1024)
                {
                    try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                    return null;
                }
                try { if (File.Exists(final)) File.Delete(final); } catch { }
                File.Move(tmp, final);
                return final;
            }
            catch (OperationCanceledException) { return null; }
            catch { return null; }
            finally
            {
                // 中间的单段文件没有复用价值，留着只会占磁盘
                foreach (var p in parts)
                {
                    if (!string.Equals(p, final, StringComparison.OrdinalIgnoreCase))
                        try { if (File.Exists(p)) File.Delete(p); } catch { }
                }
            }
        }

        /// <summary>把整条时间线上所有曲线变速片段都准备好（后台调用）。</summary>
        public static async Task<int> PrepareAll(ProjectContext ctx, CancellationToken ct)
        {
            var fps = ctx.Timeline.Fps > 0.1 ? ctx.Timeline.Fps : 30;
            var made = 0;
            foreach (var track in ctx.Timeline.Tracks)
            {
                foreach (var clip in track.Clips.ToList())
                {
                    if (!clip.HasSpeedCurve) continue;
                    var mat = ctx.FindMaterial(clip.MaterialId);
                    if (mat == null) continue;
                    try
                    {
                        var f = await Build(ctx, mat, clip, fps, ct).ConfigureAwait(false);
                        if (f != null) made++;
                    }
                    catch (OperationCanceledException) { return made; }
                    catch { }
                }
            }
            return made;
        }
    }
}
