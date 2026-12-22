using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Quiddre
{
    /// <summary>
    /// 跨平台内核。跟 Windows 桌面版共用同一套工程格式、渲染图和本地接口，
    /// 只是把界面剥掉，Linux 上由网页壳负责显示。
    ///
    /// 用法：
    ///   quiddre-core                          启动接口服务（默认 18923）
    ///   quiddre-core --port 18923 --token xxx 指定端口与令牌
    ///   quiddre-core --selftest               跑渲染自检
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

            if (args.Length > 0 && (args[0] == "--selftest" || args[0] == "selftest"))
            {
                var ok = SelfTest.Run();
                Log(ok ? "自检通过" : "自检未通过");
                return ok ? 0 : 1;
            }

            // 已经有一份在跑（用户又双击了一个 .qvd，或者又点了一次启动）：
            // 把这次要开的工程交给它，自己直接退出，绝不开第二个进程去写同一个包。
            for (int i = 0; i < args.Length - 1; i++)
                if (args[i] == "--port" && int.TryParse(args[i + 1], out var p0)) ApiServer.SetPort(p0);
            if (args.Length > 0 && (args[0] == "--stop" || args[0] == "stop"))
            {
                var stopped = ApiServer.StopExisting();
                Log(stopped ? "已让在跑的服务停下来" : "没有找到在跑的服务");
                return stopped ? 0 : 1;
            }
            if (ApiServer.IsRunning())
            {
                var wanted0 = ApiServer.ProjectArg(args);
                if (wanted0 != null) { Handoff.Send("serve", wanted0); Log("已有实例在跑，已把 " + wanted0 + " 交给它打开"); }
                else Log("已有实例在跑，本次不重复启动");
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

            // 其余情况都进服务模式：ApiServer 从 args[2] 开始读 --port / --token
            var a = new List<string> { "quiddre-core", "--serve" };
            a.AddRange(rest);
            Log($"内核启动  ffmpeg={Ffmpeg.Exe}");
            return ApiServer.Run(a.ToArray());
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
