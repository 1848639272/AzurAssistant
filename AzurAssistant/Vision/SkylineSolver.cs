using System;
using System.Collections.Generic;
using OpenCvSharp;

namespace AzurAssistant.Vision;

/// <summary>天际线求解结果。</summary>
public sealed record SkySolveResult(double Yaw, double Pitch, double Height, double Err, int Valid, double UsedRatio);

/// <summary>
/// 一帧的天际线观测：每列行号 + 可用性 + 权重。
/// <para>权重是软判据：HUD/遮挡区 0（完全不参与），屏幕中心（角色/坐骑常驻）用低权重，
/// 让中心列能出力但无法主导投票。</para>
/// </summary>
public sealed record HorizonObservation(float[] Row, bool[] Valid, float[] Weight)
{
    /// <summary>有效权重之和：用来判断这一帧到底有多少可信地平线。</summary>
    public double TotalWeight
    {
        get
        {
            double sum = 0;
            for (var i = 0; i < Valid.Length; i++) if (Valid[i] && !float.IsNaN(Row[i])) sum += Weight[i];
            return sum;
        }
    }
}

/// <summary>
/// 无模型几何求解器：天际线/山脊匹配，恢复相机 (yaw, pitch, height)。
///
/// 与 Python 版 <c>geom_solve.py</c> 的 SkySolver 一一对应：
///   - 截图侧提取天际线（每列「天空→地形」分界行）。
///   - 理论天际线 row = h/2 - (elev + pitch)·k，k = h/fov_v。
///   - pitch 是纯垂直平移 → 对固定 (yaw,height)，最优 pitch = median(row - obs)/k，
///     误差 = MAD(row - obs)；搜索空间从三维降到 (yaw,height) 二维。
///   - 全景剖面只在 (x,z) 变化时重算；每帧求解是高度-仰角查表 + 向量化比对。
///
/// 坐标约定：方位 0=北、90=东、顺时针；pitch 下俯为正。
/// </summary>
public sealed class SkylineSolver
{
    private readonly double[] _heights;   // (n_height,)
    private readonly double[][] _elev;    // (n_height, n_az) 每个高度档的仰角表
    private readonly double _dh;

    public SkylineSolver(Panorama pano, double heightLo, double heightHi, int nHeight = 61)
    {
        _heights = new double[nHeight];
        _dh = (heightHi - heightLo) / (nHeight - 1);
        for (var i = 0; i < nHeight; i++) _heights[i] = heightLo + i * _dh;
        _elev = new double[nHeight][];
        for (var i = 0; i < nHeight; i++) _elev[i] = pano.HorizonElev(_heights[i]);
    }

    /// <summary>沿高度维线性插值查表（替代每次 atan2+max）。NaN 端点就近取值。</summary>
    public double[] HorizonElev(double y)
    {
        var pos = (y - _heights[0]) / _dh;
        var i0 = Math.Clamp((int)Math.Floor(pos), 0, _heights.Length - 1);
        var i1 = Math.Min(i0 + 1, _heights.Length - 1);
        var frac = pos - i0;
        var e0 = _elev[i0];
        var e1 = _elev[i1];
        var n = e0.Length;
        var out_ = new double[n];
        for (var a = 0; a < n; a++)
        {
            var v0 = e0[a]; var v1 = e1[a];
            if (double.IsNaN(v0) && !double.IsNaN(v1)) { out_[a] = v1; continue; }
            if (double.IsNaN(v1) && !double.IsNaN(v0)) { out_[a] = v0; continue; }
            if (double.IsNaN(v0) && double.IsNaN(v1)) { out_[a] = double.NaN; continue; }
            out_[a] = v0 * (1 - frac) + v1 * frac;
        }
        return out_;
    }

    public SkySolveResult? Solve(float[] obsRow, bool[] obsValid, double fovH, int w, int h,
        double? yawHint = null, double? heightHint = null, bool refine = true)
    {
        var weight = new float[obsValid.Length];
        Array.Fill(weight, 1f);
        return Solve(new HorizonObservation(obsRow, obsValid, weight), fovH, w, h, yawHint, heightHint, refine);
    }

