using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Quiddre
{
    public static class Ffmpeg
    {
        // Linux 上可执行文件名不带 .exe，这里按平台自动选
        public static readonly string ExeName = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
        public static string Exe = ExeName;
        static readonly Regex TimeRe = new Regex(@"time=(\d+):(\d+):(\d+(?:\.\d+)?)", RegexOptions.Compiled);

        public static void Init(AppSettings st)
        {
            var baseDir = AppDomain.CurrentDomain.BaseDirectory;
            var found = Resolve(st?.FfmpegPath, ExeName, baseDir);
            if (!File.Exists(found)) EnsureDeployed(baseDir);
            Exe = Resolve(st?.FfmpegPath, ExeName, baseDir);
        }

        /// <summary>
        /// 发行包里 ffmpeg 不直接放二进制，而是压成 tools\ffmpeg.cab（61.5MB → 17.4MB），
        /// 下载包能小三分之一。第一次运行时用系统自带的 expand.exe 解出来，
        /// 不引入任何第三方解压库；解完就一直在，后续启动不重复解。
        /// </summary>
        public static void EnsureDeployed(string baseDir)
        {
            if (!OperatingSystem.IsWindows()) return;
            try
            {
                var tools = Path.Combine(baseDir, "tools");
                var exe = Path.Combine(tools, ExeName);
                if (File.Exists(exe) && new FileInfo(exe).Length > 4L * 1024 * 1024) return;
                var cab = Path.Combine(tools, "ffmpeg.cab");
                if (!File.Exists(cab)) return;

                var tmp = Path.Combine(Path.GetTempPath(), "qvideo_ff_" + Guid.NewGuid().ToString("N").Substring(0, 6));
                Directory.CreateDirectory(tmp);
                try
                {
                    var psi = new ProcessStartInfo("expand.exe", $"\"{cab}\" -F:{ExeName} \"{tmp}\"")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    };
                    using (var p = Process.Start(psi))
                    {
                        if (p != null) p.WaitForExit(180000);
                    }
                    // expand 解出来的文件名不一定叫 ffmpeg.exe（它按 cab 基名命名），
                    // 所以按体积认那个大文件，再改名搬回去。
                    var got = Directory.GetFiles(tmp)
                        .OrderByDescending(f => new FileInfo(f).Length)
                        .FirstOrDefault(f => new FileInfo(f).Length > 4L * 1024 * 1024);
                    if (got != null)
                    {
                        try { if (File.Exists(exe)) File.Delete(exe); } catch { }
                        File.Move(got, exe);
                    }
                }
                finally { try { Directory.Delete(tmp, true); } catch { } }
            }
            catch { }
        }

        static string Resolve(string configured, string fileName, string baseDir)
        {
            if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured)) return configured;
            var local = Path.Combine(baseDir, "tools", fileName);
            if (File.Exists(local)) return local;
            var local2 = Path.Combine(baseDir, fileName);
            if (File.Exists(local2)) return local2;
            return FindInPath(fileName) ?? fileName;
        }

        /// <summary>在 PATH 里找可执行文件，返回绝对路径；找不到返回 null。</summary>
        static string FindInPath(string fileName)
        {
            var path = Environment.GetEnvironmentVariable("PATH");
            if (string.IsNullOrWhiteSpace(path)) return null;
            foreach (var dir in path.Split(Path.PathSeparator))
            {
                if (string.IsNullOrWhiteSpace(dir)) continue;
                try
                {
                    var full = Path.Combine(dir.Trim(), fileName);
                    if (File.Exists(full)) return full;
                }
                catch { }
            }
            return null;
        }

        public static bool Available()
        {
            try
            {
                var psi = new ProcessStartInfo(Exe, "-hide_banner -version")
                { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
                using var p = Process.Start(psi);
                p.WaitForExit(4000);
                return p.HasExited && p.ExitCode == 0;
            }
            catch { return false; }
        }

        /// <summary>
        /// 只用 ffmpeg 自己探测素材：解析 `ffmpeg -i` 的输出，不再依赖 ffprobe（少一个 70MB 的二进制）。
        /// </summary>
        public static MediaItem ProbeMedia(string path, string thumbPath)
        {
            var item = new MediaItem { Path = path, Name = Path.GetFileName(path) };
            try
            {
                var log = RunCapture(Exe, new[] { "-hide_banner", "-i", path }, 20000);
                var dur = Regex.Match(log, @"Duration:\s*(\d+):(\d+):(\d+(?:\.\d+)?)");
                if (dur.Success)
                {
                    item.Duration = int.Parse(dur.Groups[1].Value) * 3600
                                    + int.Parse(dur.Groups[2].Value) * 60
                                    + double.Parse(dur.Groups[3].Value, CultureInfo.InvariantCulture);
                }
                foreach (var line in log.Split('\n'))
                {
                    if (!line.Contains("Stream #")) continue;
                    if (line.Contains(" Video:") && !item.HasVideo)
                    {
                        item.HasVideo = true;
                        var dim = Regex.Match(line, @"\b(\d{2,5})x(\d{2,5})\b");
                        if (dim.Success)
                        {
                            item.Width = int.Parse(dim.Groups[1].Value);
                            item.Height = int.Parse(dim.Groups[2].Value);
                        }
                        var fps = Regex.Match(line, @"([\d.]+)\s*fps");
                        if (fps.Success) item.Fps = double.Parse(fps.Groups[1].Value, CultureInfo.InvariantCulture);
                    }
                    else if (line.Contains(" Audio:")) item.HasAudio = true;
                }
            }
            catch { }
            if (item.Kind == ClipKind.Image && item.Duration <= 0) item.Duration = 5;
            if (thumbPath != null && item.HasVideo)
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(thumbPath));
                    var ss = Math.Min(1.0, Math.Max(0.1, item.Duration / 2));
                    RunCapture(Exe, new[] { "-hide_banner", "-y", "-ss", ss.ToString(CultureInfo.InvariantCulture), "-i", path,
                        "-frames:v", "1", "-vf", "scale=320:-2", "-q:v", "3", thumbPath }, 20000);
                    if (File.Exists(thumbPath)) item.Thumb = thumbPath;
                }
                catch { }
            }
            return item;
        }

        public static string RunCapture(string exe, string[] args, int timeoutMs = 60000)
        {
            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            var sb = new StringBuilder();
            p.OutputDataReceived += (s, e) => { if (e.Data != null) sb.AppendLine(e.Data); };
            p.ErrorDataReceived += (s, e) => { if (e.Data != null) sb.AppendLine(e.Data); };
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            if (!p.WaitForExit(timeoutMs))
            {
                try { p.Kill(); } catch { }
                return sb.ToString();
            }
            p.WaitForExit();
            return sb.ToString();
        }

        /// <summary>跑一次只关心成败的命令，返回退出码。探测硬件编码器就用它。</summary>
        public static int RunExit(string exe, string[] args, int timeoutMs = 30000)
        {
            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            var drain = Task.Run(() =>
            {
                try { p.StandardOutput.ReadToEnd(); } catch { }
                try { p.StandardError.ReadToEnd(); } catch { }
            });
            if (!p.WaitForExit(timeoutMs))
            {
                try { p.Kill(); } catch { }
                return -1;
            }
            drain.Wait(2000);
            return p.ExitCode;
        }

        public static async Task<int> RunAsync(IEnumerable<string> args, string workingDir, double totalSeconds,
            Action<string> onLog, Action<double> onProgress, CancellationToken ct, bool lowPriority = false,
            bool idle = false)
        {
            var psi = new ProcessStartInfo(Exe)
            {
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                CreateNoWindow = true,
                StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = workingDir ?? Environment.CurrentDirectory
            };
            foreach (var a in args) psi.ArgumentList.Add(a);

            using var p = new Process();
            p.StartInfo = psi;
            p.Start();
            // 后台渲染降优先级：预览/导出还在跑的时候，播放线程和界面不能被它压住，
            // 这就是以前"播一会儿卡一下"的直接来源之一。
            // 边播边渲时用 Idle：播放线程优先，渲染只在空闲 CPU 上慢慢补，
            // 这样播放期间不会因为后台这一段抢 CPU 而卡一下
            if (lowPriority)
            {
                try { p.PriorityClass = idle ? ProcessPriorityClass.Idle : ProcessPriorityClass.BelowNormal; }
                catch { }
            }
            var log = new StringBuilder();
            using var reg = ct.Register(() => { try { if (!p.HasExited) p.Kill(); } catch { } });

            while (!p.StandardError.EndOfStream)
            {
                var line = await p.StandardError.ReadLineAsync().ConfigureAwait(false);
                if (line == null) break;
                log.AppendLine(line);
                onLog?.Invoke(line);
                var m = TimeRe.Match(line);
                if (m.Success && totalSeconds > 0)
                {
                    var sec = int.Parse(m.Groups[1].Value) * 3600 + int.Parse(m.Groups[2].Value) * 60
                              + double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
                    onProgress?.Invoke(Math.Min(1, sec / totalSeconds));
                }
            }
            await p.WaitForExitAsync(ct).ConfigureAwait(false);
            return p.ExitCode;
        }

        public static List<(double start, double end)> DetectSilence(string path, double noiseDb = -32, double minDur = 0.35)
        {
            var res = new List<(double, double)>();
            var log = RunCapture(Exe, new[] { "-hide_banner", "-i", path, "-af",
                $"silencedetect=noise={noiseDb.ToString(CultureInfo.InvariantCulture)}dB:d={minDur.ToString(CultureInfo.InvariantCulture)}",
                "-f", "null", "-" }, 120000);
            double? cur = null;
            foreach (var line in log.Split('\n'))
            {
                var m1 = Regex.Match(line, @"silence_start:\s*(-?[\d\.]+)");
                if (m1.Success) cur = double.Parse(m1.Groups[1].Value, CultureInfo.InvariantCulture);
                var m2 = Regex.Match(line, @"silence_end:\s*(-?[\d\.]+)");
                if (m2.Success && cur.HasValue)
                {
                    var e = double.Parse(m2.Groups[1].Value, CultureInfo.InvariantCulture);
                    if (e > cur.Value) res.Add((Math.Max(0, cur.Value), e));
                    cur = null;
                }
            }
            return res;
        }

        public static List<double> DetectScenes(string path, double threshold = 0.35)
        {
            var res = new List<double>();
            var log = RunCapture(Exe, new[] { "-hide_banner", "-i", path, "-vf",
                $"select='gt(scene,{threshold.ToString(CultureInfo.InvariantCulture)})',showinfo", "-f", "null", "-" }, 180000);
            foreach (var line in log.Split('\n'))
            {
                var m = Regex.Match(line, @"pts_time:([\d\.]+)");
                if (m.Success) res.Add(double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));
            }
            return res;
        }

        /// <summary>
        /// 找节拍/重音的位置，给"一键卡点"用。
        /// 做法是最朴素也最稳的那种：解码成单声道 PCM，按 23 毫秒一帧算能量，
        /// 看能量的对数跳变（起音），再做阈值和最小间隔过滤。
        /// 不追求音乐学意义的拍号，只要"画面能踩上去"的点。
        /// </summary>
        public static List<double> DetectBeats(string path, double minGap = 0.22, double sensitivity = 1.0)
        {
            const int rate = 11025;
            const int hop = 256;
            byte[] pcm;
            var psi = new ProcessStartInfo(Exe)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var a in new[] { "-hide_banner", "-v", "error", "-i", path, "-vn", "-ac", "1",
                "-ar", rate.ToString(CultureInfo.InvariantCulture), "-f", "s16le", "-" })
                psi.ArgumentList.Add(a);

            using (var p = Process.Start(psi))
            {
                using (var ms = new MemoryStream())
                {
                    var errTask = p.StandardError.ReadToEndAsync();
                    p.StandardOutput.BaseStream.CopyTo(ms);
                    p.WaitForExit();
                    errTask.Wait(1000);
                    pcm = ms.ToArray();
                }
            }
            if (pcm.Length < hop * 8) return new List<double>();

            int frames = pcm.Length / (hop * 2);
            var energy = new double[frames];
            for (int i = 0; i < frames; i++)
            {
                double sum = 0;
                int baseIdx = i * hop * 2;
                for (int j = 0; j < hop; j++)
                {
                    short s = BitConverter.ToInt16(pcm, baseIdx + j * 2);
                    sum += (double)s * s;
                }
                energy[i] = Math.Sqrt(sum / hop) / 32768.0;
            }

            // 起音：能量对数的一阶正差，负的一半直接丢掉
            var onset = new double[frames];
            for (int i = 1; i < frames; i++)
            {
                var d = Math.Log(1 + energy[i] * 40) - Math.Log(1 + energy[i - 1] * 40);
                onset[i] = Math.Max(0, d);
            }
            // 三点平滑，避免单个毛刺当成拍子
            var sm = new double[frames];
            for (int i = 0; i < frames; i++)
            {
                double s = 0; int n = 0;
                for (int k = -1; k <= 1; k++)
                {
                    var j = i + k;
                    if (j < 0 || j >= frames) continue;
                    s += onset[j]; n++;
                }
                sm[i] = n > 0 ? s / n : 0;
            }

            double mean = sm.Average();
            double th = Math.Max(0.004, mean * (1.35 - 0.35 * Math.Max(0.2, Math.Min(1.3, sensitivity))));
            var beats = new List<double>();
            double lastT = -10;
            var hopSec = (double)hop / rate;
            for (int i = 1; i < frames - 1; i++)
            {
                if (sm[i] < th) continue;
                if (sm[i] < sm[i - 1] || sm[i] < sm[i + 1]) continue;   // 只取局部峰
                var t = i * hopSec;
                if (t - lastT < minGap) continue;
                beats.Add(Math.Round(t, 3));
                lastT = t;
            }
            return beats;
        }

        public static void ExtractWav(string path, string outWav, double maxSeconds = 0)
        {
            var args = new List<string> { "-hide_banner", "-y", "-i", path };
            if (maxSeconds > 0) { args.Add("-t"); args.Add(maxSeconds.ToString(CultureInfo.InvariantCulture)); }
            args.AddRange(new[] { "-vn", "-ac", "1", "-ar", "16000", "-f", "wav", outWav });
            RunCapture(Exe, args.ToArray(), 300000);
        }
    }
}
