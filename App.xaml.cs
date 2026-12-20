using System;
using System.IO;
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
            // 双击 .qvd 走这里：Explorer 把文件路径当第一个参数传进来
            if (args.Length > 1 && !args[1].StartsWith("--"))
            {
                var arg = args[1].Trim().Trim('"');
                if (Qvd.IsQvd(arg) || System.IO.Directory.Exists(arg))
                {
                    Settings.Current.LastProject = arg;
                    Settings.Save();
                }
            }
            // 自动播放测试：--playtest:<工程目录>，播放 15 秒后把卡顿情况写进 %TEMP%\quiddre_playtest.log
            if (args.Length > 1 && args[1].StartsWith("--playtest", StringComparison.OrdinalIgnoreCase))
            {
                var proj = args[1].Contains(":")
                    ? args[1].Substring(args[1].IndexOf(':') + 1)
                    : (args.Length > 2 ? args[2] : Settings.Current.LastProject);
                proj = proj?.Trim().Trim('"').TrimEnd('\\');
                var win = new MainWindow();
                win.Show();
                win.Dispatcher.BeginInvoke(new Action(() => win.RunPlayTest(proj)), DispatcherPriority.Background);
                return;
            }
            new MainWindow().Show();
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
