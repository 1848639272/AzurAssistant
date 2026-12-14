namespace AzurAssistant.Game.Navigation;

/// <summary>
/// Z 轴求解器：单目深度图 + 高度场渲染比对，恢复角色绝对高度与镜头俯仰（渲染-比对法）。
/// <para>移植自 <c>tools/apbettermap-up176/bsm/z_solver.py</c>（numpy/cv2 版），只保留求解所需部分：</para>
/// <list type="bullet">
/// <item>已知：小地图 x,z、朝向 yaw、高度场采样器、相对深度图（Depth Anything V2 输出，小=近）</item>
/// <item>未知：角色高度 y、俯仰 pitch、深度尺度 scale</item>
/// <item>方法：扫描 (y,pitch) 候选，用针孔相机只渲染画面中央竖剖面的“预期地面深度”，和深度图做稳健 log 中位误差，取最优</item>
/// </list>
/// </summary>
public static class ZAxisSolver
{
    public const double DefaultFovDeg = 60.0;

    /// <summary>求解结果：<see cref="Y"/> 角色绝对高度（米），<see cref="Pitch"/> 镜头俯角（度，下俯为正）。</summary>
    public readonly record struct Result(double Y, double Pitch, double Scale, double Error, int Valid);

    /// <summary>
    /// 扫描求解。
    /// </summary>
    /// <param name="depth">相对深度图，任意尺寸，<paramref name="depthW"/>×<paramref name="depthH"/>，0..1，小=近。</param>
    /// <param name="sampleHeight">高度场采样：世界 (x,z) → 地面高度（无数据给 null）。</param>
    /// <param name="x">小地图解出的世界 x。</param>
    /// <param name="z">小地图解出的世界 z。</param>
    /// <param name="yawDeg">朝向（度，北 0 顺时针）。</param>
    /// <param name="groundHere">当前 (x,z) 的地面高度，用来定扫描中心。</param>
    public static Result? Solve(
        float[] depth, int depthW, int depthH,
        Func<double, double, double?> sampleHeight,
        double x, double z, double yawDeg, double groundHere,
        double fovDeg = DefaultFovDeg,
        int outW = 160, int outH = 90,
        double ySpan = 60.0, int ySteps = 13,
        double pitchMin = 15.0, double pitchMax = 60.0, int pitchSteps = 10,
        double[]? scales = null)
    {
        if (depthW <= 0 || depthH <= 0 || depth.Length < depthW * depthH) return null;
        scales ??= new[] { 0.6, 0.8, 1.0, 1.2, 1.4, 1.6, 1.8 };

        var est = ResizeArea(depth, depthW, depthH, outW, outH);
        // Depth Anything 输出是相对逆深度（大=近），而渲染剖面是距离（大=远）。
        // 方向不写死：正反两种都试，取中位误差更小的一侧（错的方向误差会明显更大）。
        var estInv = new double[est.Length];
        for (int i = 0; i < est.Length; i++) estInv[i] = 1.0 - est[i];
        var render = new double[outH];
        var uiMask = BuildUiMask(outH, outW);

        double bestErr = double.MaxValue;
        double bestY = groundHere, bestPitch = 25, bestScale = 1;
        int bestValid = 0;

        for (int yi = 0; yi < ySteps; yi++)
        {
            double y = groundHere - ySpan + 2 * ySpan * (yi / (double)Math.Max(ySteps - 1, 1));
            for (int pi = 0; pi < pitchSteps; pi++)
            {
                double pitch = pitchMin + (pitchMax - pitchMin) * (pi / (double)Math.Max(pitchSteps - 1, 1));
                RenderProfile(render, sampleHeight, x, y, z, yawDeg, pitch, fovDeg, outH);
                foreach (double s in scales)
                {
                    foreach (var candidate in new[] { est, estInv })
                    {
                        var (err, valid) = RobustLogMedianError(candidate, outW, outH, render, s, uiMask);
                        if (err is null || valid < 12) continue;
                        if (err.Value < bestErr)
                        {
                            bestErr = err.Value;
                            bestY = y;
                            bestPitch = pitch;
                            bestScale = s;
                            bestValid = valid;
                        }
                    }
                }
            }
        }

        if (bestErr == double.MaxValue) return null;
        return new Result(bestY, bestPitch, bestScale, bestErr, bestValid);
    }

