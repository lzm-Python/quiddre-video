using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Windows.Forms;
using Microsoft.Win32;

static class Program
{
    const string AppName = "Quiddre Video";
    const string ResourceName = "payload";
    const string SetupKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\QuiddreVideo";

    static string DefaultDir
    {
        get
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\Quiddre Video");
        }
    }

    [STAThread]
    static void Main(string[] args)
    {
        bool uninstall = false;
        bool silent = false;
        string dir = null;
        bool noShortcut = false;
        foreach (string a in args)
        {
            string s = a.ToLowerInvariant();
            if (s == "/uninstall" || s == "-uninstall") uninstall = true;
            else if (s == "/s" || s == "/silent" || s == "-silent") silent = true;
            else if (s.StartsWith("/dir=")) dir = a.Substring(5).Trim('"');
            else if (s == "/noshortcut") noShortcut = true;
        }

        if (uninstall)
        {
            Uninstall();
            return;
        }

#if UNINSTALL_ONLY
        return;
#else
        if (silent)
        {
            string target = string.IsNullOrEmpty(dir) ? DefaultDir : dir;
            string msg;
            bool ok = Install(target, !noShortcut, !noShortcut, false, out msg);
            Environment.ExitCode = ok ? 0 : 1;
            return;
        }

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        if (!RuntimePresent())
        {
            string archText = ArchLabel;
            string tip = "这台电脑还没装 .NET 8 桌面运行时（" + archText + "）。\n\n"
                + "Quiddre Video 需要它才能启动，运行时不装，装完也打不开。\n\n"
                + "点「是」打开官方下载页，装完再回来运行本安装程序。\n"
                + "点「否」仍然继续安装（适合先装软件、稍后补运行时）。";
            DialogResult r = MessageBox.Show(tip, AppName + " 安装程序", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
            if (r == DialogResult.Yes)
            {
                try
                {
                    Process.Start("https://dotnet.microsoft.com/zh-cn/download/dotnet/8.0");
                }
                catch { }
                return;
            }
        }

        Application.Run(new InstallForm(dir));
#endif
    }

#if !UNINSTALL_ONLY
    static string ArchLabel
    {
        get
        {
#if X86BUILD
            return "32 位";
#else
            return "64 位";
#endif
        }
    }

    // 检测对应架构的 .NET 8 桌面运行时是否已安装
    public static bool RuntimePresent()
    {
        try
        {
            string root;
#if X86BUILD
            root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"dotnet\shared\Microsoft.WindowsDesktop.App");
#else
            root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"dotnet\shared\Microsoft.WindowsDesktop.App");
#endif
            if (Directory.Exists(root))
            {
                foreach (string d in Directory.GetDirectories(root))
                {
                    string name = Path.GetFileName(d);
                    if (name.StartsWith("8.")) return true;
                }
            }
            // 兜底：注册表里查
            string regPath;
#if X86BUILD
            regPath = @"SOFTWARE\WOW6432Node\dotnet\Setup\InstalledVersions\x86";
#else
            regPath = @"SOFTWARE\dotnet\Setup\InstalledVersions\x64";
#endif
            using (RegistryKey k = Registry.LocalMachine.OpenSubKey(regPath))
            {
                if (k != null) return true;
            }
        }
        catch { }
        return false;
    }
#endif

