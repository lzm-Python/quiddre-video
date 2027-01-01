using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json.Serialization;

namespace Quiddre
{
    public enum ClipKind { Video, Image, Audio, Text, Sequence }

    /// <summary>转场。这一版用"入场"的方式实现：片段开头 d 秒内完成过渡，
    /// 不做时间轴重叠，所以不会打乱后面片段的位置。
    /// 编号只往后加，旧工程里的数字含义不能变。</summary>
    public enum TransitionType
    {
        None = 0, Dissolve = 1, SlideLeft = 2, SlideUp = 3, SlideDown = 4, ZoomIn = 5,
        SlideRight = 6, Whip = 7, Bounce = 8, Diagonal = 9, FadeBlack = 10, FlashWhite = 11
    }

    /// <summary>滤镜预设。枚举值只往后加，别动已有编号，否则旧工程会串味。</summary>
    public enum ColorPreset
    {
        None = 0, Clear = 1, Warm = 2, Cool = 3, Cinema = 4,
        Mono = 5, Retro = 6, Vivid = 7, Fade = 8
    }

    public class MediaItem
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string Path { get; set; }
        public string Name { get; set; }
        public double Duration { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public double Fps { get; set; }
        public bool HasVideo { get; set; }
        public bool HasAudio { get; set; }
        public string Thumb { get; set; }

        /// <summary>原片字节数。2.5.0 起导入时记下来，找回素材时靠"文件名 + 大小"认人；
        /// 老工程没这个字段就是 0，只能按文件名唯一匹配。</summary>
        public long SizeBytes { get; set; }

        /// <summary>代理文件路径。素材原片太大、解码跟不上时，预览走这份低码率副本，导出仍然用原片。</summary>
        public string ProxyPath { get; set; }
        /// <summary>代理的高度（360 / 480 / 720），界面上标出来，免得用户以为画质掉了。</summary>
        public int ProxyHeight { get; set; }

        [JsonIgnore]
        public bool HasProxy => !string.IsNullOrWhiteSpace(ProxyPath) && System.IO.File.Exists(ProxyPath);

        /// <summary>素材原始文件还在不在。不在的时候界面上要标出来，否则导出黑屏找不到原因。</summary>
        [JsonIgnore]
        public bool Missing => !string.IsNullOrWhiteSpace(Path) && !System.IO.File.Exists(Path);

        [JsonIgnore]
        public string MissingLabel => Missing ? "⚠ 文件缺失" : "";

        public ClipKind Kind
        {
            get
            {
                var ext = System.IO.Path.GetExtension(Path ?? "").ToLowerInvariant();
                if (ext == ".png" || ext == ".jpg" || ext == ".jpeg" || ext == ".bmp" || ext == ".webp" || ext == ".gif")
                    return ClipKind.Image;
                if (!HasVideo) return ClipKind.Audio;
                return ClipKind.Video;
            }
        }
    }

    public class ColorSpec
    {
        public double Brightness { get; set; } = 0;   // -1 ~ 1
        public double Contrast { get; set; } = 1;     // 0.3 ~ 2
        public double Saturation { get; set; } = 1;   // 0 ~ 2.5
        public double Temperature { get; set; } = 0;  // -1 冷 ~ 1 暖
        public double Highlight { get; set; } = 0;    // -1 压高光 ~ 1 提亮高光
        public double Shadow { get; set; } = 0;       // -1 提暗部 ~ 1 压暗部
        public double Sharpen { get; set; } = 0;      // 0 ~ 1
        public double Vignette { get; set; } = 0;     // 0 ~ 1
        public ColorPreset Preset { get; set; } = ColorPreset.None;

        public bool IsDefault => Preset == ColorPreset.None
            && Math.Abs(Brightness) < 0.001 && Math.Abs(Contrast - 1) < 0.001
            && Math.Abs(Saturation - 1) < 0.001 && Math.Abs(Temperature) < 0.001
            && Math.Abs(Highlight) < 0.001 && Math.Abs(Shadow) < 0.001
            && Math.Abs(Sharpen) < 0.001 && Math.Abs(Vignette) < 0.001;
    }

