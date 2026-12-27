using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Quiddre
{
    /// <summary>
    /// 复合片段（嵌套时间线）的渲染器。
    /// 子时间线先整体渲成一份 mp4 落到 cache/seq，主时间线再把它当普通素材用：
    /// 滤镜图不用改成多级 graph，代价是子时间线内容一改就要重渲它自己那一段。
    /// 缓存文件名带内容哈希，改一个字就是新文件，旧的自然失效。
    /// </summary>
    public static class SeqRenderer
    {
        /// <summary>最多套三层，再深就没有实际意义，也容易把自己套进去。</summary>
        public const int MaxDepth = 3;
        static readonly JsonSerializerOptions JsonOpts = new JsonSerializerOptions
        {
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
        };

        /// <summary>子时间线渲染失败必须留痕，否则画面一黑完全不知道为什么。</summary>
        public static void LogSeq(string msg)
        {
            try
            {
                var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Quiddre Video");
                Directory.CreateDirectory(dir);
                File.AppendAllText(Path.Combine(dir, "core.log"),
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [seq] {msg}{Environment.NewLine}");
            }
            catch { }
        }

        public static string SeqCacheDir(ProjectContext ctx)
        {
            var d = Path.Combine(ctx.CacheDir, "seq");
            Directory.CreateDirectory(d);
            return d;
        }

        /// <summary>子时间线渲染用的画布：它自己的尺寸，但不超过 1920x1080、且必须是偶数。</summary>
        public static (int w, int h) Canvas(TimelineDoc doc)
        {
            var w = doc.Width > 0 ? doc.Width : 1920;
            var h = doc.Height > 0 ? doc.Height : 1080;
            if (w > 1920) { h = (int)Math.Round(h * 1920.0 / w); w = 1920; }
            if (h > 1080) { w = (int)Math.Round(w * 1080.0 / h); h = 1080; }
            w -= w % 2; h -= h % 2;
            if (w < 2) w = 2;
            if (h < 2) h = 2;
            return (w, h);
        }

        static string DocJson(ProjectContext ctx, string seqId)
        {
            var doc = seqId == (ctx.CurrentTimelineId ?? ProjectContext.MainTimelineId)
                ? ctx.Timeline
                : ctx.LoadTimeline(seqId);
            return doc == null ? "" : JsonSerializer.Serialize(doc, JsonOpts);
        }

        /// <summary>内容哈希：自己的 JSON + 下一层复合片段的哈希，下层一改上层跟着失效。</summary>
        public static string HashOf(ProjectContext ctx, string seqId, HashSet<string> visited = null)
        {
            visited ??= new HashSet<string>();
            if (!visited.Add(seqId)) return "cyc";
            var doc = seqId == (ctx.CurrentTimelineId ?? ProjectContext.MainTimelineId)
                ? ctx.Timeline
                : ctx.LoadTimeline(seqId);
            if (doc == null) return "none";
            var sb = new StringBuilder();
            sb.Append(JsonSerializer.Serialize(doc, JsonOpts));
            foreach (var c in doc.Tracks.SelectMany(t => t.Clips).Where(c => c.Kind == ClipKind.Sequence)
                         .OrderBy(c => c.Id, StringComparer.Ordinal))
                sb.Append("|").Append(c.SeqId).Append("=").Append(HashOf(ctx, c.SeqId, visited));
            using var sha = SHA256.Create();
            var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString()));
            return Convert.ToHexString(bytes).Substring(0, 12);
        }

        public static string PathFor(ProjectContext ctx, string seqId)
        {
            var doc = seqId == (ctx.CurrentTimelineId ?? ProjectContext.MainTimelineId)
                ? ctx.Timeline
                : ctx.LoadTimeline(seqId);
            if (doc == null) return null;
            var (w, h) = Canvas(doc);
            return Path.Combine(SeqCacheDir(ctx), $"{seqId}_{w}x{h}_{HashOf(ctx, seqId)}.mp4");
        }

        /// <summary>已渲好的产物；没有就返回 null（不在这里开渲，渲染是异步的，别阻塞滤镜图）。</summary>
        public static string Existing(ProjectContext ctx, string seqId)
        {
            var p = PathFor(ctx, seqId);
            if (p != null && File.Exists(p) && new FileInfo(p).Length > 1024) return p;
            return null;
        }

        // 时间线上给复合片段挂的标签：里头装了几个片段、还套着几层。
        // 缓存带时间戳，拖动时每帧都会调，不能每次都去读盘。
        static readonly Dictionary<string, (DateTime checkedAt, int clips, int depth)> LabelCache = new Dictionary<string, (DateTime, int, int)>();
        static readonly object LabelLock = new object();

        /// <summary>
        /// 复合片段的时间线标签，形如"内 4 片 · 2 层"。空串表示没什么可说的（简单盒子）。
        /// 目的是让"盒子里还有盒子"这件事在时间线上看得见，别进去才发现里面还套着一层。
        /// </summary>
        public static string Label(ProjectContext ctx, Clip clip)
        {
            if (ctx == null || clip == null || clip.Kind != ClipKind.Sequence) return "";
            if (string.IsNullOrWhiteSpace(clip.SeqId)) return "";
            try
            {
                int clips, depth;
                lock (LabelLock)
                {
                    bool fresh = LabelCache.TryGetValue(clip.SeqId, out var c)
                                 && (DateTime.UtcNow - c.checkedAt).TotalMilliseconds < 300;
                    if (!fresh)
                    {
                        var doc = ctx.LoadTimeline(clip.SeqId);
                        var d = NestedDepth(ctx, clip.SeqId, 1, new HashSet<string> { clip.SeqId });
                        c = (DateTime.UtcNow, doc == null ? 0 : doc.Tracks.Sum(t => t.Clips?.Count ?? 0), d);
                        LabelCache[clip.SeqId] = c;
                    }
                    clips = c.clips; depth = c.depth;
                }
                if (clips <= 0) return "";
                return depth > 1 ? $"内 {clips} 片 · {depth} 层" : $"内 {clips} 片";
            }
            catch { return ""; }
        }

        /// <summary>一条子时间线里套了几层（含它自己这一层）。网页版要标签也走这里。</summary>
        public static int Depth(ProjectContext ctx, string seqId)
        {
            if (string.IsNullOrWhiteSpace(seqId)) return 0;
            return NestedDepth(ctx, seqId, 1, new HashSet<string> { seqId });
        }

        /// <summary>一条子时间线里套了几层。自己套自己的环直接掐掉，别转圈。</summary>
        static int NestedDepth(ProjectContext ctx, string seqId, int level, HashSet<string> seen)
        {
            if (level > MaxDepth) return level;
            var doc = ctx.LoadTimeline(seqId);
            if (doc?.Tracks == null) return level;
            var inner = doc.Tracks.Where(t => t.Clips != null).SelectMany(t => t.Clips)
                .Where(c => c != null && c.Kind == ClipKind.Sequence && !string.IsNullOrWhiteSpace(c.SeqId))
                .Select(c => c.SeqId).Distinct().ToList();
            var best = level;
            foreach (var id in inner)
            {
                if (!seen.Add(id)) continue;
                var d = NestedDepth(ctx, id, level + 1, seen);
                if (d > best) best = d;
                seen.Remove(id);
            }
            return best;
        }

        /// <summary>标签缓存清一下（切换工程、删了子时间线时用）。</summary>
        public static void ClearLabels()
        {
            lock (LabelLock) LabelCache.Clear();
        }


        /// <summary>子时间线的时长。拖边缘要按比例折算速度时得知道内容有多长。</summary>
        public static double Length(ProjectContext ctx, string seqId)
        {
            if (string.IsNullOrWhiteSpace(seqId)) return 0;
            var doc = seqId == (ctx.CurrentTimelineId ?? ProjectContext.MainTimelineId)
                ? ctx.Timeline
                : ctx.LoadTimeline(seqId);
            return doc?.Length ?? 0;
        }

        /// <summary>
        /// 拖左边缘：往右就是裁掉开头（入点前移，速度不变），往左想接回更多前面内容。
        /// 入点已经到 0、还想再往左，就没有内容可接了——以前这里被钳死在入点 0，
        /// 拖不动，确切的说是「时间线这一段的开头空不出来」。现在改成降速补齐：
        /// 把片段原本用到的那段内容（从子文件 0 到原来的末端）按比例拉慢，铺满这一段。
        /// 只保留用户本来用着的内容区间，不会把没用到的子文件尾部也拉进来。
        /// </summary>
        public static bool StretchLeft(ProjectContext ctx, Clip clip, double newStart,
            double origStart, double origDuration, double origIn, double origSpeed)
        {
            if (clip?.Kind != ClipKind.Sequence || string.IsNullOrWhiteSpace(clip.SeqId)) return false;
            var len = Length(ctx, clip.SeqId);
            if (len < 0.05) return false;
            var sp = Math.Max(0.05, origSpeed);
            var end = origStart + origDuration;
            var d = Math.Max(0.05, end - Math.Max(0, newStart));
            var contentEnd = Math.Max(0.05, Math.Min(len, origIn + origDuration * sp));
            var needIn = origIn + (newStart - origStart) * sp;

            clip.Start = Math.Max(0, newStart);
            clip.Duration = d;
            if (needIn >= 0)
            {
                // 内容够用，只把入点往前挪
                clip.In = Math.Min(needIn, contentEnd);
                clip.Speed = sp;
                return true;
            }
            // 入点不够：从子文件 0 起算，把已用区间拉慢铺满
            clip.In = 0;
            clip.Speed = Math.Max(0.05, Math.Min(20, contentEnd / d));
            return true;
        }

        /// <summary>
        /// 把复合片段拉到指定占用时长：内容按比例变速，整条子时间线始终铺满这一段。
        /// 以前拖右边缘只改 Duration、Speed 不动，拖长就读过子文件末尾（画面定格再黑尾），
        /// 拖短就把后半段直接截掉。现在拖长变慢、拖短变快，画面完整。
        /// 已经用左边缘裁过开头的（In &gt; 0），只把剩下的部分铺满，不会把裁掉的又接回来。
        /// </summary>
        public static bool StretchTo(ProjectContext ctx, Clip clip, double duration)
        {
            if (clip?.Kind != ClipKind.Sequence || string.IsNullOrWhiteSpace(clip.SeqId)) return false;
            var len = Length(ctx, clip.SeqId);
            if (len < 0.05) return false;
            var d = Math.Max(0.05, duration);
            var avail = Math.Max(0.05, len - Math.Max(0, clip.In));
            clip.Duration = d;
            clip.Speed = Math.Max(0.05, Math.Min(20, avail / d));
            return true;
        }

        /// <summary>
        /// 深拷贝一条子时间线（连同它下面所有层的），返回新的 id。
        /// 复制复合片段时必须用它：以前复制只是把 SeqId 原样带过去，两份引用同一份内容，
        /// 改其中一个，另一个跟着一起变，看着像"复制失败"。
        /// </summary>
        public static string DuplicateTree(ProjectContext ctx, string srcSeqId, int depth = 0)
        {
            if (string.IsNullOrWhiteSpace(srcSeqId) || depth > MaxDepth) return null;
            var src = srcSeqId == (ctx.CurrentTimelineId ?? ProjectContext.MainTimelineId)
                ? ctx.Timeline
                : ctx.LoadTimeline(srcSeqId);
            if (src == null) return null;

            var copy = new TimelineDoc
            {
                Id = Guid.NewGuid().ToString("N").Substring(0, 12),
                Name = (string.IsNullOrWhiteSpace(src.Name) ? "复合片段" : src.Name) + " 副本",
                Width = src.Width,
                Height = src.Height,
                Fps = src.Fps,
                Background = src.Background,
            };
            foreach (var t in src.Tracks)
            {
                var nt = new Track { Type = t.Type, Name = t.Name, Muted = t.Muted, Hidden = t.Hidden };
                foreach (var c in t.Clips)
                {
                    var cc = c.Clone();
                    if (cc.Kind == ClipKind.Sequence && !string.IsNullOrWhiteSpace(cc.SeqId))
                    {
                        var child = DuplicateTree(ctx, cc.SeqId, depth + 1);
                        if (!string.IsNullOrWhiteSpace(child)) cc.SeqId = child;
                    }
                    nt.Clips.Add(cc);
                }
                copy.Tracks.Add(nt);
            }
            copy.Normalize();
            ctx.SaveTimeline(copy);
            ctx.SeqNames[copy.Id] = copy.Name;
            return copy.Id;
        }

        /// <summary>
        /// 删掉已经没有任何复合片段引用的子时间线，连同它留在 cache/seq 里的中间 mp4。
        /// 从主时间线出发按引用走一遍，走不到的都算孤儿。返回删掉的条数。
        /// </summary>
        public static int CollectGarbage(ProjectContext ctx)
        {
            var live = new HashSet<string>();
            var queue = new Queue<string>();
            void Scan(TimelineDoc doc)
            {
                if (doc?.Tracks == null) return;
                foreach (var t in doc.Tracks)
                    foreach (var c in t.Clips)
                        if (c.Kind == ClipKind.Sequence && !string.IsNullOrWhiteSpace(c.SeqId) && live.Add(c.SeqId))
                            queue.Enqueue(c.SeqId);
            }
            Scan(ctx.LoadTimeline(ProjectContext.MainTimelineId) ?? ctx.Timeline);
            while (queue.Count > 0)
            {
                var id = queue.Dequeue();
                Scan(ctx.LoadTimeline(id));
            }

            var removed = 0;
            try
            {
                foreach (var f in Directory.GetFiles(ctx.SeqDir, "*.json"))
                {
                    var id = Path.GetFileNameWithoutExtension(f);
                    if (string.IsNullOrWhiteSpace(id) || id.StartsWith("_") || id == ProjectContext.MainTimelineId) continue;
                    if (live.Contains(id)) continue;
                    try { File.Delete(f); ctx.SeqNames.Remove(id); removed++; } catch { }
                }
            }
            catch { }

            // 中间 mp4 的文件名是 <seqId>_<w>x<h>_<hash>.mp4，按前缀判断
            try
            {
                var seqCache = Path.Combine(ctx.CacheDir, "seq");
                if (Directory.Exists(seqCache))
                    foreach (var f in Directory.GetFiles(seqCache, "*.mp4"))
                    {
                        var name = Path.GetFileName(f);
                        var cut = name.IndexOf('_');
                        if (cut <= 0) continue;
                        var id = name.Substring(0, cut);
                        if (live.Contains(id)) continue;
                        try { File.Delete(f); } catch { }
                    }
            }
            catch { }

            if (removed > 0) ctx.Save();
            return removed;
        }

        /// <summary>把复合片段包装成一个普通素材，尺寸与时长都取它子时间线的。</summary>
        public static MediaItem Virtual(ProjectContext ctx, Clip clip)
        {
            if (clip?.Kind != ClipKind.Sequence || string.IsNullOrWhiteSpace(clip.SeqId)) return null;
            var path = Existing(ctx, clip.SeqId);
            if (path == null) return null;
            var doc = clip.SeqId == (ctx.CurrentTimelineId ?? ProjectContext.MainTimelineId)
                ? ctx.Timeline
                : ctx.LoadTimeline(clip.SeqId);
            if (doc == null) return null;
            var (w, h) = Canvas(doc);
            var hasAudio = doc.Tracks.Where(t => t.Type != TrackType.Text && !t.Muted)
                .Any(t => t.Clips.Any(c => !c.Muted && c.Volume > 0.001));
            return new MediaItem
            {
                Path = path,
                Name = doc.Name,
                Duration = doc.Length,
                Width = w,
                Height = h,
                Fps = doc.Fps,
                HasVideo = true,
                HasAudio = hasAudio,
            };
        }

        /// <summary>渲染一条子时间线（先把它的下一层渲好）。返回产物路径。</summary>
        public static async Task<string> Ensure(ProjectContext ctx, string seqId, CancellationToken ct, int depth = 0)
        {
            if (string.IsNullOrWhiteSpace(seqId)) return null;
            if (depth > MaxDepth) return null;
            var doc = seqId == (ctx.CurrentTimelineId ?? ProjectContext.MainTimelineId)
                ? ctx.Timeline
                : ctx.LoadTimeline(seqId);
            if (doc == null) return null;
            var len = doc.Length;
            if (len < 0.05) return null;
            var existing = Existing(ctx, seqId);
            if (existing != null) return existing;
            LogSeq($"需要渲 {seqId} depth={depth} len={len.ToString("0.00")}");

            // 下一层先渲，不然这一层画出来是空的
            foreach (var c in doc.Tracks.SelectMany(t => t.Clips).Where(c => c.Kind == ClipKind.Sequence))
            {
                if (ct.IsCancellationRequested) return null;
                await Ensure(ctx, c.SeqId, ct, depth + 1).ConfigureAwait(false);
            }
            if (ct.IsCancellationRequested) return null;

            var target = PathFor(ctx, seqId);
            var (w, h) = Canvas(doc);
            var tmp = target + ".part.mp4";
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            RenderPlan plan = null;
            try { plan = GraphBuilder.Build(ctx, 0, len, w, h, true, tmp, ctx.CacheDir, false, null, doc); }
            catch (Exception ex)
            {
                LogSeq($"建图失败 seq={seqId} depth={depth} {ex.GetType().Name}: {ex.Message}");
                return null;
            }
            if (plan == null) { LogSeq($"建图返回空 seq={seqId} depth={depth}"); return null; }
            plan.Args.InsertRange(0, new[] { "-y" });
            var rc = await Ffmpeg.RunAsync(plan.Args, ctx.CacheDir, len, m => { }, null, ct, false, false).ConfigureAwait(false);
            if (ct.IsCancellationRequested || rc != 0 || !File.Exists(tmp) || new FileInfo(tmp).Length < 512)
            {
                LogSeq($"ffmpeg 失败 seq={seqId} depth={depth} rc={rc} len={len} w={w} h={h} 存在={File.Exists(tmp)}");
                LogSeq("args: " + string.Join(" ", plan.Args));
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                return null;
            }
            // 子时间线的产物必须带音轨：上层嵌套时把它当普通素材，滤镜图里无条件引用 [0:a]，
            // 这一层要是没音频流（素材本来就无声、或者整层只有画面），上层会直接 "matches no streams" 报错。
            if (!plan.HasAudio)
            {
                var sil = tmp + ".silent.mp4";
                try { if (File.Exists(sil)) File.Delete(sil); } catch { }
                var a2 = new[]
                {
                    "-y", "-i", tmp,
                    "-f", "lavfi", "-i", "anullsrc=r=48000:cl=stereo",
                    "-map", "0:v:0", "-map", "1:a:0",
                    "-c:v", "copy", "-c:a", "aac", "-b:a", "64k",
                    "-shortest", "-movflags", "+faststart", sil
                };
                var rc2 = Ffmpeg.RunExit(Ffmpeg.Exe, a2, 120000);
                if (rc2 == 0 && File.Exists(sil))
                {
                    try { File.Delete(tmp); File.Move(sil, tmp); }
                    catch { }
                    LogSeq($"补静音音轨 seq={seqId}");
                }
                else
                {
                    try { if (File.Exists(sil)) File.Delete(sil); } catch { }
                    LogSeq($"补静音音轨失败 seq={seqId} rc={rc2}");
                }
            }
            try
            {
                if (File.Exists(target)) File.Delete(target);
                File.Move(tmp, target);
            }
            catch
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                return null;
            }
            LogSeq($"完成 {seqId} depth={depth} -> {target}");
            return target;
        }

        /// <summary>把当前时间线里用到的复合片段全部渲好（下次 Build 才有素材可用）。</summary>
        public static async Task<int> EnsureAll(ProjectContext ctx, Action<double> progress, CancellationToken ct)
        {
            var seqs = ctx.Timeline?.Tracks?.SelectMany(t => t.Clips)
                .Where(c => c.Kind == ClipKind.Sequence && !string.IsNullOrWhiteSpace(c.SeqId))
                .Select(c => c.SeqId).Distinct().ToList() ?? new List<string>();
            int ok = 0;
            for (int i = 0; i < seqs.Count; i++)
            {
                if (ct.IsCancellationRequested) break;
                progress?.Invoke(seqs.Count == 0 ? 1 : (double)(i + 1) / seqs.Count);
                var p = await Ensure(ctx, seqs[i], ct).ConfigureAwait(false);
                if (p != null) ok++;
            }
            return ok;
        }

        static T DeepCopy<T>(T v)
        {
            return JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(v, JsonOpts), JsonOpts);
        }

        /// <summary>
        /// 拆开复合片段：把子时间线里的片段按原时间铺回当前时间线，复合片段本身删掉。
        ///
        /// 注意不能只给 Start 加个偏移就算了。复合片段在主时间线上占 [Start, End)，
        /// 但它读的是子文件 [In, In + Duration*Speed) 这一段；子时间线里的时刻 u
        /// 落回主时间线是 Start + (u - In) / Speed。所以入点、变速、被裁掉的头尾
        /// 都得一起换算，否则加过速或往前挪过入点的复合片段拆开就是错位的。
        /// 片段是深拷贝，拆完之后两边改谁都不影响谁。返回铺回来的片段数。
        /// </summary>
        public static int Unpack(ProjectContext ctx, string clipId)
        {
            var host = ctx.Timeline.Tracks.FirstOrDefault(t => t.Clips.Any(c => c.Id == clipId));
            var seqClip = host?.Clips.FirstOrDefault(c => c.Id == clipId);
            if (seqClip == null || seqClip.Kind != ClipKind.Sequence || string.IsNullOrWhiteSpace(seqClip.SeqId)) return 0;
            var doc = ctx.LoadTimeline(seqClip.SeqId);
            if (doc == null) return 0;

            var spd = Math.Max(0.1, seqClip.Speed);
            var winFrom = Math.Max(0, seqClip.In);
            var winTo = winFrom + seqClip.Duration * spd;
            var baseStart = seqClip.Start;

            var count = 0;
            foreach (var st in doc.Tracks)
            {
                // 先把这一轨要铺回的片段算出来：位置、被裁掉的头、剩下多长
                var items = new List<(Clip src, double a, double b)>();
                foreach (var c in st.Clips.OrderBy(x => x.Start))
                {
                    var a = Math.Max(c.Start, winFrom);
                    var b = Math.Min(c.End, winTo);
                    if (b <= a + 0.001) continue;      // 整段落在复合片段读的范围外，铺回去也看不见
                    items.Add((c, a, b));
                }
                if (items.Count == 0) continue;

                var dest = PickDest(ctx.Timeline, st, items, seqClip);
                foreach (var (src, a, b) in items)
                {
                    var copy = DeepCopy(src);
                    copy.Id = Guid.NewGuid().ToString("N");
                    var cutHead = a - src.Start;                       // 子时间线里被切掉的头长
                    copy.Start = baseStart + (a - winFrom) / spd;
                    copy.Duration = Math.Max(0.02, (b - a) / spd);
                    copy.In = Math.Max(0, src.In + cutHead * Math.Max(0.1, src.Speed));

                    // 复合片段自己的速度叠到片段上：主时间线上跑得快，片段读素材也更快
                    if (copy.HasSpeedCurve)
                    {
                        var pts = (copy.SpeedCurve ?? new List<SpeedPoint>())
                            .Where(p => p.T >= cutHead - 0.001 && p.T <= (b - src.Start) + 0.001)
                            .Select(p => new SpeedPoint { T = p.T - cutHead, Speed = Math.Max(0.05, p.Speed * spd) })
                            .ToList();
                        copy.SpeedCurve = pts.Count >= 2 ? pts : null;
                    }
                    else
                    {
                        copy.Speed = Math.Max(0.05, Math.Max(0.1, src.Speed) * spd);
                    }

                    copy.ParentId = null;
                    if (!string.IsNullOrWhiteSpace(copy.SeqId))
                    {
                        // 里面还套着一层的，原样作为一个复合片段铺回来
                        copy.Kind = ClipKind.Sequence;
                    }
                    dest.Clips.Add(copy);
                    count++;
                }
            }
            host.Clips.Remove(seqClip);
            ctx.Timeline.Normalize();
            ctx.Save();
            return count;
        }

        /// <summary>
        /// 给一轨子片段挑主时间线上的落点：优先同类型且这段区间空着的轨道，
        /// 全被占了就新开一条。以前一律塞进"第一个同类型轨道"，
        /// 铺回去会和那条轨道上原有的片段叠在一起，画面直接对不上。
        /// </summary>
        static Track PickDest(TimelineDoc doc, Track sub, List<(Clip src, double a, double b)> items, Clip seqClip)
        {
            bool Free(Track t)
            {
                if (t.Type != sub.Type) return false;
                foreach (var c in t.Clips)
                {
                    if (c == seqClip) continue;     // 复合片段自己马上要删掉，不算占用
                    foreach (var (_, a, b) in items)
                    {
                        var ca = a; var cb = b;
                        if (ca < c.End - 0.02 && cb > c.Start + 0.02) return false;
                    }
                }
                return true;
            }
            // 同名同名轨先试，再试同类型任意一条
            var hit = doc.Tracks.FirstOrDefault(t => t.Id == sub.Id && Free(t))
                      ?? doc.Tracks.FirstOrDefault(Free);
            return hit ?? NewTrack(doc, sub.Type);
        }

        static Track NewTrack(TimelineDoc doc, TrackType type)
        {
            var name = type == TrackType.Audio ? "音频 " : type == TrackType.Text ? "文字 " : "视频 ";
            var count = doc.Tracks.Count(t => t.Type == type) + 1;
            var track = new Track { Type = type, Name = name + count };
            doc.Tracks.Add(track);
            return track;
        }

        /// <summary>
        /// 把当前时间线上这批片段打包成新的子时间线，原位置换成一个复合片段。返回新片段（没选中返回 null）。
        /// 子时间线保留原轨道分组，片段按最靠前的起点整体左移。
        /// </summary>
        public static Clip Pack(ProjectContext ctx, IList<string> clipIds, string name = null)
        {
            if (clipIds == null || clipIds.Count == 0) return null;
            var picked = new List<(Track track, Clip clip)>();
            foreach (var t in ctx.Timeline.Tracks)
                foreach (var c in t.Clips)
                    if (clipIds.Contains(c.Id)) picked.Add((t, c));
            if (picked.Count == 0) return null;

            var minStart = picked.Min(x => x.clip.Start);
            var maxEnd = picked.Max(x => x.clip.End);
            if (string.IsNullOrWhiteSpace(name))
                name = "复合片段 " + (ctx.SeqNames.Count + 1);

            var sub = new TimelineDoc
            {
                Id = Guid.NewGuid().ToString("N").Substring(0, 12),
                Name = name,
                Width = ctx.Timeline.Width,
                Height = ctx.Timeline.Height,
                Fps = ctx.Timeline.Fps,
            };
            var map = new Dictionary<string, Track>();
            foreach (var (track, clip) in picked)
            {
                if (!map.TryGetValue(track.Id, out var nt))
                {
                    nt = new Track { Type = track.Type, Name = track.Name, Muted = track.Muted };
                    sub.Tracks.Add(nt);
                    map[track.Id] = nt;
                }
                clip.Start -= minStart;
                nt.Clips.Add(clip);
            }
            sub.Normalize();
            ctx.SaveTimeline(sub);
            ctx.SeqNames[sub.Id] = sub.Name;

            foreach (var (track, clip) in picked) track.Clips.Remove(clip);

            var host = ctx.Timeline.Tracks.FirstOrDefault(t => t.Type == TrackType.Video && !t.Hidden)
                       ?? ctx.Timeline.Tracks.FirstOrDefault()
                       ?? NewTrack(ctx.Timeline, TrackType.Video);
            var seqClip = new Clip
            {
                Kind = ClipKind.Sequence,
                SeqId = sub.Id,
                Name = sub.Name,
                Start = minStart,
                Duration = Math.Max(0.1, maxEnd - minStart),
            };
            host.Clips.Add(seqClip);
            ctx.Timeline.Normalize();
            ctx.Save();
            return seqClip;
        }
    }
}
