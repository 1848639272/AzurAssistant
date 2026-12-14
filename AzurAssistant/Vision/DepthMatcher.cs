using System;

namespace AzurAssistant.Vision;

/// <summary>
/// 深度图整图比对（夹逼搜索）：小地图给平面 x/z，这里在 yaw/pitch/离地高度上搜索，
/// 用高度场渲染候选视角的深度图，与 AI 深度模型出的整张图比对，先粗后细。
/// </summary>
public sealed class DepthMatcher
{
    public sealed record Result(double Yaw, double Pitch, double HeightAboveGround, double Err, double ValidRatio);

    private const double Near = 2.0;
    private const double Far = 500.0;
    private const double Step = 4.0;
    private const int OutW = 44;
    private const int OutH = 26;

    private readonly double[] _tanX = new double[OutW];
    private readonly double[] _tanY = new double[OutH];

    public DepthMatcher(double fovDeg = 60, double aspect = 16.0 / 9.0)
    {
        var tanHalf = Math.Tan(fovDeg * Math.PI / 180.0 / 2.0);
        for (var i = 0; i < OutW; i++) _tanX[i] = ((i + 0.5) / OutW * 2 - 1) * tanHalf * aspect;
        for (var j = 0; j < OutH; j++) _tanY[j] = (1 - (j + 0.5) / OutH * 2) * tanHalf;
    }

    public Result? Solve(
        Func<double, double, double?> sampleHeight,
        float[] depth, int dw, int dh,
        double x, double z, double yawDeg, double ground)
    {
        if (depth.Length < dw * dh) return null;
        var model = Normalize(depth, dw, dh);

        // 粗搜：yaw ±18 (9) × pitch 12..56 (9) × 离地高度 0..12 (5)
        var best = (yaw: yawDeg, pitch: 30.0, h: 2.0, err: double.MaxValue, ratio: 0.0);
        var bestErr = double.MaxValue;
        for (var yi = 0; yi < 9; yi++)
        {
            var yaw = yawDeg - 18 + 36.0 * yi / 8;
            for (var pi = 0; pi < 9; pi++)
            {
                var pitch = 12 + 44.0 * pi / 8;
                for (var hi = 0; hi < 5; hi++)
                {
                    var hOff = 12.0 * hi / 4;
                    var (err, ratio) = Evaluate(sampleHeight, model, x, z, yaw, pitch, ground, hOff);
                    if (err < bestErr) { bestErr = err; best = (yaw, pitch, hOff, err, ratio); }
                }
            }
        }
        if (bestErr == double.MaxValue) return null;

        // 细搜：在粗解附近 ±2° / ±1m
        for (var yi = -2; yi <= 2; yi++)
        {
            for (var pi = -2; pi <= 2; pi++)
            {
                for (var hi = -1; hi <= 1; hi++)
                {
                    var yaw = best.yaw + yi;
                    var pitch = Math.Clamp(best.pitch + pi, 5, 70);
                    var hOff = Math.Max(0, best.h + hi);
                    var (err, ratio) = Evaluate(sampleHeight, model, x, z, yaw, pitch, ground, hOff);
                    if (err < bestErr) { bestErr = err; best = (yaw, pitch, hOff, err, ratio); }
                }
            }
        }

        return new Result(best.yaw, best.pitch, best.h, bestErr, best.ratio);
    }

    private (double Err, double Ratio) Evaluate(
        Func<double, double, double?> h, DepthMap model,
        double x, double z, double yawDeg, double pitchDeg, double ground, double hOff)
    {
        var yawRad = yawDeg * Math.PI / 180.0;
        var pitchRad = -pitchDeg * Math.PI / 180.0;
        var cosY = Math.Cos(yawRad); var sinY = Math.Sin(yawRad);
        var cp = Math.Cos(pitchRad); var sp = Math.Sin(pitchRad);
        var eyeY = ground + hOff;

        var errSum = 0.0;
        var used = 0;
        var miss = 0;
        for (var j = 0; j < OutH; j++)
        {
            var cy = _tanY[j];
            var dy0 = cy * cp - sp;
            var dz0 = cy * sp + cp;
            for (var i = 0; i < OutW; i++)
            {
                var cx = _tanX[i];
                var wx = cx * cosY + dz0 * sinY;
                var wz = -cx * sinY + dz0 * cosY;
                var len = Math.Sqrt(wx * wx + dy0 * dy0 + wz * wz);
                var hit = Raycast(h, x, eyeY, z, wx / len, dy0 / len, wz / len);
                var mv = model.Sample((i + 0.5) / OutW, (j + 0.5) / OutH);
                if (hit is null)
                {
                    miss++;
                    continue;
                }
                var d = Math.Clamp((Far - hit.Value) / (Far - Near), 0, 1);
                errSum += Math.Abs(d - mv);
                used++;
            }
        }
        if (used < OutW * OutH / 4) return (double.MaxValue, 0);
        var ratio = used / (double)(OutW * OutH);
        return (errSum / used + 0.2 * miss / (double)(OutW * OutH), ratio);
    }

    private static double? Raycast(Func<double, double, double?> h, double x0, double y0, double z0,
        double dx, double dy, double dz)
    {
        for (var t = Near; t <= Far; t += Step)
        {
            var py = y0 + dy * t;
            if (py <= -5) return t;
            var g = h(x0 + dx * t, z0 + dz * t);
            if (g is { } gy && py <= gy) return t;
        }
        return null;
    }

    private sealed class DepthMap
    {
        private readonly float[] _d;
        private readonly int _w, _h;
        public DepthMap(float[] d, int w, int h) { _d = d; _w = w; _h = h; }
        public float Sample(double u, double v)
        {
            var x = Math.Clamp((int)(u * _w), 0, _w - 1);
            var y = Math.Clamp((int)(v * _h), 0, _h - 1);
            return _d[y * _w + x];
        }
    }

    private static DepthMap Normalize(float[] depth, int dw, int dh)
    {
        var sorted = (float[])depth.Clone();
        Array.Sort(sorted);
        var lo = sorted[(int)(sorted.Length * 0.05)];
        var hi = sorted[(int)(sorted.Length * 0.95)];
        var span = Math.Max(1e-6, hi - lo);
        var norm = new float[depth.Length];
        for (var i = 0; i < depth.Length; i++) norm[i] = (float)Math.Clamp((depth[i] - lo) / span, 0, 1);
        return new DepthMap(norm, dw, dh);
    }
}