    private static bool[] BuildUiMask(int h, int w)
    {
        // 上下两条 UI 带不参与比对（和 bsm 的 DEFAULT_UI_MASK 一致）
        var mask = new bool[h * w];
        for (int y = 0; y < (int)(0.06 * h); y++)
        for (int x = 0; x < w; x++) mask[y * w + x] = true;
        for (int y = (int)(0.88 * h); y < h; y++)
        for (int x = 0; x < w; x++) mask[y * w + x] = true;
        return mask;
    }

    /// <summary>只渲染中央竖剖面的“预期地面深度”（像素行 → 射线与高度场交点距离，0=无交点）。</summary>
    private static void RenderProfile(double[] depth, Func<double, double, double?> sample, double cx, double cy, double cz,
        double yawDeg, double pitchDeg, double fovDeg, int h)
    {
        double yaw = yawDeg * Math.PI / 180, pitch = pitchDeg * Math.PI / 180;
        double fx = Math.Sin(yaw) * Math.Cos(pitch), fy = -Math.Sin(pitch), fz = Math.Cos(yaw) * Math.Cos(pitch);
        double ry = 0, rz = -Math.Sin(yaw), rx = Math.Cos(yaw);
        // up = f × r
        double ux = fy * rz - fz * ry, uy = fz * rx - fx * rz, uz = fx * ry - fy * rx;
        double fyPix = (h / 2.0) / Math.Tan(fovDeg * Math.PI / 360.0);

        for (int py = 0; py < h; py++)
        {
            double ndy = -(py + 0.5 - h / 2.0) / fyPix;
            double dx = fx + ux * ndy, dy = fy + uy * ndy, dz = fz + uz * ndy;
            depth[py] = Raycast(sample, cx, cy, cz, dx, dy, dz);
        }
    }

    private static double Raycast(Func<double, double, double?> sample, double ox, double oy, double oz,
        double dx, double dy, double dz, double tMax = 600, double step = 4)
    {
        double len = Math.Sqrt(dx * dx + dy * dy + dz * dz);
        if (len < 1e-9) return 0;
        dx /= len; dy /= len; dz /= len;
        if (dy >= 0) return 0;
        for (double t = 0; t < tMax; t += step)
        {
            double px = ox + dx * t, py = oy + dy * t, pz = oz + dz * t;
            var hy = sample(px, pz);
            if (hy is { } h && py <= h) return t;
        }
        return 0;
    }

    private static (double? Err, int Valid) RobustLogMedianError(double[] est, int w, int h, double[] render,
        double scale, bool[] mask)
    {
        if (render.Length < h) return (null, 0);
        var diffs = new List<double>(h);
        int valid = 0;
        for (int y = 0; y < h; y++)
        {
            if (mask[y * w + (w / 2)]) continue;
            double e = est[y * w + (w / 2)] * scale;
            double r = render[y];
            if (e <= 1e-6 || r <= 1e-6) continue;
            valid++;
            if (y == 0) continue;
            double prev = est[(y - 1) * w + (w / 2)];
            if (prev > 1e-6)
            {
                double ratio = e / prev;
                if (ratio > 1.35 || ratio < 1 / 1.35) continue; // 垂直突变（树/建筑边缘）剔除
            }
            diffs.Add(Math.Abs(Math.Log(e) - Math.Log(r)));
        }
        if (valid < 12 || diffs.Count < 8) return (null, valid);
        diffs.Sort();
        return (diffs[diffs.Count / 2], valid);
    }

    private static double[] ResizeArea(float[] src, int sw, int sh, int ow, int oh)
    {
        var dst = new double[ow * oh];
        for (int y = 0; y < oh; y++)
        {
            int y0 = y * sh / oh, y1 = Math.Max(y0 + 1, (y + 1) * sh / oh);
            for (int x = 0; x < ow; x++)
            {
                int x0 = x * sw / ow, x1 = Math.Max(x0 + 1, (x + 1) * sw / ow);
                double sum = 0;
                int n = 0;
                for (int yy = y0; yy < y1 && yy < sh; yy++)
                for (int xx = x0; xx < x1 && xx < sw; xx++)
                {
                    sum += src[yy * sw + xx];
                    n++;
                }
                dst[y * ow + x] = n == 0 ? 0 : sum / n;
            }
        }
        return dst;
    }
}
