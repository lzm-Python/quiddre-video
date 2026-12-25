using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Controls;
using System.Windows.Shapes;
using System.Windows.Threading;
using Path = System.IO.Path;

namespace Quiddre
{
    /// <summary>
    /// 预览播放器（1.5.0 重写）。
    ///
    /// 两个根本改动：
    /// 1. 用 MediaPlayer + VideoDrawing、画到 DrawingBrush 上，不再用 MediaElement。
    ///    MediaElement 依赖控件自身的渲染表面，布局没铺开时打不开文件，
    ///    实测在这台机器上经常 ActualWidth=0 从而整段预览黑屏/卡死。
    ///    MediaPlayer 不依赖控件，只有"源 + 绘制"两件事，稳定得多。
    /// 2. 整条时间线一次渲染成一个代理文件，播放期间绝不换源。
    ///    以前每 20 秒要重开一次文件，每次打开都要好几秒，表现就是"播一会儿卡住然后跳到后面"。
    /// </summary>
    public class PreviewController
    {
        readonly MediaPlayer _mp = new MediaPlayer();
        readonly VideoDrawing _vd = new VideoDrawing();
        readonly DrawingBrush _brush;
        /// <summary>
        /// 第二套播放器：切源前先在它上面把整条文件打开、定位、起播，
        /// 等它真的出画了再把画层换过去，这样换源那一下不会黑。
        /// </summary>
        readonly MediaPlayer _mpB = new MediaPlayer();
        readonly VideoDrawing _vdB = new VideoDrawing();
        readonly DrawingBrush _brushB;
        Rectangle _rectA;
        Rectangle _rectB;
        bool _onB;
        bool _armBusy;
        bool _armed;
        double _vol = 1;
        readonly ProjectContext _ctx;

        public double Playhead { get; private set; }
        public bool IsPlaying { get; private set; }

        public double Volume
        {
            get => _vol;
            set
            {
                _vol = Math.Max(0, Math.Min(1, value));
                try
                {
                    if (_onB) { _mpB.Volume = _vol; _mp.Volume = 0; }
                    else { _mp.Volume = _vol; _mpB.Volume = 0; }
                }
                catch { }
            }
        }

        MediaPlayer Active => _onB ? _mpB : _mp;

        static readonly SemaphoreSlim FfGate = new SemaphoreSlim(1, 1);
        readonly SemaphoreSlim _loadGate = new SemaphoreSlim(1, 1);

        string _loadedFile;
        bool _opened;
        int _seq;
        /// <summary>全片（整条时间线）已经渲好的文件，以及"前几段先播"用的边界秒数。</summary>
        string _fullPath;
        bool _fullReady;
        double _frontEnd;
        bool _switching;
        CancellationTokenSource _warmCts;
        readonly DispatcherTimer _timer;

        public event Action<double> PlayheadChanged;
        public event Action<bool, string> BusyChanged;
        public event Action<string> Error;

        /// <summary>超过这个长度的工程不再一次性渲染，避免等太久。</summary>
        const double MaxFullSeconds = 900;

        /// <summary>
        /// 一开播先渲多少秒。默认 36 秒（多数短视频整条都在里面，永远不会切源）；
        /// 环境变量 QVIDEO_FRONT_SECS 可以调小，用来压测切源那一下。
        /// </summary>
        public static double FrontSeconds = 36;
        /// <summary>前置至少几段，段太短时免得只渲一两段就开播。</summary>
        public static int MinFrontSegs = 6;

        static PreviewController()
        {
            try
            {
                var v = Environment.GetEnvironmentVariable("QVIDEO_FRONT_SECS");
                if (v != null && double.TryParse(v, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out var sec) && sec > 0)
                {
                    FrontSeconds = Math.Max(4, sec);
                    MinFrontSegs = 2;
                }
            }
            catch { }
        }