    public class TextSpec
    {
        public string Content { get; set; } = "文字";
        public double FontSize { get; set; } = 56;
        public string Color { get; set; } = "#FFFFFF";
        public double X { get; set; } = 0;
        public double Y { get; set; } = 380;
        public bool Shadow { get; set; } = true;
        public double Border { get; set; } = 0;          // 描边宽度，0 表示不描边
        public string BorderColor { get; set; } = "#000000";
        public string BgColor { get; set; } = "";        // 空表示不加底色条
        public double BgPad { get; set; } = 10;
        public bool Bold { get; set; }
    }

    public class TransitionSpec
    {
        public TransitionType Type { get; set; } = TransitionType.None;
        public double Duration { get; set; } = 0.5;
    }

    /// <summary>
    /// 去水印区域。X/Y/W/H 都是 0–1 的相对比例（相对画面左上角与宽高），
    /// 与素材分辨率无关，这样 Agnes 在预览图上框一下就能直接换算。
    /// </summary>
    public class DelogoSpec
    {
        public bool Enabled { get; set; }
        public double X { get; set; }
        public double Y { get; set; }
        public double W { get; set; }
        public double H { get; set; }
    }

    /// <summary>
    /// 蒙版。X/Y 是蒙版中心在画面里的相对位置（0~1），W/H 是相对画幅的宽高占比，
    /// Feather 是羽化边宽（同样按宽高占比算），羽化做好之后边缘是渐隐的，不会有硬切口。
    /// </summary>
    public class MaskSpec
    {
        public bool Enabled { get; set; }
        /// <summary>rect 矩形 / ellipse 椭圆。</summary>
        public string Shape { get; set; } = "rect";
        public double X { get; set; } = 0.5;
        public double Y { get; set; } = 0.5;
        public double W { get; set; } = 0.6;
        public double H { get; set; } = 0.6;
        public double Feather { get; set; } = 0.04;
        /// <summary>反转：只留蒙版外面那圈。</summary>
        public bool Invert { get; set; }
    }

    /// <summary>
    /// 抠像（绿幕/蓝幕）。Color 是要抠掉的颜色，Similarity 控制容差，
    /// Blend 控制边缘过渡宽度，两者都按 ffmpeg chromakey 的口径给。
    /// </summary>
    public class KeyColorSpec
    {
        public bool Enabled { get; set; }
        public string Color { get; set; } = "#00FF00";
        public double Similarity { get; set; } = 0.30;
        public double Blend { get; set; } = 0.08;
    }

    /// <summary>
    /// 变速曲线上的一个点。T 是相对片段起点的秒数，Speed 是那一段的倍速。
    /// 段内按恒定速度走（跟剪映的曲线变速一样是分段的），曲线只是把这些段连起来。
    /// </summary>
    public class SpeedPoint
    {
        public double T { get; set; }
        public double Speed { get; set; } = 1;
    }

    /// <summary>叠加在片段上的效果，可以叠很多层，按列表顺序串进滤镜链。
    /// 跟剪映的"特效"不同，这里的效果是参数，不改源文件，随时能删。</summary>
    public class EffectSpec
    {
        public string Type { get; set; } = "blur";   // blur / sharpen / glow / noise / chroma / oldfilm / vignette / grain
        public double Amount { get; set; } = 0.35;   // 0 ~ 1
    }

    /// <summary>
    /// 关键帧。T 是相对片段起点的秒数，V 是该参数在这一点上的值。
    /// 只存"打过点"的属性，没打点的属性仍旧走片段上的那个固定值，
    /// 这样老工程照旧，也不会因为加了关键帧就到处变味。
    /// </summary>
    public class Keyframe
    {
        public double T { get; set; }
        public double V { get; set; }
        /// <summary>linear / in（加速）/ out（减速）/ inout（两头慢）/ bezier（用下面四个控制点）。</summary>
        public string Ease { get; set; } = "linear";
        /// <summary>
        /// 贝塞尔控制点，取值 0~1，跟 CSS cubic-bezier 一个意思：
        /// 起点(0,0) → (X1,Y1) → (X2,Y2) → 终点(1,1)，横轴是时间进度，纵轴是数值进度。
        /// 四个都为空时走 Ease 预设，老工程不受影响。
        /// </summary>
        public double? X1 { get; set; }
        public double? Y1 { get; set; }
        public double? X2 { get; set; }
        public double? Y2 { get; set; }

