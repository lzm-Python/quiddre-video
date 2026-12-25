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
        readonly ProjectContext _ctx;

        public double Playhead { get; private set; }
        public bool IsPlaying { get; private set; }

        public double Volume
        {
            get => _mp.Volume;
            set => _mp.Volume = Math.Max(0, Math.Min(1, value));
        }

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
        readonly DispatcherTimer _timer;

        public event Action<double> PlayheadChanged;
        public event Action<bool, string> BusyChanged;
        public event Action<string> Error;

        /// <summary>超过这个长度的工程不再一次性渲染，避免等太久。</summary>
        const double MaxFullSeconds = 900;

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
            if (surface != null) surface.Background = _brush;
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
            try { t = _mp.Position.TotalSeconds; } catch { return; }
            // 短文件快播完时若整条已经就绪，趁段尾静默换过去，别让用户播到边界就停住
            if (_fullReady && _fullPath != null && _frontEnd > 0.2
                && (_loadedFile == null || !string.Equals(_loadedFile, _fullPath, StringComparison.OrdinalIgnoreCase))
                && t > _frontEnd - 1.6)
            {
                _ = SwitchToFull(t);
                return;
            }
            if (Math.Abs(t - Playhead) < 0.004) return;
            Playhead = t;
            PlayheadChanged?.Invoke(t);
        }

        void OnEnded(object sender, EventArgs e)
        {
            IsPlaying = false;
            Playhead = Math.Max(0, _ctx.Timeline.Length);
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

        /// <summary>前几段开播之后，剩下的段在后台继续补，补完再拼成整条。</summary>
        async Task WarmUp(int my)
        {
            try
            {
                var f = await EnsureFull(true, CancellationToken.None, 1);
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

        async Task<string> EnsureFull(bool quiet, CancellationToken token, int parallel = 0)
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
                    }, token, parallel);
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
                var want = Math.Max(6, (int)Math.Ceiling(36.0 / segLen));
                var r = await EnsureFront(Math.Min(want, Math.Max(1, total)), false, CancellationToken.None);
                if (my != _seq) return;
                path = r.path;
                span = r.span;
                if (path == null) return;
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
            try { _mp.Pause(); } catch { }
        }

        public void Stop()
        {
            IsPlaying = false;
            Playhead = 0;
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
            var k = Math.Min(total, Math.Max(6, (int)Math.Ceiling((t + 2.0) / segLen)));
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
            // 只预热最前面几段：出首帧快，剩下的等真正播放或拖动时再补
            var fps = _ctx.Timeline.Fps > 0.1 ? _ctx.Timeline.Fps : 30;
            var segLen = PreviewCache.SegLen(fps);
            var total = PreviewCache.SegCount(Math.Min(_ctx.Timeline.Length, MaxFullSeconds), segLen);
            var want = Math.Max(6, (int)Math.Ceiling(36.0 / segLen));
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
    }
}