    /// <summary>
    /// 带权天际线求解：误差用加权中位数/加权 MAD，权重和不足 <paramref name="minWeight"/> 时判定不可信。
    /// </summary>
    public SkySolveResult? Solve(HorizonObservation obs, double fovH, int w, int h,
        double? yawHint = null, double? heightHint = null, bool refine = true, double minWeight = 8)
    {
        var obsRow = obs.Row; var obsValid = obs.Valid;
        if (obs.TotalWeight < minWeight) return null;
        var yr = yawHint is { } yh ? (yh - 15.0, yh + 15.0, 13) : (-180.0, 180.0, 37);
        var hr = heightHint is { } hh ? (Math.Max(0.0, hh - 25.0), hh + 25.0, 13) : (_heights[0], _heights[^1], 25);
        var best = Search(yr.Item1, yr.Item2, yr.Item3, hr.Item1, hr.Item2, hr.Item3, obs, fovH, w, h);
        if (best is null) return null;
        if (refine)
            best = Search(best.Yaw - 6.0, best.Yaw + 6.0, 13,
                Math.Max(0.0, best.Height - 12.0), best.Height + 12.0, 13, obs, fovH, w, h);
        return best;
    }

    private SkySolveResult? Search(double yawLo, double yawHi, int nYaw,
        double hLo, double hHi, int nH, HorizonObservation obs, double fovH, int w, int h)
    {
        var obsRow = obs.Row; var obsValid = obs.Valid; var obsWeight = obs.Weight;
        var k = h / FovV(fovH, w, h);   // 像素/度
        var bestErr = double.PositiveInfinity;
        SkySolveResult? best = null;
        var yaws = Linspace(yawLo, yawHi, nYaw);
        var heights = Linspace(hLo, hHi, nH);
        foreach (var y in heights)
        {
            var elevFull = HorizonElev(y);
            var nAz = elevFull.Length;
            foreach (var yaw in yaws)
            {
                var elev = SampleAz(elevFull, nAz, yaw, fovH, w);
                // d = (h/2 - elev*k) - obs_row，仅两侧都有效的列参与
                var d = new List<double>();
                var dw = new List<double>();
                for (var u = 0; u < w; u++)
                {
                    if (u >= obsRow.Length) break;
                    var e = elev[u];
                    if (double.IsNaN(e) || !obsValid[u] || float.IsNaN(obsRow[u])) continue;
                    var weight = obsWeight.Length > u ? obsWeight[u] : 1f;
                    if (weight <= 0) continue;
                    d.Add((h / 2.0 - e * k) - obsRow[u]);
                    dw.Add(weight);
                }
                var totalW = 0.0; foreach (var value in dw) totalW += value;
                if (d.Count < 8 || totalW < 8) continue;
                var med = WeightedMedian(d, dw);
                var err = WeightedMad(d, dw, med);
                if (err < bestErr)
                {
                    bestErr = err;
                    best = new SkySolveResult(yaw, med / k, y, err, (int)Math.Round(totalW),
                        totalW / Math.Max(1.0, obs.TotalWeight));
                }
            }
        }
        return best;
    }

    /// <summary>
    /// 轮廓粗糙度：观测天际线二阶差分的绝对值中位数（像素）。
    /// <para>真实山脊/建筑轮廓是折线、多尺度跳变；坐骑翅膀、UI 面板这类遮挡物
    /// 轮廓平滑，二阶差分接近 0。用它区分「拟合到轮廓」还是「拟合到遮挡边」。</para>
    /// </summary>
    public static double ProfileRoughness(HorizonObservation obs)
    {
        var d2 = new List<double>();
        for (var u = 1; u + 1 < obs.Row.Length; u++)
        {
            if (!obs.Valid[u - 1] || !obs.Valid[u] || !obs.Valid[u + 1]) continue;
            if (float.IsNaN(obs.Row[u - 1]) || float.IsNaN(obs.Row[u]) || float.IsNaN(obs.Row[u + 1])) continue;
            d2.Add(Math.Abs(obs.Row[u + 1] - 2 * obs.Row[u] + obs.Row[u - 1]));
        }
        return d2.Count == 0 ? double.NaN : Median(d2);
    }

