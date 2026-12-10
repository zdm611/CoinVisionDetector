using System;
using HalconDotNet;

namespace Camerasample
{
    /// <summary>
    /// Halcon 版硬币检测器（v2：亚像素外边缘）
    ///
    /// 与 v1 的区别：
    ///   v1: 二值化 → 连通域 → gen_contour_region_xld("border") → 拟合圆
    ///       ↑ 提取的是二值区域的【边界像素】，整像素精度
    ///         而且 Threshold 切在边缘渐变带的内侧 → 半径系统性偏小
    ///
    ///   v2: 二值化只做【粗定位】→ 得到初始圆心
    ///       → 从圆心向 360 个方向发径向射线
    ///       → 每条射线找到灰度跳变最强处（亚像素插值）= 真正的物理边缘
    ///       → 用这些亚像素点拟合圆
    ///
    ///   精度从"整像素边界"提升到"亚像素物理边缘"，
    ///   且不再受二值化阈值位置影响。
    /// </summary>
    public class HalconCoinDetector
    {
        private readonly double _mmPerPixel;

        // 粗定位用的面积范围
        private readonly double _minArea;
        private readonly double _maxArea;
        private readonly double _minCircularity;

        // ===== 亚像素边缘参数 =====
        /// <summary>径向射线数量（360 = 每度一条）</summary>
        public int RayCount { get; set; } = 360;
        /// <summary>射线采样步长（像素）。越小越精细但越慢。</summary>
        public double RayStep { get; set; } = 0.5;
        /// <summary>射线搜索范围：相对粗定位半径的比例</summary>
        public double RaySearchFrom { get; set; } = 0.85;
        public double RaySearchTo { get; set; } = 1.15;
        /// <summary>梯度阈值：低于此值认为该射线没找到边</summary>
        public double MinEdgeStrength { get; set; } = 8.0;

        public double LastElapsedMs { get; private set; }

        /// <summary>上一帧各射线找到的边缘点（圆心距离，诊断用）</summary>
        public double[] LastRadii { get; private set; } = new double[0];
        /// <summary>上一帧找到边缘的射线数</summary>
        public int LastEdgeCount { get; private set; }

        public HalconCoinDetector(double mmPerPixel)
        {
            _mmPerPixel = mmPerPixel;
            _minArea = 50000;
            _maxArea = 2000000;
            _minCircularity = 0.85;
        }

        public (bool found, double cx, double cy, double r, double diamMm)
            Detect(byte[] gray, int w, int h)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var handle = System.Runtime.InteropServices.GCHandle.Alloc(
                gray, System.Runtime.InteropServices.GCHandleType.Pinned);

            HObject image = null;