        public PreviewController(Border surface, ProjectContext ctx)
        {
            _ctx = ctx;
            _mp.ScrubbingEnabled = true;
            _mp.Volume = 1;
            _vd.Player = _mp;
            var (w0, h0) = ProxySize();
            _vd.Rect = new Rect(0, 0, w0, h0);
            _brush = new DrawingBrush(_vd)
            {
                Stretch = Stretch.Uniform,
                ViewboxUnits = BrushMappingMode.Absolute,
                Viewbox = new Rect(0, 0, w0, h0),
                AlignmentX = AlignmentX.Center,
                AlignmentY = AlignmentY.Center
            };
            // 第二套播放器平时静音、画层透明，只在切源那一瞬间顶上来
            _mpB.ScrubbingEnabled = true;
            _mpB.Volume = 0;
            _vdB.Player = _mpB;
            _vdB.Rect = new Rect(0, 0, w0, h0);
            _brushB = new DrawingBrush(_vdB)
            {
                Stretch = Stretch.Uniform,
                ViewboxUnits = BrushMappingMode.Absolute,
                Viewbox = new Rect(0, 0, w0, h0),
                AlignmentX = AlignmentX.Center,
                AlignmentY = AlignmentY.Center
            };
            if (surface != null)
            {
                // 两个画层叠在同一个 Grid 里，交叉淡出只改 Opacity，不动布局
                _rectA = new Rectangle { Fill = _brush };
                _rectB = new Rectangle { Fill = _brushB, Opacity = 0 };
                var host = new Grid();
                host.Children.Add(_rectA);
                host.Children.Add(_rectB);
                surface.Background = null;
                surface.Child = host;
            }
            _mp.MediaEnded += OnEnded;
            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
            _timer.Tick += OnTick;
            _timer.Start();
        }

        (int w, int h) ProxySize()
        {
            var w = 720;
            var h = (int)Math.Round(w * (double)_ctx.Timeline.Height / Math.Max(1, _ctx.Timeline.Width));
            if (h % 2 == 1) h++;
            if (h < 2) h = 2;
            return (w, h);
        }

        void OnTick(object sender, EventArgs e)
        {
            if (!IsPlaying) return;
            double t;
            try { t = Active.Position.TotalSeconds; } catch { return; }

            // 短文件快播完时整条若已就绪：先在第二套播放器上把整条打开、对到同一时刻起播，
            // 等它真的出画了再换画层，换源那一下就不会黑。
            bool onShort = _fullPath == null || _loadedFile == null
                           || !string.Equals(_loadedFile, _fullPath, StringComparison.OrdinalIgnoreCase);
            if (!_onB && _fullReady && _fullPath != null && _frontEnd > 0.2 && onShort
                && !_switching && !_armBusy && !_armed && t > _frontEnd - 3.2)
            {
                _ = ArmFull(t);
            }
            if (!_onB && _armed && _fullPath != null)
            {
                double tb = -1;
                try { tb = _mpB.Position.TotalSeconds; } catch { tb = -1; }
                if (tb >= 0 && (tb >= t - 0.30 || t > _frontEnd - 0.15))
                {
                    SwapToB(tb > 0 ? tb : t);
                    try { t = _mpB.Position.TotalSeconds; } catch { }
                }
            }
            // 兜底：预起播没赶上（文件太大或解码慢），逼到边界就硬切，至少不卡在段尾不动
            if (!_onB && _fullReady && _fullPath != null && _frontEnd > 0.2 && onShort && t > _frontEnd - 0.75)
            {
                _ = SwitchToFull(t);
                return;
            }

            if (Math.Abs(t - Playhead) < 0.004) return;
            Playhead = t;
            PlayheadChanged?.Invoke(t);
        }

