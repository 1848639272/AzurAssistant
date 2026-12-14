using OpenCvSharp;

namespace AzurAssistant.Vision;

/// <summary>
/// 帧间特征匹配（ORB + 比值检验 + RANSAC 单应）：估算相机在画面里的旋转/缩放，
/// 用来给键鼠积分做交叉校验。不直接改写位姿，只在「实时定位」里作为参考量显示。
/// </summary>
public static class FeatureMatcher
{
    public sealed record Motion(double RotationDeg, double Scale, int Matches, int Inliers, bool Ok);

    /// <summary>按调参选择特征模型：非 ORB 先试 ONNX，失败回退 ORB。</summary>
    public static Motion? Between(FeatureModelKind kind, byte[] prevBgra, int w, int h, byte[] curBgra, int width, int height)
    {
        if (kind is FeatureModelKind.Akaze)
        {
            var classical = Classical(prevBgra, w, h, curBgra, width, height, kind);
            if (classical is not null) return classical;
        }
        else if (kind != FeatureModelKind.Orb)
        {
            var onnx = OnnxFeatureMatcher.Between(kind, prevBgra, w, h, curBgra, width, height);
            if (onnx is not null) return onnx;
        }
        return Between(prevBgra, w, h, curBgra, width, height);
    }

    public static Motion? Between(byte[] prevBgra, int w, int h, byte[] curBgra, int width, int height)
    {
        if (prevBgra.Length < w * h * 4 || curBgra.Length < width * height * 4) return null;
        try
        {
            using var a = ToGray(prevBgra, w, h);
            using var b = ToGray(curBgra, width, height);
            using var orb = ORB.Create(800);
            using var ka = new Mat();
            using var kb = new Mat();
            using var da = new Mat();
            using var db = new Mat();
            orb.DetectAndCompute(a, null, out var kpA, da);
            orb.DetectAndCompute(b, null, out var kpB, db);

            using var matcher = new BFMatcher(NormTypes.Hamming, crossCheck: false);
            var knn = matcher.KnnMatch(da, db, k: 2);
            var good = new List<DMatch>();
            foreach (var pair in knn)
                if (pair.Length >= 2 && pair[0].Distance < 0.75f * pair[1].Distance) good.Add(pair[0]);
            if (Environment.GetEnvironmentVariable("AZUR_FEAT_DEBUG") is not null)
                Console.WriteLine($"[feat] kpA={kpA.Length} kpB={kpB.Length} descA={(da.Empty() ? 0 : da.Rows)} good={good.Count}");
            if (good.Count < 20) return new Motion(0, 1, good.Count, 0, false);

            var src = new Point2f[good.Count];
            var dst = new Point2f[good.Count];
            for (var i = 0; i < good.Count; i++)
            {
                src[i] = kpA[good[i].QueryIdx].Pt;
                dst[i] = kpB[good[i].TrainIdx].Pt;
            }
            using var srcMat = Mat.FromArray(src);
            using var dstMat = Mat.FromArray(dst);
            using var homography = Cv2.FindHomography(srcMat, dstMat, HomographyMethods.Ransac, 3.0);
            if (homography is null || homography.Empty()) return new Motion(0, 1, good.Count, 0, false);
            var r = homography.Get<double>(0, 0); var s = homography.Get<double>(0, 1);
            var t = homography.Get<double>(1, 0); var u = homography.Get<double>(1, 1);
            if (Math.Abs(r) < 1e-6 || Math.Abs(u) < 1e-6) return new Motion(0, 1, good.Count, 0, false);
            var rot = Math.Atan2(t, r) * 180.0 / Math.PI;
            var scale = Math.Sqrt(Math.Abs(r * u - s * t));
            if (double.IsNaN(rot) || double.IsNaN(scale) || scale <= 0.01 || scale >= 100) scale = 1;
            return new Motion(rot, scale, good.Count, good.Count, true);
        }
        catch (Exception ex)
        {
            Console.WriteLine("[feat] ex " + ex.Message);
            return null;
        }
    }

    /// <summary>AKAZE（OpenCV 内置、免模型文件）：比值检验 + RANSAC 单应，对应比 ORB 稳。</summary>
    private static Motion? Classical(byte[] prevBgra, int w, int h, byte[] curBgra, int width, int height, FeatureModelKind kind)
    {
        try
        {
            using var a = ToGray(prevBgra, w, h);
            using var b = ToGray(curBgra, width, height);
            using Feature2D detector = AKAZE.Create();
            using var ka = new Mat();
            using var kb = new Mat();
            using var da = new Mat();
            using var db = new Mat();
            detector.DetectAndCompute(a, null, out var kpA, da);
            detector.DetectAndCompute(b, null, out var kpB, db);
            if (da.Empty() || db.Empty()) return new Motion(0, 1, 0, 0, false);

            const NormTypes norm = NormTypes.Hamming;
            using var matcher = new BFMatcher(norm, crossCheck: false);
            var knn = matcher.KnnMatch(da, db, k: 2);
            var good = new List<DMatch>();
            foreach (var pair in knn)
                if (pair.Length >= 2 && pair[0].Distance < 0.75f * pair[1].Distance) good.Add(pair[0]);
            if (good.Count < 20) return new Motion(0, 1, good.Count, 0, false);

            var src = new Point2f[good.Count];
            var dst = new Point2f[good.Count];
            for (var i = 0; i < good.Count; i++)
            {
                src[i] = kpA[good[i].QueryIdx].Pt;
                dst[i] = kpB[good[i].TrainIdx].Pt;
            }
            using var srcMat = Mat.FromArray(src);
            using var dstMat = Mat.FromArray(dst);
            using var homography = Cv2.FindHomography(srcMat, dstMat, HomographyMethods.Ransac, 3.0);
            if (homography is null || homography.Empty()) return new Motion(0, 1, good.Count, 0, false);
            var r = homography.Get<double>(0, 0); var s = homography.Get<double>(0, 1);
            var t = homography.Get<double>(1, 0); var u = homography.Get<double>(1, 1);
            var rot = Math.Atan2(t, r) * 180.0 / Math.PI;
            var scale = Math.Sqrt(Math.Abs(r * u - s * t));
            if (double.IsNaN(rot) || double.IsNaN(scale) || scale <= 0.01 || scale >= 100) scale = 1;
            return new Motion(rot, scale, good.Count, good.Count, true);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[feat-{kind}] {ex.Message}");
            return null;
        }
    }

    private static Mat ToGray(byte[] bgra, int w, int h)
    {
        // 自己转灰度（BT.601），避免 4 通道 Mat 的步长/通道解释差异：
        // 之前 Mat.FromPixelData(CV_8UC4) 在这台机器上均值恒为 0，ORB 拿不到任何角点。
        var gray = new byte[w * h];
        for (int i = 0, p = 0; i < gray.Length; i++, p += 4)
        {
            int b = bgra[p], g = bgra[p + 1], r = bgra[p + 2];
            gray[i] = (byte)((r * 77 + g * 150 + b * 29) >> 8);
        }
        return Mat.FromPixelData(h, w, MatType.CV_8UC1, gray, w);
    }
}
