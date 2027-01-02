using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace Quiddre
{
    public class RenderPlan
    {
        public List<string> Args = new List<string>();
        public bool HasAudio;
        public double Duration;
    }

    /// <summary>导出参数。为空时按老规矩：预览 ultrafast/crf30，成片 medium/crf18。</summary>
    public class ExportOptions
    {
        public int BitrateKbps { get; set; }        // > 0 时用固定码率，压过 crf
        public string Preset { get; set; }          // ultrafast / veryfast / medium / slow
        public bool Gif { get; set; }
        public double Fps { get; set; }             // > 0 时改输出帧率
        public int GifColors { get; set; } = 128;
        /// <summary>响度对齐到短视频平台的 -14 LUFS，避免上传后被压得忽大忽小。</summary>
        public bool Loudnorm { get; set; }
        /// <summary>硬件编码：nv（NVIDIA）/ qsv（Intel）/ amf（AMD），空表示用 libx264。</summary>
        public string Hw { get; set; }
    }

    public static class GraphBuilder
    {
        static string N(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

        /// <summary>滤镜预设，返回接在调色链里的片段。都为 yuv 域可用的滤镜。</summary>
        static string PresetChain(ColorPreset p)
        {
            switch (p)
            {
                case ColorPreset.Clear:  return ",eq=contrast=1.06:saturation=1.10,unsharp=5:5:0.5";
                case ColorPreset.Warm:   return ",colorbalance=rs=0.10:gs=0.02:bs=-0.10,eq=saturation=1.08";
                case ColorPreset.Cool:   return ",colorbalance=rs=-0.10:gs=0.00:bs=0.12,eq=saturation=1.05";
                case ColorPreset.Cinema: return ",curves=master='0/0 0.25/0.20 0.75/0.80 1/1',eq=contrast=1.12:saturation=0.92";
                case ColorPreset.Mono:   return ",hue=s=0,eq=contrast=1.10";
                case ColorPreset.Retro:  return ",curves=master='0/0.06 0.5/0.52 1/0.94',eq=saturation=0.78:contrast=1.04,colorbalance=rs=0.06:bs=-0.05";
                case ColorPreset.Vivid:  return ",eq=saturation=1.35:contrast=1.12";
                case ColorPreset.Fade:   return ",curves=master='0/0.10 1/0.92',eq=saturation=0.85";
                default: return "";
            }
        }

        /// <summary>叠加方式映射到 ffmpeg 的 blend 模式。返回 null 表示普通叠加。</summary>
        static string BlendMode(string blend)
        {
            switch ((blend ?? "").Trim().ToLowerInvariant())
            {
                case "screen": return "screen";
                case "multiply": return "multiply";
                case "overlay": return "overlay";
                case "softlight": return "softlight";
                case "difference": return "difference";
                case "gray": return "normal";
                default: return null;
            }
        }

        /// <summary>高光/阴影用一条 master 曲线做，两端各拉一点，比 eq 单点调亮自然。</summary>
        static string ToneCurve(double hi, double sh)
        {
            if (Math.Abs(hi) < 0.01 && Math.Abs(sh) < 0.01) return "";
            double y0  = Math.Max(0, Math.Min(1, 0 + sh * 0.10));
            double y25 = Math.Max(0, Math.Min(1, 0.25 + sh * 0.09 + hi * 0.02));
            double y50 = Math.Max(0, Math.Min(1, 0.50 + hi * 0.03));
            double y75 = Math.Max(0, Math.Min(1, 0.75 + hi * 0.09));
            double y100 = Math.Max(0, Math.Min(1, 1 + hi * 0.05));
            return $",curves=master='0/{N(y0)} 0.25/{N(y25)} 0.5/{N(y50)} 0.75/{N(y75)} 1/{N(y100)}'";
        }

        /// <summary>效果栈：按列表顺序拼成滤镜片段。每个效果只吃一个 amount，0 到 1，
        /// 这样界面上一条滑杆就够，用户不用理解每个滤镜的参数名。</summary>
        static string EffectChain(List<EffectSpec> fx)
        {
            if (fx == null || fx.Count == 0) return "";
            var sb = new StringBuilder();
            foreach (var e in fx)
            {
                if (e == null) continue;
                var a = Math.Max(0, Math.Min(1, e.Amount));
                if (a < 0.02) continue;
                switch ((e.Type ?? "").Trim().ToLowerInvariant())
                {
                    case "blur":
                        sb.Append($",gblur=sigma={N(0.4 + a * 11)}");
                        break;
                    case "glow":
                        // ffmpeg 单链做不了真正的辉光（要 split 两路），用大半径反锐化加提亮近似，
                        // 观感上接近柔光镜，成本低也不炸内存
                        sb.Append($",unsharp=13:13:{N(a * 1.9)}:13:13:0,eq=brightness={N(a * 0.055)}");
                        break;
                    case "sharpen":
                        sb.Append($",unsharp=5:5:{N(0.4 + a * 2.2)}");
                        break;
                    case "noise":
                        sb.Append($",noise=alls={N(a * 60)}:allf=t+u");
                        break;
                    case "oldfilm":
                        sb.Append($",curves=preset=vintage,noise=alls={N(8 + a * 22)}:allf=t+u,eq=saturation={N(0.75 - a * 0.35)}:contrast=1.05");
                        break;
                    case "vignette":
                        sb.Append($",vignette=angle={N(0.45 + a * 0.95)}");
                        break;
                    case "dream":
                        sb.Append($",gblur=sigma={N(a * 4)},eq=brightness={N(a * 0.10)}:saturation={N(1 + a * 0.35)}");
                        break;
                    case "tint":
                        sb.Append($",colorbalance=rs={N(a * 0.28)}:bs={N(-a * 0.28)}");
                        break;
                }
            }
            return sb.ToString();
        }

        public static RenderPlan Build(ProjectContext ctx, double t0, double t1, int outW, int outH,
            bool preview, string outputPath, string workDir, bool still = false, ExportOptions opt = null,
            TimelineDoc useDoc = null)
        {
            var doc = useDoc ?? ctx.Timeline;
            var plan = new RenderPlan { Duration = Math.Max(0.05, t1 - t0) };
            var args = plan.Args;
            var filters = new List<string>();
            int idx = 0;

            // 记录轨道序号：轨道越靠后越在上层，排序必须带上它，否则跨轨片的叠放次序会被开始时间打乱
            var videoClips = new List<(int input, Clip clip, double vs, double ve, int layer)>();
            var audioClips = new List<(int input, Clip clip, double vs, double ve)>();
            var textClips = new List<(Clip clip, double vs, double ve, int layer)>();
            var scaleFactor = outH / 1080.0;

            int layer = 0;
            foreach (var track in doc.Tracks)
            {
                int myLayer = layer++;
                if (track.Hidden) continue;
                foreach (var clip in track.Clips.OrderBy(c => c.Start))
                {
                    var vs = Math.Max(clip.Start, t0);
                    var ve = Math.Min(clip.End, t1);
                    if (ve <= vs + 0.001) continue;
                    if (clip.Kind == ClipKind.Text)
                    {
                        if (track.Type == TrackType.Text || track.Type == TrackType.Video)
                            textClips.Add((clip, vs, ve, myLayer));
                        continue;
                    }
                    // 复合片段（嵌套时间线）：已经渲成中间文件的当普通素材用，没渲好这一帧就跳过
                    MediaItem mat = null;
                    if (clip.Kind == ClipKind.Sequence) mat = SeqRenderer.Virtual(ctx, clip);
                    else mat = ctx.FindMaterial(clip.MaterialId);
                    if (mat == null || !File.Exists(mat.Path)) continue;
                    var srcPath = mat.Path;
                    var srcIn = clip.In;
                    var spd = Math.Max(0.1, clip.Speed);
                    // 曲线变速：中间文件已经生成好就直接当普通素材用（入点归零、速度归 1），
                    // 没生成好（第一次设置曲线、后台还没跑完）就先按原来的固定速度渲染，不让界面卡住。
                    if (clip.HasSpeedCurve && SpeedCurveRenderer.TryGet(ctx, mat, clip, out var vsFile))
                    {
                        srcPath = vsFile; srcIn = 0; spd = 1;
                    }
                    var srcOffset = srcIn + (vs - clip.Start) * spd;
                    var srcDur = Math.Max(0.05, (ve - vs) * spd);
                    if (mat.Kind == ClipKind.Image)
                    {
                        args.Add("-loop"); args.Add("1");
                        args.Add("-framerate"); args.Add(N(doc.Fps));
                        args.Add("-t"); args.Add(N(ve - vs));
                        args.Add("-i"); args.Add(srcPath);
                    }
                    else
                    {
                        args.Add("-ss"); args.Add(N(srcOffset));
                        args.Add("-t"); args.Add(N(srcDur));
                        args.Add("-i"); args.Add(srcPath);
                    }
                    if (clip.HasVisual && mat.HasVideo) videoClips.Add((idx, clip, vs, ve, myLayer));
                    if (mat.HasAudio && !clip.Muted && track.Type != TrackType.Text && clip.Volume > 0.001
                        && !(track.Type == TrackType.Video && clip.Muted))
                        audioClips.Add((idx, clip, vs, ve));
                    idx++;
                }
            }

            var dur = plan.Duration;
            filters.Add($"color=c={doc.Background.Replace("#", "0x")}:s={outW}x{outH}:r={N(doc.Fps)}:d={N(dur)},format=rgba[base0]");
            var cur = "base0";

            // ---- 画面：按 (轨道层级, 开始时间) 叠放 ----
            var overlayIndex = 0;
            foreach (var vc in videoClips.OrderBy(v => v.layer).ThenBy(v => v.clip.Start))
            {
                var clip = vc.clip;
                var mat = clip.Kind == ClipKind.Sequence ? SeqRenderer.Virtual(ctx, clip) : ctx.FindMaterial(clip.MaterialId);
                if (mat == null) continue;
                var mw = mat.Width > 0 ? mat.Width : outW;
                var mh = mat.Height > 0 ? mat.Height : outH;
                var fit = Math.Min((double)outW / mw, (double)outH / mh) * Math.Max(0.01, clip.Scale);
                var tw = Math.Max(2, (int)Math.Round(mw * fit));
                var th = Math.Max(2, (int)Math.Round(mh * fit));
                if (tw % 2 == 1) tw++;
                if (th % 2 == 1) th++;

                // 混合模式要两路同尺寸铺满，所以只在片段盖住整段渲染区间时启用，其余按普通叠加
                var blendMode = BlendMode(clip.Blend);
                bool grayBlend = string.Equals((clip.Blend ?? "").Trim(), "gray", StringComparison.OrdinalIgnoreCase);
                if (grayBlend) blendMode = "normal";
                bool useBlend = blendMode != null && vc.vs <= t0 + 0.001 && vc.ve >= t1 - 0.001;
                if (useBlend) { tw = outW; th = outH; }

                var sb = new StringBuilder();
                sb.Append($"[{vc.input}:v]");
                if (clip.Reverse) sb.Append("reverse,");
                if (useBlend)
                    sb.Append($"fps={N(doc.Fps)},scale={outW}:{outH}:force_original_aspect_ratio=increase,crop={outW}:{outH}");
                else
                    sb.Append($"fps={N(doc.Fps)},scale={tw}:{th}:flags=bicubic");
                if (clip.FlipH) sb.Append(",hflip");
                if (clip.FlipV) sb.Append(",vflip");
                // 放大转场：把画面先推近一点，靠 overlay 居中裁掉外圈
                if (clip.TransitionOr().Type == TransitionType.ZoomIn && !useBlend)
                    sb.Append(",scale=trunc(iw*1.14/2)*2:trunc(ih*1.14/2)*2");
                if (grayBlend) sb.Append(",hue=s=0");

                var dl = clip.Delogo;
                if (dl != null && dl.Enabled && dl.W > 0.001 && dl.H > 0.001)
                {
                    // delogo 要求整块区域落在画面内侧：x、y 至少为 1，右边和下边至少留 1 像素，
                    // 否则 ffmpeg 报 "Logo area is outside of the frame" 并整条命令失败。
                    int dx = (int)Math.Round(Math.Max(0, Math.Min(1, dl.X)) * tw);
                    int dy = (int)Math.Round(Math.Max(0, Math.Min(1, dl.Y)) * th);
                    int dw = (int)Math.Round(Math.Max(0.002, Math.Min(1, dl.W)) * tw);
                    int dh = (int)Math.Round(Math.Max(0.002, Math.Min(1, dl.H)) * th);
                    if (dx < 1) dx = 1;
                    if (dy < 1) dy = 1;
                    if (dx > tw - 3) dx = Math.Max(1, tw - 3);
                    if (dy > th - 3) dy = Math.Max(1, th - 3);
                    if (dw < 2) dw = 2;
                    if (dh < 2) dh = 2;
                    if (dx + dw > tw - 1) dw = tw - 1 - dx;
                    if (dy + dh > th - 1) dh = th - 1 - dy;
                    if (dw < 2) dw = 2;
                    if (dh < 2) dh = 2;
                    sb.Append($",delogo=x={dx}:y={dy}:w={dw}:h={dh}");
                }

                var c = clip.ColorOr();                sb.Append(PresetChain(c.Preset));
                if (Math.Abs(c.Brightness) > 0.001 || Math.Abs(c.Contrast - 1) > 0.001 || Math.Abs(c.Saturation - 1) > 0.001)
                    sb.Append($",eq=brightness={N(c.Brightness)}:contrast={N(c.Contrast)}:saturation={N(c.Saturation)}");
                if (Math.Abs(c.Temperature) > 0.001)
                    sb.Append($",colorbalance=rs={N(c.Temperature * 0.3)}:bs={N(-c.Temperature * 0.3)}");
                sb.Append(ToneCurve(c.Highlight, c.Shadow));
                if (c.Sharpen > 0.01)
                    sb.Append($",unsharp=5:5:{N(Math.Min(1.5, c.Sharpen * 1.5))}");
                if (c.Vignette > 0.01)
                    sb.Append($",vignette=angle={N(0.628 + Math.Min(1, c.Vignette) * 0.55)}");

                // 效果栈接在调色之后：调色定基调，效果叠在上面
                sb.Append(EffectChain(clip.Effects));

                // 缩放关键帧：scale 滤镜只能给固定尺寸，所以倍数变化交给 zoompan 逐帧算。
                // 只有真的打了缩放关键帧的片段才挂这一层，其余片段不付这个代价。
                var my = clip.Keys ?? new KeyTrack();
                var zExpr = KeyAnim.Expr(my.Scale, vc.vs - clip.Start, 1.0, "time");
                if (zExpr != null)
                    sb.Append($",zoompan=z='max(0.05,{zExpr})':x='iw/2-(iw/zoom/2)':y='ih/2-(ih/zoom/2)':d=1:s={tw}x{th}:fps={N(doc.Fps)}");

                sb.Append(",format=rgba");
                var rotExpr = KeyAnim.Expr(my.Rotation, vc.vs - clip.Start);
                if (rotExpr != null)
                    sb.Append($",rotate='({rotExpr})*PI/180':fillcolor=black@0");
                else if (Math.Abs(clip.Rotation) > 0.01)
                    sb.Append($",rotate={N(clip.Rotation)}*PI/180:fillcolor=black@0");
                sb.Append($",setpts=(PTS-STARTPTS)/{N(Math.Max(0.1, clip.Speed))}+{N(vc.vs - t0)}/TB");

                var tr = clip.TransitionOr();
                var transDur = 0.0;
                if (tr.Type != TransitionType.None) transDur = Math.Max(0, Math.Min(tr.Duration, (vc.ve - vc.vs) * 0.9));

                var fadeIn = Math.Max(0, clip.FadeIn);
                var fadeDelay = 0.0;
                switch (tr.Type)
                {
                    case TransitionType.Dissolve:
                        fadeIn = Math.Max(fadeIn, transDur);
                        break;
                    // 放大登场：底子先放大 1.14 倍推近，再淡上来
                    case TransitionType.ZoomIn:
                        fadeIn = Math.Max(fadeIn, transDur * 0.7);
                        break;
                    // 黑场：先让画面晚一点出现，留一小段纯黑，再淡入
                    case TransitionType.FadeBlack:
                        fadeIn = Math.Max(fadeIn, transDur * 0.65);
                        fadeDelay = transDur * 0.35;
                        break;
                    // 滑动类只配一点淡入，纯淡入会盖掉位移的方向感
                    case TransitionType.SlideLeft:
                    case TransitionType.SlideRight:
                    case TransitionType.SlideUp:
                    case TransitionType.SlideDown:
                    case TransitionType.Diagonal:
                        fadeIn = Math.Max(fadeIn, transDur * 0.45);
                        break;
                    case TransitionType.Whip:
                        fadeIn = Math.Max(fadeIn, transDur * 0.28);
                        break;
                    case TransitionType.Bounce:
                        fadeIn = Math.Max(fadeIn, transDur * 0.40);
                        break;
                }
                // 抽帧/局部渲染时 t0 > 0，淡入淡出要按"还剩多少"重算，st 不能给负数
                // 单帧图不套淡入淡出：静帧是用来定位画面的，全黑没法看
                if (still) fadeIn = 0;

                // 抠像与蒙版都改的是 alpha 通道，先统一转 rgba 再处理。
                // 放在淡入淡出之前：淡入淡出在蒙版结果上再叠一层透明，两者互不覆盖。
                var kc = clip.KeyColor;
                var mk = clip.Mask;
                var keys = clip.Keys;
                // geq 的 T 是从这个片段输入流的起点算的（-ss 之后），不是片段时间：
                // 渲染窗口从片段中间开始时得把差值补回去，速度不为 1 时还要把源时间折回片段时间。
                var spdM = Math.Max(0.1, clip.Speed);
                if (clip.HasSpeedCurve && SpeedCurveRenderer.TryGet(ctx, mat, clip, out _)) spdM = 1;
                var tvS = Math.Abs(spdM - 1) < 0.01 ? "T" : $"(T/{N(spdM)})";
                var offS = -(vc.vs - clip.Start);
                bool maskOn = mk != null && mk.Enabled && mk.W > 0.005 && mk.H > 0.005;
                // 抠像参数打了关键帧就不能再用 chromakey（它是固定选项），
                // 换成 geq 逐像素算 RGB 色距：容差当阈值、混合度当过渡带宽，都能随时间走。
                bool kcAnim = kc != null && kc.Enabled
                              && ((keys?.KeySimilarity?.Count ?? 0) > 0 || (keys?.KeyBlend?.Count ?? 0) > 0);
                bool needRgba = (kc != null && kc.Enabled) || maskOn;
                if (needRgba) sb.Append(",format=rgba");
                var alphaParts = new List<string>();
                if (kc != null && kc.Enabled && !kcAnim)
                {
                    var hex = (kc.Color ?? "#00FF00").Replace("#", "0x");
                    var sim = Math.Max(0.01, Math.Min(1, kc.Similarity));
                    var blendA = Math.Max(0, Math.Min(1, kc.Blend));
                    sb.Append($",chromakey=color={hex}:similarity={N(sim)}:blend={N(blendA)}");
                }
                else if (kcAnim)
                {
                    var hex = (kc.Color ?? "#00FF00").Replace("#", "0x");
                    int rgb = 0;
                    try { rgb = Convert.ToInt32(hex.Substring(2), 16); } catch { rgb = 0x00FF00; }
                    var kr = (rgb >> 16) & 0xFF; var kg = (rgb >> 8) & 0xFF; var kb = rgb & 0xFF;
                    var sim = Math.Max(0.01, Math.Min(1, kc.Similarity));
                    var blendA = Math.Max(0, Math.Min(1, kc.Blend));
                    // 0~1 的相似度映射到 RGB 空间距离（三个通道满差约 441）
                    var loS = KeyAnim.Expr(keys?.KeySimilarity, offS, 200.0, tvS) ?? N(sim * 200.0);
                    var bdS = KeyAnim.Expr(keys?.KeyBlend, offS, 441.0, tvS) ?? N(Math.Max(1.0, blendA * 441.0));
                    var dist = $"sqrt(pow(r(X,Y)-{kr},2)+pow(g(X,Y)-{kg},2)+pow(b(X,Y)-{kb},2))";
                    alphaParts.Add($"clip(({dist}-({loS}))/(clip({bdS},1,441)),0,1)");
                }
                if (maskOn)
                {
                    // 蒙版用 geq 只改 alpha，颜色通道原样带过去。
                    // 矩形是四条边各自算一个线性渐变再相乘，椭圆按归一化半径算距离，
                    // 羽化宽度按片段的实际像素宽折算，所以换分辨率羽化看着一样宽。
                    // 中心点、宽高、羽化都可能是关键帧：有键就换成按 T 求值的表达式。
                    var mcx = Math.Max(0, Math.Min(1, mk.X)) * tw;
                    var mcy = Math.Max(0, Math.Min(1, mk.Y)) * th;
                    var mhw = Math.Max(1.0, Math.Max(0.01, Math.Min(1, mk.W)) * tw / 2.0);
                    var mhh = Math.Max(1.0, Math.Max(0.01, Math.Min(1, mk.H)) * th / 2.0);
                    var fe = Math.Max(1.0, Math.Max(0, Math.Min(0.5, mk.Feather)) * tw);
                    var feS = KeyAnim.Expr(keys?.MaskFeather, offS, tw, tvS);
                    if (feS != null) feS = $"clip({feS},1,{N(tw)})";
                    var cxS = KeyAnim.Expr(keys?.MaskX, offS, tw, tvS) ?? N(mcx);
                    var cyS = KeyAnim.Expr(keys?.MaskY, offS, th, tvS) ?? N(mcy);
                    var hwS = KeyAnim.Expr(keys?.MaskW, offS, tw / 2.0, tvS) ?? N(mhw);
                    var hhS = KeyAnim.Expr(keys?.MaskH, offS, th / 2.0, tvS) ?? N(mhh);
                    var leftS = $"({cxS}-{hwS})"; var rightS = $"({cxS}+{hwS})";
                    var topS = $"({cyS}-{hhS})"; var bottomS = $"({cyS}+{hhS})";
                    var feU = feS ?? N(fe);
                    string aExpr;
                    if (string.Equals((mk.Shape ?? "rect").Trim(), "ellipse", StringComparison.OrdinalIgnoreCase))
                        aExpr = $"clip((1-(pow((X-{cxS})/{hwS},2)+pow((Y-{cyS})/{hhS},2)))*{hwS}/({feU}),0,1)";
                    else
                        aExpr = $"clip(min((X-{leftS})/({feU}),({rightS}-X)/({feU})),0,1)*clip(min((Y-{topS})/({feU}),({bottomS}-Y)/({feU})),0,1)";
                    if (mk.Invert) aExpr = "(1-(" + aExpr + "))";
                    alphaParts.Add(aExpr);
                }
                if (alphaParts.Count > 0)
                {
                    var a = alphaParts.Count == 1 ? alphaParts[0] : "(" + string.Join(")*(", alphaParts) + ")";
                    sb.Append($",geq=r='r(X,Y)':g='g(X,Y)':b='b(X,Y)':a='255*{a}'");
                }

                if (fadeIn > 0.01)
                {
                    var st = clip.Start - t0 + fadeDelay;
                    var d = fadeIn;
                    if (st < 0) { d += st; st = 0; }
                    if (d > 0.01) sb.Append($",fade=t=in:st={N(st)}:d={N(d)}:alpha=1");
                }
                if (!still && clip.FadeOut > 0.01)
                {
                    var st = clip.End - t0 - clip.FadeOut;
                    var d = clip.FadeOut;
                    if (st < 0) { d += st; st = 0; }
                    if (d > 0.01) sb.Append($",fade=t=out:st={N(st)}:d={N(d)}:alpha=1");
                }
                var op = Math.Max(0.0, Math.Min(1.0, clip.Opacity));
                if (op < 0.999) sb.Append($",colorchannelmixer=aa={N(op)}");

                var label = $"v{vc.input}";
                sb.Append($"[{label}]");
                filters.Add(sb.ToString());

                // overlay 位置：基础居中偏移 + 关键帧位移 + 转场位移（表达式随时间衰减到 0）
                // 关键帧的 T 从片段起点算，overlay 的 t 从渲染窗口起点算，差一个 vs-Start
                var kx = KeyAnim.Expr(my.X, clip.Start - vc.vs, scaleFactor);
                var ky = KeyAnim.Expr(my.Y, clip.Start - vc.vs, scaleFactor);
                var ox = (int)Math.Round(clip.X * scaleFactor);
                var oy = (int)Math.Round(clip.Y * scaleFactor);
                string xExpr = kx != null ? $"(main_w-overlay_w)/2+({kx})" : $"(main_w-overlay_w)/2+{ox}";
                string yExpr = ky != null ? $"(main_h-overlay_h)/2+({ky})" : $"(main_h-overlay_h)/2+{oy}";
                if (transDur > 0.02)
                {
                    var ts = clip.Start - t0;
                    var tsS = N(ts);
                    var dS = N(transDur);
                    // p 是这一段转场的归一化进度，0 刚到、1 结束
                    var p = $"min(1,max(0,(t-{tsS})/{dS}))";
                    switch (tr.Type)
                    {
                        case TransitionType.SlideLeft:
                            xExpr += $"+{outW}*(1-{p})";
                            break;
                        case TransitionType.SlideRight:
                            xExpr += $"-{outW}*(1-{p})";
                            break;
                        case TransitionType.SlideUp:
                            yExpr += $"+{outH}*(1-{p})";
                            break;
                        case TransitionType.SlideDown:
                            yExpr += $"-{outH}*(1-{p})";
                            break;
                        case TransitionType.Diagonal:
                            xExpr += $"+{outW}*(1-{p})";
                            yExpr += $"+{outH}*(1-{p})";
                            break;
                        // 甩镜：位移按平方衰减，起步猛、收得干脆
                        case TransitionType.Whip:
                            xExpr += $"+{outW}*pow(1-{p},2)";
                            break;
                        // 弹入：落到位置后带一下回弹
                        case TransitionType.Bounce:
                            yExpr += $"-{outH}*(1-{p})+{outH}*0.16*sin(PI*min(1,(1-{p})*1.7))";
                            break;
                    }
                }

                var outLabel = useBlend ? $"mix{++overlayIndex}" : $"base{++overlayIndex}";
                if (useBlend)
                {
                    filters.Add($"[{cur}][{label}]blend=all_mode={blendMode}:all_opacity=1[{outLabel}]");
                    cur = outLabel;
                }
                else
                {
                    filters.Add($"[{cur}][{label}]overlay=x='{xExpr}':y='{yExpr}':enable='between(t,{N(vc.vs - t0 + fadeDelay)},{N(vc.ve - t0)})':eof_action=pass[{outLabel}]");
                    cur = outLabel;
                    // 闪白：在片段上方压一层白色短促淡出，这是唯一需要额外一路的转场
                    if (tr.Type == TransitionType.FlashWhite && transDur > 0.02)
                    {
                        var ts = clip.Start - t0;
                        var wf = $"wf{overlayIndex}";
                        filters.Add($"color=c=white:s={outW}x{outH}:r={N(doc.Fps)}:d={N(transDur)},format=rgba," +
                                    $"fade=t=out:st=0:d={N(transDur)}:alpha=1,setpts=PTS+{N(ts)}/TB[{wf}]");
                        var wl = $"base{++overlayIndex}";
                        filters.Add($"[{cur}][{wf}]overlay=x=0:y=0:enable='between(t,{N(ts)},{N(ts + transDur)})'[{wl}]");
                        cur = wl;
                    }
                }
            }

            // ---- 文字：上层轨道的字压在下面轨道的字之上 ----
            foreach (var tc in textClips.OrderBy(t => t.layer).ThenBy(t => t.clip.Start))
            {
                var clip = tc.clip;
                var spec = clip.TextOr();
                var txtFile = Path.Combine(ctx.TxtDir, clip.Id + ".txt");
                // 分段渲染是并行的，同一段文字文件可能被两个渲染进程同时写，
                // 内容完全一样，谁写都行，被占用就跳过，不要让整个段渲染失败。
                try
                {
                    Directory.CreateDirectory(ctx.TxtDir);
                    File.WriteAllText(txtFile, spec.Content ?? "", new UTF8Encoding(false));
                }
                catch { }
                var rel = Path.Combine("tmp", "txt", clip.Id + ".txt").Replace('\\', '/');

                var fontPart = string.IsNullOrWhiteSpace(Settings.Current.FontPath)
                    ? "font='Microsoft YaHei'"
                    : $"fontfile='{EscPath(Settings.Current.FontPath)}'";
                var size = Math.Max(8, (int)Math.Round(spec.FontSize * scaleFactor));
                var color = (spec.Color ?? "#FFFFFF").Replace("#", "0x");
                var x = (int)Math.Round(spec.X * scaleFactor);
                var y = (int)Math.Round(spec.Y * scaleFactor);

                var extras = new StringBuilder();
                if (spec.Shadow) extras.Append(":shadowx=2:shadowy=2:shadowcolor=black@0.55");
                if (spec.Border > 0.01)
                    extras.Append($":borderw={(int)Math.Max(1, Math.Round(spec.Border * scaleFactor))}:bordercolor={(spec.BorderColor ?? "#000000").Replace("#", "0x")}");
                else if (spec.Bold)
                    extras.Append($":borderw={(int)Math.Max(1, Math.Round(2 * scaleFactor))}:bordercolor={(spec.Color ?? "#FFFFFF").Replace("#", "0x")}");
                if (!string.IsNullOrWhiteSpace(spec.BgColor))
                    extras.Append($":box=1:boxcolor={spec.BgColor.Replace("#", "0x")}@0.72:boxborderw={(int)Math.Max(2, Math.Round(spec.BgPad * scaleFactor))}");

                var outLabel = $"txt{clip.Id.Substring(0, 6)}";
                filters.Add($"[{cur}]drawtext=textfile='{rel}':{fontPart}:fontsize={size}:fontcolor={color}{extras}" +
                            $":x='(w-text_w)/2+{x}':y='(h-text_h)/2+{y}':enable='between(t,{N(tc.vs - t0)},{N(tc.ve - t0)})'[{outLabel}]");
                cur = outLabel;
            }

            // ---- 音频 ----
            var audioLabels = new List<string>();
            // 只出单帧图时（still）完全不做音频链，否则 ffmpeg 会报 "unconnected output"
            foreach (var ac in still ? Enumerable.Empty<(int input, Clip clip, double vs, double ve)>() : audioClips.OrderBy(a => a.clip.Start))
            {
                var clip = ac.clip;
                var sb = new StringBuilder();
                sb.Append($"[{ac.input}:a]");
                if (clip.Reverse) sb.Append("areverse,");
                sb.Append("aresample=48000,aformat=sample_fmts=fltp:channel_layouts=stereo");

                if (clip.Denoise)
                    sb.Append(",afftdn=nf=-25");

                if (Math.Abs(clip.Pitch) > 0.01)
                {
                    // 变声：改采样率让音调变化，再用 atempo 把时长拉回来
                    var p = Math.Pow(2, Math.Max(-1, Math.Min(1, clip.Pitch)));
                    sb.Append($",asetrate={N(48000 * p)},aresample=48000,atempo={N(1 / p)}");
                }

                var sp = Math.Max(0.1, clip.Speed);
                if (Math.Abs(sp - 1) > 0.01)
                {
                    if (sp >= 0.5 && sp <= 2.0) sb.Append($",atempo={N(sp)}");
                    else if (sp < 0.5) sb.Append($",atempo=0.5,atempo={N(sp / 0.5)}");
                    else sb.Append($",atempo=2.0,atempo={N(sp / 2.0)}");
                }

                // 音量关键帧：volume 滤镜支持逐帧求值，所以淡入淡出式的音量包络能直接算出来
                var volExpr = KeyAnim.Expr(clip.Keys?.Volume, clip.Start - ac.vs);
                if (volExpr != null)
                    sb.Append($",volume='min(4,max(0,{volExpr}))':eval=frame");
                else
                    sb.Append($",volume={N(Math.Max(0, Math.Min(4, clip.Volume)))}");
                // 声音的淡入淡出跟画面分开，剪映也是两组
                if (clip.AudioFadeIn > 0.01) sb.Append($",afade=t=in:st=0:d={N(clip.AudioFadeIn)}");
                if (clip.AudioFadeOut > 0.01) sb.Append($",afade=t=out:st={N(Math.Max(0, ac.ve - ac.vs - clip.AudioFadeOut))}:d={N(clip.AudioFadeOut)}");

                var delayMs = Math.Max(0, (int)Math.Round((ac.vs - t0) * 1000));
                sb.Append($",adelay={delayMs}|{delayMs}");
                // 补静音到无限长，让每一路的长度都一致，amix 就不会中途重算权重
                sb.Append(",apad");

                var label = $"a{ac.input}";
                sb.Append($"[{label}]");
                filters.Add(sb.ToString());
                audioLabels.Add(label);
            }

            // 响度对齐：短视频平台普遍按 -14 LUFS 归一，自己先对齐，上传后不会被压得忽大忽小。
            // loudnorm 内部会把采样抬到 192k，所以后面必须再落回 48k。
            var normTail = opt != null && opt.Loudnorm
                ? ",loudnorm=I=-14:TP=-1.5:LRA=11,aresample=48000"
                : "";

            if (audioLabels.Count == 1)
            {
                filters.Add($"[{audioLabels[0]}]aresample=48000{normTail}[aout]");
                plan.HasAudio = true;
            }
            else if (audioLabels.Count > 1)
            {
                // 这版 ffmpeg 的 amix 没有 normalize 参数，默认会把每路除以输入数；
                // 所以后面统一乘回来，保证多轨不比单轨小声。
                filters.Add($"{string.Concat(audioLabels.Select(l => "[" + l + "]"))}amix=inputs={audioLabels.Count}" +
                            $":duration=longest:dropout_transition=0,volume={audioLabels.Count},aresample=48000{normTail}[aout]");
                plan.HasAudio = true;
            }

            // GIF 走一遍调色板，直接出不带音频
            var gif = opt != null && opt.Gif && !still;
            var mapLabel = cur;
            if (gif)
            {
                var colors = Math.Max(8, Math.Min(256, opt.GifColors));
                filters.Add($"[{cur}]split[gs0][gs1];[gs0]palettegen=max_colors={colors}[gp];[gs1][gp]paletteuse=dither=bayer[gout]");
                mapLabel = "gout";
            }

            args.Add("-filter_complex");
            args.Add(string.Join(";", filters));
            args.Add("-map"); args.Add("[" + mapLabel + "]");
            if (plan.HasAudio && !still && !gif) { args.Add("-map"); args.Add("[aout]"); }

            if (still)
            {
                // 只出一张图（预览抽帧用），编码器交给 ffmpeg 按扩展名自动选
                args.AddRange(new[] { "-frames:v", "1", "-update", "1", "-y", outputPath });
                return plan;
            }

            if (gif)
            {
                args.AddRange(new[] { "-r", N(opt.Fps > 0.1 ? opt.Fps : 12), "-t", N(dur), "-loop", "0", "-y", outputPath });
                return plan;
            }

            var preset = opt?.Preset;
            if (string.IsNullOrWhiteSpace(preset)) preset = preview ? "ultrafast" : "medium";
            if (preview) preset = "ultrafast";

            // 硬件编码：只认显卡真能编的这三家。探测失败就退回 libx264，
            // 预览一律软编，硬编开一路会话就吃几百兆显存，预览来回切会撑爆
            var hw = preview ? "" : (opt?.Hw ?? "").Trim().ToLowerInvariant();
            if (hw == "nv" || hw == "qsv" || hw == "amf")
            {
                switch (hw)
                {
                    case "nv":
                        args.AddRange(new[] { "-c:v", "h264_nvenc", "-preset", "p5", "-rc", "vbr", "-cq", "21" });
                        break;
                    case "qsv":
                        args.AddRange(new[] { "-c:v", "h264_qsv", "-global_quality", "21" });
                        break;
                    default:
                        args.AddRange(new[] { "-c:v", "h264_amf", "-quality", "balanced", "-rc", "cqp", "-qp_i", "21", "-qp_p", "21" });
                        break;
                }
                if (opt != null && opt.BitrateKbps > 0)
                    args.AddRange(new[] { "-b:v", opt.BitrateKbps + "k" });
            }
            else
            {
                args.AddRange(new[] { "-c:v", "libx264", "-preset", preset });
                if (opt != null && opt.BitrateKbps > 0)
                {
                    // 1.5 倍的 maxrate 必须还在 ffmpeg 的整数范围里，码率填离谱了宁可封顶也不能崩
                    int kb = Math.Clamp(opt.BitrateKbps, 1, 1_400_000);
                    args.AddRange(new[] { "-b:v", kb + "k" });
                    args.AddRange(new[] { "-maxrate", (int)(kb * 1.5) + "k", "-bufsize", (int)(kb * 2) + "k" });
                }
                else
                {
                    args.AddRange(new[] { "-crf", preview ? "30" : "18" });
                }
            }
            args.AddRange(new[] { "-pix_fmt", "yuv420p" });
            if (preview)
            {
                // 关键帧加密到每 30 帧一个（1 秒），并且关掉场景切换自动插关键帧，
                // 让关键帧位置可预测：拖播放头时解码器最多回退 1 秒，不再"跳一下等好几秒"。
                // tune fastdecode 让解码端跳过环内滤波的额外开销，预览画面本来就不需要那么精细。
                args.AddRange(new[] { "-g", "30", "-keyint_min", "15", "-sc_threshold", "0", "-tune", "fastdecode" });
            }
            if (opt != null && opt.Fps > 0.1) args.AddRange(new[] { "-r", N(opt.Fps) });

            if (plan.HasAudio) args.AddRange(new[] { "-c:a", "aac", "-b:a", preview ? "96k" : "192k" });
            args.AddRange(new[] { "-movflags", "+faststart", "-t", N(dur), "-y", outputPath });
            return plan;
        }

        static string EscPath(string p)
        {
            if (string.IsNullOrWhiteSpace(p)) return "";
            return p.Replace("\\", "/").Replace(":", "\\:");
        }
    }
}