            try
            {
                // ============ ① 图像 ============
                HOperatorSet.GenImage1(out image, "byte", w, h, handle.AddrOfPinnedObject());

                // ============ ② 粗定位：亚像素边缘 + 圆拟合 ============
                // 这一步【不求精度】，只求"硬币大概在哪、大概多大"。
                //
                // 为什么不用 Threshold(0,127)：
                //   那个方法依赖"硬币暗、周围亮"的对比度足够。
                //   实测低曝光时，硬币 17、周围环形区只有 59，
                //   都小于 127 → 连成一片 → 找不到硬币。
                //   只要光稳略降就失效，鲁棒性差。
                //
                // 改用边缘检测：
                //   硬币外缘是画面里最长的连续圆弧（周长约 2000px）。
                //   只要有一点对比度，边缘就存在，不依赖绝对灰度。
                double roughCx = 0, roughCy = 0, roughR = 0;

                if (!FindByEdges(image, w, h, out roughCx, out roughCy, out roughR))
                {
                    // 边缘法失败时回退到二值化（老方法），保证兼容性
                    if (!FindByThreshold(image, w, h, out roughCx, out roughCy, out roughR))
                    {
                        LastElapsedMs = sw.Elapsed.TotalMilliseconds;
                        LastEdgeCount = 0;
                        return (false, 0, 0, 0, 0);
                    }
                }

                // ============ ③ 亚像素边缘：径向射线法 ============
                double[] radii = new double[RayCount];
                int found = 0;

                for (int k = 0; k < RayCount; k++)
                {
                    double ang = 2.0 * Math.PI * k / RayCount;
                    double dx = Math.Cos(ang);
                    double dy = Math.Sin(ang);

                    double r0 = roughR * RaySearchFrom;
                    double r1 = roughR * RaySearchTo;

                    // 沿射线采样灰度
                    int steps = (int)((r1 - r0) / RayStep) + 1;
                    var pos = new double[steps];
                    var val = new double[steps];
                    for (int s = 0; s < steps; s++)
                    {
                        double rr = r0 + s * RayStep;
                        double px = roughCx + dx * rr;
                        double py = roughCy + dy * rr;
                        pos[s] = rr;

                        int ix = (int)Math.Round(px);
                        int iy = (int)Math.Round(py);
                        if (ix < 0 || iy < 0 || ix >= w || iy >= h) { val[s] = double.NaN; continue; }
                        val[s] = gray[iy * w + ix];
                    }

                    // 找梯度绝对值最大的位置（硬币内暗外亮 → 灰度递增），
                    // 同时也接受递减（万一是亮硬币暗背景）
                    double bestGrad = 0;
                    int bestS = -1;
                    for (int s = 1; s < steps - 1; s++)
                    {
                        if (double.IsNaN(val[s]) || double.IsNaN(val[s - 1]) || double.IsNaN(val[s + 1])) continue;
                        double g = Math.Abs(val[s + 1] - val[s - 1]) / (2 * RayStep);
                        if (g > bestGrad) { bestGrad = g; bestS = s; }
                    }

                    if (bestS > 0 && bestGrad >= MinEdgeStrength)
                    {
                        // 抛物线亚像素插值：在 bestS-1, bestS, bestS+1 三点上
                        double gp = Math.Abs(val[bestS] - val[bestS - 2 < 0 ? 0 : bestS - 2]);
                        double g0 = bestGrad;
                        double gn = Math.Abs(val[bestS + 2 >= steps ? steps - 1 : bestS + 2] - val[bestS]);

                        double delta = 0;
                        double den = gp - 2 * g0 + gn;
                        if (Math.Abs(den) > 1e-9)
                        {
                            delta = 0.5 * (gp - gn) / den;
                            if (Math.Abs(delta) > 1) delta = 0;
                        }

                        radii[k] = pos[bestS] + delta * RayStep;
                        found++;
                    }
                    else
                    {
                        radii[k] = double.NaN;
                    }
                }

                LastRadii = radii;
                LastEdgeCount = found;

                // 至少一半的射线找到边，才认为可信
                if (found < RayCount / 2)
                {
                    LastElapsedMs = sw.Elapsed.TotalMilliseconds;
                    return (false, roughCx, roughCy, roughR, roughR * 2 * _mmPerPixel);
                }

                // ============ ④ 用亚像素点拟合圆 ============
                // 组装成 Halcon 的 XLD 轮廓
                int m = 0;
                var rowsArr = new double[found];
                var colsArr = new double[found];
                for (int k = 0; k < RayCount; k++)
                {
                    if (double.IsNaN(radii[k])) continue;
                    double ang = 2.0 * Math.PI * k / RayCount;
                    rowsArr[m] = roughCy + Math.Sin(ang) * radii[k];
                    colsArr[m] = roughCx + Math.Cos(ang) * radii[k];
                    m++;
                }

                HObject pts = null;
                HObject contour = null;
                try
                {
                    HOperatorSet.GenContourPolygonXld(out pts, new HTuple(rowsArr), new HTuple(colsArr));
                    HOperatorSet.CloseContoursXld(pts, out contour);

                    // FitCircleContourXld(轮廓, 算法, 最大点数, 最大闭合距离, 裁剪端点, 迭代次数, 裁剪因子)
                    //   算法用 'geometric'（几何最小二乘，最准）
                    //   不用 'atukey'：亚像素点已经干净，鲁棒算法反而会削掉真实边缘点
                    HOperatorSet.FitCircleContourXld(contour, "geometric", -1, 1.0, 0, 3, 2,
                        out HTuple fitRow, out HTuple fitCol, out HTuple fitRadius,
                        out HTuple startPhi, out HTuple endPhi, out HTuple pointOrder);

                    double cx = fitCol[0].D;
                    double cy = fitRow[0].D;
                    double r = fitRadius[0].D;

                    // 注意：Halcon 的 FitCircleContourXld 拟合的是【轮廓点路径】。
                    // 这里轮廓是闭合的圆，半径可信。

                    LastElapsedMs = sw.Elapsed.TotalMilliseconds;
                    return (true, cx, cy, r, r * 2 * _mmPerPixel);
                }
                finally
                {
                    pts?.Dispose();
                    contour?.Dispose();
                }
            }
            catch (HOperatorException ex)
            {
                LastElapsedMs = sw.Elapsed.TotalMilliseconds;
                throw new Exception($"Halcon 检测失败: {ex.Message} (错误码 {ex.GetErrorCode()})", ex);
            }
            finally
            {
                image?.Dispose();
                handle.Free();
            }
        }

        /// <summary>
        /// 获取 Halcon 版本信息（用于启动日志）。
        ///
        /// 实测 HALCON 26.05 支持的查询名（写错会抛 HALCON error #1301）：
        ///   "version"            → 26.05
        ///   "revision"           → 0
        ///   "operating_system"   → Windows NT
        /// 注意 "version_numbers" / "license_type" 在 26.05 里都不存在。
        /// </summary>
        public static string GetVersionInfo()
        {
            string ver = null;
            string rev = null;

            try
            {
                HOperatorSet.GetSystem("version", out HTuple v);
                ver = v.S;
            }
            catch { }

            try
            {
                HOperatorSet.GetSystem("revision", out HTuple r);
                rev = r.S;
            }
            catch { }

            if (ver == null) return "Halcon 版本信息不可用";
            return rev != null && rev != "0" ? $"HALCON {ver} (rev {rev})" : $"HALCON {ver}";
        }

