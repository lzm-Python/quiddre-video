using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Quiddre
{
    /// <summary>
    /// 编辑器接口（/api/*）。桌面版和网页版共用同一套模型：
    /// 界面怎么摆随你，工程数据只有一份，落在 project.json / timeline-01.json 里。
    /// </summary>
    public static class EditorApi
    {
        static readonly object Gate = new object();
        static readonly object JobLock = new object();
        static readonly Dictionary<string, ApiServer.Job> Jobs = new Dictionary<string, ApiServer.Job>();
        static int _seq;

        static ProjectContext _ctx;
        static string _root;

        static readonly JsonSerializerOptions JS = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            WriteIndented = false,
            Converters = { new JsonStringEnumConverter() },
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        static readonly string[] VideoExt = { ".mp4", ".mov", ".mkv", ".avi", ".webm", ".flv", ".m4v", ".ts" };
        static readonly string[] ImageExt = { ".png", ".jpg", ".jpeg", ".bmp", ".webp", ".gif" };
        static readonly string[] AudioExt = { ".mp3", ".wav", ".m4a", ".aac", ".flac", ".ogg" };

        // ───────────── 工程上下文 ─────────────

        public static string DefaultProjectsDir
        {
            get
            {
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                if (string.IsNullOrWhiteSpace(docs)) docs = home;
                return Path.Combine(docs, "Quiddre Projects");
            }
        }

        static string LastProjectFile => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Quiddre Video", "last-project.txt");

        static void Remember(string dir)
        {
            try
            {
                var f = LastProjectFile;
                Directory.CreateDirectory(Path.GetDirectoryName(f));
                File.WriteAllText(f, dir);
            }
            catch { }
        }

        static ProjectContext Ctx()
        {
            lock (Gate)
            {
                if (_ctx != null) return _ctx;

                // 先试着接着上次的工程，别每次都新建一个（也支持上次开的是 .qvd 单文件）
                try
                {
                    var last = LastProjectFile;
                    if (File.Exists(last))
                    {
                        var d = File.ReadAllText(last).Trim();
                        if (Qvd.IsQvd(d) && File.Exists(d))
                        {
                            _ctx = ProjectContext.OpenArchive(d);
                            _root = _ctx.Root;
                            return _ctx;
                        }
                        if (Directory.Exists(d) && File.Exists(Path.Combine(d, "project.json")))
                        {
                            _ctx = ProjectContext.Open(d);
                            _root = d;
                            return _ctx;
                        }
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[恢复上次工程失败] " + ex);
                }

                var dir = Path.Combine(DefaultProjectsDir, "未命名项目");
                int n = 2;
                while (Directory.Exists(dir) && File.Exists(Path.Combine(dir, "project.json"))) dir = Path.Combine(DefaultProjectsDir, "未命名项目 " + n++);
                _ctx = ProjectContext.Create(dir, "未命名项目", 1920, 1080, 30);
                _root = dir;
                Remember(dir);
                return _ctx;
            }
        }

        public static string CurrentRoot { get { Ctx(); return _root; } }

        static void Save()
        {
            try { _ctx?.Save(); } catch (Exception ex) { Log("保存失败: " + ex.Message); }
        }

        static void Log(string s)
        {
            try
            {
                var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Quiddre Video");
                Directory.CreateDirectory(dir);
                File.AppendAllText(Path.Combine(dir, "core.log"), $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {s}{Environment.NewLine}");
            }
            catch { }
        }

        // ───────────── 路由 ─────────────

        public static bool Handle(TcpClient client, string method, string path, string query, string body, string range = null)
        {
            if (!path.StartsWith("/api/")) return false;
            var p = path.Substring(4).TrimEnd('/');
            if (p.Length == 0) p = "/";

            try
            {
                switch (method + " " + p)
                {
                    case "GET /state": State(client, query); return true;
                    case "POST /new": NewProject(client, body); return true;
                    case "POST /open": OpenProject(client, body); return true;
                    case "POST /save": SaveProject(client); return true;
                    case "POST /canvas": Canvas(client, body); return true;
                    case "POST /ui/theme": UiTheme(client, body); return true;

                    case "POST /import": Import(client, body); return true;
                    case "POST /upload": Upload(client, body); return true;
                    case "GET /thumb": Thumb(client, query); return true;
                    case "GET /file": FileStream(client, query, range); return true;
                    case "GET /browse": Browse(client, query); return true;
                    case "GET /projects": Projects(client); return true;

                    case "POST /clip/set": ClipSet(client, body); return true;
                    case "POST /clip/delete": ClipDelete(client, body); return true;
                    case "POST /clip/split": ClipSplit(client, body); return true;
                    case "POST /clip/duplicate": ClipDuplicate(client, body); return true;

                    // 2.4.0：复合片段（多时间线嵌套）
                    case "POST /seq/pack": SeqPack(client, body); return true;
                    case "POST /seq/open": SeqOpen(client, body); return true;
                    case "POST /seq/back": SeqBack(client); return true;
                    case "POST /seq/render": SeqRender(client, body); return true;
                    case "POST /seq/unpack": SeqUnpack(client, body); return true;
                    case "POST /clip/stretch": ClipStretch(client, body); return true;
                case "POST /clip/stretch-left": ClipStretchLeft(client, body); return true;

                    case "POST /track/add": TrackAdd(client, body); return true;
                    case "POST /track/delete": TrackDelete(client, body); return true;
                    case "POST /track/update": TrackUpdate(client, body); return true;

                    case "POST /preview": Preview(client, body); return true;
                    case "POST /render": Render(client, body); return true;
                    case "GET /job": Job(client, query); return true;
                    case "GET /jobs": JobList(client); return true;
                    case "POST /frame": Frame(client, body); return true;
                    case "POST /frame/freeze": Freeze(client, body); return true;
                    case "GET /frame": FrameQuery(client, query); return true;

                    case "POST /ai/subtitle": AiSubtitle(client, body); return true;
                    case "POST /ai/silence": AiSilence(client, body); return true;
                    case "POST /ai/cleanup": Cleanup(client, body); return true;
                    case "POST /render/multi": RenderMulti(client, body); return true;
                    case "POST /batch/render": BatchRender(client, body); return true;
                    case "GET /project/json": ProjectJsonGet(client); return true;
                    case "POST /project/json": ProjectJsonSet(client, body); return true;
                    case "POST /ai/scenes": AiScenes(client, body); return true;
                    case "POST /ai/tts": AiTts(client, body); return true;

                    // 1.9.0：预览缓存、代理媒体、效果栈、片段连接、设置文本
                    case "GET /cache/state": CacheState(client); return true;
                    case "POST /cache/build": CacheBuild(client, body); return true;
                    case "POST /cache/clear": CacheClear(client); return true;
                    case "POST /proxy/build": ProxyBuild(client, body); return true;
                    case "GET /proxy/state": ProxyState(client, query); return true;
                    case "GET /effects": Effects(client); return true;
                    case "POST /clip/link": ClipLink(client, body, true); return true;
                    case "POST /clip/unlink": ClipLink(client, body, false); return true;
                    case "GET /settings/json": SettingsJsonGet(client); return true;
                    case "POST /settings/json": SettingsJsonSet(client, body); return true;

                    // 2.0.0：.qvd 单文件工程
                    case "POST /pack": PackArchive(client, body); return true;
                    case "GET /qvd/info": QvdInfo(client, query); return true;

                    // 2.1.0：关键帧、节拍卡点、文稿剪辑、硬件编码
                    case "POST /clip/keys": ClipKeys(client, body); return true;
                    case "GET /audio/beats": AudioBeats(client, query); return true;
                    case "POST /clip/beatcut": BeatCut(client, body); return true;
                    case "GET /text/list": TextList(client); return true;

                    // 2.4.7：同轨重叠诊断与复合片段标签，都只读不改
                    case "GET /overlaps": Overlaps(client); return true;
                    case "GET /seq/labels": SeqLabels(client); return true;
                    // 2.4.8：一键排开同轨重叠，只有人点了才会动
                    case "POST /timeline/tidy": TimelineTidy(client, body); return true;
                    // 2.5.0：素材找回（只读列表 + 按文件夹扫描重连，dry 只报不改）
                    case "GET /media/missing": MediaMissing(client); return true;
                    case "POST /media/relink": MediaRelinkApi(client, body); return true;
                    // 2.5.1：素材收纳（收进工程 media/，整个目录拷走就能换机器打开）
                    case "POST /media/collect": MediaCollectApi(client, body); return true;
                    // 2.5.2：工程自检与瘦身（没用到 / 重复 / media 里没人认的，先列清单再删）
                    case "GET /media/audit": MediaAuditApi(client); return true;
                    case "POST /media/audit/clean": MediaAuditCleanApi(client, body); return true;
                    case "POST /text/set": TextSet(client, body); return true;
                    case "POST /text/ripple": TextRipple(client, body); return true;
                    case "GET /hw": HwEncoders(client); return true;
                }
                return false;
            }
            catch (Exception ex)
            {
                ApiServer.Write(client, 500, new { ok = false, error = ex.Message });
                return true;
            }
        }

        // ───────────── 状态 ─────────────

        static object Snapshot(ProjectContext ctx)
        {
            return new
            {
                ok = true,
                root = ctx.Root,
                project = ctx.Project,
                timeline = ctx.Timeline,
                materials = ctx.Materials,
                length = ctx.Timeline.Length,
                version = ApiServer.Version,
                currentTimelineId = ctx.CurrentTimelineId ?? ProjectContext.MainTimelineId,
                nested = (ctx.CurrentTimelineId ?? ProjectContext.MainTimelineId) != ProjectContext.MainTimelineId,
                depth = ctx.SeqStack.Count,
                breadcrumb = Breadcrumb(ctx),
                seqNames = ctx.SeqNames
            };
        }

        class SeqPackReq
        {
            public string Name { get; set; }
            public List<string> ClipIds { get; set; }
        }

        static void State(TcpClient client, string query)
        {
            var ctx = Ctx();
            lock (Gate) ApiServer.Write(client, 200, Snapshot(ctx));
        }

        static void SaveProject(TcpClient client)
        {
            var ctx = Ctx();
            lock (Gate) Save();
            ApiServer.Write(client, 200, new { ok = true, root = ctx.Root });
        }

        static void NewProject(TcpClient client, string body)
        {
            var req = Parse<NewReq>(body) ?? new NewReq();
            var name = string.IsNullOrWhiteSpace(req.Name) ? "未命名项目" : req.Name.Trim();
            var dir = req.Dir;
            if (string.IsNullOrWhiteSpace(dir))
            {
                dir = Path.Combine(DefaultProjectsDir, name);
                int n = 2;
                while (Directory.Exists(dir)) dir = Path.Combine(DefaultProjectsDir, name + " " + n++);
            }
            int w = req.Width > 0 ? req.Width : 1920;
            int h = req.Height > 0 ? req.Height : 1080;
            double fps = req.Fps > 0 ? req.Fps : 30;
            lock (Gate)
            {
                _ctx = ProjectContext.Create(dir, name, w, h, fps);
                _root = dir;
                Remember(dir);
                ApiServer.Write(client, 200, Snapshot(_ctx));
            }
        }

        static void OpenProject(TcpClient client, string body)
        {
            var req = Parse<OpenReq>(body);
            var dir = req?.Dir;
            // 也接受直接给一个 .qvd 单文件
            if (!string.IsNullOrWhiteSpace(dir) && dir.EndsWith(Qvd.Ext, StringComparison.OrdinalIgnoreCase))
            {
                if (!File.Exists(dir))
                {
                    ApiServer.Write(client, 400, new { ok = false, error = "找不到这个 .qvd 文件" });
                    return;
                }
                lock (Gate)
                {
                    _ctx = ProjectContext.OpenArchive(dir);
                    _root = _ctx.Root;
                    Remember(_ctx.ArchivePath ?? _ctx.Root);
                    ApiServer.Write(client, 200, Snapshot(_ctx));
                }
                return;
            }
            if (string.IsNullOrWhiteSpace(dir) || !File.Exists(Path.Combine(dir, "project.json")))
            {
                ApiServer.Write(client, 400, new { ok = false, error = "这里没有 Quiddre 工程：project.json 不存在" });
                return;
            }
            lock (Gate)
            {
                _ctx = ProjectContext.Open(dir);
                _root = dir;
                Remember(dir);
                ApiServer.Write(client, 200, Snapshot(_ctx));
            }
        }

        /// <summary>
        /// 按路径打开工程，不走 HTTP。给"第二个实例把工程交给已经在跑的实例"用。
        /// 返回 true 表示确实打开了一个工程。
        /// </summary>
        public static bool OpenFromOutside(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            try
            {
                lock (Gate)
                {
                    if (Qvd.IsQvd(path) && File.Exists(path))
                    {
                        _ctx = ProjectContext.OpenArchive(path);
                        _root = _ctx.Root;
                        Remember(_ctx.ArchivePath ?? _ctx.Root);
                        return true;
                    }
                    if (Directory.Exists(path) && File.Exists(Path.Combine(path, "project.json")))
                    {
                        _ctx = ProjectContext.Open(path);
                        _root = path;
                        Remember(path);
                        return true;
                    }
                }
            }
            catch (Exception ex) { Console.WriteLine("[交接打开失败] " + ex); }
            return false;
        }

        static void Canvas(TcpClient client, string body)
        {
            var req = Parse<CanvasReq>(body);
            var ctx = Ctx();
            lock (Gate)
            {
                if (req != null && req.Width > 0 && req.Height > 0)
                {
                    ctx.Timeline.Width = Math.Min(7680, req.Width);
                    ctx.Timeline.Height = Math.Min(7680, req.Height);
                    if (req.Fps > 0) ctx.Timeline.Fps = req.Fps;
                    Save();
                }
                ApiServer.Write(client, 200, Snapshot(ctx));
            }
        }

        /// <summary>界面主题（dark / light）随工程保存，网页端与桌面端共用同一个偏好。</summary>
        static void UiTheme(TcpClient client, string body)
        {
            var req = Parse<ThemeReq>(body);
            var t = (req?.Theme ?? "").Trim().ToLowerInvariant();
            if (t != "light" && t != "dark")
            {
                ApiServer.Write(client, 400, new { ok = false, error = "theme 只能是 light 或 dark" });
                return;
            }
            var ctx = Ctx();
            lock (Gate)
            {
                ctx.Project.UiTheme = t;
                Save();
                ApiServer.Write(client, 200, new { ok = true, theme = t });
            }
        }

        // ───────────── 素材 ─────────────

        static void Import(TcpClient client, string body)
        {
            var req = Parse<ImportReq>(body);
            var ctx = Ctx();
            var paths = req?.Paths ?? new List<string>();
            if (!string.IsNullOrWhiteSpace(req?.Path)) paths.Add(req.Path);
            var added = new List<MediaItem>();
            var bad = new List<string>();
            lock (Gate)
            {
                foreach (var raw in paths.Where(x => !string.IsNullOrWhiteSpace(x)))
                {
                    var path = raw;
                    try
                    {
                        if (!File.Exists(path)) { bad.Add(path); continue; }
                        var m = ctx.Import(path);
                        if (m != null) added.Add(m);
                    }
                    catch (Exception ex) { bad.Add(Path.GetFileName(path) + ": " + ex.Message); }
                }
                if (added.Count > 0) Save();
                ApiServer.Write(client, 200, new { ok = true, added, failed = bad, materials = ctx.Materials, length = ctx.Timeline.Length });
            }
        }

        static void Upload(TcpClient client, string body)
        {
            var req = Parse<UploadReq>(body);
            if (req == null || string.IsNullOrWhiteSpace(req.Data))
            {
                ApiServer.Write(client, 400, new { ok = false, error = "没有文件内容" });
                return;
            }
            var ctx = Ctx();
            var name = string.IsNullOrWhiteSpace(req.Name) ? "上传_" + DateTime.Now.ToString("HHmmss") + ".mp4" : req.Name;
            var dir = Path.Combine(ctx.Root, "media");
            Directory.CreateDirectory(dir);
            var target = Path.Combine(dir, name);
            try
            {
                var b64 = req.Data;
                var comma = b64.IndexOf(',');
                if (b64.StartsWith("data:") && comma > 0) b64 = b64.Substring(comma + 1);
                File.WriteAllBytes(target, Convert.FromBase64String(b64));
            }
            catch (Exception ex)
            {
                ApiServer.Write(client, 400, new { ok = false, error = "写入失败: " + ex.Message });
                return;
            }
            lock (Gate)
            {
                try
                {
                    var m = ctx.Import(target);
                    Save();
                    ApiServer.Write(client, 200, new { ok = true, material = m, materials = ctx.Materials });
                }
                catch (Exception ex) { ApiServer.Write(client, 500, new { ok = false, error = ex.Message }); }
            }
        }

        static void Thumb(TcpClient client, string query)
        {
            var ctx = Ctx();
            var id = Query(query, "id");
            var m = ctx.FindMaterial(id);
            if (m == null || string.IsNullOrWhiteSpace(m.Thumb) || !File.Exists(m.Thumb))
            {
                ApiServer.WriteRaw(client, 404, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("no thumb"));
                return;
            }
            ApiServer.WriteRaw(client, 200, "image/jpeg", File.ReadAllBytes(m.Thumb));
        }

        static void FileStream(TcpClient client, string query, string range)
        {
            var path = Query(query, "path");

            // proxy=1：前端拿素材原路径来要预览，这里换成 480p 代理文件，播放就不卡了
            if (Query(query, "proxy") == "1" && !string.IsNullOrWhiteSpace(path))
            {
                var mm = Ctx().Materials.FirstOrDefault(x => string.Equals(x.Path, path, StringComparison.OrdinalIgnoreCase));
                if (mm != null && mm.HasProxy) path = mm.ProxyPath;
            }

            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                ApiServer.WriteRaw(client, 404, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("not found"));
                return;
            }
            var ext = Path.GetExtension(path).ToLowerInvariant();
            var ct = ext == ".mp4" || ext == ".m4v" ? "video/mp4"
                : ext == ".webm" ? "video/webm"
                : ext == ".mkv" ? "video/x-matroska"
                : ext == ".mov" ? "video/quicktime"
                : ext == ".mp3" ? "audio/mpeg"
                : ext == ".wav" ? "audio/wav"
                : ext == ".m4a" ? "audio/mp4"
                : ext == ".png" ? "image/png"
                : ext == ".jpg" || ext == ".jpeg" ? "image/jpeg"
                : "application/octet-stream";
            try
            {
                // 支持 Range：浏览器里的 <video> 靠它才能拖动播放
                var fi = new FileInfo(path);
                long total = fi.Length, start = 0, end = total - 1;
                bool partial = false;
                if (!string.IsNullOrWhiteSpace(range) && range.StartsWith("bytes="))
                {
                    var spec = range.Substring(6).Split(',')[0].Trim();
                    var parts = spec.Split('-');
                    long a = 0, b = -1;
                    if (parts[0].Length > 0) long.TryParse(parts[0], out a);
                    if (parts.Length > 1 && parts[1].Length > 0) long.TryParse(parts[1], out b);
                    if (parts[0].Length == 0) { a = Math.Max(0, total - Math.Max(0, b)); b = total - 1; }
                    if (b < 0 || b >= total) b = total - 1;
                    if (a > b || a >= total)
                    {
                        var e416 = Encoding.ASCII.GetBytes($"HTTP/1.1 416 Range Not Satisfiable\r\nContent-Range: bytes */{total}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                        client.GetStream().Write(e416, 0, e416.Length);
                        return;
                    }
                    start = a; end = b; partial = true;
                }
                long len = end - start + 1;
                var head = $"HTTP/1.1 {(partial ? "206 Partial Content" : "200 OK")}\r\n" +
                           $"Content-Type: {ct}\r\n" +
                           "Accept-Ranges: bytes\r\n" +
                           $"Content-Length: {len}\r\n" +
                           (partial ? $"Content-Range: bytes {start}-{end}/{total}\r\n" : "") +
                           "Access-Control-Allow-Origin: *\r\n" +
                           "Cache-Control: no-store\r\n" +
                           "Connection: close\r\n\r\n";
                var stream = client.GetStream();
                var hb = Encoding.ASCII.GetBytes(head);
                stream.Write(hb, 0, hb.Length);
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    fs.Seek(start, SeekOrigin.Begin);
                    var buf = new byte[64 * 1024];
                    long left = len;
                    while (left > 0)
                    {
                        int n = fs.Read(buf, 0, (int)Math.Min(buf.Length, left));
                        if (n <= 0) break;
                        stream.Write(buf, 0, n);
                        left -= n;
                    }
                }
                stream.Flush();
            }
            catch (Exception ex)
            {
                try { ApiServer.WriteRaw(client, 500, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(ex.Message)); } catch { }
            }
        }

        static void Browse(TcpClient client, string query)
        {
            var dir = Query(query, "dir");
            if (string.IsNullOrWhiteSpace(dir))
                dir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!Directory.Exists(dir))
            {
                ApiServer.Write(client, 400, new { ok = false, error = "目录不存在" });
                return;
            }
            var items = new List<object>();
            try
            {
                foreach (var d in Directory.GetDirectories(dir).OrderBy(x => x))
                {
                    var di = new DirectoryInfo(d);
                    if (di.Name.StartsWith(".") || di.Name.StartsWith("$")) continue;
                    items.Add(new { name = di.Name, path = d, dir = true });
                }
                foreach (var f in Directory.GetFiles(dir).OrderBy(x => x))
                {
                    var ext = Path.GetExtension(f).ToLowerInvariant();
                    if (!VideoExt.Contains(ext) && !ImageExt.Contains(ext) && !AudioExt.Contains(ext)) continue;
                    var fi = new FileInfo(f);
                    items.Add(new { name = fi.Name, path = f, dir = false, size = fi.Length });
                }
            }
            catch (Exception ex)
            {
                ApiServer.Write(client, 500, new { ok = false, error = ex.Message });
                return;
            }
            var up = Path.GetDirectoryName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            ApiServer.Write(client, 200, new { ok = true, dir, up, items });
        }

        static void Projects(TcpClient client)
        {
            var list = new List<object>();
            var root = DefaultProjectsDir;
            try
            {
                if (Directory.Exists(root))
                {
                    foreach (var d in Directory.GetDirectories(root))
                    {
                        var pf = Path.Combine(d, "project.json");
                        if (!File.Exists(pf)) continue;
                        try
                        {
                            var doc = JsonSerializer.Deserialize<ProjectDoc>(File.ReadAllText(pf), JS);
                            list.Add(new { name = doc?.Name ?? Path.GetFileName(d), path = d, updated = doc?.Updated });
                        }
                        catch { list.Add(new { name = Path.GetFileName(d), path = d, updated = (string)null }); }
                    }
                }
            }
            catch { }
            ApiServer.Write(client, 200, new { ok = true, dir = root, projects = list.OrderByDescending(x => ((dynamic)x).updated).ToList() });
        }

        // ───────────── 片段 ─────────────

        /// <summary>
        /// 改片段占用时长，但不动它的内容起点。复合片段走按比例变速（内容始终铺满），
        /// 普通片段就是改 Duration——拖右边缘时用它，前端不用知道子时间线有多长。
        /// </summary>
        /// <summary>
        /// 拖复合片段左边缘。往右移就是正常裁开头（入点前移）；往左移想要更多前面内容，
        /// 入点已经到 0 时改成降速补齐，把原用区间拉慢铺满这一段。
        /// 前端拖动是连续的，所以原始值（起点/时长/入点/速度）由调用方带上，服务端每次按原始值重算。
        /// </summary>
        /// <summary>所有子时间线的标签（"内 4 片 · 2 层"），网页版时间线拿它显示在复合片段上。</summary>
        static void SeqLabels(TcpClient client)
        {
            var ctx = Ctx();
            lock (Gate)
            {
                var map = new Dictionary<string, string>();
                var ids = new List<string>();
                try
                {
                    foreach (var f in Directory.GetFiles(ctx.SeqDir, "*.json"))
                    {
                        var id = Path.GetFileNameWithoutExtension(f);
                        if (id.StartsWith("_") || id == ProjectContext.MainTimelineId) continue;
                        ids.Add(id);
                    }
                }
                catch { }
                foreach (var id in ids)
                {
                    var doc = ctx.LoadTimeline(id);
                    if (doc?.Tracks == null) continue;
                    var n = doc.Tracks.Sum(t => t.Clips?.Count ?? 0);
                    if (n <= 0) continue;
                    var d = SeqRenderer.Depth(ctx, id);
                    var ov = doc.FindOverlaps().Count;
                    map[id] = d > 1 ? $"内 {n} 片 · {d} 层" : $"内 {n} 片";
                    if (ov > 0) map[id] += $" · 叠 {ov} 处";
                }
                ApiServer.Write(client, 200, new { ok = true, labels = map });
            }
        }

        /// <summary>
        /// 报出工程里已经存在的同轨重叠，主时间线和所有子时间线都扫一遍。只读不改：
        /// 这些是用户自己剪过的位置，自动拆开比叠着还气人，让他自己决定是挪开还是就这么用。
        /// </summary>
        static void Overlaps(TcpClient client)
        {
            var ctx = Ctx();
            lock (Gate)
            {
                var items = new List<object>();
                double secTotal = 0;
                var docs = new List<(string id, TimelineDoc doc)> { (ProjectContext.MainTimelineId, ctx.Timeline) };
                try
                {
                    foreach (var f in Directory.GetFiles(ctx.SeqDir, "*.json"))
                    {
                        var id = Path.GetFileNameWithoutExtension(f);
                        if (id.StartsWith("_") || id == ProjectContext.MainTimelineId || id == ctx.CurrentTimelineId) continue;
                        var d = ctx.LoadTimeline(id);
                        if (d != null) docs.Add((id, d));
                    }
                }
                catch { }
                foreach (var (id, doc) in docs)
                {
                    if (doc?.Tracks == null) continue;
                    foreach (var ov in doc.FindOverlaps())
                    {
                        // 重叠有多长也要报：两三秒的重叠看着像动作卡了一下，半秒的重叠只是手抖
                        secTotal += Math.Max(0, Math.Min(ov.a.End, ov.b.End) - Math.Max(ov.a.Start, ov.b.Start));
                        items.Add(new
                        {
                            timeline = id,
                            timelineName = doc.Name,
                            trackId = ov.trackId,
                            track = ov.trackName,
                            a = new { id = ov.a.Id, name = ov.a.DisplayName(), start = Math.Round(ov.a.Start, 3), end = Math.Round(ov.a.End, 3) },
                            b = new { id = ov.b.Id, name = ov.b.DisplayName(), start = Math.Round(ov.b.Start, 3), end = Math.Round(ov.b.End, 3) },
                            from = Math.Round(ov.b.Start, 3),
                            to = Math.Round(ov.a.End, 3)
                        });
                    }
                }
                // bands 是当前这条时间线合并好的重叠区间，网页版照着画斜纹带
                var bands = ctx.Timeline?.FindOverlapBands()
                    .Select(b => new { trackId = b.trackId, track = b.trackName, from = b.from, to = b.to, count = b.count })
                    .ToList();
                ApiServer.Write(client, 200, new { ok = true, count = items.Count, seconds = Math.Round(secTotal, 2), bands, items });
            }
        }

        /// <summary>
        /// 2.5.0 素材找回：列出工程里现在找不到原片的素材。只读，给网页版标红与「找回素材」按钮用。
        /// </summary>
        static void MediaMissing(TcpClient client)
        {
            var ctx = Ctx();
            lock (Gate)
            {
                var items = (ctx.Materials ?? new List<MediaItem>())
                    .Where(m => m.Missing)
                    .Select(m => new
                    {
                        id = m.Id,
                        name = m.Name,
                        path = m.Path,
                        size = m.SizeBytes,
                        inTimeline = ctx.Timeline?.Tracks?.SelectMany(t => t.Clips ?? new List<Clip>()).Count(c => c.MaterialId == m.Id) ?? 0
                    })
                    .ToList();
                ApiServer.Write(client, 200, new { ok = true, count = items.Count, items });
            }
        }

        /// <summary>
        /// 2.5.0 按文件夹找回素材：扫给定目录（递归），按"文件名 + 大小"给每个缺失素材认一份回来。
        /// 大小对不上、或同一个名字有好几份同样大小的，一律算歧义报出来，不瞎认。
        /// dry=true 只回计划不落盘；nearby=true 不传 folders 时用工程附近的默认范围。
        /// </summary>
        static void MediaRelinkApi(TcpClient client, string body)
        {
            var req = Parse<RelinkReq>(body);
            var ctx = Ctx();
            lock (Gate)
            {
                var before = (ctx.Materials ?? new List<MediaItem>()).Count(m => m.Missing);
                RelinkPlan plan;
                if (req?.Nearby == true && (req.Folders == null || req.Folders.Count == 0)) plan = Quiddre.MediaRelink.ScanNearby(ctx);
                else plan = Quiddre.MediaRelink.Scan(ctx, req?.Folders ?? new List<string>());

                int fixedCount = 0;
                if (req?.Dry != true && plan.Hits.Count > 0)
                {
                    fixedCount = Quiddre.MediaRelink.Apply(ctx, plan, true);
                    Save();
                }
                var after = (ctx.Materials ?? new List<MediaItem>()).Count(m => m.Missing);
                ApiServer.Write(client, 200, new
                {
                    ok = true,
                    dry = req?.Dry == true,
                    scanned = plan.Scanned,
                    missingBefore = before,
                    missingAfter = after,
                    fixedCount = req?.Dry == true ? plan.Hits.Count : fixedCount,
                    fixes = plan.Hits.Select(h => new
                    {
                        id = h.Id,
                        name = h.Name,
                        from = h.OldPath,
                        to = h.NewPath,
                        size = h.NewSize,
                        sizeMatched = h.SizeMatched
                    }).ToList(),
                    ambiguous = plan.Ambiguous.Select(a => new { name = a.Name, from = a.OldPath, candidates = a.Candidates }).ToList(),
                    notFound = plan.NotFound.Select(n => new { id = n.Id, name = n.Name, path = n.Path }).ToList()
                });
            }
        }

        /// <summary>
        /// 2.5.1 素材收纳：把工程用到的素材收进工程目录的 media/ 里，路径改成工程内位置，
        /// 收完整个工程目录拷到另一台电脑就能直接打开。dry=true 只算要复制多少、不落盘。
        /// move=true 复制成功后删原文件（原片搬进工程，不再占两处空间）。
        /// </summary>
        static void MediaCollectApi(TcpClient client, string body)
        {
            var req = Parse<CollectReq>(body);
            var ctx = Ctx();
            lock (Gate)
            {
                var plan = Quiddre.MediaCollect.Scan(ctx);
                int done = 0;
                if (req?.Dry != true && plan.Items.Count > 0)
                {
                    done = Quiddre.MediaCollect.Run(ctx, plan, req?.Move == true);
                    Save();
                }
                ApiServer.Write(client, 200, new
                {
                    ok = true,
                    dry = req?.Dry == true,
                    mediaDir = ctx.MediaDir,
                    total = plan.Items.Count,
                    bytes = plan.Bytes,
                    done = req?.Dry == true ? plan.Items.Count : done,
                    movedBytes = req?.Dry == true ? plan.Bytes : plan.MovedBytes,
                    already = plan.Already.Count,
                    missing = plan.Missing.Count,
                    items = plan.Items.Select(i => new
                    {
                        id = i.Id,
                        name = i.Name,
                        from = i.From,
                        to = i.To,
                        bytes = i.Bytes,
                        action = i.Action
                    }).ToList(),
                    stillMissing = plan.Missing.Select(m => new { id = m.Id, name = m.Name, path = m.Path }).ToList()
                });
            }
        }

        /// <summary>
        /// 2.5.2 工程自检：把「时间线没用到的素材」「和另一份一模一样的素材」「media/ 里没人认的文件」
        /// 列出来，只算不改。清完能省多少只按真的会从盘上删掉的算。
        /// </summary>
        static void MediaAuditApi(TcpClient client)
        {
            var ctx = Ctx();
            lock (Gate)
            {
                var plan = Quiddre.MediaAudit.Scan(ctx);
                ApiServer.Write(client, 200, new
                {
                    ok = true,
                    mediaDir = ctx.MediaDir,
                    count = plan.Count,
                    unused = plan.Unused,
                    dup = plan.Dup,
                    orphan = plan.Orphan,
                    unusedBytes = plan.UnusedBytes,
                    dupBytes = plan.DupBytes,
                    orphanBytes = plan.OrphanBytes,
                    freedBytes = plan.FreedBytes,
                    items = plan.Items.Select(i => new
                    {
                        id = i.Id, name = i.Name, path = i.Path, kind = i.Kind, bytes = i.Bytes, note = i.Note
                    }).ToList()
                });
            }
        }

        /// <summary>
        /// 2.5.2 瘦身：按选择清理（unused / dup 摘素材表并删 media 里对应文件，orphan 只删 media 里没人认的文件）。
        /// 外部路径不碰；执行前再核一遍有没有刚被放上时间线的。
        /// </summary>
        static void MediaAuditCleanApi(TcpClient client, string body)
        {
            var req = Parse<AuditCleanReq>(body);
            var ctx = Ctx();
            lock (Gate)
            {
                var plan = Quiddre.MediaAudit.Scan(ctx);
                var r = Quiddre.MediaAudit.Run(ctx, plan, req?.Unused != false, req?.Dup != false, req?.Orphan != false);
                Save();
                ApiServer.Write(client, 200, new
                {
                    ok = true,
                    removed = r.Removed,
                    filesDeleted = r.FilesDeleted,
                    freedBytes = r.FreedBytes,
                    left = Quiddre.MediaAudit.Scan(ctx).Count
                });
            }
        }

        /// <summary>
        /// 把同轨重叠排开。只有在人点了"排开重叠处"时才动：每条轨道按起点顺一遍，
        /// 后一段顶到前一段末尾，依次往后顺推；只动起点，时长、入点、速度一概不碰。
        /// dry=true 只回计划不落盘，界面可以先说清要挪几处、挪到哪，再让人决定要不要真排。
        /// 不传 timelineId 就排当前这条，all=true 连所有子时间线一起排。
        /// </summary>
        static void TimelineTidy(TcpClient client, string body)
        {
            var req = Parse<TidyReq>(body);
            var ctx = Ctx();
            lock (Gate)
            {
                var targets = new List<(string id, TimelineDoc doc, bool current)>();
                try
                {
                    if (!string.IsNullOrWhiteSpace(req?.TimelineId))
                    {
                        var id = req.TimelineId;
                        if (id == ctx.CurrentTimelineId) targets.Add((id, ctx.Timeline, true));
                        else
                        {
                            var d = ctx.LoadTimeline(id);
                            if (d == null) { ApiServer.Write(client, 404, new { ok = false, error = "没这条时间线" }); return; }
                            targets.Add((id, d, false));
                        }
                    }
                    else
                    {
                        targets.Add((ctx.CurrentTimelineId, ctx.Timeline, true));
                        if (req?.All == true)
                            foreach (var f in Directory.GetFiles(ctx.SeqDir, "*.json"))
                            {
                                var id = Path.GetFileNameWithoutExtension(f);
                                if (id.StartsWith("_") || id == ProjectContext.MainTimelineId || id == ctx.CurrentTimelineId) continue;
                                var d = ctx.LoadTimeline(id);
                                if (d != null) targets.Add((id, d, false));
                            }
                    }
                }
                catch { }

                var dry = req?.Dry == true;
                var items = new List<object>();
                foreach (var (id, doc, current) in targets)
                {
                    if (doc?.Tracks == null) continue;
                    var moved = doc.TidyOverlaps(!dry);
                    if (moved.Count == 0) continue;
                    if (!dry)
                    {
                        if (current) Save();
                        else ctx.SaveTimeline(doc);
                    }
                    foreach (var m in moved)
                        items.Add(new
                        {
                            timeline = id,
                            timelineName = doc.Name,
                            track = m.trackName,
                            clip = m.clipName,
                            from = m.from,
                            to = m.to
                        });
                }
                ApiServer.Write(client, 200, new { ok = true, dry, moved = items.Count, items });
            }
        }

        static void ClipStretchLeft(TcpClient client, string body)
        {
            var req = Parse<StretchLeftReq>(body);
            if (string.IsNullOrWhiteSpace(req?.Id)) { ApiServer.Write(client, 400, new { ok = false, error = "缺 id" }); return; }
            var ctx = Ctx();
            lock (Gate)
            {
                var clip = ctx.Timeline.FindClip(req.Id);
                if (clip == null) { ApiServer.Write(client, 404, new { ok = false, error = "没这个片段" }); return; }
                var d0 = req.OrigDuration > 0 ? req.OrigDuration : clip.Duration;
                var s0 = req.OrigStart >= 0 ? req.OrigStart : clip.Start;
                // 同轨防撞：左边缘往左拉，不能越过左边邻片的末尾
                var trk = ctx.Timeline.FindTrackOf(clip);
                bool adj = false;
                var want = Math.Max(0, req.Start);
                if (trk != null) want = trk.FitStartLeft(clip, s0, want, out adj);
                if (clip.Kind == ClipKind.Sequence && SeqRenderer.StretchLeft(ctx, clip, want, s0, d0, req.OrigIn, req.OrigSpeed))
                {
                }
                else
                {
                    clip.Start = want;
                }
                ctx.Timeline.Normalize();
                Save();
                ApiServer.Write(client, 200, new
                {
                    ok = true,
                    adjusted = adj,
                    start = Math.Round(clip.Start, 3),
                    duration = Math.Round(clip.Duration, 3),
                    inPoint = Math.Round(clip.In, 3),
                    speed = Math.Round(clip.Speed, 3),
                    state = Snapshot(ctx)
                });
            }
        }

        static void ClipStretch(TcpClient client, string body)
        {
            var req = Parse<StretchReq>(body);
            if (string.IsNullOrWhiteSpace(req?.Id)) { ApiServer.Write(client, 400, new { ok = false, error = "缺 id" }); return; }
            var ctx = Ctx();
            lock (Gate)
            {
                var clip = ctx.Timeline.FindClip(req.Id);
                if (clip == null) { ApiServer.Write(client, 404, new { ok = false, error = "没这个片段" }); return; }
                var d = Math.Max(0.05, req.Duration);
                // 同轨防撞：右边缘往右拉，不能吃掉右边邻片的开头
                var trk = ctx.Timeline.FindTrackOf(clip);
                bool adj = false;
                if (trk != null) d = trk.FitDurationRight(clip, d, out adj);
                if (clip.Kind == ClipKind.Sequence && SeqRenderer.StretchTo(ctx, clip, d))
                {
                    // 变过速了，靠预渲中间文件的曲线变速得作废（复合片段本体没有曲线，这里只是兜底）
                }
                else
                {
                    clip.Duration = d;
                }
                ctx.Timeline.Normalize();
                Save();
                ApiServer.Write(client, 200, new
                {
                    ok = true,
                    adjusted = adj,
                    duration = Math.Round(clip.Duration, 3),
                    speed = Math.Round(clip.Speed, 3),
                    state = Snapshot(ctx)
                });
            }
        }

        static void ClipSet(TcpClient client, string body)
        {
            var req = Parse<ClipSetReq>(body);
            if (req?.Clip == null) { ApiServer.Write(client, 400, new { ok = false, error = "缺少 clip" }); return; }
            var ctx = Ctx();
            lock (Gate)
            {
                var clip = req.Clip;
                if (clip.Kind == ClipKind.Text && clip.Text == null) clip.Text = new TextSpec();
                if (clip.Color == null) clip.Color = new ColorSpec();
                if (clip.Transition == null) clip.Transition = new TransitionSpec();
                // 越界值统一走 Clip.Sanitize：负起点、0 时长、20 倍以上的速度一律拧回来
                clip.Sanitize();

                // 前端整体回传片段时常常不带 keys，这时保留原有关键帧，
                // 否则用户只是拖一下位置，动画就被抹掉了
                if (clip.Keys == null)
                {
                    var prev = ctx.Timeline.FindClip(clip.Id);
                    if (prev?.Keys != null) clip.Keys = prev.Keys;
                }

                Track target = ctx.Timeline.Tracks.FirstOrDefault(t => t.Id == req.TrackId);
                if (target == null)
                    target = clip.Kind == ClipKind.Audio || clip.Kind == ClipKind.Text
                        ? (ctx.Timeline.Tracks.FirstOrDefault(t => t.Type == (clip.Kind == ClipKind.Text ? TrackType.Text : TrackType.Audio))
                           ?? AddTrack(ctx.Timeline, clip.Kind == ClipKind.Text ? TrackType.Text : TrackType.Audio))
                        : (ctx.Timeline.Tracks.FirstOrDefault(t => t.Type == TrackType.Video) ?? AddTrack(ctx.Timeline, TrackType.Video));

                var oldStart = 0.0;
                var oldEnd = 0.0;
                bool hadOld = false;
                foreach (var t in ctx.Timeline.Tracks)
                {
                    var old = t.Clips.FirstOrDefault(c => c.Id == clip.Id);
                    if (old != null) { oldStart = old.Start; oldEnd = old.End; hadOld = true; t.Clips.Remove(old); }
                }
                var mat = ctx.FindMaterial(clip.MaterialId);
                if (string.IsNullOrWhiteSpace(clip.Name) && mat != null) clip.Name = mat.Name;

                // 同轨防撞：一条轨道同一时刻只放一个片段，想叠画面就另开轨道。
                // 网页版拖动、桌面壳拖动、直接调 API 的脚本都走这一条，别在前端各写各的。
                var drag = (req.Drag ?? "").Trim().ToLowerInvariant();
                if (drag.Length == 0)
                    drag = hadOld && Math.Abs(oldStart - clip.Start) < 0.001 ? "right" : "move";
                bool fitAdj = false;
                if (drag == "left")
                {
                    // 拖左边缘右端是钉住的：起点被邻片顶回来时，时长要跟着缩，不能反把尾巴拉长
                    clip.Start = target.FitStartLeft(clip, hadOld ? oldStart : clip.Start, clip.Start, out fitAdj);
                    if (hadOld && fitAdj && oldEnd > clip.Start)
                        clip.Duration = Math.Round(oldEnd - clip.Start, 3);
                }
                else if (drag == "right")
                    clip.Duration = target.FitDurationRight(clip, clip.Duration, out fitAdj);
                else
                    clip.Start = target.FitMove(clip, hadOld ? oldStart : clip.Start, clip.Start, out fitAdj);

                // 父片段挪了位置，挂在它下面的子片段跟着挪同样的距离
                target.Clips.Add(clip);
                target.Clips = target.Clips.OrderBy(c => c.Start).ToList();

                // 曲线变速靠预先做好的中间文件生效，这里一设置就丢后台去生成，
                // 界面不等它；生成完之前预览先按固定速度走，不会卡住操作。
                if (clip.HasSpeedCurve)
                    _ = System.Threading.Tasks.Task.Run(async () =>
                    {
                        try { await SpeedCurveRenderer.PrepareAll(ctx, CancellationToken.None); } catch { }
                    });

                if (hadOld && Math.Abs(oldStart - clip.Start) > 0.001)
                {
                    var delta = clip.Start - oldStart;
                    foreach (var t in ctx.Timeline.Tracks)
                        foreach (var ch in t.Clips.Where(x => x.ParentId == clip.Id))
                        {
                            ch.Start = Math.Max(0, Math.Round(ch.Start + delta, 3));
                            ch.Offset = Math.Round(ch.Start - clip.Start, 3);
                        }
                    foreach (var t in ctx.Timeline.Tracks) t.Clips = t.Clips.OrderBy(c => c.Start).ToList();
                }

                Save();
                ApiServer.Write(client, 200, new { ok = true, adjusted = fitAdj, drag, timeline = ctx.Timeline, length = ctx.Timeline.Length });
            }
        }

        static void ClipDelete(TcpClient client, string body)
        {
            var req = Parse<IdReq>(body);
            var ctx = Ctx();
            lock (Gate)
            {
                var ids = new HashSet<string>();
                if (!string.IsNullOrWhiteSpace(req?.Id)) ids.Add(req.Id);
                if (req?.Ids != null) foreach (var i in req.Ids) if (!string.IsNullOrWhiteSpace(i)) ids.Add(i);

                // 删父片段，挂在它下面的子片段一起走，不然会留下一堆没主的字幕和配乐
                bool grew = true;
                while (grew)
                {
                    grew = false;
                    foreach (var t in ctx.Timeline.Tracks)
                        foreach (var c in t.Clips)
                            if (!string.IsNullOrWhiteSpace(c.ParentId) && ids.Contains(c.ParentId) && ids.Add(c.Id)) grew = true;
                }

                foreach (var t in ctx.Timeline.Tracks) t.Clips.RemoveAll(c => ids.Contains(c.Id));
                Save();
                // 删掉最后一个引用某条子时间线的复合片段后，它里面的内容就成了孤儿，顺手回收
                var gc = SeqRenderer.CollectGarbage(ctx);
                ApiServer.Write(client, 200, new { ok = true, removed = ids.Count, gc, timeline = ctx.Timeline, length = ctx.Timeline.Length });
            }
        }

        static void ClipSplit(TcpClient client, string body)
        {
            var req = Parse<SplitReq>(body);
            var ctx = Ctx();
            lock (Gate)
            {
                foreach (var t in ctx.Timeline.Tracks)
                {
                    var c = t.Clips.FirstOrDefault(x => x.Id == req?.Id);
                    if (c == null) continue;
                    var at = req.At;
                    var end = c.End;
                    if (at <= c.Start + 0.05 || at >= end - 0.05)
                    {
                        ApiServer.Write(client, 400, new { ok = false, error = "切开的位置不在片段中间" });
                        return;
                    }
                    var leftDur = at - c.Start;
                    var rightDur = end - at;
                    var right = c.Clone();
                    right.Start = at;
                    right.In = c.In + leftDur * Math.Max(0.1, c.Speed);
                    right.Duration = rightDur;
                    c.Duration = leftDur;
                    t.Clips.Add(right);
                    t.Clips = t.Clips.OrderBy(x => x.Start).ToList();
                    Save();
                    ApiServer.Write(client, 200, new { ok = true, timeline = ctx.Timeline, leftId = c.Id, rightId = right.Id });
                    return;
                }
                ApiServer.Write(client, 404, new { ok = false, error = "没找到片段" });
            }
        }

        static void ClipDuplicate(TcpClient client, string body)
        {
            var req = Parse<IdReq>(body);
            var ctx = Ctx();
            lock (Gate)
            {
                foreach (var t in ctx.Timeline.Tracks)
                {
                    var c = t.Clips.FirstOrDefault(x => x.Id == req?.Id);
                    if (c == null) continue;
                    var copy = c.Clone();
                    // 复合片段复制要连内容一起复制一份，否则两份共用同一条子时间线，改一个另一个跟着变
                    if (copy.Kind == ClipKind.Sequence && !string.IsNullOrWhiteSpace(copy.SeqId))
                    {
                        var newSeq = SeqRenderer.DuplicateTree(ctx, copy.SeqId);
                        if (!string.IsNullOrWhiteSpace(newSeq)) copy.SeqId = newSeq;
                    }
                    copy.Start = c.End;
                    t.Clips.Add(copy);
                    t.Clips = t.Clips.OrderBy(x => x.Start).ToList();
                    Save();
                    ApiServer.Write(client, 200, new { ok = true, timeline = ctx.Timeline, id = copy.Id, seqId = copy.SeqId });
                    return;
                }
                ApiServer.Write(client, 404, new { ok = false, error = "没找到片段" });
            }
        }

        // ───────────── 复合片段（嵌套时间线） ─────────────

        /// <summary>面包屑：主时间线 → 一路上进来的各条子时间线。</summary>
        static List<object> Breadcrumb(ProjectContext ctx)
        {
            var list = new List<object> { new { id = ProjectContext.MainTimelineId, name = "主时间线" } };
            foreach (var id in ctx.SeqStack)
            {
                if (id == ProjectContext.MainTimelineId) continue;
                var name = ctx.SeqNames != null && ctx.SeqNames.TryGetValue(id, out var n) ? n : id;
                list.Add(new { id, name });
            }
            var cur = ctx.CurrentTimelineId ?? ProjectContext.MainTimelineId;
            var cname = ctx.SeqNames != null && ctx.SeqNames.TryGetValue(cur, out var m) ? m : ctx.Timeline?.Name;
            if (cur != ProjectContext.MainTimelineId) list.Add(new { id = cur, name = cname });
            return list;
        }

        /// <summary>把选中的片段打包成一条子时间线，原位置换成一个复合片段。</summary>
        static void SeqPack(TcpClient client, string body)
        {
            var req = Parse<SeqPackReq>(body);
            var ctx = Ctx();
            lock (Gate)
            {
                if (ctx.SeqStack.Count >= SeqRenderer.MaxDepth)
                {
                    ApiServer.Write(client, 400, new { ok = false, error = $"最多套 {SeqRenderer.MaxDepth} 层复合片段" });
                    return;
                }
                var seqClip = SeqRenderer.Pack(ctx, req?.ClipIds, req?.Name);
                if (seqClip == null)
                {
                    ApiServer.Write(client, 400, new { ok = false, error = "没选到片段" });
                    return;
                }
                var sub = ctx.LoadTimeline(seqClip.SeqId);
                ApiServer.Write(client, 200, new
                {
                    ok = true,
                    seqId = seqClip.SeqId,
                    id = seqClip.Id,
                    seqLength = sub?.Length ?? seqClip.Duration,
                    state = Snapshot(ctx)
                });
            }
        }

        /// <summary>进入复合片段编辑：给的可以是复合片段的 clip id，也可以是 seqId。</summary>
        static void SeqOpen(TcpClient client, string body)
        {
            var req = Parse<IdReq>(body);
            var ctx = Ctx();
            lock (Gate)
            {
                var id = req?.Id;
                if (string.IsNullOrWhiteSpace(id))
                {
                    ApiServer.Write(client, 400, new { ok = false, error = "缺 id" });
                    return;
                }
                var clip = ctx.Timeline.Tracks.SelectMany(t => t.Clips).FirstOrDefault(c => c.Id == id);
                var seqId = clip != null ? clip.SeqId : id;
                if (string.IsNullOrWhiteSpace(seqId))
                {
                    ApiServer.Write(client, 404, new { ok = false, error = "这不是复合片段" });
                    return;
                }
                if (seqId == (ctx.CurrentTimelineId ?? ProjectContext.MainTimelineId))
                {
                    ApiServer.Write(client, 400, new { ok = false, error = "已经在这条时间线里了" });
                    return;
                }
                var doc = ctx.EnterSeq(seqId);
                if (doc == null)
                {
                    ApiServer.Write(client, 404, new { ok = false, error = "找不到这条子时间线" });
                    return;
                }
                ctx.SeqNames[seqId] = doc.Name;
                ApiServer.Write(client, 200, Snapshot(ctx));
            }
        }

        static void SeqBack(TcpClient client)
        {
            var ctx = Ctx();
            lock (Gate)
            {
                if (ctx.SeqStack.Count == 0)
                {
                    ApiServer.Write(client, 400, new { ok = false, error = "已经在主时间线" });
                    return;
                }
                var doc = ctx.LeaveSeq();
                if (doc == null)
                {
                    ApiServer.Write(client, 404, new { ok = false, error = "回不去了" });
                    return;
                }
                Save();
                ApiServer.Write(client, 200, Snapshot(ctx));
            }
        }

        /// <summary>手动把某条子时间线渲成缓存（不传 id 就渲当前时间线里用到的全部）。</summary>
        static void SeqRender(TcpClient client, string body)
        {
            var req = Parse<IdReq>(body);
            var ctx = Ctx();
            Task.Run(async () =>
            {
                var list = new List<string>();
                if (!string.IsNullOrWhiteSpace(req?.Id)) list.Add(req.Id);
                else foreach (var c in ctx.Timeline.Tracks.SelectMany(t => t.Clips).Where(c => c.Kind == ClipKind.Sequence))
                    if (!string.IsNullOrWhiteSpace(c.SeqId) && !list.Contains(c.SeqId)) list.Add(c.SeqId);
                foreach (var id in list) await SeqRenderer.Ensure(ctx, id, CancellationToken.None);
            });
            ApiServer.Write(client, 200, new { ok = true });
        }

        static void SeqUnpack(TcpClient client, string body)
        {
            var req = Parse<IdReq>(body);
            var ctx = Ctx();
            lock (Gate)
            {
                if (string.IsNullOrWhiteSpace(req?.Id))
                {
                    ApiServer.Write(client, 400, new { ok = false, error = "缺 id" });
                    return;
                }
                var n = SeqRenderer.Unpack(ctx, req.Id);
                if (n == 0)
                {
                    ApiServer.Write(client, 400, new { ok = false, error = "这不是复合片段，或者它里面的数据不见了" });
                    return;
                }
                ApiServer.Write(client, 200, new { ok = true, count = n, state = Snapshot(ctx) });
            }
        }

        static Track AddTrack(TimelineDoc doc, TrackType type)
        {
            var name = type == TrackType.Audio ? "音频 " : type == TrackType.Text ? "文字 " : "视频 ";
            var count = doc.Tracks.Count(t => t.Type == type) + 1;
            var track = new Track { Type = type, Name = name + count };
            doc.Tracks.Add(track);
            return track;
        }

        static void TrackAdd(TcpClient client, string body)
        {
            var req = Parse<TrackReq>(body);
            var ctx = Ctx();
            lock (Gate)
            {
                var type = (req?.Type ?? "video").ToLowerInvariant() == "audio" ? TrackType.Audio
                    : (req?.Type ?? "").ToLowerInvariant() == "text" ? TrackType.Text : TrackType.Video;
                var t = AddTrack(ctx.Timeline, type);
                if (!string.IsNullOrWhiteSpace(req?.Name)) t.Name = req.Name;
                Save();
                ApiServer.Write(client, 200, new { ok = true, timeline = ctx.Timeline, id = t.Id });
            }
        }

        static void TrackDelete(TcpClient client, string body)
        {
            var req = Parse<IdReq>(body);
            var ctx = Ctx();
            lock (Gate)
            {
                ctx.Timeline.Tracks.RemoveAll(t => t.Id == req?.Id);
                if (ctx.Timeline.Tracks.Count == 0) ctx.Timeline.Tracks.Add(new Track { Type = TrackType.Video, Name = "主轨" });
                Save();
                ApiServer.Write(client, 200, new { ok = true, timeline = ctx.Timeline });
            }
        }

        static void TrackUpdate(TcpClient client, string body)
        {
            var req = Parse<TrackReq>(body);
            var ctx = Ctx();
            lock (Gate)
            {
                var t = ctx.Timeline.Tracks.FirstOrDefault(x => x.Id == req?.Id);
                if (t == null) { ApiServer.Write(client, 404, new { ok = false, error = "没找到轨道" }); return; }
                if (!string.IsNullOrWhiteSpace(req.Name)) t.Name = req.Name;
                if (req.Muted.HasValue) t.Muted = req.Muted.Value;
                if (req.Hidden.HasValue) t.Hidden = req.Hidden.Value;
                Save();
                ApiServer.Write(client, 200, new { ok = true, timeline = ctx.Timeline });
            }
        }

        // ───────────── 渲染 ─────────────

        static void Preview(TcpClient client, string body)
        {
            var ctx = Ctx();
            double total = ctx.Timeline.Length;
            if (total <= 0.05) { ApiServer.Write(client, 400, new { ok = false, error = "时间线是空的" }); return; }
            var req = Parse<PreviewReq>(body);
            int w = req?.Width > 0 ? req.Width : 720;
            int h = (int)Math.Round(w * (double)ctx.Timeline.Height / Math.Max(1, ctx.Timeline.Width) / 2) * 2;
            var job = NewJob();
            var outPath = Path.Combine(ctx.PreviewDir, "web_preview.mp4");
            Directory.CreateDirectory(ctx.PreviewDir);
            Task.Run(() => RunRenderJob(job, 0, total, w, h, true, outPath, ctx));
            ApiServer.Write(client, 200, new { ok = true, jobId = job.Id, total });
        }

        static void Render(TcpClient client, string body)
        {
            var req = Parse<RenderReq>(body);
            var ctx = Ctx();
            double total = ctx.Timeline.Length;
            if (total <= 0.05) { ApiServer.Write(client, 400, new { ok = false, error = "时间线是空的" }); return; }
            int w = req?.Width > 0 ? req.Width : ctx.Timeline.Width;
            int h = req?.Height > 0 ? req.Height : ctx.Timeline.Height;
            var outPath = req?.Out;
            if (string.IsNullOrWhiteSpace(outPath))
            {
                var dir = Path.Combine(ctx.Root, "export");
                Directory.CreateDirectory(dir);
                outPath = Path.Combine(dir, (ctx.Project.Name ?? "导出") + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".mp4");
            }
            var job = NewJob();
            var opt = ToOpt(req);
            Task.Run(() => RunRenderJob(job, 0, total, w, h, false, outPath, ctx, opt));
            ApiServer.Write(client, 200, new { ok = true, jobId = job.Id, total, outline = outPath });
        }

        static ApiServer.Job NewJob()
        {
            var job = new ApiServer.Job { Id = "j" + Interlocked.Increment(ref _seq) + DateTime.Now.ToString("HHmmss") };
            lock (JobLock) Jobs[job.Id] = job;
            return job;
        }

        static void RunRenderJob(ApiServer.Job job, double t0, double t1, int w, int h, bool preview, string outPath, ProjectContext ctx,
            ExportOptions opt = null)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                job.State = "running";
                job.Total = Math.Max(0.1, t1 - t0);
                // 复合片段必须先有中间文件，不然滤镜图里这一段会被跳过（导出成黑屏）
                try
                {
                    job.State = "nested";
                    SeqRenderer.EnsureAll(ctx, p => job.Progress = p * 0.25, CancellationToken.None).GetAwaiter().GetResult();
                    job.State = "running";
                }
                catch { }
                var plan = GraphBuilder.Build(ctx, t0, t1, w, h, preview, outPath, ctx.CacheDir, false, opt);
                var tail = new List<string>();
                var rc = Ffmpeg.RunAsync(plan.Args, ctx.CacheDir, plan.Duration,
                    line =>
                    {
                        lock (tail)
                        {
                            if (string.IsNullOrWhiteSpace(line)) return;
                            tail.Add(line);
                            if (tail.Count > 4) tail.RemoveAt(0);
                        }
                        var m = System.Text.RegularExpressions.Regex.Match(line ?? "", @"time=(\d+):(\d+):(\d+(?:\.\d+)?)");
                        if (m.Success)
                        {
                            var sec = int.Parse(m.Groups[1].Value) * 3600 + int.Parse(m.Groups[2].Value) * 60 + double.Parse(m.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture);
                            job.Progress = Math.Max(0, Math.Min(100, sec / job.Total * 100));
                        }
                    }, null, CancellationToken.None).GetAwaiter().GetResult();
                job.Elapsed = sw.Elapsed.TotalSeconds;
                if (rc == 0 && File.Exists(outPath))
                {
                    job.State = "done";
                    job.Progress = 100;
                    job.File = outPath;
                }
                else
                {
                    job.State = "failed";
                    job.Error = string.Join(" | ", tail);
                }
            }
            catch (Exception ex)
            {
                job.State = "failed";
                job.Error = ex.Message;
                job.Elapsed = sw.Elapsed.TotalSeconds;
            }
        }

        static void Job(TcpClient client, string query)
        {
            var id = Query(query, "id");
            ApiServer.Job job;
            lock (JobLock) Jobs.TryGetValue(id, out job);
            if (job == null) { ApiServer.Write(client, 404, new { ok = false, error = "没有这个任务" }); return; }
            ApiServer.Write(client, 200, new { ok = true, job });
        }

        static void JobList(TcpClient client)
        {
            List<ApiServer.Job> all;
            lock (JobLock) all = Jobs.Values.OrderByDescending(j => j.Id).Take(30).ToList();
            ApiServer.Write(client, 200, new { ok = true, jobs = all });
        }

        static void Frame(TcpClient client, string body)
        {
            var req = Parse<FrameReq>(body);
            DrawFrame(client, req?.T ?? 0, req?.Width > 0 ? req.Width : 640);
        }

        static void FrameQuery(TcpClient client, string query)
        {
            double.TryParse(Query(query, "t"), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var t);
            int.TryParse(Query(query, "w"), out var w);
            DrawFrame(client, t, w > 0 ? w : 640);
        }

        static void DrawFrame(TcpClient client, double tt, int ww)
        {
            var ctx = Ctx();
            var t = Math.Max(0, tt);
            int w = ww > 0 ? ww : 640;
            int h = (int)Math.Round(w * (double)ctx.Timeline.Height / Math.Max(1, ctx.Timeline.Width) / 2) * 2;
            var dir = Path.Combine(ctx.CacheDir, "frames");
            Directory.CreateDirectory(dir);
            // 帧缓存必须带时间线内容指纹：以前只按时间和宽度命名，
            // 改完片段再抽同一时刻，回来的还是改动前那张图，界面看着像没生效。
            var fp = "";
            try { fp = CachePipeline.Fingerprint(ctx, h); } catch { }
            if (fp.Length > 10) fp = fp.Substring(0, 10);
            var outPath = Path.Combine(dir, "f_" + Math.Round(t * 100).ToString("0") + "_" + w
                                        + "_" + fp + ".png");
            try
            {
                try { if (File.Exists(outPath) && new FileInfo(outPath).Length < 200) File.Delete(outPath); } catch { }
                if (!File.Exists(outPath))
                {
                    try { SeqRenderer.EnsureAll(ctx, null, CancellationToken.None).GetAwaiter().GetResult(); } catch { }
                    var plan = GraphBuilder.Build(ctx, t, t + 0.2, w, h, true, outPath, ctx.CacheDir, true);
                    var log = Ffmpeg.RunCapture(Ffmpeg.Exe, plan.Args.ToArray(), 60000);
                    if (!File.Exists(outPath))
                    {
                        Log("抽帧失败: " + string.Join(" ", plan.Args));
                        Log("抽帧输出: " + (log ?? "").Trim());
                    }
                }
                if (File.Exists(outPath))
                {
                    TrimFrames(dir);
                    ApiServer.WriteRaw(client, 200, "image/png", File.ReadAllBytes(outPath));
                    return;
                }
                ApiServer.WriteRaw(client, 500, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("抽帧失败"));
            }
            catch (Exception ex)
            {
                Log("抽帧异常: " + ex.ToString());
                ApiServer.WriteRaw(client, 500, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(ex.Message));
            }
        }

        // ───────────── 定格 / 多比例 / 批量 / 清理口播 / 工程文本 ─────────────

        /// <summary>抽帧缓存每改一次片段就多出一批文件，只留最近的，不然缓存目录会一路涨。</summary>
        static void TrimFrames(string dir, int keep = 240)
        {
            try
            {
                var files = new DirectoryInfo(dir).GetFiles("*.png");
                if (files.Length <= keep) return;
                foreach (var f in files.OrderBy(x => x.LastWriteTime).Take(files.Length - keep))
                {
                    try { f.Delete(); } catch { }
                }
            }
            catch { }
        }

        static string San(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return "video";
            foreach (var c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
            s = s.Trim();
            return s.Length == 0 ? "video" : s;
        }

        static (int w, int h) RatioSize(string ratio)
        {
            switch ((ratio ?? "").Trim())
            {
                case "9:16": case "竖屏": return (1080, 1920);
                case "16:9": case "横屏": return (1920, 1080);
                case "1:1": case "方形": return (1080, 1080);
                case "4:5": return (1080, 1350);
                case "4:3": return (1440, 1080);
                default: return (0, 0);
            }
        }

        static ExportOptions ToOpt(RenderReq r)
        {
            if (r == null) return null;
            if (r.Bitrate <= 0 && string.IsNullOrWhiteSpace(r.Preset) && !r.Gif && r.Fps <= 0
                && !r.Loudnorm && string.IsNullOrWhiteSpace(r.Hw)) return null;
            return new ExportOptions
            {
                BitrateKbps = r.Bitrate, Preset = r.Preset, Gif = r.Gif, Fps = r.Fps,
                Loudnorm = r.Loudnorm, Hw = r.Hw
            };
        }

        /// <summary>定格：把当前时刻的画面抽成一张图，做成默认 3 秒的片段。剪映里要先导出图片再导入，这里一步。</summary>
        static void Freeze(TcpClient client, string body)
        {
            var req = Parse<FreezeReq>(body);
            var ctx = Ctx();
            double t = Math.Max(0, req?.T ?? 0);
            double dur = req != null && req.Duration > 0.1 ? Math.Min(60, req.Duration) : 3;
            int fw = Math.Min(1280, Math.Max(320, ctx.Timeline.Width));
            int fh = (int)Math.Round(fw * (double)ctx.Timeline.Height / Math.Max(1, ctx.Timeline.Width) / 2) * 2;
            var dir = Path.Combine(ctx.CacheDir, "freeze");
            Directory.CreateDirectory(dir);
            var png = Path.Combine(dir, "fz_" + DateTime.Now.ToString("HHmmssfff") + ".png");
            try
            {
                var plan = GraphBuilder.Build(ctx, t, t + 0.2, fw, fh, true, png, ctx.CacheDir, true);
                Ffmpeg.RunCapture(Ffmpeg.Exe, plan.Args.ToArray(), 60000);
                if (!File.Exists(png)) { ApiServer.Write(client, 500, new { ok = false, error = "取当前画面失败" }); return; }
                lock (Gate)
                {
                    var m = ctx.Import(png);
                    var target = ctx.Timeline.Tracks.FirstOrDefault(x => x.Id == req?.TrackId)
                                 ?? ctx.Timeline.Tracks.FirstOrDefault(x => x.Type == TrackType.Video);
                    if (target == null) target = AddTrack(ctx.Timeline, TrackType.Video);
                    var start = req != null && req.Start > 0 ? req.Start : t;
                    var clip = new Clip
                    {
                        MaterialId = m.Id, Kind = ClipKind.Image, Name = "定格",
                        Start = Math.Round(start, 2), In = 0, Duration = dur,
                        Speed = 1, Volume = 0, Opacity = 1, Scale = 1
                    };
                    target.Clips.Add(clip);
                    target.Clips = target.Clips.OrderBy(c => c.Start).ToList();
                    Save();
                    ApiServer.Write(client, 200, new { ok = true, id = clip.Id, clip, material = m, timeline = ctx.Timeline, length = ctx.Timeline.Length });
                }
            }
            catch (Exception ex) { ApiServer.Write(client, 500, new { ok = false, error = ex.Message }); }
        }

        /// <summary>一次的工程出三种画幅：竖屏、横屏、方形，各存一份。</summary>
        static void RenderMulti(TcpClient client, string body)
        {
            var req = Parse<MultiReq>(body);
            var ctx = Ctx();
            double total = ctx.Timeline.Length;
            if (total <= 0.05) { ApiServer.Write(client, 400, new { ok = false, error = "时间线是空的" }); return; }
            var list = (req?.Ratios != null && req.Ratios.Count > 0) ? req.Ratios : new List<string> { "9:16", "16:9", "1:1" };
            var outDir = string.IsNullOrWhiteSpace(req?.Dir) ? Path.Combine(ctx.Root, "export") : req.Dir;
            Directory.CreateDirectory(outDir);
            var job = NewJob();
            job.Total = list.Count;
            var opt = req != null ? new ExportOptions { BitrateKbps = req.Bitrate, Preset = req.Preset, Fps = req.Fps } : null;
            var stamp = DateTime.Now.ToString("MMdd_HHmmss");
            var baseName = San(ctx.Project.Name);
            Task.Run(() =>
            {
                job.State = "running";
                var files = new List<string>();
                try
                {
                    for (int i = 0; i < list.Count; i++)
                    {
                        var size = RatioSize(list[i]);
                        int w = size.w > 0 ? size.w : ctx.Timeline.Width;
                        int h = size.h > 0 ? size.h : ctx.Timeline.Height;
                        var outPath = Path.Combine(outDir, $"{baseName}_{list[i].Replace(":", "x")}_{stamp}.mp4");
                        var sub = new ApiServer.Job { Id = job.Id + "_" + i };
                        RunRenderJob(sub, 0, total, w, h, false, outPath, ctx, opt);
                        if (sub.State == "done") files.Add(outPath);
                        else job.Detail = (job.Detail ?? "") + list[i] + " 失败：" + sub.Error + " ";
                        job.Progress = (i + 1) * 100.0 / list.Count;
                        job.File = files.LastOrDefault();
                    }
                    job.Files = files;
                    job.State = files.Count == list.Count ? "done" : (files.Count > 0 ? "partial" : "failed");
                }
                catch (Exception ex) { job.State = "failed"; job.Error = ex.Message; }
                job.Elapsed = 0;
            });
            ApiServer.Write(client, 200, new { ok = true, jobId = job.Id, count = list.Count, dir = outDir });
        }

        /// <summary>批量出片：工程当模板，文字里的 {{键}} 按每一行数据替换，一行出一条片。</summary>
        static void BatchRender(TcpClient client, string body)
        {
            var req = Parse<BatchReq>(body);
            var ctx = Ctx();
            double total = ctx.Timeline.Length;
            if (total <= 0.05) { ApiServer.Write(client, 400, new { ok = false, error = "时间线是空的" }); return; }
            if (req?.Rows == null || req.Rows.Count == 0) { ApiServer.Write(client, 400, new { ok = false, error = "没有数据行" }); return; }
            if (req.Rows.Count > 200) { ApiServer.Write(client, 400, new { ok = false, error = "一次最多 200 条" }); return; }
            var outDir = string.IsNullOrWhiteSpace(req.Dir)
                ? Path.Combine(ctx.Root, "export", "批量_" + DateTime.Now.ToString("MMdd_HHmmss"))
                : req.Dir;
            Directory.CreateDirectory(outDir);
            var job = NewJob();
            job.Total = req.Rows.Count;
            var rows = req.Rows;
            var prefix = string.IsNullOrWhiteSpace(req.Prefix) ? "" : San(req.Prefix) + "_";
            var opt = new ExportOptions { BitrateKbps = req.Bitrate, Preset = req.Preset, Fps = req.Fps };
            Task.Run(() =>
            {
                job.State = "running";
                var textClips = ctx.Timeline.Tracks.SelectMany(t => t.Clips).Where(c => c.Kind == ClipKind.Text).ToList();
                var origin = textClips.ToDictionary(c => c.Id, c => c.Text == null ? "" : (c.Text.Content ?? ""));
                var files = new List<string>();
                try
                {
                    for (int i = 0; i < rows.Count; i++)
                    {
                        var row = rows[i] ?? new Dictionary<string, string>();
                        row["序号"] = (i + 1).ToString();
                        row["总数"] = rows.Count.ToString();
                        row["日期"] = DateTime.Now.ToString("yyyy-MM-dd");
                        foreach (var c in textClips)
                        {
                            string raw; origin.TryGetValue(c.Id, out raw);
                            var spec = c.TextOr();
                            spec.Content = Fill(raw ?? "", row);
                        }
                        var name = prefix + (i + 1).ToString("000");
                        var outPath = Path.Combine(outDir, name + ".mp4");
                        var sub = new ApiServer.Job { Id = job.Id + "-" + i };
                        RunRenderJob(sub, 0, total, ctx.Timeline.Width, ctx.Timeline.Height, false, outPath, ctx, opt);
                        if (sub.State == "done") files.Add(outPath);
                        else job.Detail = (job.Detail ?? "") + name + " 失败：" + sub.Error + " ";
                        job.Progress = (i + 1) * 100.0 / rows.Count;
                        job.File = files.LastOrDefault();
                    }
                    job.Files = files;
                    job.State = files.Count == rows.Count ? "done" : (files.Count > 0 ? "partial" : "failed");
                }
                catch (Exception ex) { job.State = "failed"; job.Error = ex.Message; }
                finally
                {
                    // 模板里的文字得原样还回去，不然工程就被数据污染了
                    foreach (var c in textClips)
                    {
                        string raw; if (origin.TryGetValue(c.Id, out raw)) c.TextOr().Content = raw;
                    }
                }
            });
            ApiServer.Write(client, 200, new { ok = true, jobId = job.Id, count = rows.Count, dir = outDir });
        }

        static string Fill(string tpl, Dictionary<string, string> row)
        {
            if (string.IsNullOrEmpty(tpl) || tpl.IndexOf("{{", StringComparison.Ordinal) < 0) return tpl;
            var s = tpl;
            foreach (var kv in row) s = s.Replace("{{" + kv.Key + "}}", kv.Value ?? "");
            return s;
        }

        /// <summary>清理口播：删停顿。整段按静音切开，把静音段从时间线上抹掉，后面的片段跟着左移。</summary>
        static void Cleanup(TcpClient client, string body)
        {
            var req = Parse<CleanupReq>(body);
            var ctx = Ctx();
            lock (Gate)
            {
                Clip clip = null; Track track = null;
                foreach (var t in ctx.Timeline.Tracks)
                {
                    var c = t.Clips.FirstOrDefault(x => x.Id == req?.Id);
                    if (c != null) { clip = c; track = t; break; }
                }
                if (clip == null || track == null) { ApiServer.Write(client, 404, new { ok = false, error = "没找到片段" }); return; }
                var mat = ctx.FindMaterial(clip.MaterialId);
                if (mat == null || !File.Exists(mat.Path)) { ApiServer.Write(client, 404, new { ok = false, error = "素材不在了" }); return; }

                double speed = Math.Max(0.1, clip.Speed);
                double srcStart = clip.In;
                double srcEnd = clip.In + clip.Duration * speed;
                var sil = Ffmpeg.DetectSilence(mat.Path);
                double pad = Math.Max(0, Math.Min(0.25, req?.Pad ?? 0.06));
                var cut = new List<(double a, double b)>();
                foreach (var s in sil)
                {
                    var a = Math.Max(srcStart, s.start + pad);
                    var b = Math.Min(srcEnd, s.end - pad);
                    if (b - a > 0.05) cut.Add((a, b));
                }
                if (cut.Count == 0)
                {
                    ApiServer.Write(client, 200, new { ok = true, removed = 0, timeline = ctx.Timeline, length = ctx.Timeline.Length, message = "没找到可以去掉的停顿" });
                    return;
                }

                var keep = new List<(double a, double b)>();
                double cur0 = srcStart;
                foreach (var c in cut.OrderBy(x => x.a))
                {
                    if (c.a - cur0 > 0.08) keep.Add((cur0, c.a));
                    cur0 = Math.Max(cur0, c.b);
                }
                if (srcEnd - cur0 > 0.08) keep.Add((cur0, srcEnd));
                if (keep.Count == 0) keep.Add((srcStart, srcEnd));

                var newClips = new List<Clip>();
                double acc = 0;
                foreach (var k in keep)
                {
                    var nc = clip.Clone();
                    nc.In = Math.Round(k.a, 3);
                    nc.Duration = Math.Max(0.06, (k.b - k.a) / speed);
                    nc.Start = Math.Round(clip.Start + acc, 3);
                    acc += nc.Duration;
                    newClips.Add(nc);
                }
                double shift = clip.Duration - acc;
                double oldEnd = clip.Start + clip.Duration;
                track.Clips.Remove(clip);
                track.Clips.AddRange(newClips);
                if (shift > 0.01)
                    foreach (var c in track.Clips)
                        if (c.Start >= oldEnd - 0.002 && !newClips.Contains(c)) c.Start = Math.Max(0, c.Start - shift);
                track.Clips = track.Clips.OrderBy(c => c.Start).ToList();
                Save();
                ApiServer.Write(client, 200, new
                {
                    ok = true,
                    removed = cut.Count,
                    pieces = newClips.Count,
                    saved = Math.Round(shift, 2),
                    timeline = ctx.Timeline,
                    length = ctx.Timeline.Length,
                    ids = newClips.Select(c => c.Id).ToList()
                });
            }
        }

        /// <summary>工程文本：把 project.json / timeline / materials 原样给出去，能改能存，剪映是私有二进制。</summary>
        static void ProjectJsonGet(TcpClient client)
        {
            var ctx = Ctx();
            ApiServer.Write(client, 200, new
            {
                ok = true,
                dir = ctx.Root,
                project = File.Exists(ctx.ProjectFile) ? File.ReadAllText(ctx.ProjectFile) : "{}",
                timeline = File.Exists(ctx.TimelineFile) ? File.ReadAllText(ctx.TimelineFile) : "{}",
                materials = File.Exists(ctx.MaterialsFile) ? File.ReadAllText(ctx.MaterialsFile) : "[]"
            });
        }

        static void ProjectJsonSet(TcpClient client, string body)
        {
            var req = Parse<JsonSetReq>(body);
            if (req == null) { ApiServer.Write(client, 400, new { ok = false, error = "没有内容" }); return; }
            lock (Gate)
            {
                try
                {
                    // 先验证能不能反序列化，宁可拒掉也不要写下坏工程
                    if (!string.IsNullOrWhiteSpace(req.Timeline))
                        JsonSerializer.Deserialize<TimelineDoc>(req.Timeline, new JsonSerializerOptions { Converters = { new JsonStringEnumConverter() } });
                    if (!string.IsNullOrWhiteSpace(req.Project))
                        JsonSerializer.Deserialize<ProjectDoc>(req.Project, new JsonSerializerOptions { Converters = { new JsonStringEnumConverter() } });

                    var root = _root;
                    if (!string.IsNullOrWhiteSpace(req.Project)) File.WriteAllText(Path.Combine(root, "project.json"), req.Project);
                    if (!string.IsNullOrWhiteSpace(req.Timeline)) File.WriteAllText(Path.Combine(root, "timelines", "timeline-01.json"), req.Timeline);
                    if (!string.IsNullOrWhiteSpace(req.Materials)) File.WriteAllText(Path.Combine(root, "materials", "materials.json"), req.Materials);
                    _ctx = ProjectContext.Open(root);
                    ApiServer.Write(client, 200, new { ok = true, state = Snapshot(_ctx) });
                }
                catch (Exception ex) { ApiServer.Write(client, 400, new { ok = false, error = "JSON 有问题：" + ex.Message }); }
            }
        }

        // ───────────── AI ─────────────

        static void AiSilence(TcpClient client, string body)
        {
            var req = Parse<IdReq>(body);
            var ctx = Ctx();
            var m = ctx.FindMaterial(req?.MaterialId ?? req?.Id);
            if (m == null) { ApiServer.Write(client, 404, new { ok = false, error = "没找到素材" }); return; }
            var segs = Ffmpeg.DetectSilence(m.Path);
            ApiServer.Write(client, 200, new { ok = true, segments = segs.Select(s => new { start = s.start, end = s.end }) });
        }

        static void AiScenes(TcpClient client, string body)
        {
            var req = Parse<IdReq>(body);
            var ctx = Ctx();
            var m = ctx.FindMaterial(req?.MaterialId ?? req?.Id);
            if (m == null) { ApiServer.Write(client, 404, new { ok = false, error = "没找到素材" }); return; }
            var cuts = Ffmpeg.DetectScenes(m.Path);
            ApiServer.Write(client, 200, new { ok = true, cuts });
        }

        static void AiSubtitle(TcpClient client, string body)
        {
            var req = Parse<SubtitleReq>(body);
            var ctx = Ctx();
            var m = ctx.FindMaterial(req?.MaterialId);
            if (m == null) { ApiServer.Write(client, 404, new { ok = false, error = "没找到素材" }); return; }
            // 原先 Task.Run 之后才写响应，可连接在 Route 返回时就被 using 关掉了，
            // 于是这个接口一直空响应：网页版点语音转字幕，等半天什么都不给。改成同步执行。
            // 2.4.6：先看有没有 Whisper 的 native 运行库（轻量包没有），再看模型在不在。
            // 顺序反了的话，轻量版没装模型会报"缺少模型"，把人引到错的地方。
            if (!AiTools.NativeEnginePresent())
            {
                ApiServer.Write(client, 400, new { ok = false, error = "轻量版不带语音识别的 native 运行库，要转字幕请装完整版" });
                return;
            }
            try
            {
                var wav = Path.Combine(ctx.TmpDir, "asr_" + m.Id + ".wav");
                Ffmpeg.ExtractWav(m.Path, wav);
                var model = AiTools.DefaultModelPath;
                if (!File.Exists(model))
                {
                    ApiServer.Write(client, 400, new { ok = false, error = "缺少语音模型，请先下载 ggml-base.bin 到 " + AiTools.ModelDir });
                    return;
                }
                var segs = AiTools.TranscribeAsync(wav, model, null, CancellationToken.None).GetAwaiter().GetResult();
                ApiServer.Write(client, 200, new { ok = true, segments = segs });
            }
            catch (Exception ex)
            {
                ApiServer.Write(client, 500, new { ok = false, error = ex.Message });
            }
        }

        static void AiTts(TcpClient client, string body)
        {
            var req = Parse<TtsReq>(body);
            var ctx = Ctx();
            try
            {
                var outWav = Path.Combine(ctx.TmpDir, "tts_" + DateTime.Now.ToString("HHmmssfff") + ".wav");
                AiTools.Synthesize(req?.Text ?? "", outWav, req?.Voice);
                var m = ctx.Import(outWav);
                Save();
                ApiServer.Write(client, 200, new { ok = true, material = m, path = outWav });
            }
            catch (Exception ex)
            {
                ApiServer.Write(client, 500, new { ok = false, error = ex.Message });
            }
        }

        // ───────────── 预览缓存 / 代理 / 效果 / 连接 / 设置（1.9.0） ─────────────

        static int CacheHeight()
        {
            var h = Settings.Current.CacheHeight;
            return h > 0 ? h : 480;
        }

        static void CacheState(TcpClient client)
        {
            var ctx = Ctx();
            lock (Gate) ApiServer.Write(client, 200, CachePipeline.Get(ctx, CacheHeight()));
        }

        static void CacheBuild(TcpClient client, string body)
        {
            var req = Parse<CacheReq>(body);
            var ctx = Ctx();
            int h = req != null && req.Height > 0 ? req.Height : CacheHeight();
            lock (Gate) ApiServer.Write(client, 200, CachePipeline.Start(ctx, h));
        }

        static void CacheClear(TcpClient client)
        {
            var ctx = Ctx();
            lock (Gate)
            {
                CachePipeline.Clear(ctx);
                ApiServer.Write(client, 200, CachePipeline.Get(ctx, CacheHeight()));
            }
        }

        static void ProxyBuild(TcpClient client, string body)
        {
            var req = Parse<IdReq>(body);
            var ctx = Ctx();
            MediaItem m;
            lock (Gate) m = ctx.FindMaterial(req?.MaterialId ?? req?.Id);
            if (m == null) { ApiServer.Write(client, 404, new { ok = false, error = "没找到素材" }); return; }
            try
            {
                int h = req != null && req.Height > 0 ? req.Height : 480;
                ProxyStore.Build(ctx, m, Math.Max(240, Math.Min(1080, h)));
                ApiServer.Write(client, 200, new { ok = true, id = m.Id, building = true });
            }
            catch (Exception ex)
            {
                ApiServer.Write(client, 400, new { ok = false, error = ex.Message });
            }
        }

        static void ProxyState(TcpClient client, string query)
        {
            var ctx = Ctx();
            lock (Gate) ApiServer.Write(client, 200, ProxyStore.State(ctx, Query(query, "id")));
        }

        static void Effects(TcpClient client)
        {
            ApiServer.Write(client, 200, new { ok = true, effects = EffectCatalog.All });
        }

        /// <summary>把片段挂到另一个片段下面（link=true），或者解开（link=false）。
        /// 挂上以后父片段平移，子片段跟着走；删父片段，子片段一起删。</summary>
        static void ClipLink(TcpClient client, string body, bool link)
        {
            var req = Parse<LinkReq>(body);
            var ctx = Ctx();
            lock (Gate)
            {
                var clip = ctx.Timeline.FindClip(req?.Id);
                if (clip == null) { ApiServer.Write(client, 404, new { ok = false, error = "没找到片段" }); return; }

                if (!link)
                {
                    clip.ParentId = null;
                    clip.Offset = 0;
                }
                else
                {
                    var parent = ctx.Timeline.FindClip(req?.ParentId);
                    if (parent == null) { ApiServer.Write(client, 400, new { ok = false, error = "没找到父片段" }); return; }
                    if (parent.Id == clip.Id) { ApiServer.Write(client, 400, new { ok = false, error = "不能挂在自己身上" }); return; }

                    // 顺着父链往上走，遇到自己说明成环了，拒绝
                    var p = parent;
                    int guard = 0;
                    while (p != null && guard++ < 128)
                    {
                        if (p.Id == clip.Id) { ApiServer.Write(client, 400, new { ok = false, error = "这样会绕成一个圈" }); return; }
                        p = string.IsNullOrWhiteSpace(p.ParentId) ? null : ctx.Timeline.FindClip(p.ParentId);
                    }

                    clip.ParentId = parent.Id;
                    clip.Offset = Math.Round(clip.Start - parent.Start, 3);
                }
                Save();
                ApiServer.Write(client, 200, new { ok = true, clip, timeline = ctx.Timeline, length = ctx.Timeline.Length });
            }
        }

        static void SettingsJsonGet(TcpClient client)
        {
            ApiServer.Write(client, 200, new { ok = true, path = Settings.JsonPath, json = Settings.ReadJson() });
        }

        static void SettingsJsonSet(TcpClient client, string body)
        {
            var req = Parse<JsonTextReq>(body);
            try
            {
                Settings.WriteJson(req?.Json);
                ApiServer.Write(client, 200, new { ok = true, json = Settings.ReadJson() });
            }
            catch (Exception ex)
            {
                ApiServer.Write(client, 400, new { ok = false, error = "JSON 没通过校验: " + ex.Message });
            }
        }

        // ───────────── .qvd 单文件工程（2.0.0） ─────────────

        static void PackArchive(TcpClient client, string body)
        {
            var req = Parse<PackReq>(body);
            var ctx = Ctx();
            lock (Gate)
            {
                try
                {
                    var path = req?.Path;
                    if (string.IsNullOrWhiteSpace(path))
                        path = Path.Combine(Path.GetDirectoryName(_root.TrimEnd('\\', '/')), ctx.Project.Name + Qvd.Ext);
                    if (!path.EndsWith(Qvd.Ext, StringComparison.OrdinalIgnoreCase)) path += Qvd.Ext;
                    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path)));

                    ctx.Save();
                    Qvd.Pack(ctx.Root, path, new Qvd.PackOptions
                    {
                        EmbedMedia = req?.Embed ?? true,
                        Name = ctx.Project.Name,
                        Width = ctx.Timeline.Width,
                        Height = ctx.Timeline.Height,
                        Fps = ctx.Timeline.Fps,
                        Duration = ctx.TimelineLength()
                    });
                    ApiServer.Write(client, 200, new
                    {
                        ok = true,
                        path,
                        size = new FileInfo(path).Length,
                        mb = Math.Round(new FileInfo(path).Length / 1048576.0, 2)
                    });
                }
                catch (Exception ex) { ApiServer.Write(client, 400, new { ok = false, error = "打包失败：" + ex.Message }); }
            }
        }

        static void QvdInfo(TcpClient client, string query)
        {
            var path = Query(query, "path");
            try
            {
                if (!Qvd.IsQvd(path)) { ApiServer.Write(client, 400, new { ok = false, error = "不是 .qvd 文件" }); return; }
                string manifest = null;
                using (var fs = File.OpenRead(path))
                using (var zip = new System.IO.Compression.ZipArchive(fs, System.IO.Compression.ZipArchiveMode.Read))
                {
                    var e = zip.GetEntry("manifest.json");
                    if (e != null)
                        using (var sr = new StreamReader(e.Open(), System.Text.Encoding.UTF8))
                            manifest = sr.ReadToEnd();
                }
                ApiServer.Write(client, 200, new { ok = true, name = Qvd.ReadDisplayName(path), size = new FileInfo(path).Length, manifest });
            }
            catch (Exception ex) { ApiServer.Write(client, 400, new { ok = false, error = ex.Message }); }
        }

        // ───────────── 关键帧 / 节拍 / 文稿（2.1.0） ─────────────

        /// <summary>给某个通道整条重写关键帧。传空数组就是清掉这个通道。</summary>
        static void ClipKeys(TcpClient client, string body)
        {
            var req = Parse<KeysReq>(body);
            if (req == null || string.IsNullOrWhiteSpace(req.Id))
            {
                ApiServer.Write(client, 400, new { ok = false, error = "缺少 id" });
                return;
            }
            var ctx = Ctx();
            lock (Gate)
            {
                var clip = ctx.Timeline.FindClip(req.Id);
                if (clip == null) { ApiServer.Write(client, 404, new { ok = false, error = "没找到片段" }); return; }

                var kt = clip.KeysOr();
                var clean = KeyAnim.Clean(req.Keys, Math.Max(0.05, clip.Duration));
                switch ((req.Channel ?? "").Trim().ToLowerInvariant())
                {
                    case "x": kt.X = clean; break;
                    case "y": kt.Y = clean; break;
                    case "rotation": kt.Rotation = clean; break;
                    case "scale": kt.Scale = clean; break;
                    case "volume": kt.Volume = clean; break;
                    case "opacity": kt.Opacity = clean; break;
                    case "maskx": kt.MaskX = clean; break;
                    case "masky": kt.MaskY = clean; break;
                    case "maskw": kt.MaskW = clean; break;
                    case "maskh": kt.MaskH = clean; break;
                    case "maskfeather": kt.MaskFeather = clean; break;
                    case "keysimilarity": kt.KeySimilarity = clean; break;
                    case "keyblend": kt.KeyBlend = clean; break;
                    default:
                        ApiServer.Write(client, 400, new { ok = false, error = "通道只能是 x / y / rotation / scale / volume / opacity / maskx / masky / maskw / maskh / maskfeather / keysimilarity / keyblend" });
                        return;
                }
                // 六条通道全空就把整个对象摘掉，工程文件里不留下空壳
                if (!kt.Any) clip.Keys = null;
                Save();
                ApiServer.Write(client, 200, new { ok = true, clip, keys = clip.Keys });
            }
        }

        /// <summary>分析素材里的重音位置，给卡点用。不传素材就取时间线上第一段有声音的。</summary>
        static void AudioBeats(TcpClient client, string query)
        {
            var ctx = Ctx();
            var mid = Query(query, "materialId") ?? Query(query, "id");
            MediaItem m = null;
            lock (Gate)
            {
                m = ctx.FindMaterial(mid);
                if (m == null)
                    m = ctx.Materials.FirstOrDefault(x => x.HasAudio && File.Exists(x.Path));
            }
            if (m == null) { ApiServer.Write(client, 404, new { ok = false, error = "没有可分析的音频素材" }); return; }

            double sens = 1.0;
            double.TryParse(Query(query, "sensitivity") ?? "", System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out sens);
            if (sens <= 0) sens = 1.0;

            try
            {
                var beats = Ffmpeg.DetectBeats(m.Path, 0.22, sens);
                ApiServer.Write(client, 200, new { ok = true, materialId = m.Id, name = m.Name, count = beats.Count, beats });
            }
            catch (Exception ex)
            {
                ApiServer.Write(client, 500, new { ok = false, error = ex.Message });
            }
        }

        /// <summary>按一串绝对时间点把一个片段切成多段，一次请求切完，比前端来回打 split 稳。</summary>
        static void BeatCut(TcpClient client, string body)
        {
            var req = Parse<BeatCutReq>(body);
            var ctx = Ctx();
            lock (Gate)
            {
                var clip = ctx.Timeline.FindClip(req?.Id);
                if (clip == null) { ApiServer.Write(client, 404, new { ok = false, error = "没找到片段" }); return; }
                Track track = null;
                foreach (var t in ctx.Timeline.Tracks)
                    if (t.Clips.Contains(clip)) { track = t; break; }
                if (track == null) { ApiServer.Write(client, 404, new { ok = false, error = "片段不在任何轨道上" }); return; }

                var cuts = (req.Times ?? new List<double>())
                    .Where(t => t > clip.Start + 0.04 && t < clip.End - 0.04)
                    .Distinct()
                    .OrderBy(t => t)
                    .ToList();
                if (cuts.Count == 0)
                {
                    ApiServer.Write(client, 400, new { ok = false, error = "这些点都不落在片段中间" });
                    return;
                }

                var bounds = new List<double> { clip.Start };
                bounds.AddRange(cuts);
                bounds.Add(clip.End);

                var start0 = clip.Start;
                var in0 = clip.In;
                var speed = clip.Speed;
                clip.Duration = Math.Round(bounds[1] - bounds[0], 3);

                // 后面每一段都从原片段复制参数，源入点按倍速换算，切完画面才接得上
                for (int i = 1; i < bounds.Count - 1; i++)
                {
                    var nc = clip.Clone();
                    nc.Start = Math.Round(bounds[i], 3);
                    nc.Duration = Math.Round(bounds[i + 1] - bounds[i], 3);
                    nc.In = Math.Round(in0 + (bounds[i] - start0) * Math.Max(0.1, speed), 3);
                    // 关键帧是相对片段起点的，切完要跟着平移，否则后半段会从动画中间开始
                    if (nc.Keys != null)
                    {
                        var shift = bounds[i] - start0;
                        foreach (var ch in new[] { nc.Keys.X, nc.Keys.Y, nc.Keys.Rotation, nc.Keys.Scale, nc.Keys.Volume,
                                                   nc.Keys.Opacity, nc.Keys.MaskX, nc.Keys.MaskY, nc.Keys.MaskW, nc.Keys.MaskH,
                                                   nc.Keys.MaskFeather, nc.Keys.KeySimilarity, nc.Keys.KeyBlend })
                            if (ch != null) foreach (var k in ch) k.T = k.T - shift;
                        nc.Keys = new KeyTrack
                        {
                            X = KeyAnim.Clean(nc.Keys.X, nc.Duration),
                            Y = KeyAnim.Clean(nc.Keys.Y, nc.Duration),
                            Rotation = KeyAnim.Clean(nc.Keys.Rotation, nc.Duration),
                            Scale = KeyAnim.Clean(nc.Keys.Scale, nc.Duration),
                            Volume = KeyAnim.Clean(nc.Keys.Volume, nc.Duration),
                            Opacity = KeyAnim.Clean(nc.Keys.Opacity, nc.Duration),
                            MaskX = KeyAnim.Clean(nc.Keys.MaskX, nc.Duration),
                            MaskY = KeyAnim.Clean(nc.Keys.MaskY, nc.Duration),
                            MaskW = KeyAnim.Clean(nc.Keys.MaskW, nc.Duration),
                            MaskH = KeyAnim.Clean(nc.Keys.MaskH, nc.Duration),
                            MaskFeather = KeyAnim.Clean(nc.Keys.MaskFeather, nc.Duration),
                            KeySimilarity = KeyAnim.Clean(nc.Keys.KeySimilarity, nc.Duration),
                            KeyBlend = KeyAnim.Clean(nc.Keys.KeyBlend, nc.Duration)
                        };
                    }
                    track.Clips.Add(nc);
                }
                if (clip.Keys != null && cuts.Count > 0)
                {
                    clip.Keys = new KeyTrack
                    {
                        X = KeyAnim.Clean(clip.Keys.X, clip.Duration),
                        Y = KeyAnim.Clean(clip.Keys.Y, clip.Duration),
                        Rotation = KeyAnim.Clean(clip.Keys.Rotation, clip.Duration),
                        Scale = KeyAnim.Clean(clip.Keys.Scale, clip.Duration),
                        Volume = KeyAnim.Clean(clip.Keys.Volume, clip.Duration),
                        Opacity = KeyAnim.Clean(clip.Keys.Opacity, clip.Duration),
                        MaskX = KeyAnim.Clean(clip.Keys.MaskX, clip.Duration),
                        MaskY = KeyAnim.Clean(clip.Keys.MaskY, clip.Duration),
                        MaskW = KeyAnim.Clean(clip.Keys.MaskW, clip.Duration),
                        MaskH = KeyAnim.Clean(clip.Keys.MaskH, clip.Duration)
                    };
                }
                track.Clips = track.Clips.OrderBy(c => c.Start).ToList();
                Save();
                ApiServer.Write(client, 200, new { ok = true, pieces = bounds.Count - 1, timeline = ctx.Timeline });
            }
        }

        static void TextList(TcpClient client)
        {
            var ctx = Ctx();
            lock (Gate)
            {
                var items = new List<object>();
                foreach (var t in ctx.Timeline.Tracks)
                {
                    if (t.Type != TrackType.Text && t.Type != TrackType.Video) continue;
                    foreach (var c in t.Clips.Where(x => x.Kind == ClipKind.Text).OrderBy(x => x.Start))
                        items.Add(new
                        {
                            id = c.Id,
                            text = c.TextOr().Content ?? "",
                            start = Math.Round(c.Start, 3),
                            dur = Math.Round(c.Duration, 3),
                            end = Math.Round(c.End, 3),
                            trackId = t.Id,
                            trackName = t.Name,
                            hidden = t.Hidden
                        });
                }
                ApiServer.Write(client, 200, new { ok = true, items, count = items.Count });
            }
        }

        /// <summary>改一句字幕的文字。这是"文稿即时间线"的最小一步：改字立刻反映到画面。</summary>
        static void TextSet(TcpClient client, string body)
        {
            var req = Parse<TextSetReq>(body);
            var ctx = Ctx();
            lock (Gate)
            {
                var clip = ctx.Timeline.FindClip(req?.Id);
                if (clip == null || clip.Kind != ClipKind.Text)
                {
                    ApiServer.Write(client, 404, new { ok = false, error = "没找到字幕片段" });
                    return;
                }
                clip.TextOr().Content = req.Text ?? "";
                if (string.IsNullOrWhiteSpace(clip.Name)) clip.Name = "字幕";
                Save();
                ApiServer.Write(client, 200, new { ok = true, clip });
            }
        }

        /// <summary>
        /// 删掉一句字幕，同轨后面的整体前移，空出来的时间自动被后面的填上。
        /// 文稿式剪辑的核心就是这一步：删一段文字，时间线跟着缩短。
        /// </summary>
        static void TextRipple(TcpClient client, string body)
        {
            var req = Parse<IdReq>(body);
            var ctx = Ctx();
            lock (Gate)
            {
                var clip = ctx.Timeline.FindClip(req?.Id);
                if (clip == null) { ApiServer.Write(client, 404, new { ok = false, error = "没找到片段" }); return; }
                Track track = null;
                foreach (var t in ctx.Timeline.Tracks)
                    if (t.Clips.Contains(clip)) { track = t; break; }

                var gap = clip.Duration;
                var cutStart = clip.Start;
                var cutEnd = clip.End;
                if (track != null)
                {
                    track.Clips.Remove(clip);
                    // 只对"独立的"片段做波纹前移，挂在父片段下面的跟着父片段走，别乱动
                    foreach (var c in track.Clips.Where(c => c.Start >= cutEnd - 0.001
                             && string.IsNullOrWhiteSpace(c.ParentId)).ToList())
                    {
                        c.Start = Math.Max(0, Math.Round(c.Start - gap, 3));
                    }
                    track.Clips = track.Clips.OrderBy(c => c.Start).ToList();
                }
                // 被删字幕挂着的子片段一起清掉
                foreach (var t in ctx.Timeline.Tracks)
                    t.Clips.RemoveAll(c => c.ParentId == clip.Id);

                Save();
                ApiServer.Write(client, 200, new
                {
                    ok = true,
                    removed = clip.Id,
                    shift = Math.Round(gap, 3),
                    from = Math.Round(cutStart, 3),
                    to = Math.Round(cutEnd, 3),
                    timeline = ctx.Timeline,
                    length = ctx.Timeline.Length
                });
            }
        }

        static string _hwCache;

        /// <summary>试探本机能不能硬编。只试编两帧，跑得通才算能用，光看编码器列表不算。</summary>
        static void HwEncoders(TcpClient client)
        {
            lock (Gate)
            {
                if (_hwCache == null)
                {
                    var found = new List<string>();
                    string enc = "";
                    try { enc = Ffmpeg.RunCapture(Ffmpeg.Exe, new[] { "-hide_banner", "-encoders" }, 20000) ?? ""; } catch { }
                    foreach (var pair in new[] { new[] { "nv", "h264_nvenc" }, new[] { "qsv", "h264_qsv" }, new[] { "amf", "h264_amf" } })
                    {
                        if (enc.IndexOf(pair[1], StringComparison.OrdinalIgnoreCase) < 0) continue;
                        try
                        {
                            var args = new[]
                            {
                                "-hide_banner", "-v", "error", "-f", "lavfi", "-i", "color=c=black:s=320x240:r=25:d=0.2",
                                "-frames:v", "2", "-c:v", pair[1], "-f", "null", "-"
                            };
                            if (Ffmpeg.RunExit(Ffmpeg.Exe, args, 25000) == 0) found.Add(pair[0]);
                        }
                        catch { }
                    }
                    _hwCache = string.Join(",", found);
                }
                ApiServer.Write(client, 200, new
                {
                    ok = true,
                    list = _hwCache.Length == 0 ? new string[0] : _hwCache.Split(','),
                    raw = _hwCache
                });
            }
        }

        // ───────────── 工具 ─────────────

        static T Parse<T>(string body) where T : class
        {
            if (string.IsNullOrWhiteSpace(body)) return null;
            try { return JsonSerializer.Deserialize<T>(body, JS); } catch { return null; }
        }

        static string Query(string query, string key)
        {
            if (string.IsNullOrEmpty(query)) return null;
            foreach (var kv in query.Split('&'))
            {
                var i = kv.IndexOf('=');
                if (i <= 0) continue;
                if (kv.Substring(0, i) == key) return Uri.UnescapeDataString(kv.Substring(i + 1));
            }
            return null;
        }

        public class NewReq { public string Name { get; set; } public string Dir { get; set; } public int Width { get; set; } public int Height { get; set; } public double Fps { get; set; } }
        public class OpenReq { public string Dir { get; set; } }
        public class CanvasReq { public int Width { get; set; } public int Height { get; set; } public double Fps { get; set; } }
        public class ThemeReq { public string Theme { get; set; } }
        public class ImportReq { public string Path { get; set; } public List<string> Paths { get; set; } }
        public class UploadReq { public string Name { get; set; } public string Data { get; set; } }
        /// <summary>Drag 是这一下拖的是哪儿：move 整段、left 左边缘、right 右边缘。
        /// 空着就按"起点变没变"猜，兼容老前端和脚本。</summary>
        public class ClipSetReq { public string TrackId { get; set; } public Clip Clip { get; set; } public string Drag { get; set; } }
        public class StretchReq { public string Id { get; set; } public double Duration { get; set; } }
        public class StretchLeftReq { public string Id { get; set; } public double Start { get; set; } public double OrigStart { get; set; } public double OrigDuration { get; set; } public double OrigIn { get; set; } public double OrigSpeed { get; set; } }
        public class IdReq { public string Id { get; set; } public string MaterialId { get; set; } public List<string> Ids { get; set; } public int Height { get; set; } }
        public class CacheReq { public int Height { get; set; } }
        public class PackReq { public string Path { get; set; } public bool? Embed { get; set; } }
        public class QvdInfoReq { public string Path { get; set; } }
        public class LinkReq { public string Id { get; set; } public string ParentId { get; set; } }
        public class JsonTextReq { public string Json { get; set; } }
        public class SplitReq { public string Id { get; set; } public double At { get; set; } }
        public class TrackReq { public string Id { get; set; } public string Type { get; set; } public string Name { get; set; } public bool? Muted { get; set; } public bool? Hidden { get; set; } }
        public class TidyReq { public string TimelineId { get; set; } public bool Dry { get; set; } public bool All { get; set; } }
        /// <summary>2.5.0 素材找回：folders 传几个文件夹就扫几个；dry 只报不改；nearby=true 用工程附近的默认范围。</summary>
        public class RelinkReq
        {
            public List<string> Folders { get; set; }
            public bool Dry { get; set; }
            public bool Nearby { get; set; }
        }
        public class CollectReq { public bool Dry { get; set; } public bool Move { get; set; } }
        /// <summary>2.5.2 瘦身请求：三个开关默认都开，传 false 就不清那一类。</summary>
        public class AuditCleanReq { public bool Unused { get; set; } = true; public bool Dup { get; set; } = true; public bool Orphan { get; set; } = true; }
        public class PreviewReq { public int Width { get; set; } }
        public class RenderReq
        {
            public int Width { get; set; }
            public int Height { get; set; }
            public string Out { get; set; }
            public int Bitrate { get; set; }
            public string Preset { get; set; }
            public bool Gif { get; set; }
            public double Fps { get; set; }
            public bool Loudnorm { get; set; }
            public string Hw { get; set; }
        }
        public class FreezeReq { public double T { get; set; } public double Duration { get; set; } public double Start { get; set; } public string TrackId { get; set; } }
        public class MultiReq { public List<string> Ratios { get; set; } public string Dir { get; set; } public int Bitrate { get; set; } public string Preset { get; set; } public double Fps { get; set; } }
        public class BatchReq
        {
            public List<Dictionary<string, string>> Rows { get; set; }
            public string Dir { get; set; }
            public string Prefix { get; set; }
            public int Bitrate { get; set; }
            public string Preset { get; set; }
            public double Fps { get; set; }
        }
        public class CleanupReq { public string Id { get; set; } public double Pad { get; set; } }
        public class JsonSetReq { public string Project { get; set; } public string Timeline { get; set; } public string Materials { get; set; } }
        public class FrameReq { public double T { get; set; } public int Width { get; set; } }
        public class SubtitleReq { public string MaterialId { get; set; } }
        public class TtsReq { public string Text { get; set; } public string Voice { get; set; } }

        // 2.1.0
        public class KeysReq { public string Id { get; set; } public string Channel { get; set; } public List<Keyframe> Keys { get; set; } }
        public class BeatCutReq { public string Id { get; set; } public List<double> Times { get; set; } }
        public class TextSetReq { public string Id { get; set; } public string Text { get; set; } }
    }
}
