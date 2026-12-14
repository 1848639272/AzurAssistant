using System;
using System.Collections.Generic;

namespace AzurAssistant.Vision;

/// <summary>特征边求解结果：yaw 固定下搜出的 (pitch, height)。</summary>
public sealed record FeatSolveResult(double Pitch, double Height, double Err, int Used);

/// <summary>
/// 大模型特征边求解器：在 yaw 锚定下搜索 (pitch, height)。
///
/// 与 Python 版 <c>fused_pose.FeatEdgeSolver</c> 一一对应：
///   1. 按 (x,z) 半径查询特征边（<see cref="FeatureEdgeField"/>，只建一次 Patch）；
///   2. 投影世界线段到屏幕，保留屏幕长边（≥ <see cref="MinLenPx"/>）；
///   3. 与截图边缘做方向感知 trimmed chamfer（<see cref="ChamferDirected"/>）；
///   4. 粗搜 (height × pitch) → 围绕最优细搜 5×5。
///
/// 相机模型与 Python <c>glb_renderer.Camera</c> 一致：正方形像素、垂直 FOV、
/// 无畸变；x 东 z 北 y 上，yaw 0=北顺时针，pitch 下俯正。
/// </summary>
public sealed class FeatureEdgeSolver
{
    private readonly FeatureEdgeField _field;
    private readonly List<int> _idx = new();

    private double _cacheX = double.NaN, _cacheZ = double.NaN;
    private float[] _xy = new float[0];
    private float[] _dir = new float[0];
    private float[] _dist = new float[0];
    private float[] _subXy = new float[0];
    private float[] _subDir2 = new float[0];

    public FeatureEdgeSolver(FeatureEdgeField field) => _field = field;

    /// <summary>查询半径（米）。与 Python 默认 200 一致。</summary>
    public double Radius { get; set; } = 200.0;
    /// <summary>屏幕线段最短长度（像素），滤掉远处/斜视的碎边。</summary>
    public double MinLenPx { get; set; } = 20.0;
    /// <summary>垂直 FOV（度），对应 Unity Camera.fieldOfView = 30。</summary>
    public double VFovDeg { get; set; } = 30.0;
    /// <summary>方向过滤阈值（度）。</summary>
    public double DirThreshDeg { get; set; } = 30.0;
    /// <summary>trimmed chamfer 保留比例（只取最近 40% 点）。</summary>
    public double KeepRatio { get; set; } = 0.4;
    /// <summary>chamfer 最多使用的截图点数。</summary>
    public int MaxPoints { get; set; } = 2000;

    /// <summary>
    /// chamfer 最多使用的投影线段数（0=不限）。投影线段过密（几千条）时
    /// 任何位姿都"贴得很近"，chamfer 退化、解会跑飞；限制到与大屏边缘点
    /// 同量级可恢复区分度。
    /// </summary>
    public int MaxProjected { get; set; } = 0;

    /// <summary>重建 (x,z) 处的特征边 Patch（平面位置变化时调用）。</summary>
    public void BuildPatch(double x, double z)
    {
        _field.Query(x, z, Radius, _idx);
        _cacheX = x; _cacheZ = z;
    }

    /// <summary>查询 (x,z) 半径内命中的线段数（诊断用）。</summary>
    public int PatchSize(double x, double z)
    {
        if (!(Math.Abs(x - _cacheX) < 1e-9 && Math.Abs(z - _cacheZ) < 1e-9))
        {
            var tmp = new List<int>();
            _field.Query(x, z, Radius, tmp);
            return tmp.Count;
        }
        return _idx.Count;
    }

