using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
#if !QUIDDRE_CORE
using System.Speech.Synthesis;
#endif
using System.Threading;
using System.Threading.Tasks;
using Whisper.net;

namespace Quiddre
{
    public class SubtitleSeg
    {
        public double Start;
        public double End;
        public string Text;
    }

    public static class AiTools
    {
        public static List<(string name, string culture)> Voices()
        {
            var list = new List<(string, string)>();
#if QUIDDRE_CORE
            // Linux 上没 System.Speech，走 espeak-ng
            if (EspeakExe() != null)
            {
                list.Add(("中文（espeak-ng）", "zh"));
                list.Add(("English (espeak-ng)", "en"));
            }
            return list;
#else
            try
            {
                using var synth = new SpeechSynthesizer();
                foreach (var v in synth.GetInstalledVoices())
                {
                    if (!v.Enabled) continue;
                    list.Add((v.VoiceInfo.Name, v.VoiceInfo.Culture.Name));
                }
            }
            catch { }
            return list;
#endif
        }

        public static string DefaultVoice()
        {
            var all = Voices();
            foreach (var v in all) if (v.culture.StartsWith("zh")) return v.name;
            return all.Count > 0 ? all[0].name : null;
        }

        public static void Synthesize(string text, string outWav, string voice, int rate = 0)
        {
#if QUIDDRE_CORE
            var exe = EspeakExe();
            if (exe == null) throw new Exception("系统里没有 espeak-ng，先装：sudo apt install espeak-ng");
            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                CreateNoWindow = true
            };
            var lang = string.IsNullOrWhiteSpace(voice) ? "zh" : voice.Trim();
            if (lang.Contains("-")) lang = lang.Split('-')[0];
            psi.ArgumentList.Add("-v"); psi.ArgumentList.Add(lang == "zh" ? "cmn" : lang);
            psi.ArgumentList.Add("-s"); psi.ArgumentList.Add(Math.Max(80, 175 + rate * 12).ToString());
            psi.ArgumentList.Add("-w"); psi.ArgumentList.Add(outWav);
            psi.ArgumentList.Add("--");
            psi.ArgumentList.Add(text ?? "");
            using var p = Process.Start(psi);
            p.StandardError.ReadToEnd();
            p.WaitForExit();
            if (p.ExitCode != 0 || !File.Exists(outWav)) throw new Exception("espeak-ng 合成失败，退出码 " + p.ExitCode);
#else
            using var synth = new SpeechSynthesizer();
            try { if (voice != null) synth.SelectVoice(voice); } catch { }
            synth.Rate = Math.Max(-5, Math.Min(5, rate));
            synth.SetOutputToWaveFile(outWav);
            synth.Speak(text);
            synth.SetOutputToNull();
#endif
        }

#if QUIDDRE_CORE
        static string EspeakExe()
        {
            foreach (var name in new[] { "espeak-ng", "espeak" })
            {
                try
                {
                    var psi = new ProcessStartInfo(name) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
                    psi.ArgumentList.Add("--version");
                    using var p = Process.Start(psi);
                    if (p == null) continue;
                    p.StandardOutput.ReadToEnd();
                    p.StandardError.ReadToEnd();
                    p.WaitForExit(2000);
                    return name;
                }
                catch { }
            }
            return null;
        }
#endif

        /// <summary>
        /// 轻量包只带 Whisper 的托管壳、不带 native 运行库。这里只看文件在不在，不真的加载，
        /// 好让界面提前把入口标明白，而不是等用户点下去再报错。
        /// </summary>
        public static bool NativeEnginePresent()
        {
            try
            {
                var baseDir = AppContext.BaseDirectory ?? "";
                string libName = OperatingSystem.IsWindows() ? "whisper.dll"
                    : OperatingSystem.IsMacOS() ? "libwhisper.dylib" : "libwhisper.so";
                if (File.Exists(Path.Combine(baseDir, libName))) return true;
                var rt = Path.Combine(baseDir, "runtimes");
                if (!Directory.Exists(rt)) return false;
                foreach (var f in Directory.EnumerateFiles(rt, "*", SearchOption.AllDirectories))
                    if (string.Equals(Path.GetFileName(f), libName, StringComparison.OrdinalIgnoreCase)) return true;
            }
            catch { }
            return false;
        }

        public static string ModelDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Quiddre Video", "models");
        public static string DefaultModelPath => Path.Combine(ModelDir, "ggml-base.bin");
        public const string ModelUrl = "https://hf-mirror.com/ggerganov/whisper.cpp/resolve/main/ggml-base.bin";

        public static async Task DownloadModel(string dest, Action<double> progress, CancellationToken ct)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(dest));
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
            using var resp = await http.GetAsync(ModelUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();
            var total = resp.Content.Headers.ContentLength ?? 0;
            await using var input = await resp.Content.ReadAsStreamAsync(ct);
            await using var output = File.Create(dest + ".part");
            var buf = new byte[81920];
            long read = 0;
            int n;
            while ((n = await input.ReadAsync(buf, 0, buf.Length, ct)) > 0)
            {
                await output.WriteAsync(buf, 0, n, ct);
                read += n;
                if (total > 0) progress?.Invoke((double)read / total);
            }
            output.Close();
            if (File.Exists(dest)) File.Delete(dest);
            File.Move(dest + ".part", dest);
        }

        public static async Task<List<SubtitleSeg>> TranscribeAsync(string wavPath, string modelPath, Action<string> log, CancellationToken ct)
        {
            var list = new List<SubtitleSeg>();
            WhisperFactory factory;
            try
            {
                factory = WhisperFactory.FromPath(modelPath);
            }
            catch (Exception ex)
            {
                // 轻量包只带托管壳、不带 Whisper 的 native 运行库，加载必然失败；
                // 完整版走到这里通常是模型文件坏了。两种情况都给一句能看懂的话，不甩原始异常。
                throw new InvalidOperationException(
                    "语音识别没跑起来：" + ex.Message +
                    "\n轻量版不带 Whisper 的 native 运行库（runtimes 目录），语音转字幕要用完整版；" +
                    "完整版报这个错，多半是模型文件不完整，删掉重新下载一次。", ex);
            }
            using var owned = factory;
            var builder = factory.CreateBuilder().WithLanguage("zh")
                .WithThreads(Math.Max(2, Environment.ProcessorCount - 1));
            using var processor = builder.Build();
            await using var fs = File.OpenRead(wavPath);
            await foreach (var seg in processor.ProcessAsync(fs, ct))
            {
                var text = (seg.Text ?? "").Trim();
                if (string.IsNullOrWhiteSpace(text)) continue;
                list.Add(new SubtitleSeg { Start = seg.Start.TotalSeconds, End = seg.End.TotalSeconds, Text = text });
            }
            return list;
        }
    }
}
