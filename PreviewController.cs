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

        async Task<string> EnsureFull(bool quiet, CancellationToken token)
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
                    }, token);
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
            var path = await EnsureFull(false, CancellationToken.None);
            if (my != _seq) return;
            if (path == null) return;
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
            var path = await EnsureFull(false, CancellationToken.None);
            if (my != _seq) return;
            if (path == null) return;
            var keepPlaying = IsPlaying;
            if (!await OpenAndPosition(path, t, keepPlaying)) return;
        }

        /// <summary>时间线内容变了：作废旧代理，停一下再重建，避免连续拖动时反复渲染。</summary>
        public void Invalidate()
        {
            _seq++;
            IsPlaying = false;
            _opened = false;
            _loadedFile = null;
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
            var path = await EnsureFull(true, CancellationToken.None);
            if (path == null) return;
            await OpenAndPosition(path, Playhead, false);
        }

        /// <summary>打开工程后后台预渲染 + 预加载，点播放时直接出画面。</summary>
        public void Prewarm()
        {
            _ = PrewarmThenShowFrame();
        }

        static void TryDelete(string p) { try { if (File.Exists(p)) File.Delete(p); } catch { } }
    }
}
