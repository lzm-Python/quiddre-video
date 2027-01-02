using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Quiddre
{
    /// <summary>
    /// 进程间交接：第二个实例（用户又双击了一个 .qvd）不自己开窗口，
    /// 把路径写成一个小的交接文件，交给已经在跑的那个实例去打开。
    /// 不做 RPC、不抢端口，一个文件就够，桌面版和 Linux 内核共用。
    /// </summary>
    public static class Handoff
    {
        static string Dir => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Quiddre Video", "inbox");

        /// <summary>把要打开的工程交给 target 那个实例（gui / serve）。</summary>
        public static void Send(string target, string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            try
            {
                Directory.CreateDirectory(Dir);
                var f = Path.Combine(Dir, $"{target}_{DateTime.Now:yyyyMMddHHmmssfff}_{Guid.NewGuid():N}.open");
                File.WriteAllText(f, path);
            }
            catch { }
        }

        /// <summary>取走一条指定目标的交接；没有就返回 null。取到即删，不会重复打开。</summary>
        public static string Take(string target)
        {
            try
            {
                if (!Directory.Exists(Dir)) return null;
                foreach (var f in Directory.GetFiles(Dir, target + "_*.open").OrderBy(x => x))
                {
                    string path = null;
                    try { path = File.ReadAllText(f).Trim(); } catch { }
                    try { File.Delete(f); } catch { }
                    if (!string.IsNullOrWhiteSpace(path)) return path;
                }
            }
            catch { }
            return null;
        }

        /// <summary>清掉过期交接文件，免得下次启动莫名其妙打开一堆旧工程。</summary>
        public static void Sweep(int keepSeconds = 0)
        {
            try
            {
                if (!Directory.Exists(Dir)) return;
                foreach (var f in Directory.GetFiles(Dir, "*.open"))
                {
                    if ((DateTime.Now - File.GetLastWriteTime(f)).TotalSeconds > keepSeconds)
                    {
                        try { File.Delete(f); } catch { }
                    }
                }
            }
            catch { }
        }
    }

    /// <summary>
    /// 本地 HTTP 接口，供 Agnes 等外部程序调用。
    /// 用法：QuiddreVideo.exe --serve [--port 18923] [--token 口令]
    /// 只绑定 127.0.0.1，外部访问不到。用 TcpListener 手写 HTTP，不依赖 http.sys，不需要管理员。
    /// </summary>
    public static class ApiServer
    {
        public const string Version = "2.5.3";

        static int _port = 18923;
        /// <summary>启动参数 --port 用；跨平台命令行入口在设置端口前调用。</summary>
        public static void SetPort(int p) { if (p > 0 && p < 65536) _port = p; }
        /// <summary>实际监听的端口，给"起完服务再开浏览器"用。</summary>
        public static int Port => _port;
        static string _token = "";
        static TcpListener _srv;
        static volatile bool _stop;
        static readonly DateTime StartedAt = DateTime.Now;

        static readonly Dictionary<string, Job> Jobs = new Dictionary<string, Job>();
        static readonly object JobLock = new object();
        static int _seq = 0;

        static readonly JsonSerializerOptions JS = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        static readonly JsonSerializerOptions JC = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            AllowTrailingCommas = true,
            ReadCommentHandling = JsonCommentHandling.Skip
        };

        public static string LogFile => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Quiddre Video", "api.log");

        static void Log(string s)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogFile));
                File.AppendAllText(LogFile, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {s}\r\n");
            }
            catch { }
        }

        // ───────────── 数据模型 ─────────────

        public class Job
        {
            public string Id { get; set; }
            public string State { get; set; } = "queued";
            public double Progress { get; set; }
            public string File { get; set; }
            public string Error { get; set; }
            public double Total { get; set; }
            public double Elapsed { get; set; }
            /// <summary>一条任务出多个文件时（多比例、批量），成品路径都放这里。</summary>
            public List<string> Files { get; set; }
            public string Detail { get; set; }
        }

        public class ScanRequest
        {
            public string Dir { get; set; }
            public int Limit { get; set; }
        }

        public class ClipRequest
        {
            public string Path { get; set; }
            public string Type { get; set; }
            public string Track { get; set; }
            public double Start { get; set; }
            public double In { get; set; }
            public double Duration { get; set; }
            public double Volume { get; set; }
            public double Speed { get; set; }
            public double Opacity { get; set; }
            public double Scale { get; set; }
            public double X { get; set; }
            public double Y { get; set; }
            public double Rotation { get; set; }
            public double FadeIn { get; set; }
            public double FadeOut { get; set; }
            public bool Muted { get; set; }
            public string Text { get; set; }
            public double FontSize { get; set; }
            public string Color { get; set; }
            public DelogoSpec Delogo { get; set; }
        }

        public class ProjectRequest
        {
            public string Name { get; set; }
            public string Root { get; set; }
            public int Width { get; set; }
            public int Height { get; set; }
            public double Fps { get; set; }
            public bool AutoLayout { get; set; }
            public List<ClipRequest> Clips { get; set; }
        }

        public class RenderRequest
        {
            public string ProjectPath { get; set; }
            public string Out { get; set; }
            public int Width { get; set; }
            public int Height { get; set; }
            public double Fps { get; set; }
            public bool Sync { get; set; }
        }

        public class OpenRequest
        {
            public string ProjectPath { get; set; }
        }

        // ───────────── 启动 ─────────────

        /// <summary>阻塞运行。返回进程退出码。</summary>
        public static int Run(string[] args)
        {
            for (int i = 2; i < args.Length; i++)
            {
                if (args[i] == "--port" && i + 1 < args.Length) int.TryParse(args[i + 1], out _port);
                else if (args[i] == "--token" && i + 1 < args.Length) _token = args[i + 1];
            }
            if (_port < 1024 || _port > 65535) _port = 18923;

            // 单实例：已经有一个 Quiddre 服务占着这个端口，就把这次要打开的工程交给它，自己退出。
            if (ProbeHealth())
            {
                var wanted = ProjectArg(args);
                if (wanted != null) Handoff.Send("serve", wanted);
                Log($"端口 {_port} 上已有 Quiddre 服务在跑，复用已有实例，本次不重复启动" +
                    (wanted != null ? "，已把 " + Path.GetFileName(wanted) + " 交给它打开" : ""));
                return 0;
            }

            try
            {
                _srv = new TcpListener(IPAddress.Loopback, _port);
                _srv.Start();
            }
            catch (Exception ex)
            {
                Log("端口 " + _port + " 无法监听: " + ex.Message);
                return 2;
            }

            Log($"服务已启动 http://127.0.0.1:{_port}/  token={(_token.Length > 0 ? "已启用" : "未启用")}  ffmpeg={Ffmpeg.Exe}");

            // 别人（用户再双击一个 .qvd，或者又点了一次启动）交过来的工程，在这里接住
            var inbox = new Thread(() =>
            {
                while (!_stop)
                {
                    try
                    {
                        var p = Handoff.Take("serve");
                        if (p != null && EditorApi.OpenFromOutside(p)) Log("接住交接，已打开：" + p);
                    }
                    catch { }
                    Thread.Sleep(600);
                }
            });
            inbox.IsBackground = true;
            inbox.Start();


            while (!_stop)
            {
                TcpClient c;
                try { c = _srv.AcceptTcpClient(); }
                catch { if (_stop) break; continue; }
                ThreadPool.QueueUserWorkItem(_ => Handle(c));
            }
            try { _srv.Stop(); } catch { }
            Log("服务已停止");
            return 0;
        }

        // ───────────── HTTP 收发 ─────────────

        /// <summary>外面想知道"是不是已经有一份在跑"。</summary>
        public static bool IsRunning() { return ProbeHealth(); }

        /// <summary>收到 SIGTERM / SIGINT 时让主循环干净退出（别把端口和锁文件留在那儿）。</summary>
        public static void RequestStop()
        {
            _stop = true;
            try { _srv?.Stop(); } catch { }
        }

        /// <summary>从命令行参数里挑出要打开的工程（.qvd 文件或含 project.json 的目录）。</summary>
        public static string ProjectArg(string[] args)
        {
            if (args == null) return null;
            foreach (var raw in args)
            {
                var a = (raw ?? "").Trim().Trim('"');
                if (a.Length == 0 || a.StartsWith("--")) continue;
                if (Qvd.IsQvd(a) && File.Exists(a)) return a;
                try { if (Directory.Exists(a) && File.Exists(Path.Combine(a, "project.json"))) return a; } catch { }
            }
            return null;
        }

        /// <summary>探一下端口上是不是已经有 Quiddre 服务。</summary>
        static bool ProbeHealth()
        {
            try
            {
                using (var c = new TcpClient())
                {
                    var ar = c.BeginConnect(IPAddress.Loopback, _port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(700)) return false;
                    c.EndConnect(ar);
                    var s = c.GetStream();
                    s.ReadTimeout = 1500;
                    var req = Encoding.ASCII.GetBytes("GET /health HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n");
                    s.Write(req, 0, req.Length);
                    using (var ms = new MemoryStream())
                    {
                        var buf = new byte[4096];
                        var sw = Stopwatch.StartNew();
                        int r;
                        while ((r = s.Read(buf, 0, buf.Length)) > 0 && sw.ElapsedMilliseconds < 1500) ms.Write(buf, 0, r);
                        var txt = Encoding.UTF8.GetString(ms.ToArray());
                        return txt.Contains("\"name\":\"Quiddre Video\"");
                    }
                }
            }
            catch { return false; }
        }

        /// <summary>让已经在跑的服务体面退出。供 --stop 使用。</summary>
        public static bool StopExisting(int port = 0)
        {
            if (port > 0) _port = port;
            try
            {
                using (var c = new TcpClient())
                {
                    var ar = c.BeginConnect(IPAddress.Loopback, _port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(700)) return false;
                    c.EndConnect(ar);
                    var s = c.GetStream();
                    s.ReadTimeout = 1500;
                    var payload = Encoding.UTF8.GetBytes("{}");
                    var head = Encoding.ASCII.GetBytes(
                        "POST /shutdown HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Type: application/json\r\n" +
                        $"Content-Length: {payload.Length}\r\nConnection: close\r\n\r\n");
                    s.Write(head, 0, head.Length);
                    s.Write(payload, 0, payload.Length);
                    s.Flush();
                    var buf = new byte[1024];
                    try { s.Read(buf, 0, buf.Length); } catch { }
                    return true;
                }
            }
            catch { return false; }
        }

        static void Handle(TcpClient client)
        {
            try
            {
                using (client)
                {
                    client.NoDelay = true;
                    var ns = client.GetStream();
                    var head = new List<byte>(1024);
                    var one = new byte[1];
                    while (head.Count < 65536)
                    {
                        int r = ns.Read(one, 0, 1);
                        if (r <= 0) return;
                        head.Add(one[0]);
                        int c = head.Count;
                        if (c >= 4 && head[c - 4] == 13 && head[c - 3] == 10 && head[c - 2] == 13 && head[c - 1] == 10) break;
                    }
                    var headerText = Encoding.UTF8.GetString(head.ToArray());
                    var lines = headerText.Split(new[] { "\r\n" }, StringSplitOptions.None);
                    if (lines.Length == 0) return;
                    var first = lines[0].Split(' ');
                    if (first.Length < 2) return;

                    var method = first[0].ToUpperInvariant();
                    var target = first[1];
                    int len = 0;
                    string token = null;
                    string rangeHeader = null;

                    foreach (var ln in lines.Skip(1))
                    {
                        int idx = ln.IndexOf(':');
                        if (idx <= 0) continue;
                        var k = ln.Substring(0, idx).Trim().ToLowerInvariant();
                        var v = ln.Substring(idx + 1).Trim();
                        if (k == "content-length") int.TryParse(v, out len);
                        else if (k == "x-quiddre-token") token = v;
                        else if (k == "range") rangeHeader = v;
                    }

                    string body = "";
                    if (len > 0)
                    {
                        var buf = new byte[len];
                        int read = 0;
                        while (read < len)
                        {
                            int r = ns.Read(buf, read, len - read);
                            if (r <= 0) break;
                            read += r;
                        }
                        body = Encoding.UTF8.GetString(buf, 0, read);
                    }

                    var path = target;
                    var query = "";
                    int qi = target.IndexOf('?');
                    if (qi >= 0) { path = target.Substring(0, qi); query = target.Substring(qi + 1); }
                    if (string.IsNullOrEmpty(token)) token = Query(query, "token");

                    if (method == "OPTIONS")
                    {
                        WriteRaw(client, 204, "text/plain", new byte[0]);
                        return;
                    }

                    if (_token.Length > 0 && token != _token)
                    {
                        Write(client, 401, new { ok = false, error = "token 不对，请求头加 X-Quiddre-Token 或参数 ?token=" });
                        return;
                    }

                    Route(client, method, path, query, body, rangeHeader);
                }
            }
            catch (Exception ex)
            {
                Log("处理请求异常: " + ex.Message);
            }
        }

        static void Route(TcpClient client, string method, string path, string query, string body, string range = null)
        {
            path = (path ?? "/").TrimEnd('/');
            if (path.Length == 0) path = "/";

            // 编辑器接口（网页版与桌面壳共用）
            if (path.StartsWith("/api/") && EditorApi.Handle(client, method, path, query, body, range)) return;

            if (method == "GET" && path == "/health")
            {
                Write(client, 200, new
                {
                    ok = true,
                    name = "Quiddre Video",
                    version = Version,
                    port = _port,
                    ffmpeg = Ffmpeg.Exe,
                    ffmpegOk = File.Exists(Ffmpeg.Exe),
                    // 轻量包不带 Whisper 的 native 运行库，界面据此把语音转字幕入口标成不可用
                    whisper = AiTools.NativeEnginePresent(),
                    whisperModel = File.Exists(AiTools.DefaultModelPath),
                    uptimeSec = (int)(DateTime.Now - StartedAt).TotalSeconds,
                    jobs = Jobs.Count
                });
                return;
            }

            if (method == "GET" && path == "/")
            {
                var html = PagePath();
                if (html != null && File.Exists(html))
                {
                    var bytes = File.ReadAllBytes(html);
                    WriteRaw(client, 200, "text/html; charset=utf-8", bytes);
                }
                else
                {
                    WriteRaw(client, 200, "text/html; charset=utf-8",
                        Encoding.UTF8.GetBytes("<html><body style='background:#111;color:#ddd;font:16px sans-serif;padding:40px'>Quiddre Video 服务在跑。页面文件 pages/agnes.html 没找到。</body></html>"));
                }
                return;
            }

            if (method == "GET" && ServeStatic(client, path)) return;

            if (method == "POST" && path == "/scan")
            {
                Scan(client, body);
                return;
            }

            if (method == "POST" && path == "/project")
            {
                BuildProject(client, body);
                return;
            }

            if (method == "POST" && path == "/open")
            {
                OpenProject(client, body);
                return;
            }

            if (method == "POST" && path == "/render")
            {
                StartRender(client, body);
                return;
            }

            if (method == "GET" && path.StartsWith("/jobs/"))
            {
                var id = path.Substring(6);
                Job job;
                lock (JobLock) Jobs.TryGetValue(id, out job);
                if (job == null) { Write(client, 404, new { ok = false, error = "没有这个任务" }); return; }
                Write(client, 200, new { ok = true, job });
                return;
            }

            if (method == "GET" && path == "/jobs")
            {
                List<Job> all;
                lock (JobLock) all = Jobs.Values.OrderByDescending(j => j.Id).Take(50).ToList();
                Write(client, 200, new { ok = true, jobs = all });
                return;
            }

            if (method == "POST" && path == "/shutdown")
            {
                Write(client, 200, new { ok = true, msg = "正在关闭" });
                _stop = true;
                try { _srv.Stop(); } catch { }
                return;
            }

            Write(client, 404, new { ok = false, error = "没有这个接口: " + path });
        }

        // ───────────── 页面文件 ─────────────

        static string PagePath()
        {
            var candidates = new[]
            {
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "pages", "studio.html"),
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "pages", "agnes.html"),
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "pages", "index.html")
            };
            return candidates.FirstOrDefault(File.Exists);
        }

        /// <summary>pages 目录下的静态文件（css/js/图片）。</summary>
        static bool ServeStatic(TcpClient client, string path)
        {
            if (string.IsNullOrEmpty(path) || path == "/") return false;
            var name = path.TrimStart('/');
            if (name.Contains("..")) return false;
            var file = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "pages", name);
            if (!File.Exists(file)) return false;
            var ext = Path.GetExtension(file).ToLowerInvariant();
            var ct = ext == ".css" ? "text/css; charset=utf-8"
                : ext == ".js" ? "application/javascript; charset=utf-8"
                : ext == ".html" ? "text/html; charset=utf-8"
                : ext == ".png" ? "image/png"
                : ext == ".jpg" || ext == ".jpeg" ? "image/jpeg"
                : ext == ".svg" ? "image/svg+xml"
                : ext == ".ico" ? "image/x-icon"
                : "application/octet-stream";
            WriteRaw(client, 200, ct, File.ReadAllBytes(file));
            return true;
        }

        // ───────────── 扫目录 ─────────────

        static readonly string[] VideoExt = { ".mp4", ".mov", ".mkv", ".avi", ".webm", ".flv", ".m4v", ".ts" };
        static readonly string[] ImageExt = { ".png", ".jpg", ".jpeg", ".bmp", ".webp", ".gif" };
        static readonly string[] AudioExt = { ".mp3", ".wav", ".m4a", ".aac", ".flac", ".ogg" };

        static void Scan(TcpClient client, string body)
        {
            ScanRequest req;
            try { req = JsonSerializer.Deserialize<ScanRequest>(body ?? "", JC) ?? new ScanRequest(); }
            catch (Exception ex) { Write(client, 400, new { ok = false, error = "参数解析失败: " + ex.Message }); return; }

            var dir = req.Dir;
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            {
                Write(client, 400, new { ok = false, error = "目录不存在: " + dir });
                return;
            }
            int limit = req.Limit > 0 ? Math.Min(req.Limit, 2000) : 500;

            var list = new List<object>();
            try
            {
                foreach (var f in new DirectoryInfo(dir).EnumerateFiles()
                             .Where(f => VideoExt.Contains(f.Extension.ToLowerInvariant())
                                      || ImageExt.Contains(f.Extension.ToLowerInvariant())
                                      || AudioExt.Contains(f.Extension.ToLowerInvariant()))
                             .OrderByDescending(f => f.LastWriteTimeUtc)
                             .Take(limit))
                {
                    var ext = f.Extension.ToLowerInvariant();
                    list.Add(new
                    {
                        path = f.FullName,
                        name = f.Name,
                        size = f.Length,
                        modified = f.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss"),
                        kind = VideoExt.Contains(ext) ? "video" : ImageExt.Contains(ext) ? "image" : "audio"
                    });
                }
            }
            catch (Exception ex)
            {
                Write(client, 500, new { ok = false, error = "扫描失败: " + ex.Message });
                return;
            }
            Write(client, 200, new { ok = true, dir, count = list.Count, files = list });
        }

        // ───────────── 建工程 ─────────────

        static void BuildProject(TcpClient client, string body)
        {
            ProjectRequest req;
            try { req = JsonSerializer.Deserialize<ProjectRequest>(body ?? "", JC) ?? new ProjectRequest(); }
            catch (Exception ex) { Write(client, 400, new { ok = false, error = "参数解析失败: " + ex.Message }); return; }

            if (req.Clips == null || req.Clips.Count == 0)
            {
                Write(client, 400, new { ok = false, error = "clips 不能为空" });
                return;
            }

            try
            {
                int w = req.Width > 0 ? req.Width : 1920;
                int h = req.Height > 0 ? req.Height : 1080;
                double fps = req.Fps > 0 ? req.Fps : 30;
                var name = string.IsNullOrWhiteSpace(req.Name) ? "Agnes 剪辑 " + DateTime.Now.ToString("MMdd-HHmmss") : req.Name;
                var root = string.IsNullOrWhiteSpace(req.Root)
                    ? Path.Combine(Path.GetTempPath(), "qvid_api", "p" + DateTime.Now.ToString("yyMMddHHmmss") + "_" + Guid.NewGuid().ToString("N").Substring(0, 4))
                    : req.Root;

                if (Directory.Exists(root) && File.Exists(Path.Combine(root, "project.json")))
                    root = root.TrimEnd('\\') + "_" + DateTime.Now.ToString("HHmmss");

                var ctx = ProjectContext.Create(root, name, w, h, fps);
                int added = 0;
                double cursor = 0;
                var warnings = new List<string>();

                foreach (var cr in req.Clips)
                {
                    var isText = string.IsNullOrEmpty(cr.Path) && !string.IsNullOrEmpty(cr.Text);
                    if (isText)
                    {
                        var tt = PickTrack(ctx.Timeline, cr.Track, TrackType.Text);
                        var dur = cr.Duration > 0 ? cr.Duration : 3;
                        var tstart = req.AutoLayout ? cursor : Math.Max(0, cr.Start);
                        tt.Clips.Add(new Clip
                        {
                            Kind = ClipKind.Text,
                            Name = string.IsNullOrEmpty(cr.Text) ? "文字" : cr.Text,
                            Start = tstart,
                            Duration = dur,
                            Opacity = cr.Opacity > 0 ? cr.Opacity : 1,
                            Text = new TextSpec
                            {
                                Content = cr.Text,
                                FontSize = cr.FontSize > 0 ? cr.FontSize : 56,
                                Color = string.IsNullOrWhiteSpace(cr.Color) ? "#FFFFFF" : cr.Color,
                                X = cr.X,
                                Y = cr.Y,
                                Shadow = true
                            }
                        });
                        added++;
                        if (req.AutoLayout) cursor = tstart + dur;
                        continue;
                    }

                    if (string.IsNullOrEmpty(cr.Path) || !File.Exists(cr.Path))
                    {
                        warnings.Add("跳过不存在的素材: " + cr.Path);
                        continue;
                    }

                    var mat = ctx.Import(cr.Path);
                    var kind = mat.Kind;
                    if (!string.IsNullOrEmpty(cr.Type))
                    {
                        var t = cr.Type.ToLowerInvariant();
                        if (t == "audio") kind = ClipKind.Audio;
                        else if (t == "image") kind = ClipKind.Image;
                        else if (t == "video") kind = ClipKind.Video;
                    }

                    var track = PickTrack(ctx.Timeline, cr.Track, kind == ClipKind.Audio ? TrackType.Audio : TrackType.Video);
                    var duration = cr.Duration > 0 ? cr.Duration : (kind == ClipKind.Image ? 5 : mat.Duration);
                    if (duration <= 0) duration = 5;
                    var start = req.AutoLayout ? cursor : Math.Max(0, cr.Start);

                    track.Clips.Add(new Clip
                    {
                        MaterialId = mat.Id,
                        Kind = kind,
                        Name = mat.Name ?? Path.GetFileName(cr.Path),
                        Start = start,
                        In = Math.Max(0, cr.In),
                        Duration = duration,
                        Speed = cr.Speed > 0 ? cr.Speed : 1,
                        Volume = cr.Volume > 0 ? cr.Volume : 1,
                        Muted = cr.Muted,
                        Opacity = cr.Opacity > 0 ? cr.Opacity : 1,
                        Scale = cr.Scale > 0 ? cr.Scale : 1,
                        X = cr.X,
                        Y = cr.Y,
                        Rotation = cr.Rotation,
                        FadeIn = Math.Max(0, cr.FadeIn),
                        FadeOut = Math.Max(0, cr.FadeOut),
                        Delogo = cr.Delogo != null && cr.Delogo.Enabled ? cr.Delogo : null
                    });
                    added++;
                    if (req.AutoLayout) cursor = start + duration;
                }

                ctx.Save();

                Write(client, 200, new
                {
                    ok = true,
                    projectPath = ctx.Root,
                    name = ctx.Project.Name,
                    width = ctx.Timeline.Width,
                    height = ctx.Timeline.Height,
                    fps = ctx.Timeline.Fps,
                    clips = added,
                    length = ctx.Timeline.Length,
                    materials = ctx.Materials.Count,
                    warnings
                });
            }
            catch (Exception ex)
            {
                Write(client, 500, new { ok = false, error = "建工程失败: " + ex.Message });
            }
        }

        static Track PickTrack(TimelineDoc doc, string name, TrackType type)
        {
            if (!string.IsNullOrEmpty(name))
            {
                var n = name.ToLowerInvariant();
                if (n == "overlay" || n == "叠加" || n == "叠加轨")
                {
                    var vids = doc.Tracks.Where(t => t.Type == TrackType.Video).ToList();
                    if (vids.Count > 1) return vids[1];
                }
                if (n == "text" || n == "文字") return doc.Tracks.First(t => t.Type == TrackType.Text);
                if (n == "audio" || n == "音频") return doc.Tracks.First(t => t.Type == TrackType.Audio);
                if (n == "main" || n == "主轨") return doc.Tracks.First(t => t.Type == TrackType.Video);
            }
            var match = doc.Tracks.FirstOrDefault(t => t.Type == type);
            if (match != null) return match;
            var fresh = new Track { Type = type, Name = type == TrackType.Audio ? "音频" : type == TrackType.Text ? "文字" : "视频" };
            doc.Tracks.Add(fresh);
            return fresh;
        }

        // ───────────── 打开界面 ─────────────

        static void OpenProject(TcpClient client, string body)
        {
            try
            {
                var req = JsonSerializer.Deserialize<OpenRequest>(body ?? "", JC);
                if (req == null || string.IsNullOrWhiteSpace(req.ProjectPath) || !Directory.Exists(req.ProjectPath))
                {
                    Write(client, 400, new { ok = false, error = "工程目录不存在" });
                    return;
                }
                var exe = Environment.ProcessPath;
                Process.Start(new ProcessStartInfo
                {
                    FileName = exe,
                    ArgumentList = { "--open", req.ProjectPath },
                    UseShellExecute = false,
                    WorkingDirectory = Path.GetDirectoryName(exe)
                });
                Write(client, 200, new { ok = true, msg = "已打开", projectPath = req.ProjectPath });
            }
            catch (Exception ex)
            {
                Write(client, 500, new { ok = false, error = "打开失败: " + ex.Message });
            }
        }

        // ───────────── 导出 ─────────────

        static void StartRender(TcpClient client, string body)
        {
            RenderRequest req;
            try { req = JsonSerializer.Deserialize<RenderRequest>(body ?? "", JC) ?? new RenderRequest(); }
            catch (Exception ex) { Write(client, 400, new { ok = false, error = "参数解析失败: " + ex.Message }); return; }

            if (string.IsNullOrWhiteSpace(req.ProjectPath) || !Directory.Exists(req.ProjectPath))
            {
                Write(client, 400, new { ok = false, error = "工程目录不存在" });
                return;
            }

            var job = new Job { Id = "j" + Interlocked.Increment(ref _seq) + "_" + DateTime.Now.ToString("HHmmss") };
            lock (JobLock) Jobs[job.Id] = job;

            var t = Task.Run(() => DoRender(job, req));

            if (req.Sync)
            {
                t.Wait(TimeSpan.FromMinutes(30));
                Write(client, 200, new { ok = job.State == "done", job });
                return;
            }
            Write(client, 200, new { ok = true, jobId = job.Id, state = job.State });
        }

        static void DoRender(Job job, RenderRequest req)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                var ctx = ProjectContext.Open(req.ProjectPath);
                var total = ctx.Timeline.Length;
                if (total <= 0.05) throw new Exception("时间线是空的，没有可导出的内容");
                job.Total = total;

                int w = req.Width > 0 ? req.Width : ctx.Timeline.Width;
                int h = req.Height > 0 ? req.Height : ctx.Timeline.Height;

                var outPath = req.Out;
                if (string.IsNullOrWhiteSpace(outPath))
                {
                    var dir = Path.Combine(Path.GetTempPath(), "qvid_api", "out");
                    Directory.CreateDirectory(dir);
                    outPath = Path.Combine(dir, (ctx.Project.Name ?? "export") + "_" + DateTime.Now.ToString("HHmmss") + ".mp4");
                }
                var outDir = Path.GetDirectoryName(outPath);
                if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);

                job.State = "running";
                var plan = GraphBuilder.Build(ctx, 0, total, w, h, false, outPath, ctx.CacheDir);
                var tail = new List<string>();
                var rc = Ffmpeg.RunAsync(plan.Args, ctx.CacheDir, plan.Duration,
                    l =>
                    {
                        lock (tail)
                        {
                            if (string.IsNullOrWhiteSpace(l)) return;
                            tail.Add(l.Trim());
                            if (tail.Count > 10) tail.RemoveAt(0);
                        }
                    },
                    p => job.Progress = Math.Round(Math.Min(1, p), 3), CancellationToken.None)
                    .GetAwaiter().GetResult();

                if (rc != 0)
                {
                    string detail;
                    lock (tail) { detail = string.Join(" / ", tail); }
                    Log("ffmpeg 失败详情: " + detail);
                    throw new Exception("ffmpeg 退出码 " + rc + (detail.Length > 0 ? "：" + detail : ""));
                }

                job.File = outPath;
                job.Progress = 1;
                job.State = "done";
                Log($"导出完成 {outPath} {new FileInfo(outPath).Length / 1024}KB 用时{sw.Elapsed.TotalSeconds:0.0}s");
            }
            catch (Exception ex)
            {
                job.State = "failed";
                job.Error = ex.Message;
                Log("导出失败: " + ex.Message);
            }
            finally
            {
                job.Elapsed = Math.Round(sw.Elapsed.TotalSeconds, 1);
            }
        }

        // ───────────── 输出 ─────────────

        static string Query(string query, string key)
        {
            if (string.IsNullOrEmpty(query)) return null;
            foreach (var kv in query.Split('&'))
            {
                int i = kv.IndexOf('=');
                if (i <= 0) continue;
                if (kv.Substring(0, i) == key) return Uri.UnescapeDataString(kv.Substring(i + 1));
            }
            return null;
        }

        public static void Write(TcpClient client, int code, object payload)
        {
            var json = JsonSerializer.Serialize(payload, JS);
            WriteRaw(client, code, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(json));
        }

        public static void WriteRaw(TcpClient client, int code, string contentType, byte[] body)
        {
            try
            {
                var head = $"HTTP/1.1 {code} {StatusText(code)}\r\n" +
                           $"Content-Type: {contentType}\r\n" +
                           $"Content-Length: {body.Length}\r\n" +
                           "Access-Control-Allow-Origin: *\r\n" +
                           "Access-Control-Allow-Headers: *\r\n" +
                           "Access-Control-Allow-Methods: GET, POST, OPTIONS\r\n" +
                           "Cache-Control: no-store\r\n" +
                           "Connection: close\r\n\r\n";
                var hb = Encoding.ASCII.GetBytes(head);
                var s = client.GetStream();
                s.Write(hb, 0, hb.Length);
                if (body.Length > 0) s.Write(body, 0, body.Length);
                s.Flush();
            }
            catch { }
        }

        static string StatusText(int code)
        {
            switch (code)
            {
                case 200: return "OK";
                case 204: return "No Content";
                case 400: return "Bad Request";
                case 401: return "Unauthorized";
                case 404: return "Not Found";
                case 500: return "Internal Server Error";
                default: return "OK";
            }
        }
    }
}
