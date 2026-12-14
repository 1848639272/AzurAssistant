using System;
using OpenCvSharp;

namespace AzurAssistant.Vision;

/// <summary>截图边缘点集：屏幕坐标 + 无向方向（弧度 [0,π)）。</summary>
public sealed class ScreenEdgePoints
{
    public float[] X { get; }
    public float[] Y { get; }
    public float[] Dir { get; }
    public int Count => X.Length;

    internal ScreenEdgePoints(float[] x, float[] y, float[] dir)
    {
        X = x; Y = y; Dir = dir;
    }

    public static ScreenEdgePoints Empty { get; } = new(Array.Empty<float>(), Array.Empty<float>(), Array.Empty<float>());
}

/// <summary>
/// 截图边缘提取：Canny 二值边缘 + Sobel 梯度方向，等间隔抽样后喂给
/// <see cref="FeatureEdgeSolver.ChamferDirected"/>。
///
/// 方向取「边缘切向」= 梯度法向 + 90°，与 Python 侧 Sobel 输出同一约定
/// （无向，[0,π)）。数量上限控制 chamfer 的 O(N·M) 成本。
/// </summary>
public static class ScreenEdges
{
    /// <summary>
    /// 提取边缘点。<paramref name="maxPoints"/> 为输出的点数上限（等间隔抽样，
    /// 保留空间分布，避免只留下屏幕上/上半部分）。
    /// </summary>
    public static unsafe ScreenEdgePoints FromFrame(Mat frameBgr, int maxPoints = 2000,
        double cannyLo = 50.0, double cannyHi = 150.0)
    {
        if (frameBgr.Empty()) return ScreenEdgePoints.Empty;

        using var gray = new Mat();
        if (frameBgr.Channels() == 1) frameBgr.CopyTo(gray);
        else Cv2.CvtColor(frameBgr, gray, ColorConversionCodes.BGR2GRAY);

        using var edges = new Mat();
        Cv2.Canny(gray, edges, cannyLo, cannyHi);

        using var gxMat = new Mat();
        using var gyMat = new Mat();
        Cv2.Sobel(gray, gxMat, MatType.CV_32F, 1, 0, 3);
        Cv2.Sobel(gray, gyMat, MatType.CV_32F, 0, 1, 3);

        var h = edges.Rows; var w = edges.Cols;
        var est = Math.Min(Math.Max(1024, w * 2), 200_000);
        var xs = new float[est]; var ys = new float[est]; var ds = new float[est];
        var n = 0;

        var eData = (byte*)edges.Data;
        var gxData = (float*)gxMat.Data;
        var gyData = (float*)gyMat.Data;
        var step = edges.Step();
        var stepX = gxMat.Step() / sizeof(float);
        var stepY = gyMat.Step() / sizeof(float);

        for (var y = 1; y < h - 1; y++)
        {
            for (var x = 1; x < w - 1; x++)
            {
                if (eData[y * step + x] == 0) continue;
                var gx = gxData[y * stepX + x];
                var gyv = gyData[y * stepY + x];
                if (gx == 0 && gyv == 0) continue;
                if (n >= xs.Length) break;
                xs[n] = x; ys[n] = y;
                var a = (float)(Math.Atan2(gyv, gx) + Math.PI / 2.0);   // 梯度法向 -> 边缘切向
                a %= (float)Math.PI; if (a < 0) a += (float)Math.PI;
                ds[n] = a;
                n++;
            }
        }

        if (n == 0) return ScreenEdgePoints.Empty;
        if (n <= maxPoints) return new ScreenEdgePoints(xs[..n], ys[..n], ds[..n]);

        // 等间隔抽样（与 Python np.linspace 一致）
        var ox = new float[maxPoints]; var oy = new float[maxPoints]; var od = new float[maxPoints];
        for (var i = 0; i < maxPoints; i++)
        {
            var j = (int)((double)i * (n - 1) / (maxPoints - 1));
            ox[i] = xs[j]; oy[i] = ys[j]; od[i] = ds[j];
        }
        return new ScreenEdgePoints(ox, oy, od);
    }
}