    /// <summary>
    /// 一致性判据：拿解出的位姿反投影，检查左右两侧残差是否一致、离群比例是否过高。
    /// <para>用途：遮挡物（坐骑/巨兽）常只覆盖一侧或中央，残差会分裂成两簇。</para>
    /// </summary>
    /// <param name="obs">观测。</param>
    /// <param name="sol">解。</param>
    /// <param name="fovH">水平 FOV（度）。</param>
    /// <param name="nCol">列数。</param>
    /// <param name="hScreen">虚拟屏高。</param>
    /// <param name="halfSplitMaxPx">左右中位残差允许差（像素）。</param>
    /// <param name="minHalfColumns">每侧至少多少列才做左右比。</param>
    /// <param name="outlierFractionMax">|残差| &gt; 8px 的列占比上限。</param>
    /// <param name="reason">拒绝原因；通过时为 null。</param>
    public bool CheckConsistency(HorizonObservation obs, SkySolveResult sol, double fovH, int nCol, int hScreen,
        out string? reason, double halfSplitMaxPx = 12.0, int minHalfColumns = 15, double outlierFractionMax = 0.6)
    {
        reason = null;
        var (pred, ok) = RenderSkyline(sol.Yaw, sol.Pitch, sol.Height, fovH, nCol, hScreen);
        var left = new List<double>(); var right = new List<double>();
        var used = 0; var outlier = 0;
        for (var u = 0; u < nCol && u < obs.Row.Length; u++)
        {
            if (!obs.Valid[u] || float.IsNaN(obs.Row[u]) || (obs.Weight.Length > u && obs.Weight[u] <= 0)) continue;
            if (!ok[u] || double.IsNaN(pred[u])) continue;
            var r = obs.Row[u] - pred[u];
            used++;
            if (Math.Abs(r) > 8.0) outlier++;
            if (u < nCol * 0.36) left.Add(r);
            else if (u > nCol * 0.64) right.Add(r);
        }
        if (used < 8) { reason = $"参与校验的列太少（{used}）"; return false; }
        if (outlier > used * outlierFractionMax) { reason = $"离群列过多（{outlier}/{used} 列残差 > 8px）"; return false; }
        if (left.Count >= minHalfColumns && right.Count >= minHalfColumns)
        {
            var diff = Math.Abs(Median(left) - Median(right));
            if (diff > halfSplitMaxPx) { reason = $"左右两侧残差分裂（{Median(left):F1}px vs {Median(right):F1}px）"; return false; }
        }
        return true;
    }

    /// <summary>渲染理论天际线：返回 (row, valid)。对应 Python render_skyline。</summary>
    public (double[] Row, bool[] Valid) RenderSkyline(double yaw, double pitch, double height, double fovH, int w, int h)
    {
        var elevFull = HorizonElev(height);
        var elev = SampleAz(elevFull, elevFull.Length, yaw, fovH, w);
        var k = h / FovV(fovH, w, h);
        var row = new double[w];
        var valid = new bool[w];
        for (var u = 0; u < w; u++)
        {
            if (double.IsNaN(elev[u])) { row[u] = double.NaN; valid[u] = false; continue; }
            row[u] = h / 2.0 - (elev[u] + pitch) * k;
            valid[u] = true;
        }
        return (row, valid);
    }