        [JsonIgnore]
        public bool IsBezier => X1.HasValue && Y1.HasValue && X2.HasValue && Y2.HasValue;

        public Keyframe Dup() => new Keyframe
        {
            T = T, V = V, Ease = Ease, X1 = X1, Y1 = Y1, X2 = X2, Y2 = Y2
        };
    }

    /// <summary>片段上的关键帧通道。用固定字段而不是字典，JSON 好看，前端也好写。</summary>
    public class KeyTrack
    {
        public List<Keyframe> X { get; set; }
        public List<Keyframe> Y { get; set; }
        public List<Keyframe> Rotation { get; set; }
        public List<Keyframe> Scale { get; set; }
        public List<Keyframe> Volume { get; set; }
        public List<Keyframe> Opacity { get; set; }
        /// <summary>
        /// 蒙版四个通道，值都是 0~1 的归一化坐标（中心点与宽高），
        /// 跟 MaskSpec 上的静态参数同一套口径，只是能随时间动。
        /// </summary>
        public List<Keyframe> MaskX { get; set; }
        public List<Keyframe> MaskY { get; set; }
        public List<Keyframe> MaskW { get; set; }
        public List<Keyframe> MaskH { get; set; }
        /// <summary>蒙版羽化边宽（0~1，按宽度折算成像素），可打点。</summary>
        public List<Keyframe> MaskFeather { get; set; }
        /// <summary>抠像容差与边缘过渡，0~1，可打点（关键帧模式走 RGB 色距近似）。</summary>
        public List<Keyframe> KeySimilarity { get; set; }
        public List<Keyframe> KeyBlend { get; set; }

        [JsonIgnore]
        public bool Any => (X?.Count ?? 0) + (Y?.Count ?? 0) + (Rotation?.Count ?? 0)
                         + (Scale?.Count ?? 0) + (Volume?.Count ?? 0) + (Opacity?.Count ?? 0)
                         + (MaskX?.Count ?? 0) + (MaskY?.Count ?? 0) + (MaskW?.Count ?? 0) + (MaskH?.Count ?? 0)
                         + (MaskFeather?.Count ?? 0) + (KeySimilarity?.Count ?? 0) + (KeyBlend?.Count ?? 0) > 0;

        public KeyTrack Copy() => new KeyTrack
        {
            X = X == null ? null : X.Select(k => k.Dup()).ToList(),
            Y = Y == null ? null : Y.Select(k => k.Dup()).ToList(),
            Rotation = Rotation == null ? null : Rotation.Select(k => k.Dup()).ToList(),
            Scale = Scale == null ? null : Scale.Select(k => k.Dup()).ToList(),
            Volume = Volume == null ? null : Volume.Select(k => k.Dup()).ToList(),
            Opacity = Opacity == null ? null : Opacity.Select(k => k.Dup()).ToList(),
            MaskX = MaskX == null ? null : MaskX.Select(k => k.Dup()).ToList(),
            MaskY = MaskY == null ? null : MaskY.Select(k => k.Dup()).ToList(),
            MaskW = MaskW == null ? null : MaskW.Select(k => k.Dup()).ToList(),
            MaskH = MaskH == null ? null : MaskH.Select(k => k.Dup()).ToList(),
            MaskFeather = MaskFeather == null ? null : MaskFeather.Select(k => k.Dup()).ToList(),
            KeySimilarity = KeySimilarity == null ? null : KeySimilarity.Select(k => k.Dup()).ToList(),
            KeyBlend = KeyBlend == null ? null : KeyBlend.Select(k => k.Dup()).ToList(),
        };
    }

