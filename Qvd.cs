using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Quiddre
{
    /// <summary>
    /// .qvd 单文件工程格式（Quiddre Video Document）。
    ///
    /// 容器是标准 ZIP，但规范由我们自己定：
    ///   manifest.json              格式版本、尺寸、时长、整包指纹
    ///   project.json               工程设置
    ///   timelines/timeline-01.json 轨道与片段
    ///   materials/materials.json   素材索引（包内为相对路径）
    ///   thumb/*.jpg                缩略图，跟着工程走
    ///   media/*                    可选的素材本体（内嵌时才有）
    ///
    /// 为什么不自己写二进制容器：ZIP 坏一个块还能救出其余部分，
    /// 任何系统都能解，出问题用户自己能翻。规范是我们定的，扩展名和图标也是我们的。
    /// </summary>
    public static class Qvd
    {
        public const string Ext = ".qvd";
        public const string Magic = "QVD1";
        public const int FormatVersion = 1;

        static readonly JsonSerializerOptions Opts = new JsonSerializerOptions
        {
            WriteIndented = true,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
        };

        public static bool IsQvd(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            return path.EndsWith(Ext, StringComparison.OrdinalIgnoreCase) && File.Exists(path);
        }

        /// <summary>工作区根目录：%LOCALAPPDATA%\Quiddre Video\workspace</summary>
        public static string WorkRoot
        {
            get
            {
                var d = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                                     "Quiddre Video", "workspace");
                Directory.CreateDirectory(d);
                return d;
            }
        }

        /// <summary>每个包一个稳定的工作目录，同一个 .qvd 每次打开都落回原处，缓存能接上。</summary>
        public static string WorkDirFor(string qvdPath)
        {
            var name = Path.GetFileNameWithoutExtension(qvdPath);
            foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
            var full = Path.GetFullPath(qvdPath).ToLowerInvariant();
            var h = Hash(full).Substring(0, 8);
            return Path.Combine(WorkRoot, name + "_" + h);
        }

        static string Hash(string s)
        {
            using var sha = SHA1.Create();
            var b = sha.ComputeHash(Encoding.UTF8.GetBytes(s));
            return BitConverter.ToString(b).Replace("-", "").ToLowerInvariant();
        }

        static string Sha1File(string path)
        {
            try
            {
                using var fs = File.OpenRead(path);
                using var sha = SHA1.Create();
                return BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
            }
            catch { return ""; }
        }

        // ───────────────────────── 解包 ─────────────────────────

        /// <summary>
        /// 把 .qvd 解到工作目录，返回可直接交给 ProjectContext.Open 的根目录。
        /// 已存在的素材文件不重复解，省时间。
        /// </summary>
        public static string Unpack(string qvdPath)
        {
            if (!File.Exists(qvdPath)) throw new FileNotFoundException("找不到工程文件", qvdPath);
            var root = WorkDirFor(qvdPath);
            Directory.CreateDirectory(root);

            using (var fs = File.OpenRead(qvdPath))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Read))
            {
                var man = zip.GetEntry("manifest.json");
                if (man == null) throw new InvalidDataException("这不是一个 Quiddre 工程文件（缺少 manifest.json）");
                using (var sr = new StreamReader(man.Open(), Encoding.UTF8))
                {
                    var text = sr.ReadToEnd();
                    if (!text.Contains("\"format\"")) throw new InvalidDataException("工程文件头不完整");
                }

                // 先把上一次解包的内容清掉（cache 留着，预览缓存还能复用）
                foreach (var sub in new[] { "media", "timelines", "materials", "thumb" })
                {
                    try { var d = Path.Combine(root, sub); if (Directory.Exists(d)) Directory.Delete(d, true); }
                    catch { }
                }
                foreach (var f in new[] { "project.json", "manifest.json" })
                {
                    try { var p2 = Path.Combine(root, f); if (File.Exists(p2)) File.Delete(p2); }
                    catch { }
                }
                // 旧版本在别的系统上解包过，会留下带反斜杠的怪文件名，顺手清掉
                try
                {
                    foreach (var stray in Directory.GetFiles(root))
                        if (Path.GetFileName(stray).IndexOf('\\') >= 0) File.Delete(stray);
                }
                catch { }

                foreach (var e in zip.Entries)
                {
                    if (string.IsNullOrEmpty(e.Name)) continue;                 // 目录
                    if (e.FullName == "mimetype") continue;                     // 类型标记，不进工程目录
                    if (e.FullName.StartsWith("media/", StringComparison.OrdinalIgnoreCase) && e.Length > 0)
                    {
                        var target = Path.Combine(root, e.FullName.Replace('/', Path.DirectorySeparatorChar));
                        if (File.Exists(target) && new FileInfo(target).Length == e.Length) continue;
                        Directory.CreateDirectory(Path.GetDirectoryName(target));
                        e.ExtractToFile(target, true);
                        continue;
                    }
                    var t2 = Path.Combine(root, e.FullName.Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(t2));
                    e.ExtractToFile(t2, true);
                }
            }

            // 包内素材是相对路径，落到工作区后转成绝对路径，后面所有代码都不用改
            AbsolutizeMaterials(root);
            return root;
        }

        /// <summary>把 materials.json 里的相对路径解析成工作区里的绝对路径。</summary>
        static void AbsolutizeMaterials(string root)
        {
            var mf = Path.Combine(root, "materials", "materials.json");
            if (!File.Exists(mf)) return;
            try
            {
                var list = JsonSerializer.Deserialize<List<MediaItem>>(File.ReadAllText(mf), Opts) ?? new List<MediaItem>();
                bool changed = false;
                foreach (var m in list)
                {
                    if (!string.IsNullOrWhiteSpace(m.Path) && !Path.IsPathRooted(m.Path))
                    {
                        var abs = Path.Combine(root, m.Path.Replace('/', Path.DirectorySeparatorChar));
                        if (File.Exists(abs)) { m.Path = abs; changed = true; }   // 没内嵌就保持相对，界面上会标缺失
                    }
                    if (!string.IsNullOrWhiteSpace(m.Thumb) && m.Thumb.StartsWith("thumb/", StringComparison.OrdinalIgnoreCase))
                    {
                        var t = Path.Combine(root, "cache", "thumb", Path.GetFileName(m.Thumb));
                        if (File.Exists(t)) { m.Thumb = t; changed = true; }
                    }
                    if (!string.IsNullOrWhiteSpace(m.ProxyPath) && !Path.IsPathRooted(m.ProxyPath))
                    {
                        var p = Path.Combine(root, m.ProxyPath.Replace('/', Path.DirectorySeparatorChar));
                        if (File.Exists(p)) { m.ProxyPath = p; changed = true; }
                    }
                }
                if (changed) File.WriteAllText(mf, JsonSerializer.Serialize(list, Opts));
            }
            catch { }
        }

        // ───────────────────────── 打包 ─────────────────────────

        public class PackOptions
        {
            public bool EmbedMedia { get; set; }
            public string Name { get; set; }
            public int Width { get; set; }
            public int Height { get; set; }
            public double Fps { get; set; }
            public double Duration { get; set; }
            /// <summary>要把哪些素材塞进包里（为空则按工程里引用的全部）。</summary>
            public List<string> MediaPaths { get; set; } = new List<string>();
        }

        /// <summary>把工作目录整个打成 .qvd。先写 .tmp 再替换，中途出错不会毁掉原文件。</summary>
        public static void Pack(string root, string qvdPath, PackOptions opt)
        {
            opt = opt ?? new PackOptions();
            var tmp = qvdPath + ".tmp";
            if (File.Exists(tmp)) File.Delete(tmp);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(qvdPath)));

            var materials = ReadMaterials(root);
            var embedded = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); // 源路径 → 包内路径

            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                // 第一条目固定写 mimetype（不压缩），这是 ODF/EPUB 那套老办法：
                // 文件类型检测靠 magic 读包内前几十字节就能定成 application/x-quiddre-video，
                // 不然 .qvd 会被当成普通 zip，双击交给归档管理器
                var mt = zip.CreateEntry("mimetype", CompressionLevel.NoCompression);
                var mtBytes = Encoding.UTF8.GetBytes("application/x-quiddre-video");
                using (var ms0 = mt.Open()) ms0.Write(mtBytes, 0, mtBytes.Length);

                if (opt.EmbedMedia)
                {
                    foreach (var m in materials)
                    {
                        if (string.IsNullOrWhiteSpace(m.Path) || !File.Exists(m.Path)) continue;
                        if (opt.MediaPaths.Count > 0 && !opt.MediaPaths.Contains(m.Path)) continue;
                        var ext = Path.GetExtension(m.Path);
                        if (string.IsNullOrEmpty(ext) || ext.Length > 6) ext = ".bin";
                        var entryName = "media/" + m.Id + ext;
                        zip.CreateEntryFromFile(m.Path, entryName, CompressionLevel.Optimal);
                        embedded[m.Path] = entryName;
                    }
                }

                // 包内的 materials.json 一律用相对路径（内嵌的指向 media/，没内嵌的保留原绝对路径）
                var relativeList = new List<MediaItem>();
                foreach (var m in materials)
                {
                    var copy = JsonSerializer.Deserialize<MediaItem>(JsonSerializer.Serialize(m, Opts), Opts);
                    if (copy == null) continue;
                    if (embedded.TryGetValue(m.Path ?? "", out var rel)) copy.Path = rel;
                    if (!string.IsNullOrEmpty(copy.Thumb)) copy.Thumb = "thumb/" + Path.GetFileName(copy.Thumb);
                    // 代理指向本机的工作区，换机器一定失效，打包时清掉让它在对方机器上重建
                    copy.ProxyPath = "";
                    copy.ProxyHeight = 0;
                    relativeList.Add(copy);
                }

                AddFileEntry(zip, "project.json", root, "project.json");
                AddFileEntry(zip, "timelines/timeline-01.json", root, Path.Combine("timelines", "timeline-01.json"));
                AddTextEntry(zip, "materials/materials.json", JsonSerializer.Serialize(relativeList, Opts));

                var thumbDir = Path.Combine(root, "cache", "thumb");
                if (Directory.Exists(thumbDir))
                    foreach (var f in Directory.GetFiles(thumbDir, "*.jpg"))
                        zip.CreateEntryFromFile(f, "thumb/" + Path.GetFileName(f), CompressionLevel.Optimal);

                var manifest = new
                {
                    format = Magic,
                    brand = "Quiddre Video Document",
                    version = FormatVersion,
                    app = "Quiddre Video",
                    appVersion = ApiServer.Version,
                    name = opt.Name,
                    width = opt.Width,
                    height = opt.Height,
                    fps = opt.Fps,
                    duration = Math.Round(opt.Duration, 3),
                    created = File.Exists(qvdPath) ? ReadManifestCreated(qvdPath) : DateTime.Now.ToString("s"),
                    saved = DateTime.Now.ToString("s"),
                    embeddedMedia = opt.EmbedMedia,
                    mediaCount = materials.Count,
                    embeddedCount = embedded.Count,
                    license = "MIT - Copyright (c) 2026 Quiddre (LZM). All Rights Reserved."
                };
                AddTextEntry(zip, "manifest.json", JsonSerializer.Serialize(manifest, Opts));
            }

            if (File.Exists(qvdPath)) File.Delete(qvdPath);
            File.Move(tmp, qvdPath);
        }

        static string ReadManifestCreated(string qvdPath)
        {
            try
            {
                using var fs = File.OpenRead(qvdPath);
                using var zip = new ZipArchive(fs, ZipArchiveMode.Read);
                var e = zip.GetEntry("manifest.json");
                if (e == null) return DateTime.Now.ToString("s");
                using var sr = new StreamReader(e.Open(), Encoding.UTF8);
                using var doc = JsonDocument.Parse(sr.ReadToEnd());
                return doc.RootElement.TryGetProperty("created", out var c) ? c.GetString() : DateTime.Now.ToString("s");
            }
            catch { return DateTime.Now.ToString("s"); }
        }

        static void AddFileEntry(ZipArchive zip, string entryName, string root, string rel)
        {
            var full = Path.Combine(root, rel);
            if (!File.Exists(full)) return;
            var e = zip.CreateEntry(entryName, CompressionLevel.Optimal);
            using var s = e.Open();
            var bytes = File.ReadAllBytes(full);
            s.Write(bytes, 0, bytes.Length);
        }

        static void AddTextEntry(ZipArchive zip, string entryName, string text)
        {
            var e = zip.CreateEntry(entryName, CompressionLevel.Optimal);
            using var s = e.Open();
            var bytes = Encoding.UTF8.GetBytes(text);
            s.Write(bytes, 0, bytes.Length);
        }

        static List<MediaItem> ReadMaterials(string root)
        {
            var mf = Path.Combine(root, "materials", "materials.json");
            if (!File.Exists(mf)) return new List<MediaItem>();
            try { return JsonSerializer.Deserialize<List<MediaItem>>(File.ReadAllText(mf), Opts) ?? new List<MediaItem>(); }
            catch { return new List<MediaItem>(); }
        }

        // ───────────────────────── 快速回写 ─────────────────────────

        /// <summary>
        /// 只替换包里的三份 JSON，不动 media 条目。编辑期间按 Ctrl+S 走这条路，几毫秒。
        /// 素材有增删时才算"结构变了"，那条走完整 Pack。
        /// </summary>
        public static void WriteJsonOnly(string qvdPath, string root, string name, int w, int h, double fps, double dur)
        {
            if (!File.Exists(qvdPath)) return;
            using (var fs = new FileStream(qvdPath, FileMode.Open, FileAccess.ReadWrite))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Update))
            {
                var created = ReadCreated(zip);
                ReplaceFile(zip, "project.json", Path.Combine(root, "project.json"));
                ReplaceFile(zip, "timelines/timeline-01.json", Path.Combine(root, "timelines", "timeline-01.json"));
                ReplaceText(zip, "manifest.json", JsonSerializer.Serialize(new
                {
                    format = Magic,
                    brand = "Quiddre Video Document",
                    version = FormatVersion,
                    app = "Quiddre Video",
                    appVersion = ApiServer.Version,
                    name, width = w, height = h, fps,
                    duration = Math.Round(dur, 3),
                    created,
                    saved = DateTime.Now.ToString("s"),
                    license = "MIT - Copyright (c) 2026 Quiddre (LZM). All Rights Reserved."
                }, Opts));
            }
        }

        static string ReadCreated(ZipArchive zip)
        {
            try
            {
                var e = zip.GetEntry("manifest.json");
                if (e == null) return DateTime.Now.ToString("s");
                using var sr = new StreamReader(e.Open(), Encoding.UTF8);
                using var doc = JsonDocument.Parse(sr.ReadToEnd());
                return doc.RootElement.TryGetProperty("created", out var c) ? c.GetString() : DateTime.Now.ToString("s");
            }
            catch { return DateTime.Now.ToString("s"); }
        }

        static void ReplaceFile(ZipArchive zip, string entry, string fullPath)
        {
            if (!File.Exists(fullPath)) return;
            zip.GetEntry(entry)?.Delete();
            var ne = zip.CreateEntry(entry, CompressionLevel.Optimal);
            using var s = ne.Open();
            var b = File.ReadAllBytes(fullPath);
            s.Write(b, 0, b.Length);
        }

        static void ReplaceText(ZipArchive zip, string entry, string text)
        {
            zip.GetEntry(entry)?.Delete();
            var ne = zip.CreateEntry(entry, CompressionLevel.Optimal);
            using var s = ne.Open();
            var b = Encoding.UTF8.GetBytes(text);
            s.Write(b, 0, b.Length);
        }

        /// <summary>读一个包的基本信息，用于"最近工程"和工作区标题。</summary>
        public static string ReadDisplayName(string qvdPath)
        {
            try
            {
                using var fs = File.OpenRead(qvdPath);
                using var zip = new ZipArchive(fs, ZipArchiveMode.Read);
                var e = zip.GetEntry("project.json");
                if (e == null) return Path.GetFileNameWithoutExtension(qvdPath);
                using var sr = new StreamReader(e.Open(), Encoding.UTF8);
                using var doc = JsonDocument.Parse(sr.ReadToEnd());
                if (doc.RootElement.TryGetProperty("Name", out var n) && n.GetString() is string s && s.Length > 0) return s;
                if (doc.RootElement.TryGetProperty("name", out var n2) && n2.GetString() is string s2 && s2.Length > 0) return s2;
            }
            catch { }
            return Path.GetFileNameWithoutExtension(qvdPath);
        }
    }
}
