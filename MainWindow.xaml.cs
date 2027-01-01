using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;

namespace Quiddre
{
    public partial class MainWindow : Window
    {
        ProjectContext _ctx;
        PreviewController _preview;
        Clip _selected;
        readonly Stack<string> _undo = new Stack<string>();
        System.Windows.Threading.DispatcherTimer _saveTimer;
        System.Windows.Threading.DispatcherTimer _previewTimer;
        DateTime _lastUndoPush = DateTime.MinValue;
        Point _dragStart;
        bool _suppressUndo;

        public MainWindow()
        {
            InitializeComponent();
            try { Icon = new System.Windows.Media.Imaging.BitmapImage(new Uri("pack://application:,,,/assets/quiddre-q.png")); } catch { }
            Loaded += OnLoaded;
            Closing += (s, e) => { try { _ctx?.Save(); _ctx?.FlushArchive(true); } catch { } };
        }

        void OnLoaded(object sender, RoutedEventArgs e)
        {
            _saveTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1.2) };
            _saveTimer.Tick += (s, a) => { _saveTimer.Stop(); try { _ctx.Save(); } catch { } Status("已保存"); };

            // 改参数时不该每一帧都重新编码预览，攒 260ms 再刷一次
            _previewTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(260) };
            _previewTimer.Tick += (s, a) => { _previewTimer.Stop(); try { _preview?.Invalidate(); } catch { } };

            _inboxTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
            _inboxTimer.Tick += (s, a) => PollInbox();
            _inboxTimer.Start();

            Timeline.SeekRequested += t => { if (_preview != null) _preview.Seek(t); };
            Timeline.SelectionChanged += c => { _selected = c; BuildProps(c); };
        Timeline.SeqOpenRequested += c => EnterSeq(c.SeqId);
            Timeline.Changed += () => MarkDirty(false);
            Timeline.MediaDropped += (item, t) => AddClip(item, t);
            Timeline.Status += s => Status(s);

            FfmpegLabel.Text = Ffmpeg.Exe;
            if (!Ffmpeg.Available()) Status("未找到 FFmpeg，请在设置里指定路径");

            var last = Settings.Current.LastProject;
            if (Qvd.IsQvd(last))
            {
                try { LoadProject(ProjectContext.OpenArchive(last)); return; } catch { }
            }
            if (last != null && Directory.Exists(last) && File.Exists(Path.Combine(last, "project.json")))
            {
                try { LoadProject(ProjectContext.Open(last)); return; } catch { }
            }
            LoadProject(NewProject());
        }

        System.Windows.Threading.DispatcherTimer _inboxTimer;

        /// <summary>交接打开留个痕，出问题能从文件里看出是哪一步炸的。</summary>
        static void HandoffLog(string msg)
        {
            try
            {
                var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Quiddre Video");
                Directory.CreateDirectory(dir);
                File.AppendAllText(Path.Combine(dir, "handoff.log"), $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {msg}\n");
            }
            catch { }
        }

        /// <summary>
        /// 每隔一会儿看一眼：是不是有别的进程（用户又双击了一个 .qvd）让我们打开工程。
        /// 只取 "gui" 那类交接，网页版的交接归 --serve 那份自己接，双方不抢。
        /// </summary>
        void PollInbox()
        {
            string path;
            try { path = Handoff.Take("gui"); } catch { return; }
            if (string.IsNullOrWhiteSpace(path)) return;
            try
            {
                if (Qvd.IsQvd(path) && File.Exists(path)) LoadProject(ProjectContext.OpenArchive(path));
                else if (Directory.Exists(path) && File.Exists(Path.Combine(path, "project.json"))) LoadProject(ProjectContext.Open(path));
                else { HandoffLog("跳过，路径不在了：" + path); Status("要打开的工程已经不在了：" + path); return; }
                HandoffLog("已接管：" + path + " → 工作区 " + _ctx.Root + " / 工程 " + _ctx.Project.Name);
                Status("已接管打开：" + Path.GetFileName(path.TrimEnd('\\', '/')));
                if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
                Activate();
                var top = Topmost; Topmost = true; Topmost = top;   // 把窗口顶到最前
            }
            catch (Exception ex) { HandoffLog("失败 " + path + " → " + ex); Status("接管打开失败：" + ex.Message); }
        }

        ProjectContext NewProject()
        {
            var baseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Quiddre Projects");
            var name = "我的项目";
            var root = Path.Combine(baseDir, name + ".qvid");
            var i = 2;
            while (File.Exists(Path.Combine(root, "project.json")))
            {
                root = Path.Combine(baseDir, $"{name} {i}.qvid");
                i++;
            }
            var ctx = ProjectContext.Create(root, name, 1920, 1080, 30);
            Settings.Current.LastProject = root;
            Settings.Save();
            return ctx;
        }

        void LoadProject(ProjectContext ctx)
        {
            _ctx = ctx;
            _selected = null;
            _undo.Clear();
            // 记住的是 .qvd 包本身，不是解出来的工作区，否则下次启动打开的是临时目录
            Settings.Current.LastProject = ctx.ArchivePath ?? ctx.Root;
            Settings.Save();
            Timeline.Doc = ctx.Timeline;
            Timeline.Ctx = ctx;
            Timeline.ThumbOf = c => ctx.Materials.FirstOrDefault(m => m.Id == c.MaterialId)?.Thumb;
            Timeline.Selected = null;
            Timeline.Playhead = 0;
            MediaList.ItemsSource = ctx.Materials;
            RefreshMediaCount();

            // 2.5.0：素材丢了先在工程附近自动找一遍。只认"文件名 + 大小都对上"的，
            // 光靠同名凑上的留给人工确认——自动把素材接到错的片上，比缺着更麻烦。
            int autoFixed = 0;
            try
            {
                if (ctx.Materials.Any(m => m.Missing))
                {
                    var plan = MediaRelink.ScanNearby(ctx);
                    var sure = new RelinkPlan();
                    foreach (var h in plan.Hits.Where(h => h.SizeMatched)) sure.Hits.Add(h);
                    if (sure.Hits.Count > 0)
                    {
                        autoFixed = MediaRelink.Apply(ctx, sure, true);
                        MediaList.Items.Refresh();
                        RefreshMediaCount();
                    }
                }
            }
            catch { }
            ResetTabs();
            Title = "Quiddre Video — " + ctx.Project.Name;

            _preview = new PreviewController(PlayerSurface, ctx);
            _preview.Volume = VolumeSlider.Value;
            _preview.PlayheadChanged += t =>
            {
                TimeLabel.Text = Timeline.TimeText(t) + " / " + Timeline.TimeText(ctx.Timeline.Length);
                Timeline.SetPlayhead(t);
                BtnPlay.Content = _preview.IsPlaying ? "暂停" : "播放";
                PreviewHint.Visibility = ctx.Timeline.Length > 0.1 ? Visibility.Collapsed : Visibility.Visible;
            };
            _preview.BusyChanged += (busy, msg) =>
            {
                BusyPanel.Visibility = busy && !(_preview?.IsPlaying ?? false) ? Visibility.Visible : Visibility.Collapsed;
                if (msg != null) BusyText.Text = msg;
                if (busy) Status(msg ?? "渲染中");
            };
            _preview.Error += m => Status("预览失败：" + m);
            _preview.Prewarm();
            ctx.CleanCache(Settings.Current.CacheDays);
            Timeline.ZoomFit();
            BuildProps(null);
            UpdateTimelineInfo();
            var lost = ctx.Materials.Count(m => m.Missing);
            // 打开工程后要立刻按时间线长度重算这行提示，否则它会一直压在预览画面上
            PreviewHint.Visibility = ctx.Timeline.Length > 0.1 && lost == 0 ? Visibility.Collapsed : Visibility.Visible;
            if (lost > 0)
                PreviewHint.Text = $"{lost} 个素材文件已经不在了，预览和导出都会是黑的。\n右键素材库 →「按文件夹批量重新定位」把它们找回来。";
            var autoNote = autoFixed > 0 ? $"（已在工程附近自动找回 {autoFixed} 个）" : "";
            Status(lost > 0
                ? $"项目已载入：{ctx.Root}　⚠ {lost} 个素材文件已丢失{autoNote}"
                : "项目已载入：" + ctx.Root + autoNote);
            BtnPlay.Content = "播放";
            RefreshCrumb();
            ReportOverlaps();
        }

        string _overlapKey;

        /// <summary>
        /// 报一下工程里已经存在的同轨重叠。只报不改：那是用户自己剪过的位置，一打开就被挪走比叠着还气人。
        /// 一条轨道同一时刻只放一个片段，重叠处后放的那段会盖住前一段，看着就像画面突然切了。
        /// </summary>
        void ReportOverlaps()
        {
            var ctx = _ctx;
            if (ctx == null) return;
            try
            {
                var n = 0;
                var here = 0;
                string where = null;
                var key = new System.Text.StringBuilder();
                void Scan(string id, TimelineDoc doc)
                {
                    if (doc?.Tracks == null) return;
                    foreach (var ov in doc.FindOverlaps())
                    {
                        if (n == 0)
                            where = (id == ProjectContext.MainTimelineId ? ov.trackName : doc.Name + " · " + ov.trackName)
                                    + " " + ov.b.Start.ToString("0.00") + "s 处";
                        n++;
                        if (id == ctx.CurrentTimelineId) here++;
                        key.Append(ov.a.Id).Append(ov.b.Id);
                    }
                }
                Scan(ProjectContext.MainTimelineId, ctx.Timeline);
                try
                {
                    foreach (var f in Directory.GetFiles(ctx.SeqDir, "*.json"))
                    {
                        var id = Path.GetFileNameWithoutExtension(f);
                        if (id.StartsWith("_") || id == ProjectContext.MainTimelineId || id == ctx.CurrentTimelineId) continue;
                        Scan(id, ctx.LoadTimeline(id));
                    }
                }
                catch { }
                var k = key.ToString();
                // 按钮只排当前这条时间线，所以在别的时间线里的重叠不亮按钮
                if (BtnTidy != null) BtnTidy.Visibility = here > 0 ? Visibility.Visible : Visibility.Collapsed;
                // 全部排开：只有别的时间线里也有重叠才亮，免得只有一个按钮时还多摆一个
                if (BtnTidyAll != null)
                    BtnTidyAll.Visibility = (n - here) > 0 ? Visibility.Visible : Visibility.Collapsed;
                if (k == _overlapKey) return;
                _overlapKey = k;
                if (n > 0)
                    Status($"注意：有 {n} 处同轨重叠（先是 {where}），后放的那段会盖住前一段。"
                           + (here > 0 ? $"要排开点右边的「排开此线重叠」，这条里占 {here} 处；" : "进到那条时间线里再排，")
                           + ((n - here) > 0 ? "别的复合时间线里还有，点「排开全部重叠」一次排完。" : "")
                           + "拖动时会顶住，旧位置不自动改。");
            }
            catch { }
        }

        /// <summary>
        /// 把当前这条时间线的同轨重叠排开——只动起点，时长、入点、速度都不碰。
        /// 打开工程时绝不自动跑（那会挪走人家剪好的位置），只有点这个按钮才动，而且撤销能退回。
        /// 只处理屏幕上这条：撤销栈按时间线存的，动了子时间线就撤不回来了。
        /// </summary>
        void OnTidyOverlaps(object sender, RoutedEventArgs e)
        {
            var ctx = _ctx;
            if (ctx?.Timeline == null) return;

            // 先干跑一遍：没重叠就什么都不做，别平白往撤销栈里塞一步
            var moved = ctx.Timeline.TidyOverlaps(false);
            if (moved.Count == 0)
            {
                var elsewhere = 0;
                try
                {
                    foreach (var f in Directory.GetFiles(ctx.SeqDir, "*.json"))
                    {
                        var id = Path.GetFileNameWithoutExtension(f);
                        if (id.StartsWith("_") || id == ProjectContext.MainTimelineId || id == ctx.CurrentTimelineId) continue;
                        var d = ctx.LoadTimeline(id);
                        if (d?.Tracks != null) elsewhere += d.FindOverlaps().Count;
                    }
                }
                catch { }
                Status(elsewhere > 0 ? "这条时间线没有重叠，重叠在别的时间线里，双击复合片段进去再排" : "没有同轨重叠，不用排");
                if (BtnTidy != null) BtnTidy.Visibility = Visibility.Collapsed;
                return;
            }

            PushUndo(true);
            _suppressUndo = true;
            try
            {
                ctx.Timeline.TidyOverlaps(true);
                ctx.Save();
                Timeline.Doc = ctx.Timeline;
                Timeline.Selected = null;
                _selected = null;
                Timeline.InvalidateVisual();
                BuildProps(null);
                MarkDirty();
                Status($"排开了 {moved.Count} 处同轨重叠（只挪起点，时长和入点没动），按撤销可退回");
            }
            finally { _suppressUndo = false; }
            _overlapKey = null;
            ReportOverlaps();
        }

        /// <summary>
        /// 主时间线加所有复合片段里的时间线，一次全排开。
        /// 2.4.8 的按钮只管屏幕上这条，重叠藏在复合片段里就得双击进去一条条点，
        /// 一个工程套三四层时根本点不完，所以给一个"全部"的入口。
        /// 一样只挪起点；撤销栈只覆盖主时间线这一步，子时间线是随文件存的。
        /// </summary>
        void OnTidyAllOverlaps(object sender, RoutedEventArgs e)
        {
            var ctx = _ctx;
            if (ctx?.Timeline == null) return;

            // 先干跑：全工程一处都没有就别往撤销栈里塞空步
            var planHere = ctx.Timeline.TidyOverlaps(false).Count;
            var planElse = 0;
            var lines = 0;
            var others = new List<(string id, TimelineDoc doc)>();
            try
            {
                foreach (var f in Directory.GetFiles(ctx.SeqDir, "*.json"))
                {
                    var id = Path.GetFileNameWithoutExtension(f);
                    if (id.StartsWith("_") || id == ProjectContext.MainTimelineId || id == ctx.CurrentTimelineId) continue;
                    var d = ctx.LoadTimeline(id);
                    if (d?.Tracks == null) continue;
                    var n = d.TidyOverlaps(false).Count;
                    if (n <= 0) continue;
                    planElse += n;
                    lines++;
                    others.Add((id, d));
                }
            }
            catch { }

            if (planHere + planElse == 0)
            {
                Status("全工程没有同轨重叠，不用排");
                ReportOverlaps();
                return;
            }

            PushUndo(true);
            _suppressUndo = true;
            try
            {
                var movedHere = planHere > 0 ? ctx.Timeline.TidyOverlaps(true).Count : 0;
                if (movedHere > 0)
                {
                    ctx.Save();
                    Timeline.Doc = ctx.Timeline;
                    Timeline.Selected = null;
                    _selected = null;
                    Timeline.InvalidateVisual();
                    BuildProps(null);
                    MarkDirty();
                }
                var movedElse = 0;
                foreach (var (_, doc) in others)
                {
                    var m = doc.TidyOverlaps(true);
                    if (m.Count == 0) continue;
                    ctx.SaveTimeline(doc);
                    movedElse += m.Count;
                }
                Status($"全工程排开 {movedHere + movedElse} 处重叠（主时间线 {movedHere} 处、{lines} 条复合时间线 {movedElse} 处），"
                       + "只挪起点，时长和入点没动；主时间线这步按撤销可退回");
            }
            finally { _suppressUndo = false; }
            _overlapKey = null;
            ReportOverlaps();
        }

        void RefreshMediaCount()
        {
            var list = (MediaList.ItemsSource as IEnumerable<MediaItem>) ?? _ctx?.Materials;
            if (list == null) { MediaCount.Text = "共 0 项"; return; }
            var all = list.ToList();
            var miss = all.Count(m => m.Missing);
            MediaCount.Text = miss > 0
                ? $"共 {all.Count} 项 · {miss} 项文件缺失"
                : $"共 {all.Count} 项";
        }

        // ── 左侧分类标签：媒体 / 音频 / 文字 / 特效 / 转场 / 滤镜 ──────────────
        string _tab = "media";

        void ResetTabs()
        {
            _tab = "media";
            foreach (var b in new[] { TabMedia, TabAudio, TabText, TabEffect, TabTrans, TabFilter })
            {
                bool on = b == TabMedia;
                b.Foreground = (Brush)FindResource(on ? "Accent" : "Muted");
                b.Background = on ? new SolidColorBrush(Color.FromRgb(0x3A, 0x33, 0x20)) : Brushes.Transparent;
            }
            ShowTab();
        }

        void OnTabClick(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn) return;
            _tab = btn.Tag as string ?? "media";
            foreach (var b in new[] { TabMedia, TabAudio, TabText, TabEffect, TabTrans, TabFilter })
            {
                bool on = b == btn;
                b.Foreground = (Brush)FindResource(on ? "Accent" : "Muted");
                b.Background = on ? new SolidColorBrush(Color.FromRgb(0x3A, 0x33, 0x20)) : Brushes.Transparent;
            }
            ShowTab();
        }

        void ShowTab()
        {
            bool isMedia = _tab == "media" || _tab == "audio";
            MediaList.Visibility = isMedia ? Visibility.Visible : Visibility.Collapsed;
            PresetList.Visibility = isMedia ? Visibility.Collapsed : Visibility.Visible;

            if (isMedia)
            {
                var src = _tab == "audio"
                    ? _ctx?.Materials.Where(m => m.Kind == ClipKind.Audio || m.HasAudio).ToList()
                    : _ctx?.Materials;
                // 素材表本身不实现变更通知（有的地方是 List），删完素材必须摘一次再挂回去才会刷新
                MediaList.ItemsSource = null;
                MediaList.ItemsSource = src;
                RefreshMediaCount();
                return;
            }

            PresetList.ItemsSource = _tab switch
            {
                "text" => Presets.Texts(),
                "effect" => Presets.Effects(),
                "trans" => Presets.Transitions(),
                _ => Presets.Filters()
            };
            MediaCount.Text = _tab switch
            {
                "text" => "点一项 → 加到文字轨",
                "effect" => "先选片段，再点应用",
                "trans" => "先选片段，转场在开头",
                _ => "先选片段，再点应用"
            };
        }

        void OnPresetItemClick(object sender, MouseButtonEventArgs e)
        {
            if (_ctx == null) return;
            if (sender is not ListBoxItem item) return;
            if (item.DataContext is not PresetEntry entry) return;
            switch (_tab)
            {
                case "text": AddTextPreset(entry); break;
                case "filter": ApplyFilter(entry); break;
                case "trans": ApplyTransition(entry); break;
                case "effect": ApplyEffect(entry); break;
            }
        }

        void AddTextPreset(PresetEntry entry)
        {
            PushUndo(true);
            var track = _ctx.Timeline.Tracks.FirstOrDefault(t => t.Type == TrackType.Text);
            if (track == null)
            {
                track = new Track { Type = TrackType.Text, Name = "文字" };
                _ctx.Timeline.Tracks.Add(track);
            }
            var s = (TextSpec)entry.Tag;
            var clip = new Clip
            {
                Kind = ClipKind.Text,
                Name = entry.Name,
                Start = Timeline.Playhead,
                Duration = 4,
                Text = new TextSpec
                {
                    Content = s.Content, FontSize = s.FontSize, Color = s.Color, X = s.X, Y = s.Y,
                    Shadow = s.Shadow, Border = s.Border, BorderColor = s.BorderColor,
                    BgColor = s.BgColor, BgPad = s.BgPad, Bold = s.Bold
                }
            };
            track.Clips.Add(clip);
            _ctx.Timeline.Normalize();
            _selected = clip;
            Timeline.Selected = clip;
            BuildProps(clip);
            MarkDirty();
            Status($"已加文字「{entry.Name}」，在右侧改成你要的字");
        }

        void ApplyFilter(PresetEntry entry)
        {
            var c = _selected;
            if (c == null) { Status("先在时间线上点一个片段"); return; }
            if (c.Kind == ClipKind.Audio) { Status("音频片段没有画面"); return; }
            PushUndo(true);
            c.ColorOr().Preset = (ColorPreset)entry.Tag;
            MarkDirty();
            BuildProps(c);
            Status($"已套用滤镜「{entry.Name}」");
        }

        void ApplyTransition(PresetEntry entry)
        {
            var c = _selected;
            if (c == null) { Status("先在时间线上点一个片段"); return; }
            PushUndo(true);
            var t = c.TransitionOr();
            t.Type = (TransitionType)entry.Tag;
            if (t.Duration <= 0.05) t.Duration = 0.5;
            MarkDirty();
            BuildProps(c);
            Status($"已加转场「{entry.Name}」");
        }

        void ApplyEffect(PresetEntry entry)
        {
            var c = _selected;
            if (c == null) { Status("先在时间线上点一个片段"); return; }
            PushUndo(true);
            if (entry.Tag is Action<Clip> act) act(c);
            MarkDirty();
            BuildProps(c);
            Status($"已应用「{entry.Name}」");
        }

        // ── 素材丢失后的重新定位 ──────────────────────────────────────
        static readonly string[] MediaExts = { ".mp4", ".mov", ".mkv", ".avi", ".webm", ".m4v", ".wmv",
            ".png", ".jpg", ".jpeg", ".bmp", ".webp", ".gif", ".mp3", ".wav", ".m4a", ".aac", ".flac" };

        void RelinkItem(MediaItem item, string newPath)
        {
            var thumb = Path.Combine(_ctx.ThumbDir, Guid.NewGuid().ToString("N") + ".jpg");
            var probe = Ffmpeg.ProbeMedia(newPath, thumb);
            item.Path = newPath;
            item.Name = string.IsNullOrWhiteSpace(probe.Name) ? Path.GetFileName(newPath) : probe.Name;
            if (probe.Duration > 0) item.Duration = probe.Duration;
            if (probe.Width > 0) { item.Width = probe.Width; item.Height = probe.Height; }
            if (probe.Fps > 0) item.Fps = probe.Fps;
            item.HasVideo = probe.HasVideo;
            item.HasAudio = probe.HasAudio;
            if (File.Exists(probe.Thumb)) item.Thumb = probe.Thumb;
        }

        void OnRelinkOne(object sender, RoutedEventArgs e)
        {
            if (_ctx == null) return;
            if (MediaList.SelectedItem is not MediaItem item) { Status("先在列表里点中一个素材"); return; }
            var dlg = new OpenFileDialog
            {
                Title = "找到这个素材的新位置",
                Filter = "媒体文件|*.mp4;*.mov;*.mkv;*.avi;*.webm;*.m4v;*.png;*.jpg;*.jpeg;*.bmp;*.webp;*.mp3;*.wav;*.m4a;*.aac|所有文件|*.*"
            };
            if (dlg.ShowDialog() != true) return;
            RelinkItem(item, dlg.FileName);
            MediaList.Items.Refresh();
            RefreshMediaCount();
            _ctx.Save();
            Status($"已重新定位：{item.Name}");
        }

        void OnRelinkFolder(object sender, RoutedEventArgs e)
        {
            if (_ctx == null) return;
            var dlg = new OpenFolderDialog { Title = "选择素材所在的文件夹（按文件名 + 大小匹配）" };
            if (dlg.ShowDialog() != true) return;

            // 2.5.0：改走共用核心。同名文件有好几份、大小又都对不上的，报歧义不瞎认。
            RelinkPlan plan;
            try { plan = MediaRelink.Scan(_ctx, new[] { dlg.FolderName }); }
            catch (Exception ex) { MessageBox.Show(this, "读取文件夹失败：" + ex.Message); return; }

            int ok = MediaRelink.Apply(_ctx, plan, true);
            MediaList.Items.Refresh();
            RefreshMediaCount();
            _ctx.Save();
            var msg = $"批量重新定位：成功 {ok} 个";
            if (plan.Ambiguous.Count > 0) msg += $"，{plan.Ambiguous.Count} 个同名文件有好几份、大小也对不上，没敢自动认";
            if (plan.NotFound.Count > 0) msg += $"，{plan.NotFound.Count} 个连同名文件都没有";
            Status(msg);
            if (plan.Ambiguous.Count > 0)
            {
                var names = string.Join("、", plan.Ambiguous.Take(6).Select(a => a.Name));
                MessageBox.Show(this, $"这些素材在文件夹里有多份同名文件，大小又和工程里记的对不上，所以没自动接：\n\n{names}\n\n" +
                    "可以在素材库右键用「重新定位这一个…」逐个指定。", "同名多份，没敢认");
            }
        }

        void OnRemoveMedia(object sender, RoutedEventArgs e)
        {
            if (_ctx == null) return;
            if (MediaList.SelectedItem is not MediaItem item) { Status("先在列表里点中一个素材"); return; }
            int used = _ctx.Timeline.Tracks.SelectMany(t => t.Clips).Count(c => c.MaterialId == item.Id);
            if (used > 0 && MessageBox.Show(this, $"这个素材在时间线上用了 {used} 次，移除后那些片段会变空白。继续？",
                "移除素材", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            _ctx.Materials.Remove(item);
            _ctx.ArchiveStructDirty = true;   // 包里的素材表要跟着重写
            ShowTab();
            _ctx.Save();
            Status("已从项目移除素材");
        }

        void Status(string msg) => StatusText.Text = msg;

        /// <summary>
        /// 时间线变更后的统一入口。这里绝对不能重建属性面板 ——
        /// 属性面板里的滑块回调会反过来调 MarkDirty，一重建就是无限递归，界面会跳死。
        /// </summary>
        void MarkDirty(bool refreshPreview = true)
        {
            UpdateTimelineInfo();
            _ctx?.Timeline?.Normalize();
            _saveTimer?.Stop();
            _saveTimer?.Start();
            Timeline.InvalidateVisual();
            PreviewHint.Visibility = _ctx.Timeline.Length > 0.1 ? Visibility.Collapsed : Visibility.Visible;
            if (refreshPreview) { _previewTimer?.Stop(); _previewTimer?.Start(); }
        }

        void UpdateTimelineInfo()
        {
            var len = _ctx?.Timeline?.Length ?? 0;
            TimelineInfo.Text = $"时长 {Timeline.TimeText(len)}   片段 {_ctx?.Timeline?.Tracks.Sum(t => t.Clips.Count) ?? 0}";
        }

        void PushUndo(bool force = false)
        {
            if (_ctx == null || _suppressUndo) return;
            if (!force && (DateTime.Now - _lastUndoPush).TotalMilliseconds < 600) return;
            _lastUndoPush = DateTime.Now;
            _undo.Push(JsonSerializer.Serialize(_ctx.Timeline));
            while (_undo.Count > 60) { var arr = _undo.ToArray(); _undo.Clear(); foreach (var x in arr.Take(59).Reverse()) _undo.Push(x); }
            BtnUndo.IsEnabled = _undo.Count > 0;
        }

        void OnUndo(object sender, RoutedEventArgs e)
        {
            if (_undo.Count == 0) return;
            var json = _undo.Pop();
            var doc = JsonSerializer.Deserialize<TimelineDoc>(json);
            _suppressUndo = true;
            _ctx.Timeline = doc;
            Timeline.Doc = doc;
            Timeline.Selected = null;
            _selected = null;
            BuildProps(null);
            BtnUndo.IsEnabled = _undo.Count > 0;
            MarkDirty();
            _suppressUndo = false;
            Status("已撤销");
        }

        // ---------- 项目 ----------

        /// <summary>画布比例。之前画布写死 1920×1080，竖屏素材进来只能缩成中间一条、两边全黑，且事后改不了。
        /// 进了复合片段之后改的是子时间线自己的画布，主时间线的画布不受影响（它会把子画面等比缩放居中）。</summary>
        void OnCanvasMenu(object sender, RoutedEventArgs e)
        {
            if (_ctx == null) { Status("先打开一个项目"); return; }
            var inSub = _ctx.CurrentTimelineId != ProjectContext.MainTimelineId;
            var menu = new ContextMenu();
            void Add(string title, int w, int h)
            {
                var mi = new MenuItem { Header = $"{title}   {w}×{h}", IsChecked = _ctx.Timeline.Width == w && _ctx.Timeline.Height == h };
                mi.Click += (s, ev) => SetCanvas(w, h);
                menu.Items.Add(mi);
            }
            if (inSub)
                menu.Items.Add(new MenuItem { Header = "子画布（只影响这条复合片段）", IsEnabled = false });
            Add("竖屏 9:16", 1080, 1920);
            Add("竖屏 4:5", 1080, 1350);
            Add("方形 1:1", 1080, 1080);
            Add("横屏 16:9", 1920, 1080);
            Add("横屏 4:3", 1440, 1080);
            menu.PlacementTarget = (Button)sender;
            menu.IsOpen = true;
        }

        void SetCanvas(int w, int h)
        {
            if (_ctx == null) return;
            if (_ctx.Timeline.Width == w && _ctx.Timeline.Height == h) return;
            var inSub = _ctx.CurrentTimelineId != ProjectContext.MainTimelineId;
            _ctx.Timeline.Width = w;
            _ctx.Timeline.Height = h;
            // 工程画布只在主时间线里跟着改；在子时间线里改的是它自己那份，工程的宽高原样保留
            if (!inSub)
            {
                _ctx.Project.Width = w;
                _ctx.Project.Height = h;
            }
            _ctx.Save();
            Timeline.InvalidateVisual();
            if (_preview != null) _preview.Invalidate();
            Status(inSub ? $"子画布已改为 {w}×{h}，主时间线里按等比缩放居中" : $"画布已改为 {w}×{h}");
        }

        void OnNewProject(object sender, RoutedEventArgs e)
        {
            var dlg = new TextInputDialog("新建项目", "项目名称", "未命名项目") { Owner = this };
            if (dlg.ShowDialog() != true) return;
            var baseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Quiddre Projects");
            var root = Path.Combine(baseDir, dlg.Value.Trim() + ".qvid");
            if (File.Exists(Path.Combine(root, "project.json"))
                && MessageBox.Show(this, "同名项目已存在，是否覆盖？", "Quiddre Video", MessageBoxButton.YesNo) != MessageBoxResult.Yes)
                return;
            var ctx = ProjectContext.Create(root, dlg.Value.Trim(), 1920, 1080, 30);
            Settings.Current.LastProject = root;
            Settings.Save();
            LoadProject(ctx);
        }

        void OnOpenProject(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog
            {
                Title = "打开工程",
                Filter = "Quiddre 工程 (*.qvd)|*.qvd|旧版工程 (project.json)|project.json|全部文件 (*.*)|*.*"
            };
            if (dlg.ShowDialog() != true) return;
            try
            {
                ProjectContext ctx;
                if (dlg.FileName.EndsWith(Qvd.Ext, StringComparison.OrdinalIgnoreCase))
                    ctx = ProjectContext.OpenArchive(dlg.FileName);
                else
                    ctx = ProjectContext.Open(Path.GetDirectoryName(dlg.FileName));
                Settings.Current.LastProject = ctx.ArchivePath ?? ctx.Root;
                Settings.Save();
                LoadProject(ctx);
            }
            catch (Exception ex) { MessageBox.Show(this, "打开失败：" + ex.Message); }
        }

        /// <summary>
        /// 2.5.1 素材收纳：把素材收进工程自己的 media 目录，路径改成工程内位置。
        /// 收完整个工程目录拷到另一台电脑就能直接打开，不用再靠"素材找回"。
        /// </summary>
        void OnCollectMedia(object sender, RoutedEventArgs e)
        {
            if (_ctx == null) return;
            CollectPlan plan;
            try { plan = MediaCollect.Scan(_ctx); }
            catch (Exception ex) { MessageBox.Show(this, "读素材失败：" + ex.Message); return; }

            if (plan.Items.Count == 0)
            {
                var tip = plan.Missing.Count > 0
                    ? $"没有可收纳的素材：{plan.Missing.Count} 个素材的原文件已经不在了，先右键素材库用「按文件夹批量重新定位」把它们找回来。"
                    : $"素材都已经在工程目录里了（{plan.Already.Count} 个），这个工程拷走就能打开。";
                MessageBox.Show(this, tip, "收纳素材");
                return;
            }

            var mb = SizeText(plan.Bytes);
            var ask = $"要把 {plan.Items.Count} 个素材收进工程目录吗？合计 {mb}。\n\n" +
                      $"是：复制一份进去（原文件留在原地，多占 {mb}）\n" +
                      "否：搬进去（原位置的文件会被删除）\n" +
                      "取消：什么都不做\n\n" +
                      (plan.Missing.Count > 0 ? $"另外还有 {plan.Missing.Count} 个素材原文件已经不在了，这次收不了。\n" : "") +
                      $"收纳后工程目录：{_ctx.MediaDir}";
            var r = MessageBox.Show(this, ask, "收纳素材", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (r == MessageBoxResult.Cancel) return;
            var move = r == MessageBoxResult.No;

            Mouse.OverrideCursor = Cursors.Wait;
            int done;
            try { done = MediaCollect.Run(_ctx, plan, move); }
            catch (Exception ex) { Mouse.OverrideCursor = null; MessageBox.Show(this, "收纳失败：" + ex.Message); return; }
            Mouse.OverrideCursor = null;

            MediaList.Items.Refresh();
            RefreshMediaCount();
            _ctx.Save();
            var got = SizeText(plan.MovedBytes);
            Status($"收纳素材：{done} 个已收进 media/（{got}，{(move ? "搬移" : "复制")}）" +
                   (plan.Missing.Count > 0 ? $"，{plan.Missing.Count} 个原文件缺失没收" : ""));
            BuildProps(_selected);
        }

        /// <summary>体积说人话：不到 1 MB 就别写成 0.0 MB。</summary>
        static string SizeText(long bytes)        {
            if (bytes < 1024) return $"{bytes} B";
            if (bytes < 1024L * 1024) return $"{bytes / 1024.0:F0} KB";
            if (bytes < 1024L * 1024 * 1024) return $"{bytes / 1024.0 / 1024.0:F1} MB";
            return $"{bytes / 1024.0 / 1024.0 / 1024.0:F2} GB";
        }

        /// <summary>自检里用：文件在外部路径上的只清列表、不省盘，别写成 0 B。</summary>
        static string BytesNote(long bytes) => bytes > 0 ? SizeText(bytes) : "文件在外部，只清列表不省盘";

        /// <summary>2.5.2 自检瘦身：列出没用到 / 重复 / media 里没人认的，确认后再删。</summary>
        void OnAuditMedia(object sender, RoutedEventArgs e)
        {
            if (_ctx == null) return;
            AuditPlan plan;
            try { plan = MediaAudit.Scan(_ctx); }
            catch (Exception ex) { MessageBox.Show(this, "自检失败：" + ex.Message, "自检瘦身"); return; }

            if (plan.Clean)
            {
                MessageBox.Show(this, "工程很干净：没有多余的素材，media 里也没有没人认的文件。", "自检瘦身");
                return;
            }

            var parts = new List<string>();
            if (plan.Unused > 0) parts.Add($"没被时间线用到 {plan.Unused} 个（{BytesNote(plan.UnusedBytes)}）");
            if (plan.Dup > 0) parts.Add($"和另一份一模一样 {plan.Dup} 个（{BytesNote(plan.DupBytes)}）");
            if (plan.Orphan > 0) parts.Add($"media 里没人认 {plan.Orphan} 个（{SizeText(plan.OrphanBytes)}）");
            var names = string.Join("、", plan.Items.Take(6).Select(i => i.Name));
            var ask = "自检结果：\n" + string.Join("\n", parts.Select(p => "· " + p)) + "\n\n" +
                      $"合计能省 {SizeText(plan.FreedBytes)}。举例：{names}" + (plan.Count > 6 ? "…" : "") + "\n\n" +
                      "是：全部清理（默认保留在用的一份，只删多余的）\n" +
                      "否：只清 media/ 里没人认的散文件（素材表一条不动）\n" +
                      "取消：什么都不做";
            var r = MessageBox.Show(this, ask, "自检瘦身", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (r == MessageBoxResult.Cancel) return;

            AuditResult res;
            Mouse.OverrideCursor = Cursors.Wait;
            try
            {
                res = r == MessageBoxResult.Yes
                    ? MediaAudit.Run(_ctx, plan, true, true, true)
                    : MediaAudit.Run(_ctx, plan, false, false, true);
            }
            catch (Exception ex) { Mouse.OverrideCursor = null; MessageBox.Show(this, "瘦身失败：" + ex.Message, "自检瘦身"); return; }
            Mouse.OverrideCursor = null;

            ShowTab();
            RefreshMediaCount();
            _ctx.Save();
            Status($"自检瘦身：摘掉 {res.Removed} 条素材、删了 {res.FilesDeleted} 个文件，省出 {SizeText(res.FreedBytes)}");
            BuildProps(_selected);
        }

        /// <summary>把当前工程（不管它来自文件夹还是 .qvd）另存成一个内嵌素材的单文件。</summary>
        void OnPackArchive(object sender, RoutedEventArgs e)
        {
            if (_ctx == null) return;
            // 先算一下要塞进去多少：素材大的工程打出来会很大，打之前得让人心里有数
            long bytes = 0; int n = 0;
            foreach (var m in _ctx.Materials)
            {
                if (string.IsNullOrWhiteSpace(m.Path) || m.Missing) continue;
                try { bytes += new FileInfo(m.Path).Length; n++; } catch { }
            }
            var est = SizeText(bytes);
            if (n == 0)
            {
                MessageBox.Show(this, "这个工程还没有能装进包里的素材（或者原文件都不在了）。", "打包成单文件");
                return;
            }
            var go = MessageBox.Show(this,
                $"会把 {n} 个素材一起装进 .qvd，素材合计 {est}，打好之后大概也是这个体积。\n\n" +
                "素材都在别的盘、体积又大的话，也可以先用顶栏「收纳素材」收进工程目录，再整个目录拷走。\n\n继续打包吗？",
                "打包成单文件", MessageBoxButton.OKCancel, MessageBoxImage.Information);
            if (go != MessageBoxResult.OK) return;
            var sfd = new SaveFileDialog
            {
                Title = "打包成单文件（素材一起装进去）",
                Filter = "Quiddre Video 工程 (*.qvd)|*.qvd",
                FileName = _ctx.Project.Name + Qvd.Ext,
                InitialDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Quiddre Projects")
            };
            if (sfd.ShowDialog() != true) return;
            try
            {
                _ctx.Save();
                Qvd.Pack(_ctx.Root, sfd.FileName, new Qvd.PackOptions
                {
                    EmbedMedia = true,
                    Name = _ctx.Project.Name,
                    Width = _ctx.Timeline.Width,
                    Height = _ctx.Timeline.Height,
                    Fps = _ctx.Timeline.Fps,
                    Duration = _ctx.TimelineLength()
                });
                Status($"已打包：{Path.GetFileName(sfd.FileName)}（{new FileInfo(sfd.FileName).Length / 1024 / 1024.0:F1} MB）");
            }
            catch (Exception ex) { MessageBox.Show(this, "打包失败：" + ex.Message); }
        }

        // ---------- 素材 ----------
        void OnImport(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog
            {
                Title = "导入素材",
                Multiselect = true,
                Filter = "媒体文件|*.mp4;*.mov;*.mkv;*.avi;*.webm;*.m4v;*.mp3;*.wav;*.m4a;*.aac;*.flac;*.png;*.jpg;*.jpeg;*.bmp;*.webp;*.gif|所有文件|*.*"
            };
            if (dlg.ShowDialog() != true) return;
            ImportFiles(dlg.FileNames);
        }

        void ImportFiles(IEnumerable<string> files)
        {
            var list = files.ToList();
            var wasEmpty = _ctx.Timeline.Tracks.Sum(t => t.Clips.Count) == 0;
            Status($"正在解析 {list.Count} 个素材…");
            Mouse.OverrideCursor = Cursors.Wait;
            try
            {
                foreach (var f in list)
                {
                    try { _ctx.Import(f); }
                    catch (Exception) { Status("导入失败：" + Path.GetFileName(f)); }
                }
            }
            finally { Mouse.OverrideCursor = null; }

            // 空项目导入竖屏素材时自动把画布切成竖屏：否则画面只占中间一条，两边全黑，
            // 而画布以前是写死的 1920×1080，用户还改不了。
            if (wasEmpty)
            {
                var first = _ctx.Materials.FirstOrDefault(m => m.Width > 0 && m.Height > 0 && !m.Missing);
                if (first != null)
                {
                    var portrait = first.Height > first.Width;
                    var sq = Math.Abs((double)first.Height / Math.Max(1, first.Width) - 1) < 0.08;
                    var curIsWide = _ctx.Timeline.Width >= _ctx.Timeline.Height;
                    if (portrait && curIsWide) SetCanvas(1080, 1920);
                    else if (sq && curIsWide) SetCanvas(1080, 1080);
                }
            }

            MediaList.ItemsSource = null;
            MediaList.ItemsSource = _ctx.Materials;
            RefreshMediaCount();
            Status($"已导入 {list.Count} 个素材");
        }

        void OnMediaMouseDown(object sender, MouseButtonEventArgs e)
        {
            _dragStart = e.GetPosition(this);
        }

        void OnMediaDragStart(object sender, MouseEventArgs e)
        {
            if (e.LeftButton != MouseButtonState.Pressed) return;
            if (MediaList.SelectedItem is not MediaItem item) return;
            var p = e.GetPosition(this);
            if ((p - _dragStart).Length < 12) return;
            var data = new DataObject("QuiddreMedia", item);
            DragDrop.DoDragDrop(MediaList, data, DragDropEffects.Copy);
        }

        void OnMediaDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (MediaList.SelectedItem is not MediaItem item) return;
            Track track;
            if (item.Kind == ClipKind.Audio)
                track = _ctx.Timeline.Tracks.FirstOrDefault(t => t.Type == TrackType.Audio)
                        ?? _ctx.Timeline.Tracks.LastOrDefault();
            else
                track = _ctx.Timeline.Tracks.Where(t => t.Type == TrackType.Video).OrderBy(t => t.Length).FirstOrDefault()
                        ?? _ctx.Timeline.Tracks.LastOrDefault();
            if (track == null) return;
            AddClip(item, track.Length);
        }

        void AddClip(MediaItem item, double at)
        {
            if (_ctx == null) return;
            PushUndo(true);
            Track track;
            if (item.Kind == ClipKind.Audio)
                track = _ctx.Timeline.Tracks.FirstOrDefault(t => t.Type == TrackType.Audio) ?? _ctx.Timeline.Tracks.Last();
            else if (item.Kind == ClipKind.Text)
                track = _ctx.Timeline.Tracks.FirstOrDefault(t => t.Type == TrackType.Text) ?? _ctx.Timeline.Tracks.Last();
            else
            {
                var vids = _ctx.Timeline.Tracks.Where(t => t.Type == TrackType.Video).ToList();
                // 找一条该位置没被占用的视频轨，都占用了就退到最上层那条
                track = vids.FirstOrDefault(t => !Overlaps(t, at, Math.Max(0.2,
                            item.Kind == ClipKind.Image ? 5 : item.Duration)))
                        ?? vids.LastOrDefault()
                        ?? _ctx.Timeline.Tracks.Last();
            }
            if (track == null) return;

            var clip = new Clip
            {
                MaterialId = item.Id,
                Kind = item.Kind,
                Name = item.Name,
                Start = Math.Max(0, at),
                In = 0,
                Duration = item.Kind == ClipKind.Image ? 5 : Math.Max(0.2, item.Duration),
                Speed = 1,
                Text = item.Kind == ClipKind.Text ? new TextSpec { Content = item.Name } : null
            };
            ResolveOverlap(track, clip);
            track.Clips.Add(clip);
            track.Clips.Sort((a, b) => a.Start.CompareTo(b.Start));
            Timeline.Selected = clip;
            _selected = clip;
            BuildProps(clip);
            MarkDirty();
            Status("已加入时间线：" + item.Name);
        }

        static bool Overlaps(Track t, double start, double dur)
        {
            var end = start + Math.Max(0.05, dur);
            return t.Clips.Any(c => start < c.End - 0.001 && end > c.Start + 0.001);
        }

        /// <summary>把片段顺延到一个不重叠的位置。原来只跟"前一个"比，中间有空洞时会叠上去。</summary>
        static void ResolveOverlap(Track track, Clip clip)
        {
            for (int guard = 0; guard < 500; guard++)
            {
                var hit = track.Clips
                    .Where(c => clip.Start < c.End - 0.001 && clip.Start + clip.Duration > c.Start + 0.001)
                    .OrderBy(c => c.Start)
                    .FirstOrDefault();
                if (hit == null) return;
                clip.Start = hit.End;
            }
        }

        // ---------- 播放 ----------
        void OnPlayPause(object sender, RoutedEventArgs e)
        {
            if (_preview == null) return;
            if (_ctx.Timeline.Length < 0.1) { Status("时间线为空"); return; }
            _preview.Toggle();
            BtnPlay.Content = _preview.IsPlaying ? "暂停" : "播放";
        }

        void OnVolumeChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_preview != null) _preview.Volume = e.NewValue;
            Settings.Current.PreviewVolume = e.NewValue;
        }

        void OnKeyDown(object sender, KeyEventArgs e)
        {
            // 焦点在输入框里时，空格、Delete、方向键都必须留给文本框，
            // 否则打字时会误删片段、误触发播放。
            if (Keyboard.FocusedElement is TextBoxBase) return;

            if (e.Key == Key.Space) { OnPlayPause(null, null); e.Handled = true; }
            else if (e.Key == Key.Delete) { DeleteSelected(); e.Handled = true; }
            else if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control) { SplitSelected(); e.Handled = true; }
            else if (e.Key == Key.Z && Keyboard.Modifiers == ModifierKeys.Control) { OnUndo(null, null); e.Handled = true; }
            else if (e.Key == Key.Left || e.Key == Key.Right)
            {
                if (_preview == null) return;
                var step = Keyboard.Modifiers == ModifierKeys.Shift ? 0.1 : 1.0;
                _preview.Seek(_preview.Playhead + (e.Key == Key.Left ? -step : step));
                e.Handled = true;
            }
        }

        // ---------- 时间线操作 ----------
        void OnSplit(object sender, RoutedEventArgs e) => SplitSelected();

        void SplitSelected()
        {
            if (_selected == null || _preview == null) { Status("未选中片段"); return; }
            var t = _preview.Playhead;
            if (t <= _selected.Start + 0.05 || t >= _selected.End - 0.05) { Status("播放头需在片段内部"); return; }
            PushUndo(true);
            var track = _ctx.Timeline.FindTrackOf(_selected);
            if (track == null) return;
            var clip = _selected;
            var right = clip.Clone();
            right.Start = t;
            right.In = clip.In + (t - clip.Start) * clip.Speed;
            right.Duration = clip.End - t;
            clip.Duration = t - clip.Start;
            track.Clips.Add(right);
            track.Clips.Sort((a, b) => a.Start.CompareTo(b.Start));
            Timeline.Selected = right;
            _selected = right;
            BuildProps(right);
            MarkDirty();
            Status("已分割");
        }

        void OnDeleteClip(object sender, RoutedEventArgs e) => DeleteSelected();

        void DeleteSelected()
        {
            if (_selected == null) return;
            PushUndo(true);
            var track = _ctx.Timeline.FindTrackOf(_selected);
            if (track != null) track.Clips.Remove(_selected);
            Timeline.Selected = null;
            _selected = null;
            var gc = SeqRenderer.CollectGarbage(_ctx);
            BuildProps(null);
            MarkDirty();
            if (gc > 0) Status($"已删除（顺带回收 {gc} 条没人用的子时间线）");
        }

        void OnZoomFit(object sender, RoutedEventArgs e) => Timeline.ZoomFit();

        // ---------- 属性面板 ----------
        void BuildProps(Clip c)
        {
            PropPanel.Children.Clear();
            if (c == null)
            {
                PropPanel.Children.Add(Hint("在时间线上选中片段后可调整参数。"));
                PropPanel.Children.Add(Hint("拖片段两端可裁剪；双击素材直接落到时间线；空格播放。"));
                return;
            }
            PropPanel.Children.Add(Header(c.Kind == ClipKind.Text ? "文字片段" : c.Kind == ClipKind.Audio ? "音频片段" : "画面片段"));

            if (c.Kind == ClipKind.Text)
            {
                var spec = c.TextOr();
                PropPanel.Children.Add(LabelBox("内容"));
                var tb = new TextBox
                {
                    Style = (Style)FindResource("DarkText"),
                    Text = spec.Content ?? "",
                    AcceptsReturn = true,
                    Height = 76,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 0, 0, 8)
                };
                tb.TextChanged += (s, e) =>
                {
                    var sel = _selected;
                    if (sel == null) return;
                    PushUndo();
                    sel.TextOr().Content = tb.Text;
                    MarkDirty();
                };
                PropPanel.Children.Add(tb);
                PropPanel.Children.Add(SliderRow("字号", 16, 160, spec.FontSize, v => spec.FontSize = v, "0"));
                PropPanel.Children.Add(SliderRow("纵向位置", -460, 460, spec.Y, v => spec.Y = v, "0"));
                PropPanel.Children.Add(SliderRow("横向位置", -800, 800, spec.X, v => spec.X = v, "0"));
                PropPanel.Children.Add(TextBoxRow("颜色 (#RRGGBB)", spec.Color ?? "#FFFFFF", v =>
                {
                    if (v.StartsWith("#")) spec.Color = v;
                }));
                PropPanel.Children.Add(Header("描边与底色"));
                PropPanel.Children.Add(SliderRow("描边粗细", 0, 8, spec.Border, v => spec.Border = v, "0.0"));
                PropPanel.Children.Add(TextBoxRow("描边颜色", spec.BorderColor ?? "#000000", v =>
                {
                    if (v.StartsWith("#")) spec.BorderColor = v;
                }));
                PropPanel.Children.Add(TextBoxRow("底色（留空不加）", spec.BgColor ?? "", v =>
                {
                    spec.BgColor = v.StartsWith("#") ? v : "";
                }));
                PropPanel.Children.Add(CheckRow("加阴影", spec.Shadow, v => spec.Shadow = v));
                PropPanel.Children.Add(CheckRow("加粗（用描边模拟）", spec.Bold, v => spec.Bold = v));
            }
            else
            {
                PropPanel.Children.Add(TextBoxRow("开始 (秒)", c.Start.ToString("0.00"), v =>
                { if (double.TryParse(v, out var n)) { c.Start = Math.Max(0, n); } }, true));
                PropPanel.Children.Add(TextBoxRow("时长 (秒)", c.Duration.ToString("0.00"), v =>
                { if (double.TryParse(v, out var n)) { c.Duration = Math.Max(0.1, n); } }, true));

                if (c.Kind != ClipKind.Audio)
                {
                    PropPanel.Children.Add(Header("画面"));
                    PropPanel.Children.Add(SliderRow("缩放", 0.1, 3, c.Scale, v => c.Scale = v, "0.00"));
                    PropPanel.Children.Add(SliderRow("不透明度", 0, 1, c.Opacity, v => c.Opacity = v, "0.00"));
                    PropPanel.Children.Add(SliderRow("横向偏移", -960, 960, c.X, v => c.X = v, "0"));
                    PropPanel.Children.Add(SliderRow("纵向偏移", -540, 540, c.Y, v => c.Y = v, "0"));
                    PropPanel.Children.Add(SliderRow("旋转", -180, 180, c.Rotation, v => c.Rotation = v, "0"));
                }

                // 2.2.0：蒙版 / 抠像 / 变速曲线
                AddImageExtra(c);

                // 2.1.1：关键帧。跟网页版共用同一份数据结构，导出也走同一条渲染链。
                AddKeyframePanel(c);

                if (c.Kind == ClipKind.Video || c.Kind == ClipKind.Image)
                {
                    PropPanel.Children.Add(Header("滤镜"));
                    var presetBox = new ComboBox { Style = (Style)FindResource("DarkCombo"), Margin = new Thickness(0, 0, 0, 6) };
                    foreach (var name in new[] { "原片", "清晰", "暖阳", "冷调", "电影", "黑白", "复古", "鲜亮", "褪色" })
                        presetBox.Items.Add(name);
                    presetBox.SelectedIndex = (int)c.ColorOr().Preset;
                    presetBox.SelectionChanged += (s, e) =>
                    {
                        if (_selected == null) return;
                        PushUndo(true);
                        _selected.ColorOr().Preset = (ColorPreset)Math.Max(0, presetBox.SelectedIndex);
                        MarkDirty();
                    };
                    PropPanel.Children.Add(presetBox);

                    var col = c.ColorOr();
                    PropPanel.Children.Add(Header("调色"));
                    PropPanel.Children.Add(SliderRow("亮度", -1, 1, col.Brightness, v => col.Brightness = v, "0.00"));
                    PropPanel.Children.Add(SliderRow("对比度", 0.3, 2, col.Contrast, v => col.Contrast = v, "0.00"));
                    PropPanel.Children.Add(SliderRow("饱和度", 0, 2.5, col.Saturation, v => col.Saturation = v, "0.00"));
                    PropPanel.Children.Add(SliderRow("色温", -1, 1, col.Temperature, v => col.Temperature = v, "0.00"));
                    PropPanel.Children.Add(SliderRow("高光", -1, 1, col.Highlight, v => col.Highlight = v, "0.00"));
                    PropPanel.Children.Add(SliderRow("阴影", -1, 1, col.Shadow, v => col.Shadow = v, "0.00"));
                    PropPanel.Children.Add(SliderRow("锐化", 0, 1, col.Sharpen, v => col.Sharpen = v, "0.00"));
                    PropPanel.Children.Add(SliderRow("暗角", 0, 1, col.Vignette, v => col.Vignette = v, "0.00"));
                }

                if (c.Kind == ClipKind.Video || c.Kind == ClipKind.Image)
                {
                    PropPanel.Children.Add(Header("转场（片段入场）"));
                    var tr = c.TransitionOr();
                    var combo = new ComboBox { Style = (Style)FindResource("DarkCombo"), Margin = new Thickness(0, 0, 0, 6) };
                    foreach (var name in new[] { "无", "叠化", "向左滑入", "向上滑入", "向下滑入" })
                        combo.Items.Add(name);
                    combo.SelectedIndex = Math.Max(0, Math.Min(4, (int)tr.Type));
                    combo.SelectionChanged += (s, e) =>
                    {
                        if (_selected == null) return;
                        PushUndo(true);
                        _selected.TransitionOr().Type = (TransitionType)Math.Max(0, Math.Min(4, combo.SelectedIndex));
                        MarkDirty();
                    };
                    PropPanel.Children.Add(combo);
                    PropPanel.Children.Add(SliderRow("转场时长", 0, 2, tr.Duration, v => tr.Duration = v, "0.0"));
                }

                if (c.Kind == ClipKind.Video || c.Kind == ClipKind.Audio)
                {
                    PropPanel.Children.Add(Header("音频"));
                    PropPanel.Children.Add(SliderRow("音量", 0, 2, c.Volume, v => c.Volume = v, "0.00"));
                    PropPanel.Children.Add(SliderRow("变声", -1, 1, c.Pitch, v => c.Pitch = v, "0.00"));
                    PropPanel.Children.Add(CheckRow("降噪", c.Denoise, v => c.Denoise = v));
                    PropPanel.Children.Add(SliderRow("淡入 (秒)", 0, 3, c.FadeIn, v => c.FadeIn = v, "0.0"));
                    PropPanel.Children.Add(SliderRow("淡出 (秒)", 0, 3, c.FadeOut, v => c.FadeOut = v, "0.0"));
                }

                if (c.Kind == ClipKind.Video)
                {
                    PropPanel.Children.Add(SliderRow("变速", 0.25, 4, c.Speed, v => c.Speed = v, "0.00"));
                    PropPanel.Children.Add(Header("去水印"));
                    var dl = c.Delogo ??= new DelogoSpec();
                    PropPanel.Children.Add(CheckRow("启用", dl.Enabled, v => dl.Enabled = v));
                    PropPanel.Children.Add(SliderRow("左边距", 0, 1, dl.X, v => dl.X = v, "0.00"));
                    PropPanel.Children.Add(SliderRow("上边距", 0, 1, dl.Y, v => dl.Y = v, "0.00"));
                    PropPanel.Children.Add(SliderRow("宽度", 0.01, 1, Math.Max(0.01, dl.W), v => dl.W = v, "0.00"));
                    PropPanel.Children.Add(SliderRow("高度", 0.01, 1, Math.Max(0.01, dl.H), v => dl.H = v, "0.00"));
                }

                var mat = _ctx.FindMaterial(c.MaterialId);
                if (mat != null)
                    PropPanel.Children.Add(Hint($"素材时长 {mat.Duration:0.0}s，可裁范围 {mat.Duration:0.0}s"));
            }

            var del = new Button { Style = (Style)FindResource("ToolBtn"), Content = "删除该片段", Margin = new Thickness(0, 16, 0, 0) };
            del.Click += (s, e) => DeleteSelected();
            PropPanel.Children.Add(del);
        }

        TextBlock Header(string t) => new TextBlock
        {
            Text = t, Foreground = (Brush)FindResource("Accent"), FontSize = 12, FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 14, 0, 8)
        };

        /// <summary>
        /// 蒙版 / 抠像 / 变速曲线（2.2.0）。
        /// 蒙版与抠像改的是片段上的 mask / keyColor，渲染时由 GraphBuilder 翻成 geq 与 chromakey；
        /// 变速曲线依赖 SpeedCurveRenderer 生成的中间文件，这里只改值并在后台触发生成。
        /// </summary>
        void AddImageExtra(Clip c)
        {
            if (c.Kind != ClipKind.Video && c.Kind != ClipKind.Image) return;

            var mk = c.MaskOr();
            PropPanel.Children.Add(Header("蒙版"));
            PropPanel.Children.Add(CheckRow("启用蒙版（只露这块画面）", mk.Enabled, v => mk.Enabled = v));

            var shapeBox = new ComboBox { Style = (Style)FindResource("DarkCombo"), Margin = new Thickness(0, 0, 0, 6) };
            foreach (var name in new[] { "矩形", "椭圆" }) shapeBox.Items.Add(name);
            shapeBox.SelectedIndex = string.Equals((mk.Shape ?? "rect").Trim(), "ellipse", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            shapeBox.SelectionChanged += (s, e) =>
            {
                if (_selected == null) return;
                PushUndo();
                _selected.MaskOr().Shape = shapeBox.SelectedIndex == 1 ? "ellipse" : "rect";
                MarkDirty();
            };
            PropPanel.Children.Add(shapeBox);

            PropPanel.Children.Add(SliderRow("中心 X", 0, 1, mk.X, v => mk.X = v, "0.00"));
            PropPanel.Children.Add(SliderRow("中心 Y", 0, 1, mk.Y, v => mk.Y = v, "0.00"));
            PropPanel.Children.Add(SliderRow("宽度", 0.05, 1.5, mk.W, v => mk.W = v, "0.00"));
            PropPanel.Children.Add(SliderRow("高度", 0.05, 1.5, mk.H, v => mk.H = v, "0.00"));
            PropPanel.Children.Add(SliderRow("羽化", 0, 0.5, mk.Feather, v => mk.Feather = v, "0.00"));
            PropPanel.Children.Add(CheckRow("反转（挖洞）", mk.Invert, v => mk.Invert = v));
            // 蒙版的中心与宽高都能打关键帧，播放头挪到哪就地钉一个点，蒙版就跟着走过去
            PropPanel.Children.Add(MaskKeyRow(c));
            PropPanel.Children.Add(Hint("「打点」把该值钉在当前播放头，X/Y/宽/高/羽化都能打"));

            var kc = c.KeyColorOr();
            PropPanel.Children.Add(Header("抠像"));
            PropPanel.Children.Add(CheckRow("启用抠像", kc.Enabled, v => kc.Enabled = v));
            var keyBox = new ComboBox { Style = (Style)FindResource("DarkCombo"), Margin = new Thickness(0, 0, 0, 6) };
            foreach (var name in new[] { "绿幕", "蓝幕", "品红" }) keyBox.Items.Add(name);
            var cur = (kc.Color ?? "#00FF00").ToUpperInvariant();
            keyBox.SelectedIndex = cur == "#0000FF" ? 1 : (cur == "#FF00FF" ? 2 : 0);
            keyBox.SelectionChanged += (s, e) =>
            {
                if (_selected == null) return;
                PushUndo();
                _selected.KeyColorOr().Color = keyBox.SelectedIndex == 1 ? "#0000FF"
                    : keyBox.SelectedIndex == 2 ? "#FF00FF" : "#00FF00";
                MarkDirty();
            };
            PropPanel.Children.Add(keyBox);
            PropPanel.Children.Add(SliderRow("容差", 0.05, 0.9, kc.Similarity, v => kc.Similarity = v, "0.00"));
            PropPanel.Children.Add(SliderRow("边缘过渡", 0, 0.5, kc.Blend, v => kc.Blend = v, "0.00"));
            // 容差与边缘过渡也能打点：打了点就走 geq 逐像素色距，抠像范围随时间收缩/放宽
            PropPanel.Children.Add(KeyColorKeyRow(c));
            PropPanel.Children.Add(Hint("「打点」后抠像改用逐像素色距计算，数值随时间走"));

            var d = Math.Max(0.1, c.Duration);
            PropPanel.Children.Add(Header("变速曲线"));
            PropPanel.Children.Add(CheckRow("启用分段变速（3 段）", c.HasSpeedCurve, v =>
            {
                var clip = _selected; if (clip == null) return;
                if (!v) { clip.SpeedCurve = null; return; }
                var dd = Math.Max(0.1, clip.Duration);
                clip.SpeedCurve = new List<SpeedPoint>
                {
                    new SpeedPoint { T = 0, Speed = 1 },
                    new SpeedPoint { T = dd / 3, Speed = 1 },
                    new SpeedPoint { T = dd * 2 / 3, Speed = 1 },
                    new SpeedPoint { T = dd, Speed = 1 },
                };
                QueueSpeedBuild();
            }));
            PropPanel.Children.Add(SliderRow("前段", 0.25, 4, SpeedOf(c.SpeedCurve, 0), v => SetSpeedSeg(0, v), "0.00"));
            PropPanel.Children.Add(SliderRow("中段", 0.25, 4, SpeedOf(c.SpeedCurve, d / 3), v => SetSpeedSeg(1, v), "0.00"));
            PropPanel.Children.Add(SliderRow("后段", 0.25, 4, SpeedOf(c.SpeedCurve, d * 2 / 3), v => SetSpeedSeg(2, v), "0.00"));
            PropPanel.Children.Add(Hint("三段均分。改完松手后台生成变速副本，几秒后预览生效"));
        }

        UIElement MaskKeyRow(Clip c)
        {
            var wrap = new WrapPanel { Margin = new Thickness(0, 2, 0, 6) };
            var defs = new (string Label, string Ch, Func<Clip, double> Get)[]
            {
                ("X 打点", "maskx", x => x.MaskOr().X),
                ("Y 打点", "masky", x => x.MaskOr().Y),
                ("宽 打点", "maskw", x => x.MaskOr().W),
                ("高 打点", "maskh", x => x.MaskOr().H),
                ("羽化 打点", "maskfeather", x => x.MaskOr().Feather),
            };
            foreach (var d in defs)
            {
                var cap = d;
                var b = new Button
                {
                    Content = cap.Label,
                    Style = (Style)FindResource("MiniBtn"),
                    Margin = new Thickness(0, 0, 6, 0)
                };
                b.Click += (s, e) =>
                {
                    var clip = _selected; if (clip == null) return;
                    PushUndo();
                    var at = Math.Max(0, Math.Min(clip.Duration, (_preview == null ? 0 : _preview.Playhead) - clip.Start));
                    AddMaskKey(clip, cap.Ch, at, cap.Get(clip));
                    MarkDirty();
                };
                wrap.Children.Add(b);
            }
            return wrap;
        }

        /// <summary>
        /// 在片段的蒙版通道上钉一个关键帧。第一次打点时顺手把 0 秒按原静态值钉住，
        /// 否则整段会被这一个点带跑，看起来像参数突然失效。
        /// </summary>
        UIElement KeyColorKeyRow(Clip c)
        {
            var wrap = new WrapPanel { Margin = new Thickness(0, 2, 0, 6) };
            var defs = new (string Label, string Ch, Func<Clip, double> Get)[]
            {
                ("容差 打点", "keysimilarity", x => x.KeyColorOr().Similarity),
                ("过渡 打点", "keyblend", x => x.KeyColorOr().Blend),
            };
            foreach (var d in defs)
            {
                var cap = d;
                var b = new Button
                {
                    Content = cap.Label,
                    Style = (Style)FindResource("MiniBtn"),
                    Margin = new Thickness(0, 0, 6, 0)
                };
                b.Click += (s, e) =>
                {
                    var clip = _selected; if (clip == null) return;
                    PushUndo();
                    var at = Math.Max(0, Math.Min(clip.Duration, (_preview == null ? 0 : _preview.Playhead) - clip.Start));
                    AddMaskKey(clip, cap.Ch, at, cap.Get(clip));
                    MarkDirty();
                };
                wrap.Children.Add(b);
            }
            return wrap;
        }

        static void AddMaskKey(Clip clip, string ch, double at, double v)
        {
            var kt = clip.KeysOr();
            var list = ch == "maskx" ? kt.MaskX
                     : ch == "masky" ? kt.MaskY
                     : ch == "maskw" ? kt.MaskW
                     : ch == "maskh" ? kt.MaskH
                     : ch == "maskfeather" ? kt.MaskFeather
                     : ch == "keysimilarity" ? kt.KeySimilarity
                     : kt.KeyBlend;
            var arr = (list ?? new List<Keyframe>()).Select(k => k.Dup()).ToList();
            if (arr.Count == 0)
            {
                // 第一次打点：0 秒按原来的静态值钉住，整段行为不变，只多一个可动的点
                var mk = clip.MaskOr();
                var kc = clip.KeyColorOr();
                var baseV = ch == "maskx" ? mk.X
                          : ch == "masky" ? mk.Y
                          : ch == "maskw" ? mk.W
                          : ch == "maskh" ? mk.H
                          : ch == "maskfeather" ? mk.Feather
                          : ch == "keysimilarity" ? kc.Similarity
                          : kc.Blend;
                arr.Add(new Keyframe { T = 0, V = baseV, Ease = "linear" });
            }
            var hit = arr.FirstOrDefault(k => Math.Abs(k.T - at) < 0.03);
            if (hit != null) hit.V = v;
            else arr.Add(new Keyframe { T = Math.Round(at, 3), V = v, Ease = "linear" });
            arr = arr.OrderBy(k => k.T).ToList();
            if (ch == "maskx") kt.MaskX = arr;
            else if (ch == "masky") kt.MaskY = arr;
            else if (ch == "maskw") kt.MaskW = arr;
            else if (ch == "maskh") kt.MaskH = arr;
            else if (ch == "maskfeather") kt.MaskFeather = arr;
            else if (ch == "keysimilarity") kt.KeySimilarity = arr;
            else kt.KeyBlend = arr;
            if (ch == "maskx" || ch == "masky" || ch == "maskw" || ch == "maskh" || ch == "maskfeather")
            {
                if (!clip.MaskOr().Enabled) clip.MaskOr().Enabled = true;
            }
            else if (!clip.KeyColorOr().Enabled) clip.KeyColorOr().Enabled = true;
        }

        // 勾选行统一走下面带 DarkCheck 样式的 CheckRow（2.2.0 起）

        static double SpeedOf(List<SpeedPoint> pts, double t)
        {
            var v = 1.0;
            if (pts == null) return v;
            foreach (var p in pts) if (p.T <= t + 0.0001) v = p.Speed;
            return v;
        }

        void SetSpeedSeg(int i, double v)
        {
            var c = _selected; if (c == null) return;
            var d = Math.Max(0.1, c.Duration);
            var pts = c.SpeedCurve != null && c.SpeedCurve.Count >= 4
                ? c.SpeedCurve.Select(p => new SpeedPoint { T = p.T, Speed = p.Speed }).ToList()
                : new List<SpeedPoint>
                {
                    new SpeedPoint { T = 0, Speed = 1 },
                    new SpeedPoint { T = d / 3, Speed = 1 },
                    new SpeedPoint { T = d * 2 / 3, Speed = 1 },
                    new SpeedPoint { T = d, Speed = 1 },
                };
            if (i >= pts.Count) return;
            pts[i].Speed = v;
            if (i == 2 && pts.Count > 3) pts[3].Speed = v;
            c.SpeedCurve = pts;
            QueueSpeedBuild();
        }

        void QueueSpeedBuild()
        {
            var ctx = _ctx;
            if (ctx == null) return;
            Status("变速副本后台生成中…");
            _ = System.Threading.Tasks.Task.Run(async () =>
            {
                try { await SpeedCurveRenderer.PrepareAll(ctx, System.Threading.CancellationToken.None); } catch { }
            });
        }

        /// <summary>
        /// 关键帧面板：五条通道各一行，按播放头位置打点。
        /// 数据落在 Clip.Keys 上，跟网页版是同一个字段，两边改同一个工程不会打架。
        /// </summary>
        void AddKeyframePanel(Clip c)
        {
            PropPanel.Children.Add(Header("动效关键帧"));

            var easeCombo = new ComboBox { Style = (Style)FindResource("DarkCombo"), Margin = new Thickness(0, 0, 0, 6) };
            foreach (var name in new[] { "线性", "缓入", "缓出", "进出", "回弹" }) easeCombo.Items.Add(name);
            easeCombo.SelectedIndex = 0;
            PropPanel.Children.Add(LabelBox("新打的点用什么曲线"));
            PropPanel.Children.Add(easeCombo);
            PropPanel.Children.Add(Hint("播放头停在片段里，点「打点」记下当前值。两点之间按曲线过渡，导出和预览走同一套求值。"));

            var chans = new (string Label, Func<Clip, List<Keyframe>> Get, Action<Clip, List<Keyframe>> Set, Func<Clip, double> Bas, string Fmt)[]
            {
                ("位置 X", x => x.KeysOr().X, (x, v) => x.KeysOr().X = v, x => x.X, "0"),
                ("位置 Y", x => x.KeysOr().Y, (x, v) => x.KeysOr().Y = v, x => x.Y, "0"),
                ("缩放",   x => x.KeysOr().Scale, (x, v) => x.KeysOr().Scale = v, x => x.Scale, "0.00"),
                ("旋转",   x => x.KeysOr().Rotation, (x, v) => x.KeysOr().Rotation = v, x => x.Rotation, "0"),
                ("音量",   x => x.KeysOr().Volume, (x, v) => x.KeysOr().Volume = v, x => x.Volume, "0.00"),
            };

            var tHead = Math.Max(0, Math.Min(c.Duration, (_preview == null ? 0 : _preview.Playhead) - c.Start));

            foreach (var ch in chans)
            {
                var list = ch.Get(c);
                var row = new Grid { Margin = new Thickness(0, 3, 0, 3) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(62) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(74) });

                var lbl = new TextBlock
                {
                    Text = ch.Label, Foreground = (Brush)FindResource("Muted"), FontSize = 11,
                    VerticalAlignment = VerticalAlignment.Center
                };
                var info = new TextBlock
                {
                    Text = KeyRowText(list, tHead, ch.Bas(c), ch.Fmt),
                    Foreground = (Brush)FindResource("Fg"), FontSize = 11,
                    VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis
                };
                var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
                var add = new Button { Style = (Style)FindResource("ToolBtn"), Content = "打点", Padding = new Thickness(6, 1, 6, 1), FontSize = 11, Margin = new Thickness(0, 0, 4, 0) };
                var clr = new Button { Style = (Style)FindResource("ToolBtn"), Content = "清", Padding = new Thickness(6, 1, 6, 1), FontSize = 11 };
                btns.Children.Add(add);
                btns.Children.Add(clr);

                Grid.SetColumn(lbl, 0); Grid.SetColumn(info, 1); Grid.SetColumn(btns, 2);
                row.Children.Add(lbl); row.Children.Add(info); row.Children.Add(btns);
                PropPanel.Children.Add(row);

                add.Click += (s, e) =>
                {
                    var sel = _selected;
                    if (sel == null) return;
                    var t = Math.Max(0, Math.Min(sel.Duration, (_preview == null ? 0 : _preview.Playhead) - sel.Start));
                    var cur = ch.Get(sel);
                    var v = KeyAnim.Eval(cur, t, ch.Bas(sel));
                    var l = KeyAnim.Clean(cur, sel.Duration) ?? new List<Keyframe>();
                    var hit = l.FirstOrDefault(k => Math.Abs(k.T - t) < 0.03);
                    if (hit != null) hit.V = v;
                    else
                    {
                        var nk = new Keyframe { T = Math.Round(t, 3), V = v };
                        ApplyEase(nk, easeCombo.SelectedIndex);
                        l.Add(nk);
                        l.Sort((a, b) => a.T.CompareTo(b.T));
                    }
                    ch.Set(sel, KeyAnim.Clean(l, sel.Duration));
                    PushUndo(true);
                    MarkDirty();
                    BuildProps(sel);
                    Status("已在 " + t.ToString("0.00") + "s 打点");
                };

                clr.Click += (s, e) =>
                {
                    var sel = _selected;
                    if (sel == null) return;
                    ch.Set(sel, null);
                    PushUndo(true);
                    MarkDirty();
                    BuildProps(sel);
                };
            }

            var all = new Button { Style = (Style)FindResource("ToolBtn"), Content = "清空这个片段的全部关键帧", Margin = new Thickness(0, 8, 0, 0) };
            all.Click += (s, e) =>
            {
                var sel = _selected;
                if (sel == null) return;
                sel.Keys = null;
                PushUndo(true);
                MarkDirty();
                BuildProps(sel);
            };
            PropPanel.Children.Add(all);
        }

        static string KeyRowText(List<Keyframe> keys, double t, double baseVal, string fmt)
        {
            var ks = KeyAnim.Sorted(keys);
            if (ks == null) return baseVal.ToString(fmt, CultureInfo.InvariantCulture);
            var now = KeyAnim.Eval(ks, t, baseVal).ToString(fmt, CultureInfo.InvariantCulture);
            var bez = ks.Count(k => k.IsBezier);
            return now + "   " + ks.Count + " 点" + (bez > 0 ? "（" + bez + " 曲线）" : "");
        }

        static void ApplyEase(Keyframe k, int idx)
        {
            switch (idx)
            {
                case 1: k.Ease = "in"; break;
                case 2: k.Ease = "out"; break;
                case 3: k.Ease = "inout"; break;
                case 4:
                    k.Ease = "bezier";
                    k.X1 = 0.34; k.Y1 = 1.56; k.X2 = 0.64; k.Y2 = 1.0;
                    break;
                default: k.Ease = "linear"; break;
            }
        }

        TextBlock Hint(string t) => new TextBlock
        {
            Text = t, Foreground = (Brush)FindResource("Muted"), FontSize = 11, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 8), LineHeight = 18
        };

        FrameworkElement LabelBox(string label) => new TextBlock
        {
            Text = label, Foreground = (Brush)FindResource("Muted"), FontSize = 11, Margin = new Thickness(0, 2, 0, 4)
        };

        FrameworkElement TextBoxRow(string label, string value, Action<string> apply, bool refresh = true)
        {
            var panel = new StackPanel { Margin = new Thickness(0, 2, 0, 6) };
            panel.Children.Add(LabelBox(label));
            var tb = new TextBox { Style = (Style)FindResource("DarkText"), Text = value };
            tb.LostFocus += (s, e) => { apply(tb.Text); if (refresh) MarkDirty(); };
            tb.KeyDown += (s, e) => { if (e.Key == Key.Enter) { apply(tb.Text); if (refresh) MarkDirty(); } };
            panel.Children.Add(tb);
            return panel;
        }

        FrameworkElement CheckRow(string label, bool value, Action<bool> apply)
        {
            var cb = new CheckBox
            {
                Style = (Style)FindResource("DarkCheck"),
                Content = label,
                IsChecked = value,
                Margin = new Thickness(0, 4, 0, 6)
            };
            cb.Checked += (s, e) => { PushUndo(true); apply(true); MarkDirty(); };
            cb.Unchecked += (s, e) => { PushUndo(true); apply(false); MarkDirty(); };
            return cb;
        }

        FrameworkElement SliderRow(string label, double min, double max, double value, Action<double> apply, string fmt)
        {
            var grid = new Grid { Margin = new Thickness(0, 2, 0, 4) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(62) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(44) });
            var lbl = new TextBlock { Text = label, Foreground = (Brush)FindResource("Muted"), FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
            var slider = new Slider
            {
                Style = (Style)FindResource("DarkSlider"),
                Minimum = min, Maximum = max,
                Value = Math.Max(min, Math.Min(max, value)),
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0)
            };
            var val = new TextBlock
            {
                Text = slider.Value.ToString(fmt, CultureInfo.InvariantCulture), Foreground = (Brush)FindResource("Fg"),
                FontSize = 11, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right
            };
            slider.ValueChanged += (s, e) =>
            {
                val.Text = e.NewValue.ToString(fmt, CultureInfo.InvariantCulture);
                PushUndo();
                apply(e.NewValue);
                // 这里只更新数据和时间线，不重建面板，否则滑块一拖就被销毁重建
                MarkDirty();
            };
            Grid.SetColumn(lbl, 0); Grid.SetColumn(slider, 1); Grid.SetColumn(val, 2);
            grid.Children.Add(lbl); grid.Children.Add(slider); grid.Children.Add(val);
            return grid;
        }

        // ---------- 复合片段（子时间线） ----------
        static string SeqName(ProjectContext ctx, string id)
        {
            if (id == ProjectContext.MainTimelineId) return "主时间线";
            if (ctx.SeqNames != null && ctx.SeqNames.TryGetValue(id, out var n) && !string.IsNullOrWhiteSpace(n)) return n;
            return "复合片段";
        }

        void RefreshCrumb()
        {
            if (_ctx == null) { BtnCrumb.Visibility = Visibility.Collapsed; return; }
            var stack = _ctx.SeqStack ?? new List<string>();
            if (stack.Count == 0 && _ctx.CurrentTimelineId == ProjectContext.MainTimelineId)
            {
                BtnCrumb.Visibility = Visibility.Collapsed;
                BtnCrumb.Content = "";
                return;
            }
            var parts = new List<string> { "主时间线" };
            foreach (var id in stack) if (id != ProjectContext.MainTimelineId) parts.Add(SeqName(_ctx, id));
            if (_ctx.CurrentTimelineId != ProjectContext.MainTimelineId) parts.Add(SeqName(_ctx, _ctx.CurrentTimelineId));
            BtnCrumb.Content = "◀ " + string.Join(" / ", parts);
            BtnCrumb.Visibility = Visibility.Visible;
        }

        void OnSeqMenu(object sender, RoutedEventArgs e)
        {
            var cm = new ContextMenu();
            MenuItem Item(string title, Action act, bool enabled = true)
            {
                var mi = new MenuItem { Header = title, IsEnabled = enabled };
                mi.Click += (s, a) => act();
                return mi;
            }
            var canPack = _selected != null && _selected.Kind != ClipKind.Text;
            var canEnter = _selected != null && _selected.Kind == ClipKind.Sequence && !string.IsNullOrWhiteSpace(_selected.SeqId);
            var canBack = (_ctx?.SeqStack?.Count ?? 0) > 0;
            cm.Items.Add(Item("把选中片段打包成复合片段", PackSelectedClip, canPack));
            cm.Items.Add(Item("进入这个复合片段", () => EnterSeq(_selected?.SeqId), canEnter));
            cm.Items.Add(Item("拆开这个复合片段（片段铺回本轨）", UnpackSelected, canEnter));
            cm.Items.Add(new Separator());
            cm.Items.Add(Item("返回上一级", () => BackTimeline(true), canBack));
            cm.Items.Add(Item("把整条时间线渲成中间文件", () => PrewarmSeqs()));
            cm.PlacementTarget = BtnSeq;
            cm.IsOpen = true;
        }

        /// <summary>选中片段 + 挂在它下面的文字/贴图一起打包，字幕才不会留在外面。</summary>
        void PackSelectedClip()
        {
            if (_selected == null) { MessageBox.Show(this, "请先在时间线上选中一个片段。"); return; }
            if (_selected.Kind == ClipKind.Text) { MessageBox.Show(this, "文字片段不能单独打包，选它下面那条视频。"); return; }
            if (_ctx.SeqStack.Count >= SeqRenderer.MaxDepth)
            {
                MessageBox.Show(this, $"已经在第 {_ctx.SeqStack.Count} 层里了，最多套 {SeqRenderer.MaxDepth} 层。");
                return;
            }
            var ids = new List<string> { _selected.Id };
            var queue = new List<Clip> { _selected };
            while (queue.Count > 0)
            {
                var parent = queue[0];
                queue.RemoveAt(0);
                foreach (var t in _ctx.Timeline.Tracks)
                    foreach (var c in t.Clips)
                        if (c.ParentId == parent.Id && !ids.Contains(c.Id)) { ids.Add(c.Id); queue.Add(c); }
            }
            var seqClip = SeqRenderer.Pack(_ctx, ids, null);
            if (seqClip == null) { Status("打包失败：没选到片段"); return; }
            AfterTimelineChanged(seqClip.Id);
            PrewarmSeqs($"复合片段「{seqClip.Name}」");
        }

        void UnpackSelected()
        {
            if (_selected == null) return;
            var n = SeqRenderer.Unpack(_ctx, _selected.Id);
            if (n == 0) { Status("拆不开：这不是复合片段，或者它里面的数据不见了"); return; }
            AfterTimelineChanged();
            Status($"已拆开，铺回 {n} 个片段");
        }

        /// <summary>时间线被换成另一条（打包 / 进入 / 返回）后，界面统一刷新一遍。</summary>
        void AfterTimelineChanged(string selectId = null)
        {
            _selected = null;
            Timeline.Doc = _ctx.Timeline;
            Timeline.Ctx = _ctx;
            Timeline.Selected = null;
            Timeline.Playhead = Math.Min(Timeline.Playhead, Math.Max(0, _ctx.Timeline.Length));
            Timeline.ZoomFit();
            Timeline.InvalidateVisual();
            MediaList.ItemsSource = null;
            MediaList.ItemsSource = _ctx.Materials;
            RefreshMediaCount();
            if (selectId != null)
            {
                var found = _ctx.Timeline.Tracks.SelectMany(t => t.Clips).FirstOrDefault(c => c.Id == selectId);
                if (found != null) { Timeline.Selected = found; _selected = found; }
            }
            BuildProps(_selected);
            UpdateTimelineInfo();
            RefreshCrumb();
            try { _preview?.Invalidate(); } catch { }
        }

        void EnterSeq(string seqId)
        {
            if (_ctx == null || string.IsNullOrWhiteSpace(seqId)) return;
            if (_ctx.CurrentTimelineId == seqId) { Status("已经在这条复合片段里了"); return; }
            if (_ctx.SeqStack.Count >= SeqRenderer.MaxDepth)
            {
                MessageBox.Show(this, $"最多套 {SeqRenderer.MaxDepth} 层复合片段，再深就没法看了。");
                return;
            }
            var doc = _ctx.EnterSeq(seqId);
            if (doc == null) { Status("这个复合片段的数据不见了"); return; }
            _preview?.Pause();
            AfterTimelineChanged();
            Status("进入：" + SeqName(_ctx, seqId) + "（双击别的复合片段可以再往里走，点左上角面包屑回来）");
        }

        void BackTimeline(bool announce)
        {
            if (_ctx == null || _ctx.SeqStack.Count == 0) return;
            _preview?.Pause();
            var left = _ctx.CurrentTimelineId;
            var doc = _ctx.LeaveSeq();
            if (doc == null) { Status("返回失败"); return; }
            AfterTimelineChanged();
            PrewarmSeqs($"「{SeqName(_ctx, left)}」改完了");
            if (announce) Status("已返回：" + SeqName(_ctx, _ctx.CurrentTimelineId) + "，子时间线的中间文件正在按新内容重渲");
        }

        void OnSeqBack(object sender, RoutedEventArgs e) => BackTimeline(true);

        /// <summary>把当前时间线里所有复合片段的中间 mp4 渲出来（抽帧、导出、播放都要它）。</summary>
        void PrewarmSeqs(string why = null)
        {
            var seqs = _ctx?.Timeline?.Tracks?.SelectMany(t => t.Clips)
                .Where(c => c.Kind == ClipKind.Sequence && !string.IsNullOrWhiteSpace(c.SeqId)).ToList();
            if (seqs == null || seqs.Count == 0) return;
            Status((why == null ? "" : why + "，") + "正在渲复合片段…");
            var ok = Task.Run(() =>
            {
                try { SeqRenderer.EnsureAll(_ctx, null, CancellationToken.None).GetAwaiter().GetResult(); return true; }
                catch { return false; }
            }).ContinueWith(t =>
            {
                Dispatcher.Invoke(() =>
                {
                    Status(t.Result ? "复合片段已就绪" : "复合片段渲染失败，看看导出日志");
                    try { _preview?.Invalidate(); } catch { }
                });
            });
        }

        // ---------- AI ----------
        void OnAiMenu(object sender, RoutedEventArgs e)
        {
            var cm = new ContextMenu();
            MenuItem Item(string title, Action act)
            {
                var mi = new MenuItem { Header = title };
                mi.Click += (s, a) => act();
                return mi;
            }
            var sub = Item("语音转字幕", AiSubtitles);
            if (!AiTools.NativeEnginePresent())
            {
                // 轻量包只带托管壳，点了也只会报"native 库找不到"；入口直接标明白、不给点
                sub.IsEnabled = false;
                sub.Header = "语音转字幕（轻量版不支持）";
                sub.ToolTip = "轻量版不带语音识别的 native 运行库，要转字幕请装完整版";
            }
            cm.Items.Add(sub);
            cm.Items.Add(Item("生成配音（离线）", AiVoiceover));
            cm.Items.Add(Item("删除静音停顿", AiRemoveSilence));
            cm.Items.Add(Item("按镜头自动切分", AiSceneSplit));
            cm.Items.Add(new Separator());
            cm.Items.Add(Item("下载 / 更新语音模型", AiDownloadModel));
            cm.PlacementTarget = BtnAi;
            cm.IsOpen = true;
        }

        bool RequireClip()
        {
            if (_selected == null) { MessageBox.Show(this, "请先在时间线上选中一个视频或音频片段。"); return false; }
            if (_selected.Kind == ClipKind.Text) { MessageBox.Show(this, "文字片段不支持该操作。"); return false; }
            var mat = _ctx.FindMaterial(_selected.MaterialId);
            if (mat == null || !File.Exists(mat.Path)) { MessageBox.Show(this, "素材文件缺失。"); return false; }
            return true;
        }

        async void AiSubtitles()
        {
            if (!RequireClip()) return;
            var model = Settings.Current.WhisperModel;
            if (string.IsNullOrWhiteSpace(model) || !File.Exists(model))
            {
                model = AiTools.DefaultModelPath;
                if (!File.Exists(model))
                {
                    if (MessageBox.Show(this, "尚未下载语音模型（约 142 MB），现在下载？", "语音转字幕",
                        MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
                    if (!await DownloadModelFlow(model)) return;
                }
                Settings.Current.WhisperModel = model;
                Settings.Save();
            }
            var clip = _selected;
            var mat = _ctx.FindMaterial(clip.MaterialId);
            var wav = Path.Combine(_ctx.TmpDir, "asr_" + Guid.NewGuid().ToString("N") + ".wav");
            Status("提取音频…");
            Ffmpeg.ExtractWav(mat.Path, wav, 0);
            if (!File.Exists(wav)) { Status("音频提取失败"); return; }
            var win = new ProgressWindow("正在识别语音", true) { Owner = this };
            win.Show();
            try
            {
                var segs = await AiTools.TranscribeAsync(wav, model, null, win.Token);
                win.Close();
                if (segs.Count == 0) { Status("没有识别到语音"); return; }
                PushUndo(true);
                var textTrack = _ctx.Timeline.Tracks.FirstOrDefault(t => t.Type == TrackType.Text);
                if (textTrack == null)
                {
                    textTrack = new Track { Type = TrackType.Text, Name = "文字" };
                    _ctx.Timeline.Tracks.Add(textTrack);
                }
                var baseOffset = clip.Start - clip.In / Math.Max(0.1, clip.Speed);
                var created = 0;
                foreach (var seg in segs)
                {
                    var s = baseOffset + seg.Start / Math.Max(0.1, clip.Speed);
                    var e = baseOffset + seg.End / Math.Max(0.1, clip.Speed);
                    if (e < clip.Start || s > clip.End) continue;
                    s = Math.Max(clip.Start, s); e = Math.Min(clip.End, e);
                    if (e - s < 0.15) continue;
                    textTrack.Clips.Add(new Clip
                    {
                        Kind = ClipKind.Text, Start = s, Duration = e - s, Name = seg.Text,
                        Text = new TextSpec { Content = seg.Text, FontSize = 54, Color = "#FFFFFF", Y = 380 }
                    });
                    created++;
                }
                textTrack.Clips.Sort((a, b) => a.Start.CompareTo(b.Start));
                MarkDirty();
                Status($"已生成 {created} 条字幕");
            }
            catch (Exception ex) { win.Close(); MessageBox.Show(this, "识别失败：" + ex.Message); }
            finally { try { File.Delete(wav); } catch { } }
        }

        async Task<bool> DownloadModelFlow(string dest)
        {
            var win = new ProgressWindow("下载语音模型", true) { Owner = this };
            win.Show();
            try
            {
                await AiTools.DownloadModel(dest, p => win.SetProgress(p), win.Token);
                win.Close();
                return File.Exists(dest);
            }
            catch (Exception ex)
            {
                win.Close();
                MessageBox.Show(this, "下载失败：" + ex.Message + "\n可手动下载 ggml-base.bin 放到 " + AiTools.ModelDir);
                return false;
            }
        }

        void AiDownloadModel()
        {
            var dest = AiTools.DefaultModelPath;
            if (File.Exists(dest) && MessageBox.Show(this, "模型已存在，重新下载？", "Quiddre Video", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
            _ = DownloadModelFlow(dest).ContinueWith(t =>
            {
                if (t.Result)
                {
                    Settings.Current.WhisperModel = dest;
                    Settings.Save();
                    Dispatcher.Invoke(() => Status("语音模型已就绪"));
                }
            });
        }

        void AiVoiceover()
        {
            var voices = AiTools.Voices();
            if (voices.Count == 0) { MessageBox.Show(this, "系统里没有可用的语音，请在 Windows 设置里添加中文语音包。"); return; }
            var dlg = new VoiceDialog(voices, AiTools.DefaultVoice()) { Owner = this };
            if (dlg.ShowDialog() != true) return;
            var wav = Path.Combine(_ctx.TmpDir, "tts_" + Guid.NewGuid().ToString("N") + ".wav");
            try { AiTools.Synthesize(dlg.ResultText, wav, dlg.ResultVoice, dlg.ResultRate); }
            catch (Exception ex) { MessageBox.Show(this, "配音失败：" + ex.Message); return; }
            if (!File.Exists(wav)) { MessageBox.Show(this, "配音未生成。"); return; }
            var item = _ctx.Import(wav);
            MediaList.ItemsSource = null;
            MediaList.ItemsSource = _ctx.Materials;
            RefreshMediaCount();
            var at = _preview?.Playhead ?? 0;
            AddClip(item, at);
            Status("配音已生成并加入音频轨");
        }

        void AiRemoveSilence()
        {
            if (!RequireClip()) return;
            var clip = _selected;
            if (Math.Abs(clip.Speed - 1) > 0.01) { MessageBox.Show(this, "去停顿只支持原速片段。"); return; }
            var mat = _ctx.FindMaterial(clip.MaterialId);
            Status("正在分析静音…");
            var silences = Ffmpeg.DetectSilence(mat.Path);
            var rangeEnd = clip.In + clip.Duration;
            var cuts = silences.Where(x => x.end > clip.In && x.start < rangeEnd).ToList();
            if (cuts.Count == 0) { Status("没有检测到静音"); return; }
            PushUndo(true);
            var track = _ctx.Timeline.FindTrackOf(clip);
            if (track == null) return;
            var keep = new List<(double s, double e)>();
            double cursor = clip.In;
            foreach (var c in cuts.OrderBy(x => x.start))
            {
                var s = Math.Max(clip.In, c.start);
                var e = Math.Min(rangeEnd, c.end);
                if (s > cursor) keep.Add((cursor, s));
                cursor = Math.Max(cursor, e);
            }
            if (cursor < rangeEnd) keep.Add((cursor, rangeEnd));
            track.Clips.Remove(clip);
            double pos = clip.Start;
            foreach (var k in keep)
            {
                if (k.e - k.s < 0.08) continue;
                var nc = clip.Clone();
                nc.Start = pos;
                nc.In = k.s;
                nc.Duration = k.e - k.s;
                track.Clips.Add(nc);
                pos += k.e - k.s;
            }
            track.Clips.Sort((a, b) => a.Start.CompareTo(b.Start));
            _selected = null; Timeline.Selected = null;
            BuildProps(null);
            MarkDirty();
            Status($"已删除 {cuts.Count} 段停顿");
        }

        void AiSceneSplit()
        {
            if (!RequireClip()) return;
            var clip = _selected;
            if (Math.Abs(clip.Speed - 1) > 0.01) { MessageBox.Show(this, "镜头切分只支持原速片段。"); return; }
            var mat = _ctx.FindMaterial(clip.MaterialId);
            Status("正在检测镜头切换…");
            var scenes = Ffmpeg.DetectScenes(mat.Path);
            var points = scenes.Where(t => t > clip.In + 0.2 && t < clip.In + clip.Duration - 0.2).ToList();
            if (points.Count == 0) { Status("没有检测到镜头切换"); return; }
            PushUndo(true);
            var track = _ctx.Timeline.FindTrackOf(clip);
            if (track == null) return;
            var list = new List<Clip>();
            double srcStart = clip.In;
            double pos = clip.Start;
            foreach (var p in points)
            {
                var nc = clip.Clone();
                nc.Start = pos; nc.In = srcStart; nc.Duration = p - srcStart;
                list.Add(nc);
                pos += p - srcStart;
                srcStart = p;
            }
            var last = clip.Clone();
            last.Start = pos; last.In = srcStart; last.Duration = clip.In + clip.Duration - srcStart;
            list.Add(last);
            track.Clips.Remove(clip);
            track.Clips.AddRange(list);
            track.Clips.Sort((a, b) => a.Start.CompareTo(b.Start));
            _selected = null; Timeline.Selected = null;
            BuildProps(null);
            MarkDirty();
            Status($"已切分为 {list.Count} 段");
        }

        // ---------- 导出 ----------
        void OnExport(object sender, RoutedEventArgs e)
        {
            if (_ctx.Timeline.Length < 0.1) { MessageBox.Show(this, "时间线为空，先放点素材。"); return; }

            var lost = _ctx.Materials.Where(m => m.Missing).ToList();
            if (lost.Count > 0)
            {
                var names = string.Join("\n", lost.Take(6).Select(m => "· " + m.Name));
                var more = lost.Count > 6 ? $"\n… 还有 {lost.Count - 6} 个" : "";
                var r = MessageBox.Show(this,
                    $"有 {lost.Count} 个素材文件找不到：\n\n{names}{more}\n\n用到这些素材的片段会导出成黑屏。要继续吗？",
                    "素材缺失", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (r != MessageBoxResult.Yes) return;
            }

            var dlg = new ExportDialog(_ctx.Project.Name, _ctx.Timeline.Width, _ctx.Timeline.Height, _ctx.Timeline.Fps) { Owner = this };
            if (dlg.ShowDialog() != true) return;
            _ = RunExport(dlg.OutputPath, dlg.OutWidth, dlg.OutHeight, dlg.OutFps, dlg.Quality);
        }

        async Task RunExport(string path, int w, int h, double fps, int crf)
        {
            var win = new ProgressWindow("正在导出", true) { Owner = this };
            win.Show();
            var doc = _ctx.Timeline;
            var oldFps = doc.Fps;
            try
            {
                _preview?.Pause();
                doc.Fps = fps;
                var plan = GraphBuilder.Build(_ctx, 0, doc.Length, w, h, false, path, _ctx.CacheDir);
                plan.Args.InsertRange(0, new[] { "-hide_banner" });
                plan.Args.InsertRange(0, new[] { "-y" });
                var rc = await Ffmpeg.RunAsync(plan.Args, _ctx.CacheDir, doc.Length, null,
                    p => win.SetProgress(p), win.Token);
                win.Close();
                if (rc == 0 && File.Exists(path))
                {
                    Status("导出完成：" + path);
                    if (MessageBox.Show(this, "导出完成，打开所在文件夹？", "Quiddre Video", MessageBoxButton.YesNo) == MessageBoxResult.Yes)
                        System.Diagnostics.Process.Start("explorer.exe", "/select," + path);
                }
                else Status("导出失败，检查设置里的 FFmpeg 路径");
            }
            catch (Exception ex)
            {
                win.Close();
                MessageBox.Show(this, "导出失败：" + ex.Message);
            }
            finally { doc.Fps = oldFps; }
        }

        // ---------- 设置 ----------
        /// <summary>
        /// 自动播放测试：加载工程 → 播放 → 连续采样播放头，记录每次卡顿与跳帧。
        /// 判定标准：两次采样之间真实耗时超过 250ms 就算一次停顿；播放头一次跳超 1 秒算跳帧。
        /// </summary>
        public async void RunPlayTest(string projectRoot)
        {
            var log = Path.Combine(Path.GetTempPath(), "quiddre_playtest.log");
            var lines = new List<string>();
            try
            {
                // 等窗口真正显示出来：MediaElement 没有渲染表面时打不开文件
                try
                {
                    WindowState = WindowState.Normal;
                    Topmost = true;
                    Left = 40; Top = 40;
                    Width = 1400; Height = 880;
                    Activate();
                }
                catch { }
                await Task.Delay(1500);
                UpdateLayout();
                lines.Add($"预热前 画面尺寸: {PlayerSurface.ActualWidth:0}x{PlayerSurface.ActualHeight:0}，窗口 {Width:0}x{Height:0}，状态 {WindowState}");
                LoadProject(ProjectContext.Open(projectRoot));
                var sw = System.Diagnostics.Stopwatch.StartNew();
                double lastT = -1, lastWall = 0, maxGap = 0, maxJump = 0;
                int stalls = 0, jumps = 0;
                var detail = new List<string>();

                _preview.Error += m => { if (detail.Count < 40) detail.Add("预览错误: " + m); };
                _preview.BusyChanged += (b, m) => { if (b && detail.Count < 40) detail.Add("忙: " + m); };

                _preview.PlayheadChanged += t =>
                {
                    double wall = sw.Elapsed.TotalSeconds;
                    // 人为暂停期间播放头本来就不动，不算抖
                    if (!_preview.IsPlaying) { lastT = t; lastWall = wall; return; }
                    if (lastT >= 0)
                    {
                        double dw = wall - lastWall;
                        double dt = t - lastT;
                        if (dw > 0.25)
                        {
                            stalls++;
                            if (dw > maxGap) maxGap = dw;
                            if (detail.Count < 30) detail.Add($"停顿 {dw:0.00}s，播放头 {t:0.00}s（这一格前进 {dt:0.00}s）");
                        }
                        else if (dt > 1.0)
                        {
                            jumps++;
                            if (dt > maxJump) maxJump = dt;
                            if (detail.Count < 30) detail.Add($"跳帧 {dt:0.00}s，跳到 {t:0.00}s");
                        }
                    }
                    lastT = t;
                    lastWall = wall;
                };

                _preview.Play();
                // 可选的「暂停补渲」实验：播 6 秒停 15 秒再播，
                // 验证暂停期间后台把整条补齐、再播时没有边播边渲的抖动
                if (Environment.GetEnvironmentVariable("QVIDEO_PAUSE_TEST") == "1")
                {
                    // 等真正播起来（前置渲好、播放头开始走）再暂停，模拟「看几秒就停手改参数」
                    var t0 = DateTime.UtcNow;
                    while (_preview.Playhead < 3 && (DateTime.UtcNow - t0).TotalSeconds < 20)
                        await Task.Delay(200);
                    _preview.Pause();
                    var at = _preview.Playhead;
                    lines.Add($"暂停于 {at:0.00}s，等 15 秒补渲");
                    var secs = 15;
                    try { secs = int.Parse(Environment.GetEnvironmentVariable("QVIDEO_PAUSE_SECS") ?? "15"); } catch { }
                    lines.Add($"暂停 {secs} 秒补渲");
                    await Task.Delay(secs * 1000);
                    _preview.Play();
                    lines.Add("已再播，看下面的停顿明细");
                }
                // 测试时长默认 30 秒；要看长工程的切源点可以用 QVIDEO_PLAY_SECS 拉长
                var playSecs = 30.0;
                try
                {
                    var ps = Environment.GetEnvironmentVariable("QVIDEO_PLAY_SECS");
                    if (ps != null && double.TryParse(ps, out var pv) && pv > 0) playSecs = pv;
                }
                catch { }
                var tmr = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(playSecs) };
                tmr.Tick += (s, e) =>
                {
                    tmr.Stop();
                    lines.Add($"时间线总长: {_ctx.Timeline.Length:0.00}s");
                    lines.Add($"播放到: {_preview.Playhead:0.00}s");
                    lines.Add($"IsPlaying: {_preview.IsPlaying}");
                    lines.Add($"状态栏: {StatusText.Text}");
                    try
                    {
                        lines.Add($"画面尺寸: {PlayerSurface.ActualWidth}x{PlayerSurface.ActualHeight}");
                        lines.Add($"窗口可见: {IsVisible}  窗口状态: {WindowState}");
                    }
                    catch (Exception ex2) { lines.Add("Player 状态读取失败: " + ex2.Message); }
                    lines.Add($"停顿次数: {stalls}，最长停顿 {maxGap:0.00}s");
                    lines.Add($"跳帧次数: {jumps}，最大跳帧 {maxJump:0.00}s");
                    lines.Add("--- 明细 ---");
                    lines.AddRange(detail);
                    File.WriteAllLines(log, lines);
                    Close();
                };
                tmr.Start();
            }
            catch (Exception ex)
            {
                File.WriteAllText(log, "测试失败: " + ex);
                Close();
            }
        }

        void OnSettings(object sender, RoutedEventArgs e)
        {
            var dlg = new SettingsDialog() { Owner = this };
            if (dlg.ShowDialog() != true) return;
            Settings.Save();
            Ffmpeg.Init(Settings.Current);
            FfmpegLabel.Text = Ffmpeg.Exe;
            if (_preview != null) _preview.Volume = VolumeSlider.Value;
            Status("设置已保存");
        }
    }
}
