using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Quiddre
{
    /// <summary>
    /// 把 .qvd 绑到本程序上：装完（或绿色版第一次启动）就注册，双击 .qvd 直接用 Quiddre Video 打开。
    /// 全写在 HKCU 下，不需要管理员权限。
    /// </summary>
    public static class FileAssoc
    {
        public const string ProgId = "Quiddre.Video.Document";
        public const string Ext = ".qvd";

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern void SHChangeNotify(int eventId, int flags, IntPtr item1, IntPtr item2);
        const int SHCNE_ASSOCCHANGED = 0x08000000;
        const int SHCNF_IDLIST = 0x0000;

        public static bool IsRegistered(string exePath = null)
        {
            try
            {
                exePath = exePath ?? ExePath;
                using var k = Registry.CurrentUser.OpenSubKey($@"Software\Classes\{ProgId}\shell\open\command");
                var v = k?.GetValue(null) as string;
                return v != null && v.Contains(exePath, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        public static string ExePath =>
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "QuiddreVideo.exe");

        /// <summary>注册（重复调用无副作用）。绿色版每次启动都会走一遍，保证换了目录也能对上。</summary>
        public static bool Ensure(string exePath = null)
        {
            try
            {
                exePath = exePath ?? ExePath;
                if (!File.Exists(exePath)) return false;

                using (var ext = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{Ext}"))
                {
                    if (ext == null) return false;
                    ext.SetValue(null, ProgId);
                    ext.SetValue("Content Type", "application/x-quiddre-video");
                    ext.SetValue("PerceivedType", "video");
                }

                using (var prog = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{ProgId}"))
                {
                    if (prog == null) return false;
                    prog.SetValue(null, "Quiddre Video 工程");
                    prog.SetValue("FriendlyTypeName", "Quiddre Video 工程");
                    prog.SetValue("AlwaysShowExt", "");
                }

                using (var ico = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{ProgId}\DefaultIcon"))
                    ico?.SetValue(null, $"\"{exePath}\",0");

                using (var cmd = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{ProgId}\shell\open\command"))
                    cmd?.SetValue(null, $"\"{exePath}\" \"%1\"");

                // 让「打开方式」列表里出现本程序
                using (var app = Registry.CurrentUser.CreateSubKey(@"Software\Classes\Applications\QuiddreVideo.exe"))
                {
                    app?.SetValue("FriendlyAppName", "Quiddre Video");
                }
                using (var appcmd = Registry.CurrentUser.CreateSubKey(@"Software\Classes\Applications\QuiddreVideo.exe\shell\open\command"))
                    appcmd?.SetValue(null, $"\"{exePath}\" \"%1\"");
                using (var appsup = Registry.CurrentUser.CreateSubKey(@"Software\Classes\Applications\QuiddreVideo.exe\SupportedTypes"))
                    appsup?.SetValue(Ext, "");

                // 打开方式里排到前面
                try
                {
                    using var choice = Registry.CurrentUser.CreateSubKey(
                        $@"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\{Ext}\OpenWithProgids");
                    choice?.SetValue(ProgId, new byte[0], RegistryValueKind.Binary);
                }
                catch { }

                SHChangeNotify(SHCNE_ASSOCCHANGED, SHCNF_IDLIST, IntPtr.Zero, IntPtr.Zero);
                return true;
            }
            catch { return false; }
        }

        /// <summary>取消关联：只删自己写的键，不碰系统里别的程序。</summary>
        public static bool Remove()
        {
            try
            {
                Registry.CurrentUser.DeleteSubKeyTree($@"Software\Classes\{ProgId}", false);
                using (var ext = Registry.CurrentUser.OpenSubKey($@"Software\Classes\{Ext}", true))
                {
                    if (ext != null && (ext.GetValue(null) as string) == ProgId)
                        ext.DeleteValue("", false);
                }
                try
                {
                    using var choice = Registry.CurrentUser.OpenSubKey(
                        $@"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\{Ext}\OpenWithProgids", true);
                    choice?.DeleteValue(ProgId, false);
                }
                catch { }
                Registry.CurrentUser.DeleteSubKeyTree(@"Software\Classes\Applications\QuiddreVideo.exe", false);
                SHChangeNotify(SHCNE_ASSOCCHANGED, SHCNF_IDLIST, IntPtr.Zero, IntPtr.Zero);
                return true;
            }
            catch { return false; }
        }
    }
}