    public class Clip
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string MaterialId { get; set; }
        /// <summary>复合片段的来源时间线 id（Kind=Sequence 时有效）。指向 timelines/&lt;id&gt;.json。</summary>
        public string SeqId { get; set; }
        public ClipKind Kind { get; set; } = ClipKind.Video;
        public string Name { get; set; } = "";
        public double Start { get; set; }
        public double In { get; set; }
        public double Duration { get; set; } = 1;
        public double Speed { get; set; } = 1;
        public double Volume { get; set; } = 1;
        public bool Muted { get; set; }
        public double Opacity { get; set; } = 1;
        public double X { get; set; }
        public double Y { get; set; }
        public double Scale { get; set; } = 1;
        public double Rotation { get; set; }
        public double FadeIn { get; set; }
        public double FadeOut { get; set; }
        /// <summary>声音自己的淡入淡出，跟画面色分开，剪映也是分开的两组。</summary>
        public double AudioFadeIn { get; set; }
        public double AudioFadeOut { get; set; }
        /// <summary>倒放：整段按倒序渲染。ffmpeg 会先把整段读进内存，超过 60 秒的片段会自动跳过。</summary>
        public bool Reverse { get; set; }
        public bool FlipH { get; set; }
        public bool FlipV { get; set; }
        /// <summary>叠加方式：normal / screen / multiply / overlay / softlight / difference / gray。
        /// 只在片段铺满整段渲染区间时生效，其余情况按普通叠加处理。</summary>
        public string Blend { get; set; } = "normal";
        public bool Denoise { get; set; }
        public double Pitch { get; set; } = 0;   // -1 低沉 ~ 1 尖细，0 原声
        public TransitionSpec Transition { get; set; } = new TransitionSpec();
        public ColorSpec Color { get; set; } = new ColorSpec();
        public TextSpec Text { get; set; }

        /// <summary>效果栈：按顺序叠加，可为空。</summary>
        public List<EffectSpec> Effects { get; set; } = new List<EffectSpec>();

