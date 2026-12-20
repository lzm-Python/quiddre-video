using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace Quiddre
{
    public class ProjectContext
    {
        public string Root { get; set; }
        public ProjectDoc Project { get; set; }
        public TimelineDoc Timeline { get; set; }
        public List<MediaItem> Materials { get; set; } = new List<MediaItem>();

        public string ProjectFile => Path.Combine(Root, "project.json");
        public string TimelineFile => Path.Combine(Root, "timelines", "timeline-01.json");
        public string MaterialsFile => Path.Combine(Root, "materials", "materials.json");
        public string CacheDir => Path.Combine(Root, "cache");
        public string PreviewDir => Path.Combine(CacheDir, "preview");
        public string ThumbDir => Path.Combine(CacheDir, "thumb");
        public string TmpDir => Path.Combine(CacheDir, "tmp");
        public string TxtDir => Path.Combine(TmpDir, "txt");

        /// <summary>这份工程是不是来自一个 .qvd 单文件。是的话保存时要回写包里。</summary>
        public string ArchivePath { get; set; }
        /// <summary>包里是否内嵌了素材本体。</summary>
        public bool ArchiveEmbedMedia { get; set; }
        /// <summary>素材有增删，包里的引用表得整个重写。</summary>
        public bool ArchiveStructDirty { get; set; }

        DateTime _lastFlush = DateTime.MinValue;

        /// <summary>打开一个 .qvd：解到工作区，记下包路径，后面所有代码照旧在文件夹上跑。</summary>
        public static ProjectContext OpenArchive(string qvdPath)
        {
            var root = Qvd.Unpack(qvdPath);
            var ctx = Open(root);
            ctx.ArchivePath = Path.GetFullPath(qvdPath);
            ctx.ArchiveEmbedMedia = ArchiveHasMedia(qvdPath);
            return ctx;
        }

        static bool ArchiveHasMedia(string qvdPath)
        {
            try
            {
                using var fs = File.OpenRead(qvdPath);
                using var zip = new System.IO.Compression.ZipArchive(fs, System.IO.Compression.ZipArchiveMode.Read);
                return zip.Entries.Any(e => e.FullName.StartsWith("media/", StringComparison.OrdinalIgnoreCase) && e.Length > 0);
            }
            catch { return false; }
        }

        /// <summary>
        /// 回写 .qvd。素材没变就只换三份 JSON，几毫秒；素材增删过才整包重打。
        /// 编辑时会被频繁调用，加一道 1.5 秒闸，关窗口时 force 一次。
        /// </summary>
        public void FlushArchive(bool force)
        {
            if (string.IsNullOrWhiteSpace(ArchivePath)) return;
            if (!force && (DateTime.Now - _lastFlush).TotalSeconds < 1.5) return;
            _lastFlush = DateTime.Now;
            try
            {
                if (ArchiveStructDirty)
                {
                    Qvd.Pack(Root, ArchivePath, new Qvd.PackOptions
                    {
                        EmbedMedia = ArchiveEmbedMedia,
                        Name = Project.Name,
                        Width = Timeline.Width,
                        Height = Timeline.Height,
                        Fps = Timeline.Fps,
                        Duration = TimelineLength()
                    });
                    ArchiveStructDirty = false;
                }
                else
                {
                    Qvd.WriteJsonOnly(ArchivePath, Root, Project.Name, Timeline.Width, Timeline.Height, Timeline.Fps, TimelineLength());
                }
            }
            catch { /* 写包失败不能连累工作区，下一次保存再试 */ }
        }

        public double TimelineLength()
        {
            double max = 0;
            if (Timeline?.Tracks != null)
                foreach (var t in Timeline.Tracks)
                    if (t.Clips != null)
                        foreach (var c in t.Clips)
                            max = Math.Max(max, c.Start + c.Duration);
            return max;
        }

        static readonly JsonSerializerOptions JsonOpts = new JsonSerializerOptions
        {
            WriteIndented = true,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
        };

        public static ProjectContext Create(string root, string name, int w, int h, double fps)
        {
            Directory.CreateDirectory(root);
            var ctx = new ProjectContext
            {
                Root = root,
                Project = new ProjectDoc { Name = name, Width = w, Height = h, Fps = fps },
                Timeline = TimelineDoc.CreateDefault()
            };
            ctx.Timeline.Width = w; ctx.Timeline.Height = h; ctx.Timeline.Fps = fps;
            ctx.EnsureDirs();
            ctx.Save();
            return ctx;
        }

        public void EnsureDirs()
        {
            foreach (var d in new[] { CacheDir, PreviewDir, ThumbDir, TmpDir, TxtDir, Path.GetDirectoryName(TimelineFile), Path.GetDirectoryName(MaterialsFile) })
                Directory.CreateDirectory(d);
        }

        public static ProjectContext Open(string root)
        {
            var ctx = new ProjectContext { Root = root };
            ctx.Project = JsonSerializer.Deserialize<ProjectDoc>(File.ReadAllText(Path.Combine(root, "project.json")), JsonOpts);
            ctx.Timeline = JsonSerializer.Deserialize<TimelineDoc>(File.ReadAllText(Path.Combine(root, "timelines", "timeline-01.json")), JsonOpts);
            var mf = Path.Combine(root, "materials", "materials.json");
            if (File.Exists(mf)) ctx.Materials = JsonSerializer.Deserialize<List<MediaItem>>(File.ReadAllText(mf), JsonOpts) ?? new List<MediaItem>();
            ctx.EnsureDirs();
            return ctx;
        }

        public void Save()
        {
            EnsureDirs();
            Project.Updated = DateTime.Now.ToString("s");
            Project.Width = Timeline.Width; Project.Height = Timeline.Height; Project.Fps = Timeline.Fps;
            File.WriteAllText(ProjectFile, JsonSerializer.Serialize(Project, JsonOpts));
            File.WriteAllText(TimelineFile, JsonSerializer.Serialize(Timeline, JsonOpts));
            File.WriteAllText(MaterialsFile, JsonSerializer.Serialize(Materials, JsonOpts));
            FlushArchive(false);
        }

        public MediaItem Import(string path)
        {
            var existing = Materials.FirstOrDefault(m => string.Equals(m.Path, path, StringComparison.OrdinalIgnoreCase));
            if (existing != null) return existing;
            var thumb = Path.Combine(ThumbDir, Guid.NewGuid().ToString("N") + ".jpg");
            var item = Ffmpeg.ProbeMedia(path, thumb);
            if (item.Duration <= 0) item.Duration = 5;
            Materials.Add(item);
            ArchiveStructDirty = true;
            Save();
            return item;
        }

        public MediaItem FindMaterial(string id) => Materials.FirstOrDefault(m => m.Id == id);

        public void CleanCache(int days)
        {
            try
            {
                if (!Directory.Exists(PreviewDir)) return;
                var limit = DateTime.Now.AddDays(-Math.Max(1, days));
                foreach (var f in Directory.GetFiles(PreviewDir, "*.mp4", SearchOption.TopDirectoryOnly))
                    if (File.GetLastWriteTime(f) < limit) File.Delete(f);
            }
            catch { }
        }
    }

    public static class Settings
    {
        public static AppSettings Current = new AppSettings();
        static string FilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Quiddre Video", "settings.json");

        /// <summary>设置文件的绝对路径，界面上要把这个路径显示出来，用户才知道自己改的是哪一份。</summary>
        public static string JsonPath => FilePath;

        /// <summary>原样读出设置文件。文件不存在就现生成一份当前默认值，别让用户面对空白。</summary>
        public static string ReadJson()
        {
            try
            {
                if (File.Exists(FilePath)) return File.ReadAllText(FilePath);
            }
            catch { }
            return JsonSerializer.Serialize(Current, new JsonSerializerOptions { WriteIndented = true });
        }

        /// <summary>整份覆盖。先反序列化验证一遍，写不进去就别把文件搞坏。</summary>
        public static void WriteJson(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) throw new ArgumentException("内容为空");
            var obj = JsonSerializer.Deserialize<AppSettings>(json);
            if (obj == null) throw new ArgumentException("解析不出设置对象");
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
            File.WriteAllText(FilePath, json);
            Load();
        }

        public static void Load()
        {
            try
            {
                if (File.Exists(FilePath))
                    Current = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
            }
            catch { Current = new AppSettings(); }
            if (string.IsNullOrWhiteSpace(Current.FontPath))
            {
                var candidates = new[] { @"C:\Windows\Fonts\simhei.ttf", @"C:\Windows\Fonts\Deng.ttf", @"C:\Windows\Fonts\arial.ttf" };
                Current.FontPath = candidates.FirstOrDefault(File.Exists) ?? @"C:\Windows\Fonts\simhei.ttf";
            }
            Ffmpeg.Init(Current);
        }

        public static void Save()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                File.WriteAllText(FilePath, JsonSerializer.Serialize(Current, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch { }
        }
    }
}
