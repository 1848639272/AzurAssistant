using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using SharpDX;

namespace AzurAssistant.Vision;

/// <summary>
/// 渲染对比（render-and-compare）：把同一张地图在候选位姿下投影成轮廓线段，
/// 与参考帧的边缘点做 trimmed chamfer，用来解算高度（也可扩展到 yaw/pitch/xy）。
///
/// 与 GLB 渲染器共用几何：Patch 只装「离相机近的实例」的世界顶点/面法线/边邻接；
/// 每条边的两个邻面朝向相机不一致时就画出来（轮廓边），边界边永远画。
/// </summary>
public static class RenderCompare
{
    public readonly struct Pose
    {
        public readonly double X, Y, Z, YawDeg, PitchDeg, VfovDeg;

        public Pose(double x, double y, double z, double yawDeg, double pitchDeg, double vfovDeg = 60.0)
        {
            X = x; Y = y; Z = z; YawDeg = yawDeg; PitchDeg = pitchDeg; VfovDeg = vfovDeg;
        }

        public void Basis(out Vector3 r, out Vector3 u, out Vector3 f)
        {
            var ya = YawDeg * Math.PI / 180.0;
            var pi = PitchDeg * Math.PI / 180.0;
            var cy = Math.Cos(ya); var sy = Math.Sin(ya);
            var cp = Math.Cos(pi); var sp = Math.Sin(pi);
            f = new Vector3((float)(sy * cp), (float)(-sp), (float)(cy * cp));
            var up = new Vector3(0, 1, 0);
            var rr = Vector3.Cross(up, f);
            if (rr.Length() < 1e-9f)
                rr = sp < 0 ? new Vector3((float)cy, 0, (float)-sy) : new Vector3((float)-cy, 0, (float)sy);
            r = Vector3.Normalize(rr);
            u = Vector3.Cross(f, r);
        }
    }

    public sealed class Patch
    {
        public required float[] Vx, Vy, Vz;      // 世界顶点
        public required float[] Fnx, Fny, Fnz;   // 面法线
        public required float[] Fcx, Fcy, Fcz;   // 面心
        public required int[] E0, E1;            // 边顶点
        public required int[] A0, A1;            // 边邻面（-1 = 边界）
        public int VertexCount => Vx.Length;
        public int EdgeCount => E0.Length;
    }

    public sealed class Segments
    {
        public required float[] X0, Y0, X1, Y1;
        public int Count => X0.Length;
    }

    /// <summary>把参考线段采样成点（step 像素间隔）。</summary>
    public static (float[] X, float[] Y) SamplePoints(Segments seg, double stepPx = 2.0)
    {
        var xs = new List<float>(seg.Count * 4);
        var ys = new List<float>(seg.Count * 4);
        for (var i = 0; i < seg.Count; i++)
        {
            var dx = seg.X1[i] - seg.X0[i];
            var dy = seg.Y1[i] - seg.Y0[i];
            var len = Math.Sqrt(dx * dx + dy * dy);
            var n = Math.Max(2, (int)Math.Ceiling(len / stepPx));
            for (var k = 0; k < n; k++)
            {
                var t = k / (double)(n - 1);
                xs.Add((float)(seg.X0[i] + dx * t));
                ys.Add((float)(seg.Y0[i] + dy * t));
            }
        }
        return (xs.ToArray(), ys.ToArray());
    }

    /// <summary>把 Patch 在给定位姿下投影成轮廓线段（屏幕像素坐标，y 向下）。</summary>
    public static Segments Project(Patch patch, Pose pose, int w, int h,
        double near = 2.0, double maxDepth = 400.0, double minLen = 1.5)
    {
        var cx = (float)pose.X; var cy = (float)pose.Y; var cz = (float)pose.Z;
        pose.Basis(out var r, out var u, out var f);
        var cam = new Vector3(cx, cy, cz);
        var fy = (h / 2.0) / Math.Tan(pose.VfovDeg * Math.PI / 360.0);
        var fx = fy;

        var n = patch.VertexCount;
        var px = new float[n]; var py = new float[n]; var pz = new float[n];
        Parallel.For(0, n, i =>
        {
            var dx = patch.Vx[i] - cam.X;
            var dy = patch.Vy[i] - cam.Y;
            var dz = patch.Vz[i] - cam.Z;
            // 相机系：x=right, y=up, z=forward
            var X = dx * r.X + dy * r.Y + dz * r.Z;
            var Y = dx * u.X + dy * u.Y + dz * u.Z;
            var Z = dx * f.X + dy * f.Y + dz * f.Z;
            pz[i] = Z;
            if (Z > 1e-4f)
            {
                px[i] = (float)(fx * X / Z + w / 2.0);
                py[i] = (float)(-fy * Y / Z + h / 2.0);
            }
            else { px[i] = float.NaN; py[i] = float.NaN; }
        });

        var xs0 = new List<float>(patch.EdgeCount);
        var ys0 = new List<float>(patch.EdgeCount);
        var xs1 = new List<float>(patch.EdgeCount);
        var ys1 = new List<float>(patch.EdgeCount);

        for (var e = 0; e < patch.EdgeCount; e++)
        {
            var a = patch.E0[e];
            var b = patch.E1[e];
            var za = pz[a]; var zb = pz[b];
            if (za <= near || zb <= near || za > maxDepth || zb > maxDepth) continue;

            var face0 = patch.A0[e];
            var face1 = patch.A1[e];

            bool facing0 = FaceFacing(patch, face0, cam);
            bool draw = face1 < 0 || facing0 != FaceFacing(patch, face1, cam);
            if (!draw) continue;

            var x0 = px[a]; var y0 = py[a]; var x1 = px[b]; var y1 = py[b];
            if (float.IsNaN(x0) || float.IsNaN(x1)) continue;
            if (Math.Max(x0, x1) < -100 || Math.Min(x0, x1) > w + 100) continue;
            if (Math.Max(y0, y1) < -100 || Math.Min(y0, y1) > h + 100) continue;
            var len = Math.Sqrt((x1 - x0) * (x1 - x0) + (y1 - y0) * (y1 - y0));
            if (len < minLen) continue;

            xs0.Add(x0); ys0.Add(y0); xs1.Add(x1); ys1.Add(y1);
        }

        return new Segments { X0 = xs0.ToArray(), Y0 = ys0.ToArray(), X1 = xs1.ToArray(), Y1 = ys1.ToArray() };
    }