    /// <summary>
    /// 投影 Patch 内特征边到屏幕。返回线段数，结果写在 <paramref name="xy"/>（4/条：
    /// x0,y0,x1,y1）和 <paramref name="dir"/>（1/条，弧度 [0,π)）。
    /// </summary>
    public int Project(double x, double y, double z, double yaw, double pitch, int w, int h,
        out float[] xy, out float[] dir)
    {
        if (!(Math.Abs(x - _cacheX) < 1e-9 && Math.Abs(z - _cacheZ) < 1e-9)) BuildPatch(x, z);

        var segs = _field.Segments;
        var n = _idx.Count;
        if (_xy.Length < n * 4) { _xy = new float[n * 4]; _dir = new float[n]; }
        xy = _xy; dir = _dir;

        var ya = yaw * (Math.PI / 180.0);
        var pi = pitch * (Math.PI / 180.0);
        var cyw = Math.Cos(ya); var syw = Math.Sin(ya);
        var cp = Math.Cos(pi); var sp = Math.Sin(pi);
        // forward = (sinYaw·cosPitch, -sinPitch, cosYaw·cosPitch)
        var fx3 = syw * cp; var fy3 = -sp; var fz3 = cyw * cp;
        // right = normalize(up × forward) = (fz, 0, -fx) / |·|
        var rn = Math.Sqrt(fz3 * fz3 + fx3 * fx3);
        double rx, ry, rz;
        if (rn < 1e-9)
        {
            // 正上/正下退化：与 Python 相同的兜底
            if (sp < 0) { rx = cyw; ry = 0; rz = -syw; }
            else { rx = -cyw; ry = 0; rz = syw; }
        }
        else { rx = fz3 / rn; ry = 0; rz = -fx3 / rn; }
        // up = forward × right
        var ux = fy3 * rz - fz3 * ry;
        var uy = fz3 * rx - fx3 * rz;
        var uz = fx3 * ry - fy3 * rx;

        var fy = (h / 2.0) / Math.Tan(VFovDeg / 2.0 * Math.PI / 180.0);
        var fxp = fy;
        var cxp = w / 2.0; var cyp = h / 2.0;

        var count = 0;
        var minLen2 = MinLenPx * MinLenPx;
        for (var k = 0; k < n; k++)
        {
            var si = _idx[k] * 6;
            var dx0 = segs[si + 0] - x; var dy0 = segs[si + 1] - y; var dz0 = segs[si + 2] - z;
            var dx1 = segs[si + 3] - x; var dy1 = segs[si + 4] - y; var dz1 = segs[si + 5] - z;
            var z0 = dx0 * fx3 + dy0 * fy3 + dz0 * fz3;
            var z1 = dx1 * fx3 + dy1 * fy3 + dz1 * fz3;
            if (z0 <= 2.0 || z1 <= 2.0) continue;
            var px0 = dx0 * rx + dy0 * ry + dz0 * rz;
            var py0 = dx0 * ux + dy0 * uy + dz0 * uz;
            var px1 = dx1 * rx + dy1 * ry + dz1 * rz;
            var py1 = dx1 * ux + dy1 * uy + dz1 * uz;
            var sx0 = fxp * px0 / z0 + cxp;
            var sy0 = -fy * py0 / z0 + cyp;
            var sx1 = fxp * px1 / z1 + cxp;
            var sy1 = -fy * py1 / z1 + cyp;
            if (!double.IsFinite(sx0) || !double.IsFinite(sy0) || !double.IsFinite(sx1) || !double.IsFinite(sy1)) continue;
            // 端点至少一个落在画面内
            var inX = (sx0 >= 0 && sx0 <= w) || (sx1 >= 0 && sx1 <= w);
            var inY = (sy0 >= 0 && sy0 <= h) || (sy1 >= 0 && sy1 <= h);
            if (!inX || !inY) continue;
            var lx = sx1 - sx0; var ly = sy1 - sy0;
            if (lx * lx + ly * ly < minLen2) continue;
            var o = count * 4;
            xy[o + 0] = (float)sx0; xy[o + 1] = (float)sy0;
            xy[o + 2] = (float)sx1; xy[o + 3] = (float)sy1;
            var a = Math.Atan2(ly, lx);
            a %= Math.PI; if (a < 0) a += Math.PI;
            dir[count] = (float)a;
            count++;
        }
        return count;
    }

    /// <summary>
    /// 方向感知 trimmed chamfer：截图边缘点只匹配方向一致的投影线段，返回最近 k 点的
    /// 平均距离（像素）与参与点数。与 Python <c>chamfer_directed</c> 同语义。
    /// </summary>
    public double ChamferDirected(float[] px, float[] py, float[] pdir,
        float[] xy, float[] dir, int segCount, out int used)
    {
        used = 0;
        var nPts = px.Length;
        if (nPts == 0 || segCount == 0) return double.PositiveInfinity;

        // 点数超限时按等间隔抽样（对应 np.linspace）
        var limit = nPts;
        if (nPts > MaxPoints) limit = MaxPoints;

        if (_dist.Length < limit) _dist = new float[limit];
        var thresh = DirThreshDeg * Math.PI / 180.0;

        for (var i = 0; i < limit; i++)
        {
            var pi = nPts <= MaxPoints ? i : (int)((double)i * (nPts - 1) / (MaxPoints - 1));
            var qx = px[pi]; var qy = py[pi]; var qd = pdir[pi];
            var best = float.PositiveInfinity;
            for (var s = 0; s < segCount; s++)
            {
                var dd = MathF.Abs(qd - dir[s]);
                if (dd > MathF.PI - dd) dd = MathF.PI - dd;   // 无向夹角，落在 [0, π/2]
                if (dd >= thresh) continue;
                var o = s * 4;
                var ax = xy[o + 0]; var ay = xy[o + 1];
                var dx = xy[o + 2] - ax; var dy = xy[o + 3] - ay;
                var l2 = dx * dx + dy * dy;
                if (l2 < 1e-12f) l2 = 1e-12f;
                var t = ((qx - ax) * dx + (qy - ay) * dy) / l2;
                if (t < 0) t = 0; else if (t > 1) t = 1;
                var ex = qx - (ax + t * dx); var ey = qy - (ay + t * dy);
                var d = (float)Math.Sqrt(ex * ex + ey * ey);
                if (d < best) best = d;
            }
            _dist[i] = best;
        }

        var k = Math.Max(20, (int)(limit * KeepRatio));
        if (k > limit) k = limit;
        Array.Sort(_dist, 0, limit);
        double sum = 0; var cnt = 0;
        for (var i = 0; i < k; i++)
        {
            var d = _dist[i];
            if (float.IsPositiveInfinity(d)) continue;
            sum += d; cnt++;
        }
        if (cnt == 0) return double.PositiveInfinity;
        used = cnt;
        return sum / cnt;
    }