    /// <summary>从全景仰角按 yaw 采样出屏幕上每一列的理论仰角（双线性）。</summary>
    private static double[] SampleAz(double[] elevFull, int nAz, double yaw, double fovH, int w)
    {
        var out_ = new double[w];
        var step = fovH / w;
        for (var u = 0; u < w; u++)
        {
            var az = yaw + (u - (w - 1) / 2.0) * step;
            az = az % 360.0; if (az < 0) az += 360.0;
            var pos = az / (360.0 / nAz);
            var i0 = (int)Math.Floor(pos) % nAz; if (i0 < 0) i0 += nAz;
            var i1 = (i0 + 1) % nAz;
            var frac = pos - Math.Floor(pos);
            var v0 = elevFull[i0]; var v1 = elevFull[i1];
            if (double.IsNaN(v0) && double.IsNaN(v1)) { out_[u] = double.NaN; continue; }
            if (double.IsNaN(v0)) { out_[u] = v1; continue; }
            if (double.IsNaN(v1)) { out_[u] = v0; continue; }
            out_[u] = v0 * (1 - frac) + v1 * frac;
        }
        return out_;
    }

    private static double FovV(double fovH, int w, int h) =>
        2.0 * Math.Atan(Math.Tan(fovH / 2.0 * Math.PI / 180.0) * h / w) * 180.0 / Math.PI;

    private static double[] Linspace(double lo, double hi, int n)
    {
        var out_ = new double[n];
        for (var i = 0; i < n; i++) out_[i] = lo + (hi - lo) * (n == 1 ? 0 : i / (double)(n - 1));
        return out_;
    }

    /// <summary>加权中位数：按值排序后取累计权重过半处的值。</summary>
    private static double WeightedMedian(List<double> values, List<double> weights)
    {
        if (values.Count == 0) return double.NaN;
        var idx = new int[values.Count];
        for (var i = 0; i < idx.Length; i++) idx[i] = i;
        Array.Sort(idx, (a, b) => values[a].CompareTo(values[b]));
        var total = 0.0; foreach (var w in weights) total += w;
        var half = total / 2.0; var cum = 0.0;
        for (var i = 0; i < idx.Length; i++)
        {
            cum += weights[idx[i]];
            if (cum >= half) return values[idx[i]];
        }
        return values[idx[^1]];
    }

    /// <summary>加权 MAD：|d − 加权中位数| 的加权中位数。</summary>
    private static double WeightedMad(List<double> values, List<double> weights, double med)
    {
        var dev = new List<double>(values.Count);
        foreach (var value in values) dev.Add(Math.Abs(value - med));
        return WeightedMedian(dev, weights);
    }

    private static int CountTrue(bool[] v) { var c = 0; foreach (var b in v) if (b) c++; return c; }

    private static double Median(List<double> values)
    {
        if (values.Count == 0) return double.NaN;
        var a = values.ToArray();
        Array.Sort(a);
        var m = a.Length / 2;
        return a.Length % 2 == 1 ? a[m] : (a[m - 1] + a[m]) / 2.0;
    }

    private static double Mad(List<double> values)
    {
        if (values.Count == 0) return double.NaN;
        var med = Median(values);
        var abs = new double[values.Count];
        for (var i = 0; i < values.Count; i++) abs[i] = Math.Abs(values[i] - med);
        Array.Sort(abs);
        var m = abs.Length / 2;
        return abs.Length % 2 == 1 ? abs[m] : (abs[m - 1] + abs[m]) / 2.0;
    }

    /// <summary>从 BGR 截图提取天际线：每列「天空→地形」分界行。对应 Python extract_horizon。</summary>
    public static (float[] Row, bool[] Valid) ExtractHorizon(Mat frameBgr, int nCol = 160, double topRatio = 0.15, int minRun = 4)
    {
        var obs = ExtractHorizon(frameBgr, nCol, topRatio, minRun, (IOcclusionMask?)null, 1.0, 0.0, 0);
        return (obs.Row, obs.Valid);
    }

