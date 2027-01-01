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

        /// <summary>主时间线的固定 id。子时间线（复合片段）各占 timelines/&lt;id&gt;.json。</summary>
        public const string MainTimelineId = "timeline-01";
        /// <summary>当前正在编辑的时间线 id；进入复合片段时指向子时间线。</summary>
        public string CurrentTimelineId { get; set; } = MainTimelineId;
        /// <summary>从主时间线进到子时间线走过的路径，用来做面包屑与「返回上一级」。</summary>
        public List<string> SeqStack { get; } = new List<string>();
        /// <summary>子时间线的显示名缓存（id → 名字），面包屑与片段名都靠它。</summary>
        public Dictionary<string, string> SeqNames { get; set; } = new Dictionary<string, string>();
        public string SeqDir => Path.Combine(Root, "timelines");

        public string ProjectFile => Path.Combine(Root, "project.json");
        public string TimelineFile => Path.Combine(Root, "timelines", "timeline-01.json");
        public string MaterialsFile => Path.Combine(Root, "materials", "materials.json");
        public string CacheDir => Path.Combine(Root, "cache");
        /// <summary>工程自带素材的目录。收进这里的素材跟着工程走，整个目录拷走就能换机器打开。</summary>
        public string MediaDir => Path.Combine(Root, "media");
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
                        // 包的元数据永远记主时间线画布：当前可能正开在一条子时间线里，
                        // 拿 Timeline 的宽高写进去会把整个工程的画布改成子画布的
                        Width = Project.Width,
                        Height = Project.Height,
                        Fps = Project.Fps,
                        Duration = MainTimelineLength()
                    });
                    ArchiveStructDirty = false;
                }
                else
                {
                    Qvd.WriteJsonOnly(ArchivePath, Root, Project.Name, Project.Width, Project.Height, Project.Fps, MainTimelineLength());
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

        /// <summary>主时间线的长度。正在子时间线里编辑时，包的元数据要用这个，不能用子时间线的。</summary>
        public double MainTimelineLength()
        {
            if (CurrentTimelineId == MainTimelineId) return TimelineLength();
            var doc = LoadTimeline(MainTimelineId);
            return doc?.Length ?? TimelineLength();
        }

        static readonly JsonSerializerOptions JsonOpts = new JsonSerializerOptions
        {
            WriteIndented = true,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
        };

        /// <summary>主时间线的 Id 固定；历史工程里是随机 id 的要纠正回来，否则会被另存成 timelines/&lt;乱码&gt;.json。</summary>
        static void PinMainId(ProjectContext ctx)
        {
            if (ctx?.Timeline == null) return;
            if (string.IsNullOrWhiteSpace(ctx.CurrentTimelineId)) ctx.CurrentTimelineId = MainTimelineId;
            ctx.Timeline.Id = MainTimelineId;
        }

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
            PinMainId(ctx);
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
            var names = Path.Combine(root, "timelines", "_seqnames.json");
            if (File.Exists(names))
            {
                try { ctx.SeqNames = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(names), JsonOpts) ?? new Dictionary<string, string>(); }
                catch { }
            }
            var mf = Path.Combine(root, "materials", "materials.json");
            if (File.Exists(mf)) ctx.Materials = JsonSerializer.Deserialize<List<MediaItem>>(File.ReadAllText(mf), JsonOpts) ?? new List<MediaItem>();
            PinMainId(ctx);
            ctx.EnsureDirs();
            return ctx;
        }

        public string TimelineFileFor(string id)
            => Path.Combine(SeqDir, (string.IsNullOrWhiteSpace(id) ? MainTimelineId : id) + ".json");

        /// <summary>读一条时间线：主时间线读 TimelineFile，子时间线读 timelines/&lt;id&gt;.json。</summary>
        public TimelineDoc LoadTimeline(string id)
        {
            var f = id == MainTimelineId ? TimelineFile : TimelineFileFor(id);
            if (!File.Exists(f)) return null;
            try
            {
                return JsonSerializer.Deserialize<TimelineDoc>(File.ReadAllText(f), JsonOpts);
            }
            catch { return null; }
        }

        public void SaveTimeline(TimelineDoc doc)
        {
            if (doc == null) return;
            Directory.CreateDirectory(SeqDir);
            File.WriteAllText(TimelineFileFor(doc.Id), JsonSerializer.Serialize(doc, JsonOpts));
        }

        /// <summary>可以把当前画布切到某条子时间线里编辑。</summary>
        public TimelineDoc EnterSeq(string id)
        {
            if (string.IsNullOrWhiteSpace(id) || id == MainTimelineId) return Timeline;
            var doc = LoadTimeline(id);
            if (doc == null) return null;
            // 先把当前这条存回去，用户在子时间线里改完再回来时数据是全的
            SaveTimeline(Timeline);
            SeqStack.Add(CurrentTimelineId);
            CurrentTimelineId = id;
            Timeline = doc;
            return doc;
        }

        /// <summary>回到上一级；到主时间线为止。</summary>
        public TimelineDoc LeaveSeq()
        {
            if (SeqStack.Count == 0) return Timeline;
            SaveTimeline(Timeline);
            var back = SeqStack[SeqStack.Count - 1];
            SeqStack.RemoveAt(SeqStack.Count - 1);
            var doc = back == MainTimelineId ? LoadTimeline(MainTimelineId) : LoadTimeline(back);
            if (doc == null) return null;
            CurrentTimelineId = back;
            Timeline = doc;
            SeqNames[Timeline.Id] = Timeline.Name;
            return doc;
        }

        public void Save()
        {
            EnsureDirs();
            Project.Updated = DateTime.Now.ToString("s");
            // 只有当前开的是主时间线，工程画布才跟着它走。
            // 在子时间线里编辑时把工程的宽高改成子画布，会让主时间线跟着变成子尺寸，
            // 包（.qvd）的元数据也会被写成子画布，等于拆了东墙补西墙。
            if (CurrentTimelineId == MainTimelineId)
            {
                Project.Width = Timeline.Width; Project.Height = Timeline.Height; Project.Fps = Timeline.Fps;
            }
            File.WriteAllText(ProjectFile, JsonSerializer.Serialize(Project, JsonOpts));
            if (CurrentTimelineId == MainTimelineId)
            {
                File.WriteAllText(TimelineFile, JsonSerializer.Serialize(Timeline, JsonOpts));
            }
            else
            {
                // 当前开的是子时间线：它写自己那份，主时间线仍然从盘上那份原样保留
                SaveTimeline(Timeline);
            }
            if (SeqNames.Count > 0)
                File.WriteAllText(Path.Combine(Root, "timelines", "_seqnames.json"), JsonSerializer.Serialize(SeqNames, JsonOpts));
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
            try { item.SizeBytes = new FileInfo(path).Length; } catch { }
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
