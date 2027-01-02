using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Quiddre
{
    /// <summary>
    /// 跨平台内核。跟 Windows 桌面版共用同一套工程格式、渲染图和本地接口，
    /// 只是把界面剥掉，Linux 上由浏览器里的编辑器负责显示。
    ///
    /// 用法：
    ///   quiddre-core                          启动接口服务（默认 18923）
    ///   quiddre-core --browser                起完服务顺手把默认浏览器开到编辑器
    ///   quiddre-core --port 18923 --token xxx 指定端口与令牌
    ///   quiddre-core 工程路径 / x.qvd          直接打开这个工程
    ///   quiddre-core --stop                   让在跑的那份停下来
    ///   quiddre-core --selftest               跑渲染自检
    ///   quiddre-core --version                打印版本
    /// </summary>
    static class Program
    {
        static readonly object LogLock = new object();

        static int Main(string[] args)
        {
            AppDomain.CurrentDomain.UnhandledException += (s, e) =>
            {
                Log("未处理异常: " + e.ExceptionObject);
            };

            try { Settings.Load(); } catch (Exception ex) { Log("读取设置失败: " + ex.Message); }
            try { Ffmpeg.Init(Settings.Current); } catch (Exception ex) { Log("初始化 ffmpeg 失败: " + ex.Message); }

            // ffmpeg 覆盖优先级：命令行 --ffmpeg > 环境变量 QUIDDRE_FFMPEG > 设置文件 > PATH
            var envFf = Environment.GetEnvironmentVariable("QUIDDRE_FFMPEG");
            if (!string.IsNullOrWhiteSpace(envFf) && File.Exists(envFf)) Ffmpeg.Exe = envFf;
            for (int i = 0; i < args.Length - 1; i++)
                if (args[i] == "--ffmpeg") Ffmpeg.Exe = args[i + 1];

            // 参数不分先后：桌面文件/AppImage 的 wrapper 会在最前面塞一个 --browser，
            // 以前只认 args[0]，于是 "quiddre-video --version" 会一路起服务、永远不退出
            bool flagVersion = Has(args, "--version", "-v", "version");
            bool flagSelfTest = Has(args, "--selftest", "selftest");
            bool flagStop = Has(args, "--stop", "stop");

            static bool Has(string[] a, params string[] keys)
            {
                foreach (var x in a) foreach (var k in keys) if (x == k) return true;
                return false;
            }

            if (flagVersion)
            {
                Console.WriteLine("Quiddre Video " + ApiServer.Version);
                return 0;
            }

            if (flagSelfTest)
            {
                var ok = SelfTest.Run();
                Log(ok ? "自检通过" : "自检未通过");
                return ok ? 0 : 1;
            }

            // 端口先定下来，后面"已经有实例在跑"的判断、以及开浏览器都用这个端口
            int port = 18923;
            bool wantUi = false, wantHelp = false;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--port" && i + 1 < args.Length && int.TryParse(args[i + 1], out var p0)) port = p0;
                else if (args[i] == "--browser" || args[i] == "--ui" || args[i] == "--webui") wantUi = true;
                else if (args[i] == "--help" || args[i] == "-h") wantHelp = true;
            }
            if (port < 1024 || port > 65535) port = 18923;
            ApiServer.SetPort(port);

            if (wantHelp)
            {
                Console.WriteLine("用法: quiddre-video [--browser] [--port 18923] [--token 口令] [工程路径|.qvd]");
                Console.WriteLine("      quiddre-video --stop | --selftest | --version");
                return 0;
            }

            if (flagStop)
            {
                var stopped = ApiServer.StopExisting();
                Log(stopped ? "已让在跑的服务停下来" : "没有找到在跑的服务");
                return stopped ? 0 : 1;
            }

            // 已经有一份在跑（用户又双击了一个 .qvd，或者又点了一次启动）：
            // 把这次要开的工程交给它，自己直接退出，绝不开第二个进程去写同一个包。
            if (ApiServer.IsRunning())
            {
                var wanted0 = ApiServer.ProjectArg(args);
                if (wanted0 != null) { Handoff.Send("serve", wanted0); Log("已有实例在跑，已把 " + wanted0 + " 交给它打开"); }
                else Log($"已有实例在跑（http://127.0.0.1:{port}/studio.html），本次不重复启动");
                if (wantUi) OpenBrowser($"http://127.0.0.1:{port}/studio.html");
                return 0;
            }

            // 命令行里带工程路径（双击 .qvd / 工程目录）就先记下，起来直接打开它
            var rest = new List<string>();
            foreach (var arg in args)
            {
                try
                {
                    if (Qvd.IsQvd(arg) && File.Exists(arg))
                    {
                        var lastF = Path.Combine(
                            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                            "Quiddre Video", "last-project.txt");
                        Directory.CreateDirectory(Path.GetDirectoryName(lastF));
                        File.WriteAllText(lastF, arg);
                        Settings.Current.LastProject = arg;
                        Log("双击打开：" + arg);
                        continue;
                    }
                    if (Directory.Exists(arg) && File.Exists(Path.Combine(arg, "project.json")))
                    {
                        var lastF = Path.Combine(
                            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                            "Quiddre Video", "last-project.txt");
                        Directory.CreateDirectory(Path.GetDirectoryName(lastF));
                        File.WriteAllText(lastF, arg);
                        Settings.Current.LastProject = arg;
                        Log("打开工程：" + arg);
                        continue;
                    }
                }
                catch { }
                rest.Add(arg);
            }

            // SIGTERM / SIGINT：systemd stop、关终端、Ctrl+C 都要干净退出，别把端口占着
            var regs = new List<PosixSignalRegistration>();
            try
            {
                regs.Add(PosixSignalRegistration.Create(PosixSignal.SIGINT, c => { c.Cancel = true; ApiServer.RequestStop(); }));
                regs.Add(PosixSignalRegistration.Create(PosixSignal.SIGTERM, c => { c.Cancel = true; ApiServer.RequestStop(); }));
            }
            catch { /* 老系统/特殊平台没有就算了，进程被杀也能退出 */ }

            // 起完服务自己把浏览器开到编辑器（桌面图标、应用商店启动器走的就是这条）
            if (wantUi)
            {
                var uiPort = port;
                var t = new Thread(() => OpenUiWhenReady(uiPort)) { IsBackground = true };
                t.Start();
            }

            var a = new List<string> { "quiddre-core", "--serve" };
            a.AddRange(rest);
            Log($"内核启动  ffmpeg={Ffmpeg.Exe}  端口={port}" + (wantUi ? "  界面：自动开浏览器" : ""));
            try { return ApiServer.Run(a.ToArray()); }
            finally
            {
                foreach (var r in regs) { try { r.Dispose(); } catch { } }
            }
        }

        /// <summary>等端口真的起来了再把浏览器开过去，避免"打不开"的白屏。</summary>
        static void OpenUiWhenReady(int port)
        {
            for (int i = 0; i < 100; i++)
            {
                if (ApiServer.IsRunning()) break;
                Thread.Sleep(300);
            }
            OpenBrowser($"http://127.0.0.1:{port}/studio.html");
        }

        /// <summary>
        /// 打开默认浏览器。Linux 上按 xdg-open → gio open → $BROWSER → sensible-browser 依次试；
        /// 没有图形环境（纯 ssh / 服务器）就只打印地址，不报错也不假装打开了。
        /// </summary>
        static void OpenBrowser(string url)
        {
            if (!HasGraphicalSession())
            {
                Log("没有图形环境（DISPLAY / WAYLAND_DISPLAY 都没设），界面地址：" + url);
                Console.WriteLine("界面地址：" + url);
                return;
            }

            var tries = new List<(string exe, string[] argv)>();
            if (OperatingSystem.IsLinux())
            {
                tries.Add(("xdg-open", new[] { url }));
                tries.Add(("gio", new[] { "open", url }));
                var envBrowser = Environment.GetEnvironmentVariable("BROWSER");
                if (!string.IsNullOrWhiteSpace(envBrowser))
                    tries.Add((envBrowser.Split(' ')[0], new[] { url }));
                tries.Add(("sensible-browser", new[] { url }));
            }
            else if (OperatingSystem.IsMacOS())
            {
                tries.Add(("open", new[] { url }));
            }

            foreach (var (exe, argv) in tries)
            {
                try
                {
                    var psi = new ProcessStartInfo(exe) { UseShellExecute = false };
                    foreach (var v in argv) psi.ArgumentList.Add(v);
                    using var p = Process.Start(psi);
                    Log("已用 " + exe + " 打开界面：" + url);
                    return;
                }
                catch (Exception ex) { Log("用 " + exe + " 打开界面失败：" + ex.Message); }
            }

            try
            {
                var psi = new ProcessStartInfo(url) { UseShellExecute = true };
                Process.Start(psi);
                Log("已用系统默认程序打开界面：" + url);
                return;
            }
            catch (Exception ex) { Log("打开界面失败：" + ex.Message); }

            Console.WriteLine("没找到能打开浏览器的程序，请手动访问：" + url);
        }

        /// <summary>有没有图形会话：WSL/容器/纯 ssh 上不该去调 xdg-open。</summary>
        static bool HasGraphicalSession()
        {
            if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()) return true;
            bool x11 = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY"));
            bool wl = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
            return x11 || wl;
        }

        static void Log(string msg)
        {
            try
            {
                var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {msg}";
                Console.WriteLine(line);
                var dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "Quiddre Video");
                Directory.CreateDirectory(dir);
                lock (LogLock) File.AppendAllText(Path.Combine(dir, "core.log"), line + Environment.NewLine, Encoding.UTF8);
            }
            catch { }
        }
    }
}
