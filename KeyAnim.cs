using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Quiddre
{
    /// <summary>
    /// 关键帧的求值与 ffmpeg 表达式生成。
    /// 求值那份给界面画曲线和算当前值，表达式那份给导出用；
    /// 两边必须用同一套缓动，不然预览跟成片对不上。
    /// </summary>
    public static class KeyAnim
    {
        static string N(double v) => v.ToString("0.####", CultureInfo.InvariantCulture);

        public static List<Keyframe> Sorted(List<Keyframe> keys)
        {
            if (keys == null) return null;
            var l = keys.Where(k => k != null).OrderBy(k => k.T).ToList();
            return l.Count == 0 ? null : l;
        }

        static double EaseNum(string e, double p)
        {
            p = Math.Max(0, Math.Min(1, p));
            switch ((e ?? "").Trim().ToLowerInvariant())
            {
                case "in": return p * p;
                case "out": return 1 - (1 - p) * (1 - p);
                case "inout": return p * p * (3 - 2 * p);
                default: return p;
            }
        }

        static string EaseExpr(string e, string p)
        {
            switch ((e ?? "").Trim().ToLowerInvariant())
            {
                case "in": return $"({p}*{p})";
                case "out": return $"(1-(1-{p})*(1-{p}))";
                case "inout": return $"({p}*{p}*(3-2*{p}))";
                default: return p;
            }
        }

        /// <summary>在片段内时刻 t 取通道值；没有关键帧时返回 fallback。</summary>
        public static double Eval(List<Keyframe> keys, double t, double fallback)
        {
            var ks = Sorted(keys);
            if (ks == null) return fallback;
            if (ks.Count == 1) return ks[0].V;
            if (t <= ks[0].T) return ks[0].V;
            if (t >= ks[ks.Count - 1].T) return ks[ks.Count - 1].V;
            for (int i = 0; i < ks.Count - 1; i++)
            {
                var a = ks[i];
                var b = ks[i + 1];
                if (t >= a.T && t <= b.T)
                {
                    var span = b.T - a.T;
                    if (span < 1e-6) return b.V;
                    return a.V + (b.V - a.V) * EaseNum(a.Ease, (t - a.T) / span);
                }
            }
            return ks[ks.Count - 1].V;
        }

        /// <summary>
        /// 拼 ffmpeg 表达式。offset 是"表达式 t=0 时片段已经播了多少秒"，
        /// 因为 overlay 的 t 从渲染窗口起点算，而关键帧从片段起点算。
        /// scale 用来把工程坐标换成实际像素，非 1 时缓存和成片才对得上。
        /// </summary>
        public static string Expr(List<Keyframe> keys, double offset, double scale = 1.0, string tvar = "t")
        {
            var ks = Sorted(keys);
            if (ks == null) return null;
            if (ks.Count == 1) return N(ks[0].V * scale);

            var tail = N(ks[ks.Count - 1].V * scale);
            for (int i = ks.Count - 2; i >= 0; i--)
            {
                var a = ks[i];
                var b = ks[i + 1];
                var at = offset + a.T;
                var bt = offset + b.T;
                var span = bt - at;
                string seg;
                if (span < 1e-4)
                {
                    // 两个点贴在一起，直接跳变
                    seg = N(b.V * scale);
                }
                else
                {
                    var p = $"min(1,max(0,({tvar}-{N(at)})/{N(span)}))";
                    var e = EaseExpr(a.Ease, p);
                    seg = $"({N(a.V * scale)}+({N((b.V - a.V) * scale)})*{e})";
                }
                tail = $"if(lt({tvar},{N(bt)}),{seg},{tail})";
            }
            return tail;
        }

        /// <summary>把关键帧挪到位：按 T 排序、去掉负数、掐掉超出片段长度的点。</summary>
        public static List<Keyframe> Clean(List<Keyframe> keys, double dur)
        {
            if (keys == null) return null;
            var l = keys.Where(k => k != null)
                        .Select(k => new Keyframe
                        {
                            T = Math.Round(Math.Max(0, Math.Min(Math.Max(0.01, dur), k.T)), 3),
                            V = k.V,
                            Ease = string.IsNullOrWhiteSpace(k.Ease) ? "linear" : k.Ease.Trim().ToLowerInvariant()
                        })
                        .OrderBy(k => k.T)
                        .ToList();
            // 同一时刻只留最后一个，否则表达式里出现零长区间
            var outp = new List<Keyframe>();
            foreach (var k in l)
            {
                if (outp.Count > 0 && Math.Abs(outp[outp.Count - 1].T - k.T) < 0.005) outp[outp.Count - 1] = k;
                else outp.Add(k);
            }
            return outp.Count == 0 ? null : outp;
        }
    }
}
