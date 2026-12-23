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
    ///
    /// 缓动有两种写法：Ease 预设（linear/in/out/inout）和控制点（bezier）。
    /// 控制点按 CSS cubic-bezier 的语义，起点 (0,0) 终点 (1,1)，横轴推进时间，纵轴推进数值。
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

        /// <summary>
        /// 三次贝塞尔在给定时间进度 p 上的数值进度。
        /// 先解 x(t)=p 拿到参数 t，再代入 y(t)；二分 26 次，误差远小于一帧。
        /// x 单调（控制点 x 被夹在 0~1），二分一定收敛。
        /// </summary>
        public static double Bezier(double x1, double y1, double x2, double y2, double p)
        {
            if (p <= 0) return 0;
            if (p >= 1) return 1;
            double lo = 0, hi = 1, t = p;
            for (int i = 0; i < 26; i++)
            {
                t = (lo + hi) * 0.5;
                double mt = 1 - t;
                double x = 3 * mt * mt * t * x1 + 3 * mt * t * t * x2 + t * t * t;
                if (x < p) lo = t; else hi = t;
            }
            double m = 1 - t;
            return 3 * m * m * t * y1 + 3 * m * t * t * y2 + t * t * t;
        }

        /// <summary>这一段的缓动曲线：p 是时间进度，返回数值进度。</summary>
        public static double EaseNum(Keyframe k, double p)
        {
            p = Math.Max(0, Math.Min(1, p));
            if (k != null && k.IsBezier)
                return Bezier(k.X1.Value, k.Y1.Value, k.X2.Value, k.Y2.Value, p);
            return EaseNum(k == null ? null : k.Ease, p);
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

        /// <summary>
        /// 贝塞尔段没法直接写成 ffmpeg 表达式（要解三次方程），
        /// 就先在曲线采样 41 个点，最小二乘拟合成四次多项式再塞进去。
        /// 拟合误差通常小于千分之一，一帧一两像素的画面完全看不出来。
        /// </summary>
        static double[] FitBezier(Keyframe k)
        {
            const int deg = 4;
            int n = deg + 1;
            var A = new double[n, n];
            var b = new double[n];
            for (int s = 0; s <= 40; s++)
            {
                double p = s / 40.0;
                double y = Bezier(k.X1.Value, k.Y1.Value, k.X2.Value, k.Y2.Value, p);
                var pw = new double[n];
                pw[0] = 1;
                for (int j = 1; j < n; j++) pw[j] = pw[j - 1] * p;
                for (int i = 0; i < n; i++)
                {
                    for (int j = 0; j < n; j++) A[i, j] += pw[i] * pw[j];
                    b[i] += pw[i] * y;
                }
            }
            // 高斯消元（带部分主元）
            for (int col = 0; col < n; col++)
            {
                int piv = col;
                for (int r = col + 1; r < n; r++)
                    if (Math.Abs(A[r, col]) > Math.Abs(A[piv, col])) piv = r;
                if (Math.Abs(A[piv, col]) < 1e-12) continue;
                if (piv != col)
                {
                    for (int c2 = 0; c2 < n; c2++)
                    {
                        double tmp = A[col, c2]; A[col, c2] = A[piv, c2]; A[piv, c2] = tmp;
                    }
                    double tb = b[col]; b[col] = b[piv]; b[piv] = tb;
                }
                for (int r = col + 1; r < n; r++)
                {
                    double f = A[r, col] / A[col, col];
                    if (f == 0) continue;
                    for (int c2 = col; c2 < n; c2++) A[r, c2] -= f * A[col, c2];
                    b[r] -= f * b[col];
                }
            }
            var co = new double[n];
            for (int r = n - 1; r >= 0; r--)
            {
                double s = b[r];
                for (int c2 = r + 1; c2 < n; c2++) s -= A[r, c2] * co[c2];
                co[r] = Math.Abs(A[r, r]) < 1e-12 ? 0 : s / A[r, r];
            }
            return co;
        }

        static string BezExpr(Keyframe k, string p)
        {
            var c = FitBezier(k);
            string cur = N(c[0]);
            for (int i = 1; i < c.Length; i++)
            {
                string mul = string.Concat(Enumerable.Repeat("*" + p, i));
                cur = $"({cur}+{N(c[i])}{mul})";
            }
            return cur;
        }

        static string SegExpr(Keyframe a, string p)
        {
            if (a.IsBezier) return BezExpr(a, p);
            return EaseExpr(a.Ease, p);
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
                    return a.V + (b.V - a.V) * EaseNum(a, (t - a.T) / span);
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
                    var e = SegExpr(a, p);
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
                        .Select(k =>
                        {
                            var d = k.Dup();
                            d.T = Math.Round(Math.Max(0, Math.Min(Math.Max(0.01, dur), k.T)), 3);
                            d.Ease = string.IsNullOrWhiteSpace(k.Ease)
                                ? (k.IsBezier ? "bezier" : "linear")
                                : k.Ease.Trim().ToLowerInvariant();
                            if (d.IsBezier)
                            {
                                // x 必须在 0~1 之间，否则曲线不再单调、求值会跳；
                                // y 允许出界，那正是"回弹"这类过冲的来源
                                d.X1 = Clamp01(d.X1.Value);
                                d.X2 = Clamp01(d.X2.Value);
                                d.Y1 = ClampRange(d.Y1.Value, -1.5, 2.5);
                                d.Y2 = ClampRange(d.Y2.Value, -1.5, 2.5);
                            }
                            return d;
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

        static double Clamp01(double v) => v < 0 ? 0 : (v > 1 ? 1 : v);
        static double ClampRange(double v, double lo, double hi) => v < lo ? lo : (v > hi ? hi : v);
    }
}