        /// <summary>挂在哪个片段下面。父片段移动时子片段跟着走，删父片段时子片段一起删。
        /// 字幕、配乐、贴图最需要这个，不然每挪一下主片就要重排一遍。</summary>
        public string ParentId { get; set; }
        /// <summary>相对父片段起点的偏移，ParentId 有值时才生效。</summary>
        public double Offset { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public DelogoSpec Delogo { get; set; }

        /// <summary>蒙版。空着就是整幅画面，不受影响。</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public MaskSpec Mask { get; set; }

        /// <summary>抠像（绿幕/蓝幕）。</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public KeyColorSpec KeyColor { get; set; }

        /// <summary>
        /// 变速曲线。只有一个点时等于普通变速；两个以上按段走不同速度。
        /// 实际渲染时靠预先做好的变速中间文件，见 SpeedCurveRenderer。
        /// </summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<SpeedPoint> SpeedCurve { get; set; }

        /// <summary>关键帧。空着就是静态参数，跟以前完全一样。</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public KeyTrack Keys { get; set; }

        [JsonIgnore] public double End => Start + Duration;
        [JsonIgnore] public bool HasVisual => Kind == ClipKind.Video || Kind == ClipKind.Image || Kind == ClipKind.Text
                                            || Kind == ClipKind.Sequence;

        /// <summary>时间线上显示的标题：文字片段显示正文，复合片段显示它自己那条时间线的名字。</summary>
        public string DisplayName()
        {
            var n = Kind == ClipKind.Text ? (Text?.Content ?? "文字")
                  : Kind == ClipKind.Sequence ? (string.IsNullOrWhiteSpace(Name) ? "复合片段" : Name)
                  : Name;
            if (string.IsNullOrWhiteSpace(n)) n = Kind.ToString();
            return n.Length > 40 ? n.Substring(0, 40) : n;
        }

        /// <summary>老工程反序列化后 Color/Transition 可能是 null，所有读写都走这里。</summary>
        public ColorSpec ColorOr() => Color ??= new ColorSpec();
        public TransitionSpec TransitionOr() => Transition ??= new TransitionSpec();
        public TextSpec TextOr() => Text ??= new TextSpec();
        public KeyTrack KeysOr() => Keys ??= new KeyTrack();
        public MaskSpec MaskOr() => Mask ??= new MaskSpec();
        public KeyColorSpec KeyColorOr() => KeyColor ??= new KeyColorSpec();

        /// <summary>有多段速度才算"曲线变速"，一个点或空列表当普通变速处理。</summary>
        [JsonIgnore]
        public bool HasSpeedCurve => SpeedCurve != null && SpeedCurve.Count >= 2
            && SpeedCurve.Any(p => Math.Abs(p.Speed - 1) > 0.001);

        /// <summary>
        /// 把越界的数值拉回合法区间。网页版、桌面壳、直接调 API 的脚本都走这一条：
        /// 负起点、0 时长、超过 20 倍的速度写进工程只会在渲染时炸，这里一次性拧回来。
        /// 幂等，重复调用无副作用。
        /// </summary>
        public void Sanitize()
        {
            if (double.IsNaN(Start) || Start < 0) Start = 0;
            if (double.IsNaN(In) || In < 0) In = 0;
            if (double.IsNaN(Duration) || Duration < 0.05) Duration = 0.05;
            if (double.IsNaN(Speed)) Speed = 1;
            Speed = Math.Min(20, Math.Max(0.05, Speed));
            if (double.IsNaN(Volume) || Volume < 0) Volume = 0;
            if (double.IsNaN(Opacity)) Opacity = 1;
            Opacity = Math.Min(1, Math.Max(0, Opacity));
        }

        public Clip Clone() => new Clip
        {
            Id = Guid.NewGuid().ToString("N"), MaterialId = MaterialId, SeqId = SeqId, Kind = Kind, Name = Name,
            Start = Start, In = In, Duration = Duration, Speed = Speed, Volume = Volume, Muted = Muted,
            Opacity = Opacity, X = X, Y = Y, Scale = Scale, Rotation = Rotation, FadeIn = FadeIn, FadeOut = FadeOut,
            AudioFadeIn = AudioFadeIn, AudioFadeOut = AudioFadeOut,
            Reverse = Reverse, FlipH = FlipH, FlipV = FlipV, Blend = Blend,
            Denoise = Denoise, Pitch = Pitch,
            Transition = new TransitionSpec { Type = Transition.Type, Duration = Transition.Duration },
            Color = new ColorSpec
            {
                Brightness = Color.Brightness, Contrast = Color.Contrast, Saturation = Color.Saturation,
                Temperature = Color.Temperature, Highlight = Color.Highlight, Shadow = Color.Shadow,
                Sharpen = Color.Sharpen, Vignette = Color.Vignette, Preset = Color.Preset
            },
            Text = Text == null ? null : new TextSpec
            {
                Content = Text.Content, FontSize = Text.FontSize, Color = Text.Color, X = Text.X, Y = Text.Y,
                Shadow = Text.Shadow, Border = Text.Border, BorderColor = Text.BorderColor,
                BgColor = Text.BgColor, BgPad = Text.BgPad, Bold = Text.Bold
            },
            Delogo = Delogo == null ? null : new DelogoSpec { Enabled = Delogo.Enabled, X = Delogo.X, Y = Delogo.Y, W = Delogo.W, H = Delogo.H },
            Mask = Mask == null ? null : new MaskSpec
            {
                Enabled = Mask.Enabled, Shape = Mask.Shape, X = Mask.X, Y = Mask.Y,
                W = Mask.W, H = Mask.H, Feather = Mask.Feather, Invert = Mask.Invert
            },
            KeyColor = KeyColor == null ? null : new KeyColorSpec
            {
                Enabled = KeyColor.Enabled, Color = KeyColor.Color,
                Similarity = KeyColor.Similarity, Blend = KeyColor.Blend
            },
            SpeedCurve = SpeedCurve == null ? null : SpeedCurve.Select(p => new SpeedPoint { T = p.T, Speed = p.Speed }).ToList(),
            Effects = (Effects ?? new List<EffectSpec>())
                .Select(e => new EffectSpec { Type = e.Type, Amount = e.Amount }).ToList(),
            Keys = Keys?.Copy(),
            ParentId = ParentId, Offset = Offset
        };
    }

    public enum TrackType { Video, Audio, Text }

    public class Track
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public TrackType Type { get; set; } = TrackType.Video;
        public string Name { get; set; } = "视频 1";
        public bool Muted { get; set; }
        public bool Hidden { get; set; }
        public List<Clip> Clips { get; set; } = new List<Clip>();
        public double Length => Clips.Count == 0 ? 0 : Clips.Max(c => c.End);

        // ---------------- 同轨防撞 ----------------
        // 一条轨道同一时刻只放一个片段，想叠画面就另开轨道。三个入口（网页版拖动、
        // 桌面壳拖动、直接调 API 的脚本）都走下面这三条，别在前端各写各的：
        // 剪映也是这个规矩，同轨叠上去只会被上面那一段盖住，看着像"画面突然切了"。
        const double Eps = 0.001;