    private static bool FaceFacing(Patch patch, int face, Vector3 cam)
    {
        if (face < 0) return false;
        var dx = cam.X - patch.Fcx[face];
        var dy = cam.Y - patch.Fcy[face];
        var dz = cam.Z - patch.Fcz[face];
        return patch.Fnx[face] * dx + patch.Fny[face] * dy + patch.Fnz[face] * dz > 0;
    }

    /// <summary>
    /// 参考点 -> 候选线段的 trimmed chamfer（分桶加速）。
    /// 与 Python 原型 (glb_renderer.chamfer_bucketed) 语义一致：返回最小距离的 keepRatio 比例均值。
    /// </summary>
    public static double Chamfer(float[] refX, float[] refY, Segments seg,
        int cell = 64, double keepRatio = 0.4, int maxPts = 2000)
    {
        var n = refX.Length;
        if (n == 0 || seg.Count == 0) return double.PositiveInfinity;
        if (n > maxPts)
        {
            var step = (n - 1) / (double)(maxPts - 1);
            var nx = new float[maxPts]; var ny = new float[maxPts];
            for (var i = 0; i < maxPts; i++)
            {
                var j = (int)Math.Round(i * step);
                nx[i] = refX[j]; ny[i] = refY[j];
            }
            refX = nx; refY = ny; n = maxPts;
        }

        var buckets = new Dictionary<long, List<int>>();
        for (var i = 0; i < seg.Count; i++)
        {
            var ax = seg.X0[i]; var ay = seg.Y0[i]; var bx = seg.X1[i]; var by = seg.Y1[i];
            var gx0 = (int)Math.Floor(Math.Min(ax, bx) / cell);
            var gx1 = (int)Math.Floor(Math.Max(ax, bx) / cell);
            var gy0 = (int)Math.Floor(Math.Min(ay, by) / cell);
            var gy1 = (int)Math.Floor(Math.Max(ay, by) / cell);
            if (gx1 - gx0 > 4 || gy1 - gy0 > 4)
            {
                gx0 = gx1 = (int)Math.Floor((ax + bx) * 0.5 / cell);
                gy0 = gy1 = (int)Math.Floor((ay + by) * 0.5 / cell);
            }
            for (var gx = gx0; gx <= gx1; gx++)
            for (var gy = gy0; gy <= gy1; gy++)
            {
                var key = ((long)gx << 32) ^ (uint)gy;
                if (!buckets.TryGetValue(key, out var list))
                    buckets[key] = list = new List<int>(4);
                list.Add(i);
            }
        }

        var dmin = new double[n];
        for (var i = 0; i < n; i++) dmin[i] = double.PositiveInfinity;
        var bx0 = (int)Math.Floor(refX[0] / cell); // unused, keep analyzer calm
        _ = bx0;
        for (var i = 0; i < n; i++)
        {
            var px = refX[i]; var py = refY[i];
            var gx = (int)Math.Floor(px / cell);
            var gy = (int)Math.Floor(py / cell);
            var best = double.PositiveInfinity;
            for (var kx = gx - 1; kx <= gx + 1; kx++)
            for (var ky = gy - 1; ky <= gy + 1; ky++)
            {
                var key = ((long)kx << 32) ^ (uint)ky;
                if (!buckets.TryGetValue(key, out var list)) continue;
                foreach (var si in list)
                {
                    var d = PointSegmentDistance(px, py, seg.X0[si], seg.Y0[si], seg.X1[si], seg.Y1[si]);
                    if (d < best) best = d;
                }
            }
            dmin[i] = best;
        }

        var finite = new List<double>(n);
        foreach (var d in dmin) if (d < double.PositiveInfinity) finite.Add(d);
        if (finite.Count == 0) return double.PositiveInfinity;
        var k = Math.Max(20, (int)(finite.Count * keepRatio));
        k = Math.Min(k, finite.Count);
        var arr = finite.ToArray();
        Array.Sort(arr);
        var sum = 0.0;
        for (var i = 0; i < k; i++) sum += arr[i];
        return sum / k;
    }

    private static double PointSegmentDistance(float px, float py, float ax, float ay, float bx, float by)
    {
        var vx = bx - ax; var vy = by - ay;
        var wx = px - ax; var wy = py - ay;
        var c1 = vx * wx + vy * wy;
        if (c1 <= 0) return Math.Sqrt((px - ax) * (px - ax) + (py - ay) * (py - ay));
        var c2 = vx * vx + vy * vy;
        if (c2 <= c1) return Math.Sqrt((px - bx) * (px - bx) + (py - by) * (py - by));
        var t = c1 / c2;
        var qx = ax + t * vx; var qy = ay + t * vy;
        return Math.Sqrt((px - qx) * (px - qx) + (py - qy) * (py - qy));
    }
}