        /// <summary>在第二套播放器上预起播整条文件，位置对齐到 t。失败就放着，兜底走硬切。</summary>
        async Task ArmFull(double t)
        {
            if (_armBusy || _onB || _fullPath == null) return;
            _armBusy = true;
            var my = _seq;
            try
            {
                var (w, h) = ProxySize();
                _vdB.Rect = new Rect(0, 0, w, h);
                _brushB.Viewbox = new Rect(0, 0, w, h);
                _mpB.Volume = 0;
                var ready = new TaskCompletionSource<bool>();
                EventHandler onOpen = null;
                onOpen = (a, b) => { try { _mpB.MediaOpened -= onOpen; } catch { } ready.TrySetResult(true); };
                _mpB.MediaOpened += onOpen;
                try { _mpB.Open(new Uri(_fullPath)); }
                catch { try { _mpB.MediaOpened -= onOpen; } catch { } return; }
                var done = await Task.WhenAny(ready.Task, Task.Delay(2600));
                try { _mpB.MediaOpened -= onOpen; } catch { }
                if (done != ready.Task || my != _seq || _onB || !IsPlaying)
                {
                    Log($"预起播放弃 原因={(done != ready.Task ? "打开超时" : my != _seq ? "序号变了" : !IsPlaying ? "已暂停" : "已在B")}");
                    try { _mpB.Close(); } catch { }
                    return;
                }
                // 稍微往前一点定位：两路解码器速度不可能完全一致，给点余量，
                // 交换时 B 基本追平或略领先，画面不会往后退
                _mpB.Position = TimeSpan.FromSeconds(Math.Max(0, t + 0.15));
                _mpB.Play();
                _armed = true;
                Log($"预起播就绪 对齐 {t:0.00}s");
            }
            catch { try { _mpB.Close(); } catch { } }
            finally { _armBusy = false; }
        }

        /// <summary>把显示层与声音交给第二套播放器，主播放器退到后台停住。</summary>
        void SwapToB(double t)
        {
            if (_onB) return;
            _onB = true;
            _armed = false;
            try
            {
                if (_rectB != null) _rectB.Opacity = 1;
                if (_rectA != null) _rectA.Opacity = 0;
            }
            catch { }
            try { _mpB.Volume = _vol; } catch { }
            try { _mp.Pause(); _mp.Volume = 0; } catch { }
            _loadedFile = _fullPath;
            _opened = true;
            Log($"换层到整条 {t:0.00}s（无黑屏）");
            Playhead = Math.Max(0, t);
            PlayheadChanged?.Invoke(Playhead);
        }

        /// <summary>退回主播放器。keepFile=false 时连第二套的源一起关掉，避免占着解码器。</summary>
        void ResetB(bool keepFile = false)
        {
            _armed = false;
            _armBusy = false;
            if (_onB)
            {
                _onB = false;
                try
                {
                    if (_rectB != null) _rectB.Opacity = 0;
                    if (_rectA != null) _rectA.Opacity = 1;
                }
                catch { }
            }
            try { _mpB.Pause(); } catch { }
            if (!keepFile) { try { _mpB.Close(); } catch { } }
            try { _mp.Volume = _vol; } catch { }
        }

        async void OnEnded(object sender, EventArgs e)
        {
            var len = _ctx.Timeline.Length;
            var played = Playhead;
            // 播完的只是"前置那一段"，整条还在后台渲：这不是播完，暂停这一格等它渲好接着播
            if (_fullPath == null && len > played + 0.6 && _seq > 0)
            {
                IsPlaying = false;
                try { _mp.Pause(); } catch { }
                Report(false, "后面的部分还在渲染，渲好自动接着播…");
                string f = null;
                try { f = await EnsureFull(true, CancellationToken.None, 0); } catch { }
                if (f != null)
                {
                    _fullPath = f;
                    _fullReady = true;
                    _frontEnd = 0;
                    if (await OpenAndPosition(f, played, true))
                    {
                        IsPlaying = true;
                        Report(false, null);
                        PlayheadChanged?.Invoke(played);
                        return;
                    }
                }
                Report(false, null);
                Playhead = played;
                PlayheadChanged?.Invoke(played);
                return;
            }
            IsPlaying = false;
            Playhead = Math.Max(0, len);
            PlayheadChanged?.Invoke(Playhead);
        }