        /// <summary>挂父片段下面的（字幕、配乐）位置由父带着走，不参与防撞，
        /// 否则挪父片段会被这些子片段莫名其妙顶住。</summary>
        static bool IsFree(Clip c) => c != null && string.IsNullOrEmpty(c.ParentId);

        /// <summary>某个片段按 start/dur 摆在轨道上，会不会压到别的片段。</summary>
        public bool ClashWith(Clip self, double start, double dur)
        {
            var end = start + dur;
            foreach (var o in Clips)
            {
                if (o == null || ReferenceEquals(o, self) || (self != null && o.Id == self.Id)) continue;
                if (!IsFree(o)) continue;
                if (start < o.End - Eps && end > o.Start + Eps) return true;
            }
            return false;
        }

        /// <summary>
        /// 整段平移：把想要落的位置挪到离它最近的、不压到邻片的位置，也就是"顶住"。
        /// 找不到（这条轨道上没有这么宽的空档）就退回 origStart——那是它原来的位置，本来就合法。
        /// 返回 false 表示没动，调用方别报"已经调整过"。
        /// </summary>
        public double FitMove(Clip self, double origStart, double wantStart, out bool adjusted)
        {
            adjusted = false;
            if (self == null || !string.IsNullOrEmpty(self.ParentId)) return Math.Max(0, wantStart);
            if (wantStart < 0) wantStart = 0;
            var dur = Math.Max(0.05, self.Duration);
            // 原来就叠着的（旧工程）不硬拆：让它保持原样挪动，等它自己挪出重叠以后才开始管。
            // 否则用户一碰就会被弹到一个"合法"位置，比叠着还莫名其妙。
            if (ClashWith(self, origStart, dur)) return Math.Round(wantStart, 3);
            if (!ClashWith(self, wantStart, dur)) return Math.Round(wantStart, 3);

            var cands = new List<double> { 0 };
            foreach (var o in Clips)
            {
                if (o == null || ReferenceEquals(o, self) || o.Id == self.Id || !IsFree(o)) continue;
                cands.Add(o.End);          // 贴在这个片子右边
                cands.Add(o.Start - dur);  // 贴在这个片子左边
            }
            var best = double.NaN;
            foreach (var c in cands)
            {
                var cs = Math.Round(Math.Max(0, c), 3);
                if (ClashWith(self, cs, dur)) continue;
                if (double.IsNaN(best) || Math.Abs(cs - wantStart) < Math.Abs(best - wantStart)) best = cs;
            }
            if (double.IsNaN(best)) return Math.Max(0, Math.Round(origStart, 3));
            adjusted = Math.Abs(best - wantStart) > Eps;
            return best;
        }

        /// <summary>
        /// 拖右边缘：起点不动，时长不能吃掉右边邻片的开头——顶住就缩回来，不是整段挪走。
        /// 起点已经在某条旧重叠里就不管了，只禁止越拉越长；不然打开老工程一动就跳。
        /// </summary>
        public double FitDurationRight(Clip self, double wantDur, out bool adjusted)
        {
            adjusted = false;
            if (self == null || !string.IsNullOrEmpty(self.ParentId)) return Math.Max(0.05, wantDur);
            if (wantDur < 0.05) wantDur = 0.05;
            var start = self.Start;
            bool legacy = false;
            double limit = double.PositiveInfinity;
            foreach (var o in Clips)
            {
                if (o == null || ReferenceEquals(o, self) || o.Id == self.Id || !IsFree(o)) continue;
                if (start >= o.Start - Eps && start < o.End - Eps) { legacy = true; break; }
                if (o.Start >= start && o.Start < limit) limit = o.Start;
            }
            if (legacy || double.IsInfinity(limit)) return Math.Round(wantDur, 3);
            var cap = Math.Max(0.05, Math.Round(limit - start, 3));
            if (wantDur > cap) { adjusted = true; return cap; }
            return Math.Round(wantDur, 3);
        }