#if !UNINSTALL_ONLY
    public static bool Install(string dir, bool desktopShortcut, bool startMenu, bool launch, out string message)
    {
        message = "";
        try
        {
            if (Directory.Exists(dir))
            {
                foreach (string f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                {
                    try { File.SetAttributes(f, FileAttributes.Normal); } catch { }
                }
            }
            Directory.CreateDirectory(dir);

            Assembly asm = Assembly.GetExecutingAssembly();
            using (Stream raw = asm.GetManifestResourceStream(ResourceName))
            {
                if (raw == null) { message = "安装包不完整，找不到内部数据。"; return false; }
                using (ZipArchive za = new ZipArchive(raw, ZipArchiveMode.Read))
                {
                    foreach (ZipArchiveEntry e in za.Entries)
                    {
                        string rel = e.FullName.Replace('/', '\\');
                        string target = Path.Combine(dir, rel);
                        if (rel.EndsWith("\\"))
                        {
                            Directory.CreateDirectory(target);
                            continue;
                        }
                        string parent = Path.GetDirectoryName(target);
                        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                        e.ExtractToFile(target, true);
                    }
                }
            }

            string exe = Path.Combine(dir, "QuiddreVideo.exe");
            if (!File.Exists(exe)) { message = "安装包内缺少主程序。"; return false; }

            // 卸载程序由安装包自带，避免把 20MB 的安装器再复制一份
            string uninstaller = Path.Combine(dir, "uninstall.exe");
            if (!File.Exists(uninstaller))
            {
                try
                {
                    string self = Assembly.GetExecutingAssembly().Location;
                    if (!string.Equals(self, uninstaller, StringComparison.OrdinalIgnoreCase))
                        File.Copy(self, uninstaller, true);
                }
                catch { }
            }

            if (startMenu)
            {
                string programs = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
                CreateShortcut(Path.Combine(programs, AppName + ".lnk"), exe, dir, AppName);
            }
            if (desktopShortcut)
            {
                string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                CreateShortcut(Path.Combine(desktop, AppName + ".lnk"), exe, dir, AppName);
            }

            WriteUninstallKey(dir, exe);
            RegisterQvd(dir, exe);

            if (launch)
            {
                try { Process.Start(new ProcessStartInfo(exe) { WorkingDirectory = dir }); } catch { }
            }
            return true;
        }
        catch (Exception ex)
        {
            message = ex.Message;
            return false;
        }
    }

    static void WriteUninstallKey(string dir, string exe)
    {
        using (RegistryKey k = Registry.CurrentUser.CreateSubKey(SetupKey))
        {
            k.SetValue("DisplayName", AppName);
            k.SetValue("DisplayVersion", "2.2.1");
            k.SetValue("Publisher", "Quiddre (LZM)");
            k.SetValue("InstallLocation", dir);
            k.SetValue("DisplayIcon", exe);
            k.SetValue("UninstallString", "\"" + Path.Combine(dir, "uninstall.exe") + "\" /uninstall");
            k.SetValue("QuietUninstallString", "\"" + Path.Combine(dir, "uninstall.exe") + "\" /uninstall");
            k.SetValue("NoModify", 1, RegistryValueKind.DWord);
            k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        }
    }

    /* 2.1.1：把 .qvd 挂到本程序上 —— 装完就能双击打开工程文件 */
    static void RegisterQvd(string dir, string exe)
    {
        try
        {
            const string ProgId = "Quiddre.Video.Document";
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(@"Software\Classes\.qvd"))
                k.SetValue("", ProgId);
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(@"Software\Classes\" + ProgId))
            {
                k.SetValue("", "Quiddre Video 工程");
                k.SetValue("FriendlyTypeName", "Quiddre Video 工程");
            }
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(@"Software\Classes\" + ProgId + @"\DefaultIcon"))
                k.SetValue("", "\"" + exe + "\",0");
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(@"Software\Classes\" + ProgId + @"\shell\open\command"))
                k.SetValue("", "\"" + exe + "\" \"%1\"");
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(@"Software\Classes\" + ProgId + @"\shell\open"))
                k.SetValue("FriendlyAppName", AppName);

            // 让"打开方式"列表里出现
            string appKey = @"Software\Classes\Applications\QuiddreVideo.exe";
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(appKey))
            {
                k.SetValue("FriendlyAppName", AppName);
            }
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(appKey + @"\shell\open\command"))
                k.SetValue("", "\"" + exe + "\" \"%1\"");
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(appKey + @"\SupportedTypes"))
                k.SetValue(".qvd", "");

            // 刷新资源管理器图标缓存
            SHChangeNotify(0x8000000, 0x1000, IntPtr.Zero, IntPtr.Zero);
        }
        catch { }
    }

    static void UnregisterQvd()
    {
        try
        {
            Registry.CurrentUser.DeleteSubKeyTree(@"Software\Classes\.qvd", false);
            Registry.CurrentUser.DeleteSubKeyTree(@"Software\Classes\Quiddre.Video.Document", false);
            Registry.CurrentUser.DeleteSubKeyTree(@"Software\Classes\Applications\QuiddreVideo.exe", false);
            SHChangeNotify(0x8000000, 0x1000, IntPtr.Zero, IntPtr.Zero);
        }
        catch { }
    }

    [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Auto)]
    static extern void SHChangeNotify(int eventId, int flags, IntPtr item1, IntPtr item2);

    static void CreateShortcut(string lnkPath, string target, string workDir, string desc)
    {
        Type t = Type.GetTypeFromProgID("WScript.Shell");
        object shell = Activator.CreateInstance(t);
        object lnk = t.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { lnkPath });
        Type lt = lnk.GetType();
        lt.InvokeMember("TargetPath", BindingFlags.SetProperty, null, lnk, new object[] { target });
        lt.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, lnk, new object[] { workDir });
        lt.InvokeMember("Description", BindingFlags.SetProperty, null, lnk, new object[] { desc });
        lt.InvokeMember("IconLocation", BindingFlags.SetProperty, null, lnk, new object[] { target + ",0" });
        lt.InvokeMember("Save", BindingFlags.InvokeMethod, null, lnk, null);
    }