        string Key()
        {
            var (w, h) = ProxySize();
            var src = JsonSerializer.Serialize(_ctx.Timeline) + $"|{w}x{h}|full|v2";
            return Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(src))).Substring(0, 16) + "_" + w + "x" + h;
        }

        string FullFile() => Path.Combine(_ctx.PreviewDir, Key() + ".mp4");

        string FrontFile(int segs)
        {
            var (w, h) = ProxySize();
            var src = JsonSerializer.Serialize(_ctx.Timeline) + $"|{w}x{h}|front{segs}|v2";
            var k = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(src))).Substring(0, 16) + "_" + w + "x" + h;
            return Path.Combine(_ctx.PreviewDir, "front_" + k + ".mp4");
        }

        /// <summary>只渲最前面 segCount 段，拼成一个短文件先让播放器跑起来。</summary>
        async Task<(string path, double span)> EnsureFront(int segCount, bool quiet, CancellationToken token)
        {
            var len = _ctx.Timeline.Length;
            if (len < 0.05) return (null, 0);
            if (len > MaxFullSeconds) len = MaxFullSeconds;
            var fps = _ctx.Timeline.Fps > 0.1 ? _ctx.Timeline.Fps : 30;
            var segLen = PreviewCache.SegLen(fps);
            var total = PreviewCache.SegCount(len, segLen);
            var k = Math.Max(1, Math.Min(segCount, total));
            var span = Math.Min(len, k * segLen);
            var full = FullFile();
            // 时间线本来就只有这么几段，那短文件就等于全片，直接归位，省掉后面的切源
            if (k >= total && File.Exists(full) && new FileInfo(full).Length > 1024)
                return (full, span);
            var file = FrontFile(k);
            if (File.Exists(file) && new FileInfo(file).Length > 1024) return (file, span);

            await FfGate.WaitAsync(token);
            try
            {
                if (File.Exists(file) && new FileInfo(file).Length > 1024) return (file, span);
                if (k >= total && File.Exists(full) && new FileInfo(full).Length > 1024) return (full, span);
                var (w, h) = ProxySize();
                if (!quiet) Report(true, "正在准备预览…");
                try
                {
                    Directory.CreateDirectory(_ctx.PreviewDir);
                    Directory.CreateDirectory(_ctx.TmpDir);
                    var ok = await PreviewCache.EnsureRange(_ctx, w, h, len, 0, k, p =>
                    {
                        if (!quiet) Report(true, $"正在准备预览 {(int)Math.Round(p * 100)}%");
                    }, token);
                    if (!ok) { ReportError("预览分段渲染失败，先确认素材文件还在"); return (null, 0); }
                    var list = PreviewCache.Plan(_ctx, w, h, len);
                    if (!await PreviewCache.Concat(_ctx, list.GetRange(0, Math.Min(k, list.Count)), file))
                    {
                        ReportError("预览拼接失败");
                        return (null, 0);
                    }
                    if (k >= total && File.Exists(file))
                    {
                        TryDelete(full);
                        try { File.Move(file, full); return (full, span); }
                        catch { return (file, span); }
                    }
                    return (File.Exists(file) ? file : null, span);
                }
                catch (OperationCanceledException) { return (null, 0); }
                catch (Exception ex) { ReportError(ex.Message); return (null, 0); }
                finally { if (!quiet) Report(false, null); }
            }
            finally { FfGate.Release(); }
        }

        /// <summary>把短文件整段读一遍塞进系统文件缓存。
        /// 后台补渲和拼接会大量写盘、冲刷缓存，先把要播的这几十兆读进内存，
        /// 播放器读它时就不会被写盘挤掉、在固定位置卡半秒。</summary>
        static void WarmFileCache(string path)
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 20);
                var buf = new byte[1 << 20];
                while (fs.Read(buf, 0, buf.Length) > 0) { }
                Log($"短文件预热完成 {new FileInfo(path).Length / 1048576.0:0.0}MB");
            }
            catch (Exception ex) { Log("短文件预热失败 " + ex.Message); }
        }

        /// <summary>前几段开播之后，剩下的段在后台继续补，补完再拼成整条。</summary>
        async Task WarmUp(int my)
        {
            try
            {
                _warmCts = new CancellationTokenSource();
                var f = await EnsureFull(true, _warmCts.Token, 1, 0);
                if (my != _seq) return;
                if (f != null) { _fullPath = f; _fullReady = true; }
            }
            catch { }
        }

        /// <summary>快播到短文件末尾时静默换到整条文件，之后就一直用整条。</summary>
        async Task SwitchToFull(double t)
        {
            if (_switching || _fullPath == null) return;
            _switching = true;
            Log($"兜底硬切 {t:0.00}s（预起播没赶上）");
            ResetB(false);
            try { await OpenAndPosition(_fullPath, t, IsPlaying); }
            catch { }
            finally { _switching = false; }
        }

        /// <summary>跨线程播事件：分段渲染的进度回调来自线程池，不能直接碰界面。</summary>
        void Report(bool busy, string msg)
        {
            var app = System.Windows.Application.Current;
            if (app != null && !app.Dispatcher.CheckAccess())
                app.Dispatcher.BeginInvoke(new Action(() => BusyChanged?.Invoke(busy, msg)));
            else BusyChanged?.Invoke(busy, msg);
        }

        void ReportError(string msg)
        {
            var app = System.Windows.Application.Current;
            if (app != null && !app.Dispatcher.CheckAccess())
                app.Dispatcher.BeginInvoke(new Action(() => Error?.Invoke(msg)));
            else Error?.Invoke(msg);
        }

        async Task<string> EnsureFull(bool quiet, CancellationToken token, int parallel = 0, int yieldMs = 0)
        {
            var len = _ctx.Timeline.Length;
            if (len < 0.05) return null;
            if (len > MaxFullSeconds) len = MaxFullSeconds;

            var file = FullFile();
            if (File.Exists(file) && new FileInfo(file).Length > 1024) return file;

            await FfGate.WaitAsync(token);
            try
            {
                if (File.Exists(file) && new FileInfo(file).Length > 1024) return file;
                if (token.IsCancellationRequested) return null;

                var (w, h) = ProxySize();
                if (!quiet) Report(true, "正在准备预览…");
                try
                {
                    Directory.CreateDirectory(_ctx.PreviewDir);
                    Directory.CreateDirectory(_ctx.TmpDir);

                    // 分段渲染：只补缺的段，已有的段直接复用，
                    // 所以时间线只动一个片段时，通常只重渲一两段就完事。
                    var lastPct = -1;
                    var ok = await PreviewCache.EnsureAll(_ctx, w, h, len, p =>
                    {
                        var pct = (int)Math.Round(p * 100);
                        if (pct == lastPct) return;
                        lastPct = pct;
                        if (!quiet) Report(true, $"正在准备预览 {pct}%");
                    }, token, parallel, yieldMs, () => IsPlaying);
                    if (token.IsCancellationRequested) return null;
                    if (!ok)
                    {
                        ReportError("预览分段渲染失败，先确认素材文件还在");
                        return null;
                    }

                    var list = PreviewCache.Plan(_ctx, w, h, len);
                    if (!await PreviewCache.Concat(_ctx, list, file))
                    {
                        ReportError("预览拼接失败");
                        return null;
                    }
                    PreviewCache.Trim(_ctx);
                    return File.Exists(file) ? file : null;
                }
                catch (OperationCanceledException) { return null; }
                catch (Exception ex) { ReportError(ex.Message); return null; }
                finally { if (!quiet) Report(false, null); }
            }
            finally { FfGate.Release(); }
        }

        /// <summary>等播放器真正就绪。不看 MediaOpened 事件（这台机器上它根本不来），只看时长有没有出来。</summary>
        async Task<bool> WaitReady(int timeoutMs)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                try
                {
                    if (_mp.NaturalDuration.HasTimeSpan && _mp.NaturalDuration.TimeSpan.TotalSeconds > 0.05) return true;
                }
                catch { }
                await Task.Delay(40);
            }
            return false;
        }

        async Task<bool> OpenAndPosition(string path, double offset, bool play)
        {
            if (path == null) return false;
            if (_onB && path != null && !string.Equals(path, _fullPath, StringComparison.OrdinalIgnoreCase))
            {
                // 要打开的不是第二套正在播的那个文件，先退回主画层
                try
                {
                    if (_rectB != null) _rectB.Opacity = 0;
                    if (_rectA != null) _rectA.Opacity = 1;
                }
                catch { }
                _onB = false;
            }
            await _loadGate.WaitAsync();
            try
            {
                if (!string.Equals(_loadedFile, path, StringComparison.OrdinalIgnoreCase) || !_opened)
                {
                    _opened = false;
                    _loadedFile = path;
                    var (w, h) = ProxySize();
                    _vd.Rect = new Rect(0, 0, w, h);
                    _brush.Viewbox = new Rect(0, 0, w, h);
                    try { _mp.Open(new Uri(path)); }
                    catch (Exception ex) { _loadedFile = null; Error?.Invoke(ex.Message); return false; }

                    if (!await WaitReady(8000))
                    {
                        _loadedFile = null;
                        Error?.Invoke("预览加载超时");
                        return false;
                    }
                    _opened = true;
                }
                try
                {
                    var total = _mp.NaturalDuration.HasTimeSpan ? _mp.NaturalDuration.TimeSpan.TotalSeconds : 0;
                    var max = total > 0.1 ? Math.Max(0, total - 0.05) : offset;
                    _mp.Position = TimeSpan.FromSeconds(Math.Max(0, Math.Min(offset, max)));
                }
                catch { }
                if (play) { try { _mp.Play(); } catch { } }
                else { try { _mp.Pause(); } catch { } }
                return true;
            }
            finally { _loadGate.Release(); }
        }

        public void Toggle()
        {
            if (IsPlaying) Pause(); else _ = Play();
        }

        public async Task Play()
        {
            // 已经在第二套播放器上播整条了，直接续播，别把源再开一遍
            if (_onB && _fullPath != null
                && string.Equals(_loadedFile, _fullPath, StringComparison.OrdinalIgnoreCase))
            {
                try { _mpB.Play(); } catch { }
                IsPlaying = true;
                PlayheadChanged?.Invoke(Playhead);
                return;
            }
            ResetB(false);
            var my = ++_seq;
            var full = FullFile();
            var hasFull = File.Exists(full) && new FileInfo(full).Length > 1024;
            string path;
            double span = 0;
            if (hasFull)
            {
                // 整条已经在缓存里，直接播整条，不存在切源
                _fullPath = full;
                _fullReady = true;
                _frontEnd = 0;
                path = full;
            }
            else
            {
                // 先渲前几段就开播，剩下的后台补，长工程第一次打开不用干等
                var fps = _ctx.Timeline.Fps > 0.1 ? _ctx.Timeline.Fps : 30;
                var segLen = PreviewCache.SegLen(fps);
                var total = PreviewCache.SegCount(Math.Min(_ctx.Timeline.Length, MaxFullSeconds), segLen);
                var want = Math.Max(MinFrontSegs, (int)Math.Ceiling(FrontSeconds / segLen));
                var r = await EnsureFront(Math.Min(want, Math.Max(1, total)), false, CancellationToken.None);
                if (my != _seq) return;
                path = r.path;
                span = r.span;
                if (path == null) return;
                WarmFileCache(path);
                _frontEnd = span;
                _fullReady = false;
                _fullPath = null;
                _ = WarmUp(my);
            }
            if (!await OpenAndPosition(path, Playhead, true)) return;
            if (my != _seq) return;
            IsPlaying = true;
            PlayheadChanged?.Invoke(Playhead);
        }

        public void Pause()
        {
            IsPlaying = false;
            try { Active.Pause(); } catch { }
            // 一暂停就把剩下的段全速补渲：用户改参数、看细节的那几秒正好拿来渲，
            // 再点播放就是整条文件，没有边播边渲的抖动。
            // 先把慢慢渲的那一路叫停，否则两路会卡在同一把渲染锁上串行。
            try { _warmCts?.Cancel(); } catch { }
            FillWhileIdle();
        }

        /// <summary>空闲时全速补齐整条（没有播放就不必让路，并行数拉满）。</summary>
        void FillWhileIdle()
        {
            if (_fullReady && _fullPath != null) return;
            if (_ctx.Timeline.Length < 0.05) return;
            var my = _seq;
            _ = Task.Run(async () =>
            {
                try
                {
                    var f = await EnsureFull(true, CancellationToken.None, 0, 0);
                    if (f == null || my != _seq) return;
                    _fullPath = f;
                    _fullReady = true;
                    Log($"暂停期间补齐整条（{_ctx.Timeline.Length:0.0}s）");
                }
                catch { }
            });
        }

        public void Stop()
        {
            IsPlaying = false;
            Playhead = 0;
            ResetB(true);
            try { _mp.Pause(); _mp.Position = TimeSpan.Zero; } catch { }
            PlayheadChanged?.Invoke(0);
        }

        public void Seek(double t)
        {
            var len = _ctx.Timeline.Length;
            t = Math.Max(0, Math.Min(t, len <= 0 ? 0 : len - 0.03));
            Playhead = t;
            PlayheadChanged?.Invoke(t);
            _ = SeekAsync(t);
        }

        async Task SeekAsync(double t)
        {
            // 拖动/跳转统一交给主播放器：先把第二套退掉，否则两路画面会打架
            ResetB(false);
            var my = ++_seq;
            var keepPlaying = IsPlaying;
            var full = FullFile();
            if (File.Exists(full) && new FileInfo(full).Length > 1024)
            {
                await OpenAndPosition(full, t, keepPlaying);
                return;
            }
            // 还在播短文件、目标也在短文件范围内：直接定位，不必为一次拖动去渲整条
            if (_loadedFile != null && _frontEnd > 0.2
                && !string.Equals(_loadedFile, _fullPath, StringComparison.OrdinalIgnoreCase)
                && t <= _frontEnd - 0.05)
            {
                await OpenAndPosition(_loadedFile, t, keepPlaying);
                return;
            }
            // 拖到短文件之外：把短文件扩到目标位置再定位，只渲到那儿
            var fps = _ctx.Timeline.Fps > 0.1 ? _ctx.Timeline.Fps : 30;
            var segLen = PreviewCache.SegLen(fps);
            var total = PreviewCache.SegCount(Math.Min(_ctx.Timeline.Length, MaxFullSeconds), segLen);
            var k = Math.Min(total, Math.Max(MinFrontSegs, (int)Math.Ceiling((t + 2.0) / segLen)));
            var r = await EnsureFront(k, false, CancellationToken.None);
            if (my != _seq) return;
            if (r.path == null) return;
            if (r.path == full) { _fullPath = full; _fullReady = true; _frontEnd = 0; }
            else { _frontEnd = r.span; }
            await OpenAndPosition(r.path, t, keepPlaying);
        }

        /// <summary>时间线内容变了：作废旧代理，停一下再重建，避免连续拖动时反复渲染。</summary>
        public void Invalidate()
        {
            _seq++;
            IsPlaying = false;
            _opened = false;
            _loadedFile = null;
            _fullPath = null;
            _fullReady = false;
            _frontEnd = 0;
            ResetB(false);
            try { _mp.Close(); } catch { }
            var my = _seq;
            _ = DebouncedRebuild(my);
        }

        /// <summary>450 毫秒防抖：连着拖片段、连着改参数时只在停下来之后渲染一次。</summary>
        async Task DebouncedRebuild(int my)
        {
            try { await Task.Delay(450); } catch { return; }
            if (my != _seq) return;
            await PrewarmThenShowFrame();
        }

        async Task PrewarmThenShowFrame()
        {
            ResetB(false);
            // 只预热最前面几段：出首帧快，剩下的等真正播放或拖动时再补
            var fps = _ctx.Timeline.Fps > 0.1 ? _ctx.Timeline.Fps : 30;
            var segLen = PreviewCache.SegLen(fps);
            var total = PreviewCache.SegCount(Math.Min(_ctx.Timeline.Length, MaxFullSeconds), segLen);
            var want = Math.Max(MinFrontSegs, (int)Math.Ceiling(FrontSeconds / segLen));
            var r = await EnsureFront(Math.Min(want, Math.Max(1, total)), true, CancellationToken.None);
            if (r.path == null) return;
            _frontEnd = r.span;
            await OpenAndPosition(r.path, Playhead, false);
        }

        /// <summary>打开工程后后台预渲染 + 预加载，点播放时直接出画面。</summary>
        public void Prewarm()
        {
            _ = PrewarmThenShowFrame();
        }

        static void TryDelete(string p) { try { if (File.Exists(p)) File.Delete(p); } catch { } }

        /// <summary>切源诊断：每次预起播、换层、兜底硬切都记一行，出问题直接看这里。</summary>
        internal static void Log(string msg)
        {
            try
            {
                File.AppendAllText(Path.Combine(Path.GetTempPath(), "quiddre_switch.log"),
                    DateTime.Now.ToString("HH:mm:ss.fff") + "  " + msg + Environment.NewLine);
            }
            catch { }
        }
    }
}