    /// <summary>
    /// 分层搜 (pitch, height)，yaw 固定：粗搜 → 围绕最优 5×5 细搜。
    /// 参数语义与 Python <c>FeatEdgeSolver.solve</c> 完全一致。
    /// </summary>
    public FeatSolveResult? Solve(float[] px, float[] py, float[] pdir,
        double x, double z, double yaw, int w, int h,
        double heightLo, double heightHi, int nH, double pitchLo, double pitchHi, int nP)
    {
        var best = Search(px, py, pdir, x, z, yaw, w, h, heightLo, heightHi, nH, pitchLo, pitchHi, nP);
        if (best is null) return null;
        var hstep = (heightHi - heightLo) / Math.Max(1, nH - 1);
        var pstep = (pitchHi - pitchLo) / Math.Max(1, nP - 1);
        return Search(px, py, pdir, x, z, yaw, w, h,
            Math.Max(heightLo, best.Height - hstep), Math.Min(heightHi, best.Height + hstep), 5,
            Math.Max(pitchLo, best.Pitch - pstep), Math.Min(pitchHi, best.Pitch + pstep), 5);
    }

    private FeatSolveResult? EvalAt(float[] px, float[] py, float[] pdir,
        double x, double z, double yaw, int w, int h, double pitch, double height)
    {
        var cnt = Project(x, height, z, yaw, pitch, w, h, out var xy, out var dir);
        if (cnt < 20) return null;
        if (MaxProjected > 0 && cnt > MaxProjected)
        {
            if (_subXy.Length < MaxProjected * 4) { _subXy = new float[MaxProjected * 4]; _subDir2 = new float[MaxProjected]; }
            for (var t = 0; t < MaxProjected; t++)
            {
                var src = (int)((double)t * (cnt - 1) / (MaxProjected - 1));
                var o4 = t * 4; var s4 = src * 4;
                _subXy[o4] = xy[s4]; _subXy[o4 + 1] = xy[s4 + 1];
                _subXy[o4 + 2] = xy[s4 + 2]; _subXy[o4 + 3] = xy[s4 + 3];
                _subDir2[t] = dir[src];
            }
            cnt = MaxProjected; xy = _subXy; dir = _subDir2;
        }
        var err = ChamferDirected(px, py, pdir, xy, dir, cnt, out var used);
        return new FeatSolveResult(pitch, height, err, used);
    }

    /// <summary>
    /// 评估整个 (pitch, height) 粗网格的 chamfer 值（诊断用：与 Python 的误差
    /// 地形逐格对比，证明移植一致，而不只看 argmin 是否相同）。
    /// </summary>
    public List<FeatSolveResult> EvalGrid(float[] px, float[] py, float[] pdir,
        double x, double z, double yaw, int w, int h,
        double hLo, double hHi, int nH, double pLo, double pHi, int nP)
    {
        var list = new List<FeatSolveResult>(nH * nP);
        for (var i = 0; i < nH; i++)
        {
            var hh = hLo + (hHi - hLo) * (nH == 1 ? 0 : i / (double)(nH - 1));
            for (var j = 0; j < nP; j++)
            {
                var pp = pLo + (pHi - pLo) * (nP == 1 ? 0 : j / (double)(nP - 1));
                var r = EvalAt(px, py, pdir, x, z, yaw, w, h, pp, hh);
                if (r is not null) list.Add(r);
            }
        }
        return list;
    }

    private FeatSolveResult? Search(float[] px, float[] py, float[] pdir,
        double x, double z, double yaw, int w, int h,
        double hLo, double hHi, int nH, double pLo, double pHi, int nP)
    {
        FeatSolveResult? best = null;
        for (var i = 0; i < nH; i++)
        {
            var hh = hLo + (hHi - hLo) * (nH == 1 ? 0 : i / (double)(nH - 1));
            for (var j = 0; j < nP; j++)
            {
                var pp = pLo + (pHi - pLo) * (nP == 1 ? 0 : j / (double)(nP - 1));
                var r = EvalAt(px, py, pdir, x, z, yaw, w, h, pp, hh);
                if (r is null) continue;
                if (best is null || r.Err < best.Err) best = r;
            }
        }
        return best;
    }
}