#endif

    static void Uninstall()
    {
        string dir = null;
        try
        {
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(SetupKey))
            {
                if (k != null) dir = k.GetValue("InstallLocation") as string;
            }
        }
        catch { }
        if (string.IsNullOrEmpty(dir)) dir = DefaultDir;

        try
        {
            string programs = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
            File.Delete(Path.Combine(programs, AppName + ".lnk"));
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            File.Delete(Path.Combine(desktop, AppName + ".lnk"));
        }
        catch { }

        try { Registry.CurrentUser.DeleteSubKeyTree(SetupKey, false); } catch { }
        UnregisterQvd();

        try
        {
            if (!Directory.Exists(dir)) return;
            foreach (string f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
            {
                try { File.SetAttributes(f, FileAttributes.Normal); } catch { }
            }
            foreach (string f in Directory.GetFiles(dir))
            {
                string name = Path.GetFileName(f);
                if (string.Equals(name, "uninstall.exe", StringComparison.OrdinalIgnoreCase)) continue;
                try { File.Delete(f); } catch { }
            }
            foreach (string d in Directory.GetDirectories(dir))
            {
                try { Directory.Delete(d, true); } catch { }
            }

            string bat = Path.Combine(Path.GetTempPath(), "quiddre_cleanup.bat");
            string body =
                "@echo off\r\n" +
                "ping -n 3 127.0.0.1 >nul\r\n" +
                "del /f /q \"" + Path.Combine(dir, "uninstall.exe") + "\" >nul 2>&1\r\n" +
                "rd /s /q \"" + dir + "\" >nul 2>&1\r\n" +
                "del /f /q \"%~f0\" >nul 2>&1\r\n";
            File.WriteAllText(bat, body, Encoding.Default);
            Process.Start(new ProcessStartInfo("cmd.exe", "/c \"" + bat + "\"") { WindowStyle = ProcessWindowStyle.Hidden, CreateNoWindow = true });
        }
        catch { }
    }

