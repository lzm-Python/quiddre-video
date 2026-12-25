using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Threading;

namespace Quiddre
{
    public partial class App : Application
    {
        protected override void OnStartup(StartupEventArgs e)
        {
            DispatcherUnhandledException += (s, a) =>
            {
                Log(a.Exception);
                var args0 = Environment.GetCommandLineArgs();
                if (args0.Length > 1 && (args0[1] == "--selftest" || args0[1] == "--serve")) { a.Handled = true; Shutdown(1); return; }
                MessageBox.Show("Quiddre Video 遇到错误：\n" + a.Exception.Message, "Quiddre Video");
                a.Handled = true;
            };
            AppDomain.CurrentDomain.UnhandledException += (s, a) => Log((Exception)a.ExceptionObject);
            base.OnStartup(e);
            Settings.Load();
            MarkInstall();
            try { FileAssoc.Ensure(); } catch { }   // 双击 .qvd 直接开，绿色版也一样

            var args = Environment.GetCommandLineArgs();
            if (args.Length > 1 && args[1] == "--selftest")
            {
                int rc = 1;
                var th = new System.Threading.Thread(() => { rc = SelfTest.Run() ? 0 : 1; });
                th.Start();
                th.Join();
                Shutdown(rc);
                return;
            }
            if (args.Length > 1 && args[1] == "--serve")
            {
                ShutdownMode = ShutdownMode.OnExplicitShutdown;
                var srv = new System.Threading.Thread(() =>
                {
                    int rc = ApiServer.Run(args);
                    Dispatcher.Invoke(() => Shutdown(rc));
                });
                srv.IsBackground = true;
                srv.Start();
                return;
            }
            if (args.Length > 1 && args[1] == "--stop")
            {
                ApiServer.StopExisting();
                Shutdown(0);
                return;
            }
            if (args.Length > 2 && args[1] == "--open" && System.IO.Directory.Exists(args[2]))
            {
                Settings.Current.LastProject = args[2];
                Settings.Save();
            }
            // 自动播放测试：--playtest:<工程目录>，播放 15 秒后把卡顿情况写进 %TEMP%\quiddre_playtest.log
            // 参数位置不固定（有的启动方式会把 exe 自己塞进 args[0]），所以整串里找一下；
            // 也要放在双击关联之前，否则这串参数会被当成工程路径递交给已经开着的窗口
            var ptArg = args.FirstOrDefault(a => a != null && a.StartsWith("--playtest", StringComparison.OrdinalIgnoreCase));
            if (ptArg != null)
            {
                var proj = ptArg.Contains(":")
                    ? ptArg.Substring(ptArg.IndexOf(':') + 1)
                    : Settings.Current.LastProject;
                proj = proj?.Trim().Trim('"').TrimEnd('\\');
                var win = new MainWindow();
                win.Show();
                win.Dispatcher.BeginInvoke(new Action(() => win.RunPlayTest(proj)), DispatcherPriority.Background);
                return;
            }
            // 双击 .qvd 走这里：Explorer 把文件路径当第一个参数传进来
            var wanted = ApiServer.ProjectArg(args);
            if (wanted != null)
            {
                Settings.Current.LastProject = wanted;
                Settings.Save();
            }

            // ── 单实例：同一时间只留一份在跑 ──
            // 网页版（--serve）已经在跑，就把这次的工程交给它，网页里会自己刷新；
            // 桌面版已经在跑，就交给那个窗口，不另开一个进程去写同一个包。
            if (ApiServer.IsRunning())
            {
                Handoff.Send("serve", wanted);
                // 网页版在跑：把工程交给它，顺手把网页带到前台，别让用户以为双击没反应
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("http://127.0.0.1:18923/studio.html") { UseShellExecute = true }); } catch { }
                Shutdown(0);
                return;
            }
            if (!TakeSingleInstance())
            {
                Handoff.Send("gui", wanted);
                Shutdown(0);
                return;
            }
            Handoff.Sweep();
            new MainWindow().Show();
        }

        static System.Threading.Mutex _single;
        static bool _held;

        /// <summary>抢桌面版单实例锁；抢不到说明已经有一个窗口在跑。</summary>
        static bool TakeSingleInstance()
        {
            try
            {
                _single = new System.Threading.Mutex(false, @"Local\Quiddre.Video.Desktop");
                _held = _single.WaitOne(0);
                return _held;
            }
            catch { return true; }   // 锁本身出问题就别拦着用户
        }

        protected override void OnExit(ExitEventArgs e)
        {
            try { if (_held && _single != null) _single.ReleaseMutex(); } catch { }
            base.OnExit(e);
        }

        /// <summary>
        /// 把程序位置记到注册表，供 Agnes 等外部程序定位。
        /// HKCU\Software\Quiddre Video\ 下写 InstallPath / ExePath / Version。
        /// </summary>
        static void MarkInstall()
        {
            try
            {
                var dir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
                using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Quiddre Video"))
                {
                    if (k == null) return;
                    k.SetValue("InstallPath", dir);
                    k.SetValue("ExePath", Path.Combine(dir, "QuiddreVideo.exe"));
                    k.SetValue("Version", ApiServer.Version);
                }
            }
            catch { }
        }

        static void Log(Exception ex)
        {
            try
            {
                var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Quiddre Video");
                Directory.CreateDirectory(dir);
                File.AppendAllText(Path.Combine(dir, "crash.log"),
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {ex}\n\n");
            }
            catch { }
        }
    }
}