        /// <summary>拖左边缘：右端不动，起点不能越过左边邻片的末尾。</summary>
        public double FitStartLeft(Clip self, double origStart, double wantStart, out bool adjusted)
        {
            adjusted = false;
            if (self == null || !string.IsNullOrEmpty(self.ParentId)) return Math.Max(0, wantStart);
            if (wantStart < 0) wantStart = 0;
            if (wantStart >= origStart - Eps) return Math.Round(wantStart, 3);  // 往右缩，碰不到人
            var limit = 0.0;
            foreach (var o in Clips)
            {
                if (o == null || ReferenceEquals(o, self) || o.Id == self.Id || !IsFree(o)) continue;
                if (o.End <= origStart + Eps && o.End > limit) limit = o.End;
            }
            if (wantStart < limit - Eps) { adjusted = true; return Math.Round(limit, 3); }
            return Math.Round(wantStart, 3);
        }
    }

    public class TimelineDoc
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string Name { get; set; } = "时间线 01";
        public int Width { get; set; } = 1920;
        public int Height { get; set; } = 1080;
        public double Fps { get; set; } = 30;
        public string Background { get; set; } = "#000000";
        public List<Track> Tracks { get; set; } = new List<Track>();
        public double Length => Tracks.Count == 0 ? 0 : Tracks.Max(t => t.Length);

        public static TimelineDoc CreateDefault()
        {
            var doc = new TimelineDoc();
            doc.Tracks.Add(new Track { Type = TrackType.Video, Name = "主轨" });
            doc.Tracks.Add(new Track { Type = TrackType.Video, Name = "叠加轨" });
            doc.Tracks.Add(new Track { Type = TrackType.Audio, Name = "音频" });
            doc.Tracks.Add(new Track { Type = TrackType.Text, Name = "文字" });
            return doc;
        }

        public Clip FindClip(string id)
        {
            foreach (var t in Tracks) foreach (var c in t.Clips) if (c.Id == id) return c;
            return null;
        }

        public Track FindTrackOf(Clip clip) => Tracks.FirstOrDefault(t => t.Clips.Contains(clip));

        /// <summary>把片段按起点重新排一遍，属性面板改数值后调用，防止时间线渲染顺序错乱。</summary>
        public void Normalize()
        {
            foreach (var t in Tracks)
            {
                // 负起点/0 时长这类越界值一律在这里拧回合法区间，渲染前不用再各自兜底
                foreach (var c in t.Clips) c?.Sanitize();
                t.Clips.Sort((a, b) => a.Start.CompareTo(b.Start));
            }
        }

        /// <summary>
        /// 已经存在的同轨重叠。只报出来给人看，不自动拆——那是用户自己剪过的位置，
        /// 一打开工程就被挪走比叠着还气人。挂父片段的子片段不算，它们本来就允许叠。
        /// </summary>
        public List<(string trackId, string trackName, Clip a, Clip b)> FindOverlaps()
        {
            var list = new List<(string, string, Clip, Clip)>();
            foreach (var t in Tracks)
            {
                var cs = t.Clips.Where(c => c != null && string.IsNullOrEmpty(c.ParentId))
                                .OrderBy(c => c.Start).ToList();
                for (int i = 0; i < cs.Count; i++)
                    for (int j = i + 1; j < cs.Count; j++)
                    {
                        if (cs[j].Start >= cs[i].End - 0.001) break;  // 后面的更靠右，不必再找
                        list.Add((t.Id, t.Name, cs[i], cs[j]));
                    }
            }
            return list;
        }

        /// <summary>
        /// 把同轨重叠压成一条条"区间带"：同一条轨道上挨着的几处重叠并成一段，
        /// 时间线照着带子画斜纹就行，不用一角一角去比。带的起止是被盖住的真实时间段，
        /// count 是这段里叠了几处，宽度太窄时也得留得下 2px，不然人根本看不见。
        /// </summary>
        public List<(string trackId, string trackName, double from, double to, int count)> FindOverlapBands()
        {
            var list = new List<(string, string, double, double, int)>();
            foreach (var t in Tracks)
            {
                if (t?.Clips == null) continue;
                var cs = t.Clips.Where(c => c != null && string.IsNullOrEmpty(c.ParentId))
                                .OrderBy(c => c.Start).ThenBy(c => c.End).ToList();
                double from = 0, to = 0;
                int cnt = 0;
                for (int i = 0; i < cs.Count; i++)
                    for (int j = i + 1; j < cs.Count; j++)
                    {
                        if (cs[j].Start >= cs[i].End - 0.001) break;
                        var a = Math.Round(Math.Max(cs[i].Start, cs[j].Start), 3);
                        var b = Math.Round(Math.Min(cs[i].End, cs[j].End), 3);
                        if (b - a <= 0.001) continue;
                        if (cnt > 0 && a <= to + 0.01)
                        {
                            to = Math.Max(to, b);
                            cnt++;
                        }
                        else
                        {
                            if (cnt > 0) list.Add((t.Id, t.Name, from, to, cnt));
                            from = a; to = b; cnt = 1;
                        }
                    }
                if (cnt > 0) list.Add((t.Id, t.Name, from, to, cnt));
            }
            return list;
        }

        /// <summary>
        /// 把同轨重叠排开：每条轨道按起点顺一遍，后一段顶到前一段末尾，依次往后顺推。
        /// 只动起点——时长、入点、速度一概不碰，排开是腾地方，不是重新剪一遍。
        /// 只有用户明确点"排开重叠处"才跑，打开工程时绝不自动调这个。
        /// 挂父片段的子片段不参与（位置由父带着走），父片段挪多远，子片段跟着挪多远。
        /// apply=false 只算不动，先给人看要挪几处、挪到哪，再决定要不要真排。
        /// </summary>
        public List<(string trackName, string clipName, double from, double to)> TidyOverlaps(bool apply = true)
        {
            var moved = new List<(string, string, double, double)>();
            foreach (var t in Tracks)
            {
                if (t?.Clips == null) continue;
                var cs = t.Clips.Where(c => c != null && string.IsNullOrEmpty(c.ParentId))
                                .OrderBy(c => c.Start).ThenBy(c => c.End).ToList();
                double prevEnd = double.NegativeInfinity;
                foreach (var c in cs)
                {
                    var from = c.Start;
                    var to = Math.Round(from, 3);
                    if (!double.IsNegativeInfinity(prevEnd) && to < prevEnd - 0.001) to = Math.Round(prevEnd, 3);
                    if (Math.Abs(to - from) > 0.001)
                    {
                        var delta = Math.Round(to - from, 3);
                        if (apply)
                        {
                            c.Start = to;
                            // 挂在它下面的字幕、贴图、配乐整块跟着走，别把父子撕开
                            foreach (var t2 in Tracks)
                            {
                                if (t2?.Clips == null) continue;
                                foreach (var ch in t2.Clips.Where(x => x != null && x.ParentId == c.Id))
                                {
                                    ch.Start = Math.Max(0, Math.Round(ch.Start + delta, 3));
                                    ch.Offset = Math.Round(ch.Start - c.Start, 3);
                                }
                            }
                        }
                        moved.Add((t.Name, c.DisplayName(), Math.Round(from, 3), to));
                    }
                    prevEnd = Math.Max(prevEnd, to + Math.Max(0.05, c.Duration));
                }
                if (apply) t.Clips.Sort((a, b) => a.Start.CompareTo(b.Start));
            }
            return moved;
        }
    }

    public class ProjectDoc
    {
        public string Name { get; set; } = "未命名项目";
        public int Width { get; set; } = 1920;
        public int Height { get; set; } = 1080;
        public double Fps { get; set; } = 30;
        public string Background { get; set; } = "#000000";
        /// <summary>界面主题：dark / light，随工程走，换电脑打开同一工程也一致。</summary>
        public string UiTheme { get; set; }
        public string Created { get; set; } = DateTime.Now.ToString("s");
        public string Updated { get; set; } = DateTime.Now.ToString("s");
    }

    public class AppSettings
    {
        public string FfmpegPath { get; set; }
        public string FontPath { get; set; }
        public string WhisperModel { get; set; }
        public string LastProject { get; set; }
        public double PreviewVolume { get; set; } = 0.8;
        public int CacheDays { get; set; } = 7;
        /// <summary>导入时自动生成 480p 代理。默认关，老机器上开一次导入大文件会有几秒等待。</summary>
        public bool ProxyOnImport { get; set; }
        /// <summary>编辑停下几秒后自动重建预览缓存。默认开，这是治播放卡顿的关键。</summary>
        public bool AutoCache { get; set; } = true;
        /// <summary>预览缓存的高度，宽度按工程比例算。</summary>
        public int CacheHeight { get; set; } = 480;
    }
}