#if !UNINSTALL_ONLY
    public class InstallForm : Form
    {
        TextBox txtDir;
        CheckBox chkDesktop;
        CheckBox chkStart;
        CheckBox chkRun;
        Button btnInstall;
        Button btnBrowse;
        ProgressBar bar;
        Label lblTip;
        bool busy;

        public InstallForm(string initial)
        {
            Text = AppName + " 安装程序";
            ClientSize = new Size(560, 330);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.FromArgb(24, 24, 26);
            ForeColor = Color.Gainsboro;
            Font = new Font("Microsoft YaHei UI", 9f);

            Label title = new Label();
            title.Text = AppName + "  2.2.1";
            title.Font = new Font("Microsoft YaHei UI", 15f, FontStyle.Bold);
            title.ForeColor = Color.FromArgb(230, 190, 90);
            title.Location = new Point(24, 20);
            title.AutoSize = true;
            Controls.Add(title);

            Label sub = new Label();
            sub.Text = "视频剪辑工具，安装到当前用户，不需要管理员权限。";
            sub.ForeColor = Color.Gray;
            sub.Location = new Point(26, 58);
            sub.AutoSize = true;
            Controls.Add(sub);

            Label lblDirTitle = new Label();
            lblDirTitle.Text = "安装位置";
            lblDirTitle.Location = new Point(26, 100);
            lblDirTitle.AutoSize = true;
            Controls.Add(lblDirTitle);

            txtDir = new TextBox();
            txtDir.Text = string.IsNullOrEmpty(initial) ? DefaultDir : initial;
            txtDir.Location = new Point(28, 124);
            txtDir.Width = 410;
            Controls.Add(txtDir);

            btnBrowse = new Button();
            btnBrowse.Text = "浏览";
            btnBrowse.Location = new Point(448, 122);
            btnBrowse.Width = 84;
            btnBrowse.FlatStyle = FlatStyle.Flat;
            btnBrowse.Click += delegate
            {
                using (FolderBrowserDialog d = new FolderBrowserDialog())
                {
                    d.SelectedPath = txtDir.Text;
                    if (d.ShowDialog() == DialogResult.OK) txtDir.Text = d.SelectedPath;
                }
            };
            Controls.Add(btnBrowse);

            chkDesktop = new CheckBox();
            chkDesktop.Text = "创建桌面快捷方式";
            chkDesktop.Checked = true;
            chkDesktop.Location = new Point(28, 164);
            chkDesktop.AutoSize = true;
            Controls.Add(chkDesktop);

            chkStart = new CheckBox();
            chkStart.Text = "创建开始菜单快捷方式";
            chkStart.Checked = true;
            chkStart.Location = new Point(230, 164);
            chkStart.AutoSize = true;
            Controls.Add(chkStart);

            chkRun = new CheckBox();
            chkRun.Text = "安装完成后立即运行";
            chkRun.Checked = true;
            chkRun.Location = new Point(28, 192);
            chkRun.AutoSize = true;
            Controls.Add(chkRun);

            bar = new ProgressBar();
            bar.Location = new Point(28, 226);
            bar.Width = 504;
            bar.Height = 16;
            Controls.Add(bar);

            lblTip = new Label();
            lblTip.Text = "";
            lblTip.ForeColor = Color.Gray;
            lblTip.Location = new Point(28, 248);
            lblTip.AutoSize = true;
            Controls.Add(lblTip);

            btnInstall = new Button();
            btnInstall.Text = "开始安装";
            btnInstall.Location = new Point(396, 278);
            btnInstall.Width = 136;
            btnInstall.Height = 32;
            btnInstall.FlatStyle = FlatStyle.Flat;
            btnInstall.BackColor = Color.FromArgb(200, 160, 60);
            btnInstall.ForeColor = Color.Black;
            btnInstall.Click += delegate { DoInstall(); };
            Controls.Add(btnInstall);
        }

        void DoInstall()
        {
            if (busy) return;
            string dir = txtDir.Text.Trim();
            if (dir.Length == 0)
            {
                MessageBox.Show(this, "请选择安装位置。", AppName);
                return;
            }
            busy = true;
            btnInstall.Enabled = false;
            btnBrowse.Enabled = false;
            bar.Style = ProgressBarStyle.Marquee;
            lblTip.Text = "正在复制文件…";
            Application.DoEvents();

            string msg = "";
            bool ok = Install(dir, chkDesktop.Checked, chkStart.Checked, false, out msg);
            bar.Style = ProgressBarStyle.Continuous;
            bar.Value = 100;
            if (ok)
            {
                lblTip.Text = "安装完成。";
                if (chkRun.Checked)
                {
                    try { Process.Start(new ProcessStartInfo(Path.Combine(dir, "QuiddreVideo.exe")) { WorkingDirectory = dir }); } catch { }
                }
                MessageBox.Show(this, "安装完成。\r\n\r\n程序位置：" + dir + "\r\n卸载：开始菜单或控制面板里的 " + AppName, AppName);
                Close();
            }
            else
            {
                busy = false;
                btnInstall.Enabled = true;
                btnBrowse.Enabled = true;
                lblTip.Text = "安装失败。";
                MessageBox.Show(this, "安装失败：" + msg, AppName, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
    }
#endif
}