    /// <summary>
    /// 提取天际线（带掩码与权重）。
    /// <para><paramref name="mask"/>：遮挡掩码。硬跳过区（HUD 面板）既不当作天空也不触发转变；
    /// 软框区按 <see cref="IOcclusionMask.WeightAt"/> 给列加权，框外露出来的地形照常判定。</para>
    /// <para><paramref name="centerWeight"/>：屏幕中央列的额外权重系数（与掩码权重相乘）。</para>
    /// <para><paramref name="minRowRatio"/>：转变行太靠上（&lt; 比例×屏高）判为遮挡物顶边，停用该列。</para>
    /// <para><paramref name="minSkyRun"/>：转变前上方至少要有多少行天空，否则该列不算天空交界。</para>
    /// </summary>
    public static HorizonObservation ExtractHorizon(Mat frameBgr, int nCol = 160, double topRatio = 0.15, int minRun = 4,
        IOcclusionMask? mask = null, double centerWeight = 0.25, double minRowRatio = 0.10, int minSkyRun = 6)
    {
        var h = frameBgr.Rows; var w = frameBgr.Cols;
        var hScreen = Math.Max(20, (int)(nCol * (double)h / w));
        var topRows = Math.Max(1, (int)(h * topRatio));
        var topX = w / 4; var topW = w - w / 4 - w / 4;
        using var top = new Mat(frameBgr, new Rect(topX, 0, topW, topRows));
        using var mean = new Mat(); using var std = new Mat();
        Cv2.MeanStdDev(top, mean, std);
        var sky = new double[3]; var skyStd = new double[3];
        for (var c = 0; c < 3; c++) { sky[c] = mean.At<double>(c, 0); skyStd[c] = std.At<double>(c, 0) + 1e-6; }

        using var small = new Mat();
        Cv2.Resize(frameBgr, small, new Size(nCol, hScreen), 0, 0, InterpolationFlags.Area);

        var row = new float[nCol];
        var valid = new bool[nCol];
        var weight = new float[nCol];
        Array.Fill(row, float.NaN);

        var centerLo = w * 0.36; var centerHi = w * 0.64;

        for (var c = 0; c < nCol; c++)
        {
            var colX = (c + 0.5) * w / nCol;

            // 硬跳过区占比过高（如右侧队伍面板整列遮住）→ 该列不参与
            if (mask is not null)
            {
                var blocked = 0;
                for (var r = 0; r < hScreen; r++)
                    if (mask.IsBlocked(colX, (r + 0.5) * h / hScreen)) blocked++;
                if (blocked > hScreen * 0.4) continue;
            }

            var run = 0; var skyRun = 0;
            for (var r = 0; r < hScreen; r++)
            {
                var yReal = (r + 0.5) * h / hScreen;
                // 硬跳过像素：当作「仍是天空」，既不算转变也不打断 run
                if (mask is not null && mask.IsBlocked(colX, yReal)) continue;
                var px = small.At<Vec3b>(r, c);
                double maxDiff = 0;
                maxDiff = Math.Max(maxDiff, Math.Abs(px.Item0 - sky[0]) / (skyStd[0] * 3.0));
                maxDiff = Math.Max(maxDiff, Math.Abs(px.Item1 - sky[1]) / (skyStd[1] * 3.0));
                maxDiff = Math.Max(maxDiff, Math.Abs(px.Item2 - sky[2]) / (skyStd[2] * 3.0));
                if (maxDiff > 1.0) run++; else { run = 0; skyRun = r + 1; }
                if (run >= minRun)
                {
                    var start = r - minRun + 1;
                    // 转变行太靠上：多半是紧贴镜头的遮挡物，不是远处地平线
                    if (start >= minRowRatio * hScreen && skyRun >= minSkyRun)
                    {
                        row[c] = start; valid[c] = true;
                        var maskWeight = 1f;
                        if (mask is not null)
                        {
                            // 整段天空游程取最小权重：遮挡物内部/软框核心只要压住任何一段，
                            // 这条列的地平线就不该被全信（不只是转变行那两点）。
                            var y0 = start * h / hScreen;
                            var yEnd = y0 + h * Math.Max(skyRun, minRun) / hScreen;
                            var stepY = Math.Max(1, (int)(h * 0.02));
                            for (var y = y0; y <= yEnd; y += stepY)
                                maskWeight = Math.Min(maskWeight, mask.WeightAt(colX, y));
                        }
                        var centerFactor = colX >= centerLo && colX <= centerHi ? (float)centerWeight : 1f;
                        weight[c] = maskWeight * centerFactor;
                    }
                    break;
                }
            }
        }
        return new HorizonObservation(row, valid, weight);
    }
}