        //============================================================
        //  粗定位方法
        //============================================================

        /// <summary>
        /// 定位方法一（首选）：边缘检测 + 圆拟合
        ///
        /// 原理：
        ///   硬币外缘是画面里最长、最连续的圆弧。
        ///   edges_sub_pix 找出的边缘轮廓里，硬币的那一段长度约 2000px，
        ///   而背景/背光板边缘都被拆成短段。
        ///   所以按长度筛一遍，剩下的基本就是硬币。
        ///
        /// 优点：不依赖绝对灰度，光照稍暗也能工作。
        /// </summary>
        private bool FindByEdges(HObject image, int w, int h,
            out double cx, out double cy, out double r)
        {
            cx = cy = r = 0;
            HObject edges = null, longEdges = null, contours = null;

            try
            {
                // 低/高阈值取图像动态范围的 15% / 35%，
                // 这样曝光变化时阈值自动跟着缩放，不会因为暗而漏检
                HOperatorSet.MinMaxGray(image, image, 0, out HTuple mn, out HTuple mx, out HTuple _);
                double range = mx.D - mn.D;
                if (range < 10) return false;      // 对比度太低，边缘检测没意义

                double low = mn.D + range * 0.15;
                double high = mn.D + range * 0.35;

                HOperatorSet.EdgesSubPix(image, out edges, "canny", 1.5, low, high);

                HOperatorSet.CountObj(edges, out HTuple nE);
                if (nE.I == 0) return false;

                // 硬币周长 ≈ 2πr。r 大概 250~450 → 周长 1570~2830。
                // 这里放宽到 1200 以上，只要"明显长"的轮廓
                HOperatorSet.SelectContoursXld(edges, out longEdges,
                    "contour_length", 1200, 9999999, -0.5, 0.5);

                HOperatorSet.CountObj(longEdges, out HTuple nL);
                if (nL.I == 0) return false;

                // 逐条拟合圆，取半径合理且闭合最好的
                HOperatorSet.FitCircleContourXld(longEdges, "algebraic", -1, 3.0, 0, 3, 2,
                    out HTuple fRow, out HTuple fCol, out HTuple fRad,
                    out HTuple startPhi, out HTuple endPhi, out HTuple pointOrder);

                double bestScore = double.MinValue;
                bool ok = false;

                for (int i = 0; i < fRad.Length; i++)
                {
                    double rr = fRad[i].D;
                    // 硬币半径范围：按面积范围反推
                    //   面积 50000 → r ≈ 126；  面积 2000000 → r ≈ 798
                    if (rr < 120 || rr > 900) continue;

                    // 圆心要在画面内
                    double ccx = fCol[i].D, ccy = fRow[i].D;
                    if (ccx < 0 || ccy < 0 || ccx >= w || ccy >= h) continue;

                    // 评分：轮廓越接近整圆（起止角跨度大）越好
                    double span = endPhi[i].D - startPhi[i].D;
                    if (span < 0) span += 2 * Math.PI;
                    double score = span;

                    if (score > bestScore)
                    {
                        bestScore = score;
                        cx = ccx; cy = ccy; r = rr;
                        ok = true;
                    }
                }

                // 至少要接近整圆（跨度 > 270°）
                return ok && bestScore > Math.PI * 1.5;
            }
            catch
            {
                return false;
            }
            finally
            {
                edges?.Dispose();
                longEdges?.Dispose();
                contours?.Dispose();
            }
        }

        /// <summary>
        /// 定位方法二（回退）：二值化 + 连通域
        /// 老方法，仅在边缘法失败时用。
        /// </summary>
        private bool FindByThreshold(HObject image, int w, int h,
            out double cx, out double cy, out double r)
        {
            cx = cy = r = 0;
            HObject dark = null, conn = null, sel = null;

            try
            {
                HOperatorSet.Threshold(image, out dark, 0, 127);
                HOperatorSet.Connection(dark, out conn);
                HOperatorSet.SelectShape(conn, out sel,
                    new HTuple("area", "circularity"), "and",
                    new HTuple(_minArea, _minCircularity),
                    new HTuple(_maxArea, 1.0));

                HOperatorSet.CountObj(sel, out HTuple n);
                if (n.I == 0) return false;

                HOperatorSet.AreaCenter(sel, out HTuple areas, out HTuple rows, out HTuple cols);
                int best = 0;
                for (int i = 1; i < n.I; i++)
                    if (areas[i].D > areas[best].D) best = i;

                cx = cols[best].D;
                cy = rows[best].D;
                r = Math.Sqrt(areas[best].D / Math.PI);
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                dark?.Dispose();
                conn?.Dispose();
                sel?.Dispose();
            }
        }
    }
}