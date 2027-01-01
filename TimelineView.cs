using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Quiddre
{
    public class TimelineView : FrameworkElement
    {
        public TimelineDoc Doc { get; set; }
        /// <summary>用来查素材真实长度，拖动裁剪时不能拉过素材末尾。</summary>
        public ProjectContext Ctx { get; set; }
        /// <summary>片段 → 缩略图路径。给了就在片段里平铺缩略图，像剪映那样。</summary>
        public Func<Clip, string> ThumbOf { get; set; }
        public double Pps { get; private set; } = 80;
        public double ScrollX { get; private set; } = 0;
        public double Playhead { get; set; } = 0;
        public Clip Selected { get; set; }

        static readonly Dictionary<string, BitmapSource> _thumbs = new Dictionary<string, BitmapSource>();

        static BitmapSource LoadThumb(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            if (_thumbs.TryGetValue(path, out var cached)) return cached;
            try
            {
                if (!File.Exists(path)) { _thumbs[path] = null; return null; }
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
                bmp.DecodePixelHeight = 96;
                bmp.UriSource = new Uri(path, UriKind.Absolute);
                bmp.EndInit();
                bmp.Freeze();
                _thumbs[path] = bmp;
                return bmp;
            }
            catch { _thumbs[path] = null; return null; }
        }

        public static void ClearThumbCache() => _thumbs.Clear();

        public event Action<double> SeekRequested;
        public event Action<Clip> SelectionChanged;
        public event Action Changed;
        public event Action<string> Status;
        public event Action<MediaItem, double> MediaDropped;
        public event Action<Clip> SeqOpenRequested;

        const double HeaderW = 78;
        const double RulerH = 26;

        bool dragging;
        int dragMode; // 0 move, 1 left, 2 right, 3 playhead
        double dragOriginTime;
        double dragClipStart;
        double dragClipIn;
        double dragClipDur;
        double dragClipSpeed;   // 拖动起点时的原始速度，复合片段往左拖按它折算
        bool dragHitZero;       // 整段拖到时间线开头顶住了没，只提示一次
        bool dragHitNeighbor;   // 撞到同轨邻片顶住了没，只提示一次
        Track dragTrack;

        public TimelineView()
        {
            Focusable = true;
            ClipToBounds = true;
            AllowDrop = true;
            DragOver += HandleDragOver;
            Drop += HandleDrop;
        }

        double RowHeight(Track t)
        {
            if (t.Type == TrackType.Audio) return 46;
            if (t.Type == TrackType.Text) return 40;
            return 64;
        }

        double TotalTrackHeight => Doc == null ? 0 : Doc.Tracks.Sum(RowHeight);

        double TrackTop(Track track)
        {
            double y = RulerH;
            foreach (var t in Doc.Tracks)
            {
                if (t == track) return y;
                y += RowHeight(t);
            }
            return y;
        }

        protected override void OnRender(DrawingContext dc)
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x18, 0x18, 0x1A)), null, new Rect(0, 0, ActualWidth, ActualHeight));
            if (Doc == null) return;

            DrawRuler(dc);
            // 同轨重叠在时间线上直接画成红色斜纹带：光靠状态栏一句话，人得自己在轨道上找那几秒，
            // 一带子盖上去，哪里叠、叠多长一眼就能看见。带子只画不改位置。
            var bands = Doc.FindOverlapBands();
            double y = RulerH;
            foreach (var track in Doc.Tracks)
            {
                double h = RowHeight(track);
                var laneBrush = new SolidColorBrush(track.Type == TrackType.Audio ? Color.FromRgb(0x1E, 0x22, 0x24) : Color.FromRgb(0x21, 0x21, 0x24));
                dc.DrawRectangle(laneBrush, null, new Rect(0, y, ActualWidth, h - 1));
                dc.DrawLine(new Pen(new SolidColorBrush(Color.FromRgb(0x2C, 0x2C, 0x30)), 1), new Point(0, y + h - 1), new Point(ActualWidth, y + h - 1));

                foreach (var clip in track.Clips)
                {
                    var x1 = HeaderW + clip.Start * Pps - ScrollX;
                    var x2 = HeaderW + clip.End * Pps - ScrollX;
                    if (x2 < HeaderW || x1 > ActualWidth) continue;
                    DrawClip(dc, clip, x1, y + 5, Math.Max(3, x2 - x1), h - 11, clip == Selected);
                }
                foreach (var band in bands)
                {
                    if (band.trackId != track.Id) continue;
                    DrawOverlapBand(dc, HeaderW + band.from * Pps - ScrollX,
                                    HeaderW + band.to * Pps - ScrollX, y + 5, h - 11, band.count);
                }
                y += h;
            }

            DrawHeaders(dc);
            DrawPlayhead(dc);
            if (Doc.Length > 0)
            {
                double endX = HeaderW + Doc.Length * Pps - ScrollX;
                if (endX > HeaderW && endX < ActualWidth)
                    dc.DrawLine(new Pen(new SolidColorBrush(Color.FromArgb(60, 255, 255, 255)), 1), new Point(endX, 0), new Point(endX, ActualHeight));
            }
        }

        void DrawRuler(DrawingContext dc)
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x12, 0x12, 0x14)), null, new Rect(0, 0, ActualWidth, RulerH));
            var step = Pps >= 140 ? 1.0 : (Pps >= 60 ? 2.0 : 5.0);
            var startT = ScrollX / Pps;
            var endT = (ScrollX + ActualWidth) / Pps;
            var pen = new Pen(new SolidColorBrush(Color.FromRgb(0x3A, 0x3A, 0x40)), 1);
            var textBrush = new SolidColorBrush(Color.FromRgb(0x8A, 0x8A, 0x92));
            var tf = new Typeface("Segoe UI");
            var first = Math.Floor(startT / step) * step;
            for (double t = first; t <= endT; t += step)
            {
                if (t < 0) continue;
                double x = HeaderW + t * Pps - ScrollX;
                dc.DrawLine(pen, new Point(x, RulerH - 7), new Point(x, RulerH));
                var label = TimeText(t);
                var ft = new FormattedText(label, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tf, 10, textBrush, 1.0);
                dc.DrawText(ft, new Point(x + 3, 5));
            }
            dc.DrawLine(new Pen(new SolidColorBrush(Color.FromRgb(0x33, 0x33, 0x38)), 1), new Point(0, RulerH), new Point(ActualWidth, RulerH));
        }

        void DrawHeaders(DrawingContext dc)
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x1A, 0x1A, 0x1D)), null, new Rect(0, 0, HeaderW, ActualHeight));
            dc.DrawLine(new Pen(new SolidColorBrush(Color.FromRgb(0x33, 0x33, 0x38)), 1), new Point(HeaderW, 0), new Point(HeaderW, ActualHeight));
            double y = RulerH;
            var tf = new Typeface("Microsoft YaHei");
            foreach (var track in Doc.Tracks)
            {
                double h = RowHeight(track);
                var brush = new SolidColorBrush(track.Type == TrackType.Audio ? Color.FromRgb(0x4F, 0xC3, 0x8A)
                    : track.Type == TrackType.Text ? Color.FromRgb(0xD8, 0xB8, 0x5A) : Color.FromRgb(0x5B, 0x8D, 0xFF));
                dc.DrawRectangle(brush, null, new Rect(6, y + (h - 3) / 2 - 9, 3, 18));
                var ft = new FormattedText(track.Name, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tf, 11, new SolidColorBrush(Color.FromRgb(0xB8, 0xB8, 0xC0)), 1.0);
                dc.DrawText(ft, new Point(14, y + (h - 15) / 2));
                y += h;
            }
        }

        void DrawClip(DrawingContext dc, Clip clip, double x, double y, double w, double h, bool sel)
        {
            Color fill = clip.Kind == ClipKind.Audio ? Color.FromRgb(0x1E, 0x4D, 0x38)
                : clip.Kind == ClipKind.Text ? Color.FromRgb(0x4A, 0x3E, 0x18)
                : clip.Kind == ClipKind.Sequence ? Color.FromRgb(0x45, 0x2B, 0x66)
                : Color.FromRgb(0x22, 0x36, 0x63);
            var brush = new SolidColorBrush(fill);
            var border = sel ? new Pen(new SolidColorBrush(Color.FromRgb(0xF2, 0xC9, 0x5C)), 2)
                             : new Pen(new SolidColorBrush(Color.FromArgb(70, 255, 255, 255)), 1);
            dc.DrawRoundedRectangle(brush, border, new Rect(x, y, w, h), 4, 4);

            // 缩略图平铺成胶片条，这是剪映时间线最直观的东西
            var bmp = LoadThumb(ThumbOf?.Invoke(clip));
            if (bmp != null && w > 26 && h > 12)
            {
                dc.PushClip(new RectangleGeometry(new Rect(x, y, w, h), 4, 4));
                double th = h;
                double tw = th * bmp.PixelWidth / (double)Math.Max(1, bmp.PixelHeight);
                if (tw < 10) tw = 10;
                for (double px = x; px < x + w; px += tw)
                    dc.DrawImage(bmp, new Rect(px, y, tw, th));
                dc.Pop();
                dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(118, 0, 0, 0)), null, new Rect(x, y, w, h), 4, 4);
            }

            if (w > 30)
            {
                var name = clip.DisplayName();
                if (clip.Kind == ClipKind.Sequence)
                {
                    // 复合片段除了名字，还要标出"里头装了几个片段、还套着几层"，
                    // 不然层数一多，进进出出全靠记，时间线上看不出盒子里还有盒子
                    name = "◆ " + name;
                    var tag = SeqRenderer.Label(Ctx, clip);
                    if (tag.Length > 0) name += "  " + tag;
                }
                if (string.IsNullOrWhiteSpace(name)) name = clip.Kind.ToString();
                var tf = new Typeface("Microsoft YaHei");
                var ft = new FormattedText(name, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tf, 11,
                    new SolidColorBrush(Color.FromRgb(0xEC, 0xEC, 0xF0)), 1.0);
                ft.MaxTextWidth = Math.Max(10, w - 12);
                ft.MaxLineCount = 1;
                ft.Trimming = TextTrimming.CharacterEllipsis;
                dc.DrawText(ft, new Point(x + 6, y + 6));
                if (h > 30)
                {
                    var d = new FormattedText(TimeText(clip.Duration), CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tf, 9,
                        new SolidColorBrush(Color.FromArgb(150, 255, 255, 255)), 1.0);
                    dc.DrawText(d, new Point(x + 6, y + h - 16));
                }
            }
            if (sel)
            {
                dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0xF2, 0xC9, 0x5C)), null, new Rect(x - 3, y + h / 2 - 9, 3, 18));
                dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0xF2, 0xC9, 0x5C)), null, new Rect(x + w, y + h / 2 - 9, 3, 18));
            }
        }

        /// <summary>
        /// 画一处同轨重叠：半透明红底 + 45° 斜纹 + 细边，宽度够时写上"叠 N"。
        /// 斜纹是为了在缩略图上也能看清——纯红底压在胶片条上会被画面糊掉。
        /// </summary>
        void DrawOverlapBand(DrawingContext dc, double x1, double x2, double y, double h, int count)
        {
            if (h < 4) return;
            var a = Math.Max(HeaderW, x1);
            var b = Math.Min(ActualWidth, x2);
            if (b < HeaderW || a > ActualWidth) return;
            var w = Math.Max(3, b - a);
            var box = new Rect(a, y, w, h);

            dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(44, 0xE8, 0x4B, 0x4B)), null, box);
            dc.PushClip(new RectangleGeometry(box, 0, 0));
            var pen = new Pen(new SolidColorBrush(Color.FromArgb(110, 0xE8, 0x4B, 0x4B)), 1.6);
            for (double px = a - h; px < a + w + h; px += 8)
                dc.DrawLine(pen, new Point(px, y + h), new Point(px + h, y));
            dc.Pop();
            dc.DrawRectangle(null, new Pen(new SolidColorBrush(Color.FromArgb(190, 0xE8, 0x4B, 0x4B)), 1.2), box);

            if (w > 30 && h > 16)
            {
                var tf = new Typeface("Microsoft YaHei");
                var ft = new FormattedText("叠 " + count, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tf,
                    Math.Min(11, h - 6), new SolidColorBrush(Color.FromRgb(0xFF, 0xD9, 0xD9)), 1.0);
                ft.MaxTextWidth = Math.Max(10, w - 8);
                ft.MaxLineCount = 1;
                ft.Trimming = TextTrimming.CharacterEllipsis;
                dc.DrawText(ft, new Point(a + 4, y + (h - ft.Height) / 2));
            }
        }

        void DrawPlayhead(DrawingContext dc)
        {
            double x = HeaderW + Playhead * Pps - ScrollX;
            if (x < HeaderW || x > ActualWidth) return;
            dc.DrawLine(new Pen(new SolidColorBrush(Color.FromRgb(0xF2, 0x5C, 0x5C)), 2), new Point(x, 0), new Point(x, ActualHeight));
            var tri = new StreamGeometry();
            using (var g = tri.Open())
            {
                g.BeginFigure(new Point(x - 6, 0), true, true);
                g.LineTo(new Point(x + 6, 0), true, false);
                g.LineTo(new Point(x, 9), true, false);
            }
            dc.DrawGeometry(new SolidColorBrush(Color.FromRgb(0xF2, 0x5C, 0x5C)), null, tri);
        }

        public string TimeText(double t)
        {
            if (t < 0) t = 0;
            var h = (int)(t / 3600);
            var m = (int)((t % 3600) / 60);
            var s = (int)(t % 60);
            var f = (int)Math.Round((t - Math.Floor(t)) * 100);
            return h > 0 ? $"{h}:{m:00}:{s:00}.{f:00}" : $"{m:00}:{s:00}.{f:00}";
        }

        Track TrackAt(Point p)
        {
            if (Doc == null) return null;
            double y = RulerH;
            foreach (var t in Doc.Tracks)
            {
                var h = RowHeight(t);
                if (p.Y >= y && p.Y < y + h) return t;
                y += h;
            }
            return null;
        }

        double TimeAt(double x) => Math.Max(0, (x - HeaderW + ScrollX) / Pps);

        Clip ClipAt(Track t, double time, out int mode)
        {
            mode = 0;
            foreach (var c in t.Clips)
            {
                if (time >= c.Start - 4 / Pps && time <= c.End + 4 / Pps)
                {
                    if (Math.Abs(time - c.Start) <= 6 / Pps) mode = 1;
                    else if (Math.Abs(time - c.End) <= 6 / Pps) mode = 2;
                    else mode = 0;
                    return c;
                }
            }
            return null;
        }

        protected override void OnMouseDown(MouseButtonEventArgs e)
        {
            if (Doc == null) return;
            Focus();
            var p = e.GetPosition(this);
            if (p.Y < RulerH || p.X < HeaderW)
            {
                if (p.X >= HeaderW)
                {
                    Playhead = TimeAt(p.X);
                    SeekRequested?.Invoke(Playhead);
                    InvalidateVisual();
                }
                if (p.Y < RulerH)
                {
                    dragMode = 3;
                    dragging = true;
                    CaptureMouse();
                }
                return;
            }
            var track = TrackAt(p);
            if (track == null) return;
            var time = TimeAt(p.X);
            int mode;
            var clip = ClipAt(track, time, out mode);
            if (clip != null)
            {
                Selected = clip;
                SelectionChanged?.Invoke(clip);
                if (e.ClickCount == 2 && clip.Kind == ClipKind.Sequence && !string.IsNullOrWhiteSpace(clip.SeqId))
                {
                    dragging = false;
                    SeqOpenRequested?.Invoke(clip);
                    return;
                }
                dragClipStart = clip.Start; dragClipIn = clip.In; dragClipDur = clip.Duration; dragClipSpeed = clip.Speed;
                dragHitZero = false;
                dragHitNeighbor = false;
                dragOriginTime = time; dragMode = mode; dragging = true; dragTrack = track;
                CaptureMouse();
            }
            else
            {
                Selected = null;
                SelectionChanged?.Invoke(null);
                Playhead = time;
                SeekRequested?.Invoke(Playhead);
                dragging = true; dragMode = 3; dragTrack = track;
                CaptureMouse();
            }
            InvalidateVisual();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (Doc == null) return;
            var p = e.GetPosition(this);
            if (dragging && Selected != null && dragMode < 3)
            {
                var t = TimeAt(p.X);
                var snap = SnapTime(t, Selected);
                if (dragMode == 0)
                {
                    // 整段平移：只挪位置，时长和入点都不动。两条硬边界——时间线开头（0），
                    // 以及同轨邻片：一条轨道同一时刻只放一个片段，想叠画面请另开轨道。
                    var want = dragClipStart + (t - dragOriginTime);
                    var snapped = SnapValue(Math.Max(0, want), Selected);
                    bool adj = false;
                    var fit = dragTrack == null ? snapped : dragTrack.FitMove(Selected, dragClipStart, snapped, out adj);
                    Selected.Start = Math.Max(0, fit);
                    if (want < 0 && !dragHitZero)
                    {
                        dragHitZero = true;
                        Status?.Invoke("已经到时间线开头，整段平移时长不变");
                    }
                    else if (adj && !dragHitNeighbor)
                    {
                        dragHitNeighbor = true;
                        Status?.Invoke("和同轨的片段挨着了，一条轨道只放一段，要叠画面请另开轨道");
                    }
                }
                else if (dragMode == 1)
                {
                    // 拖左边缘：向左拉长、向右缩短都要支持。
                    // 两个硬约束——Start 不能小于 0，In 不能小于 0（否则会拉到素材开头之前）；
                    // 再一个是不能压到同轨左边那个片段，顶住为止。
                    var newStart = SnapValue(Math.Max(0, t), Selected);
                    bool hitN = false;
                    if (dragTrack != null) newStart = dragTrack.FitStartLeft(Selected, dragClipStart, newStart, out hitN);
                    if (Selected.Kind == ClipKind.Sequence)
                    {
                        // 复合片段：往左拖超过入点就不再钳死，改成降速补齐（内容铺满这一段）
                        SeqRenderer.StretchLeft(Ctx, Selected, newStart,
                            dragClipStart, dragClipDur, dragClipIn, dragClipSpeed);
                    }
                    else
                    {
                        var delta = newStart - dragClipStart;
                        var sp = Math.Max(0.1, Selected.Speed);
                        var maxLeft = Math.Min(dragClipIn / sp, dragClipStart); // 可为正数
                        if (delta < -maxLeft) delta = -maxLeft;
                        if (dragClipDur - delta < 0.1) delta = dragClipDur - 0.1;
                        Selected.Start = Math.Max(0, dragClipStart + delta);
                        Selected.In = Math.Max(0, dragClipIn + delta * sp);
                        Selected.Duration = Math.Max(0.1, dragClipDur - delta);
                    }
                    if (hitN && !dragHitNeighbor)
                    {
                        dragHitNeighbor = true;
                        Status?.Invoke("左边挨着同轨的片段了，再往左会压上去");
                    }
                }
                else if (dragMode == 2)
                {
                    var end = Math.Max(Selected.Start + 0.1, SnapValue(t, Selected));
                    var nd = end - Selected.Start;
                    bool hitN = false;
                    if (dragTrack != null) nd = dragTrack.FitDurationRight(Selected, nd, out hitN);
                    if (Selected.Kind == ClipKind.Sequence)
                        // 复合片段拖长拖短 = 按比例变速，内容始终铺满这一段，不会黑尾也不会截断
                        SeqRenderer.StretchTo(Ctx, Selected, nd);
                    else
                    {
                        // 不能拉过素材本身剩下的长度，否则尾部会冻在最后一帧
                        var cap = MaterialCap(Selected);
                        if (cap > 0 && nd > cap) nd = cap;
                        Selected.Duration = Math.Max(0.1, nd);
                    }
                    if (hitN && !dragHitNeighbor)
                    {
                        dragHitNeighbor = true;
                        Status?.Invoke("右边挨着同轨的片段了，拖长顶住到这里为止");
                    }
                }
                Changed?.Invoke();
                InvalidateVisual();
                return;
            }
            if (dragging && dragMode == 3)
            {
                Playhead = TimeAt(p.X);
                SeekRequested?.Invoke(Playhead);
                InvalidateVisual();
                return;
            }
            if (p.Y > RulerH && p.X > HeaderW)
            {
                var track = TrackAt(p);
                if (track != null)
                {
                    int mode;
                    var clip = ClipAt(track, TimeAt(p.X), out mode);
                    Cursor = clip == null ? Cursors.Arrow : (mode == 1 || mode == 2 ? Cursors.SizeWE : Cursors.SizeAll);
                    return;
                }
            }
            Cursor = Cursors.Arrow;
        }

        /// <summary>素材还允许拖多长；图片和文字不限，返回 0 表示不限制。</summary>
        double MaterialCap(Clip c)
        {
            if (c == null || c.Kind == ClipKind.Image || c.Kind == ClipKind.Text) return 0;
            var m = Ctx?.FindMaterial(c.MaterialId);
            if (m == null || m.Duration <= 0) return 0;
            return Math.Max(0.1, (m.Duration - c.In) / Math.Max(0.1, c.Speed));
        }

        double SnapValue(double t, Clip except)
        {
            if (Doc == null) return Math.Max(0, t);
            const double tolPx = 8;
            var candidates = new List<double> { 0, Playhead };
            foreach (var track in Doc.Tracks)
                foreach (var c in track.Clips)
                {
                    if (ReferenceEquals(c, except)) continue;
                    candidates.Add(c.Start); candidates.Add(c.End);
                }
            double best = t;
            double bestDist = tolPx / Math.Max(1, Pps);
            foreach (var c in candidates)
            {
                var d = Math.Abs(c - t);
                if (d < bestDist) { bestDist = d; best = c; }
            }
            return Math.Max(0, best);
        }

        double SnapTime(double t, Clip c) => SnapValue(t, c);

        protected override void OnMouseUp(MouseButtonEventArgs e)
        {
            if (dragging) { dragging = false; ReleaseMouseCapture(); Changed?.Invoke(); }
        }

        protected override void OnMouseWheel(MouseWheelEventArgs e)
        {
            if (Keyboard.Modifiers == ModifierKeys.Control)
            {
                var pos = e.GetPosition(this);
                var tAt = TimeAt(pos.X);
                Pps = Math.Max(16, Math.Min(420, Pps * (e.Delta > 0 ? 1.2 : 0.83)));
                ScrollX = Math.Max(0, tAt * Pps - (pos.X - HeaderW));
            }
            else
            {
                ScrollX = Math.Max(0, ScrollX - e.Delta * 0.5);
            }
            InvalidateVisual();
            e.Handled = true;
        }

        public void SetPlayhead(double t)
        {
            Playhead = t;
            var viewEnd = (ScrollX + ActualWidth - HeaderW) / Pps;
            if (t > viewEnd - 0.5) ScrollX = Math.Max(0, t * Pps - (ActualWidth - HeaderW) * 0.6);
            else if (t * Pps < ScrollX) ScrollX = Math.Max(0, t * Pps - 40);
            InvalidateVisual();
        }

        public void ZoomFit()
        {
            var len = Doc?.Length ?? 0;
            if (len > 1 && ActualWidth > 200)
                Pps = Math.Max(16, Math.Min(420, (ActualWidth - HeaderW - 40) / len));
            ScrollX = 0;
            InvalidateVisual();
        }

        void HandleDragOver(object sender, DragEventArgs e)
        {
            if (e.Data.GetDataPresent("QuiddreMedia")) { e.Effects = DragDropEffects.Copy; e.Handled = true; }
        }

        void HandleDrop(object sender, DragEventArgs e)
        {
            var item = e.Data.GetData("QuiddreMedia") as MediaItem;
            if (item == null) return;
            var p = e.GetPosition(this);
            MediaDropped?.Invoke(item, Math.Max(0, TimeAt(p.X)));
            e.Handled = true;
        }
    }
}
