using System.IO;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;

namespace AzurAssistant.Vision;

/// <summary>
/// 学习式特征匹配（XFeat / SuperPoint / LoFTR）：ONNX 推理关键点+描述子，互近邻过滤后用相似变换
/// 给出帧间旋转/缩放。模型缺失或输出格式不认识时返回 null，由上层回落 ORB。
/// </summary>
internal static class OnnxFeatureMatcher
{
    private sealed record RunResult(List<Point2f> Points, float[] Descriptors, int Count, int Dim);

    // 固定输入的模型（导出时锁死了尺寸），必须按它们的尺寸 letterbox，否则 ONNX 直接报维度错
    private const int SuperPointWidth = 640;
    private const int SuperPointHeight = 480;
    private const int LoFtrSize = 480;

    private static readonly Dictionary<FeatureModelKind, InferenceSession?> Sessions = new();
    private static readonly object Gate = new();

    public static FeatureMatcher.Motion? Between(FeatureModelKind kind, byte[] prevBgra, int w, int h, byte[] curBgra, int width, int height)
    {
        var session = GetSession(kind);
        if (session is null) return null;
        try
        {
            switch (kind)
            {
                case FeatureModelKind.XFeat:
                    return XFeatBetween(session, prevBgra, w, h, curBgra, width, height);
                case FeatureModelKind.SuperPoint:
                    return SuperPointBetween(session, prevBgra, w, h, curBgra, width, height);
                case FeatureModelKind.LoFTR:
                    return LoFtrBetween(session, prevBgra, w, h, curBgra, width, height);
                default:
                    return null;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[feat-onnx:{kind}] {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private static InferenceSession? GetSession(FeatureModelKind kind)
    {
        lock (Gate)
        {
            if (Sessions.TryGetValue(kind, out var cached)) return cached;
            InferenceSession? session = null;
            var path = FeatureModelCatalog.PathFor(kind);
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
            {
                try
                {
                    var options = new SessionOptions { IntraOpNumThreads = 4, GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL };
                    session = new InferenceSession(path, options);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[feat-onnx:{kind}] 载入失败 {ex.Message}");
                }
            }
            Sessions[kind] = session;
            return session;
        }
    }

    // ---------- XFeat（单图 → 关键点+描述子）----------

    private static FeatureMatcher.Motion? XFeatBetween(InferenceSession session, byte[] prevBgra, int w, int h, byte[] curBgra, int width, int height)
    {
        var a = RunXFeat(session, prevBgra, w, h);
        var b = RunXFeat(session, curBgra, width, height);
        if (a is null || b is null) return null;
        if (a.Count < 12 || b.Count < 12 || a.Dim == 0 || a.Dim != b.Dim) return null;
        return MotionFromMatches(MatchDescriptors(a, b));
    }

    /// <summary>
    /// XFeat backbone：输入 3 通道 RGB [0,1]，输出 64 维描述子/热力图网格（H/8×W/8）。
    /// 取热力图 top-k 当关键点，把网格坐标映射回原图。
    /// </summary>
    private static RunResult? RunXFeat(InferenceSession session, byte[] bgra, int w, int h)
    {
        const int target = 320;
        const int maxPoints = 400;
        var scale = Math.Min(1.0, target / (double)Math.Max(w, h));
        var rw = Math.Max(32, ((int)Math.Round(w * scale) + 7) / 8 * 8);
        var rh = Math.Max(32, ((int)Math.Round(h * scale) + 7) / 8 * 8);

        using var src = Mat.FromPixelData(h, w, MatType.CV_8UC4, bgra);
        using var rgb = new Mat();
        Cv2.CvtColor(src, rgb, ColorConversionCodes.BGRA2RGB);
        using var small = new Mat();
        Cv2.Resize(rgb, small, new Size(rw, rh), 0, 0, InterpolationFlags.Area);

        var input = new DenseTensor<float>(new[] { 1, 3, rh, rw });
        for (var y = 0; y < rh; y++)
            for (var x = 0; x < rw; x++)
            {
                var v = small.At<Vec3b>(y, x);
                input[0, 0, y, x] = v.Item0 / 255f;
                input[0, 1, y, x] = v.Item1 / 255f;
                input[0, 2, y, x] = v.Item2 / 255f;
            }

        var inputName = session.InputMetadata.Keys.First();
        using var results = session.Run(new[] { NamedOnnxValue.CreateFromTensor(inputName, input) });

        float[]? desc = null;
        float[]? heat = null;
        var dw = 0;
        var dh = 0;
        var dim = 0;
        foreach (var result in results)
        {
            var name = result.Name.ToLowerInvariant();
            if (result.AsTensor<float>() is not Tensor<float> tensor) continue;
            var dims = tensor.Dimensions.ToArray();
            if (Environment.GetEnvironmentVariable("AZUR_FEAT_DEBUG") == "1")
                Console.WriteLine($"[xfeat] out {result.Name} shape={string.Join("x", dims)}");
            if (name.Contains("desc"))
            {
                dim = dims[1];
                dh = dims[2];
                dw = dims[3];
                desc = tensor.ToArray();
            }
            else if (name.Contains("heat"))
            {
                heat = tensor.ToArray();
            }
        }

        if (desc is null || heat is null || dw <= 0 || dh <= 0 || dim <= 0) return null;

        // heatmap 是原分辨率（rh×rw），描述子网格是 rh/8 × rw/8
        var heatW = 0;
        var heatH = 0;
        foreach (var result in results)
        {
            if (!result.Name.ToLowerInvariant().Contains("heat")) continue;
            if (result.AsTensor<float>() is Tensor<float> t)
            {
                var d = t.Dimensions.ToArray();
                heatH = d[2];
                heatW = d[3];
            }
        }
        if (heatW <= 0 || heatH <= 0) return null;

        var sx = w / (double)heatW;
        var sy = h / (double)heatH;
        var candidates = new List<(float Score, int Index)>();
        for (var i = 0; i < heat.Length; i++)
            if (heat[i] > 0.05f) candidates.Add((heat[i], i));
        if (candidates.Count == 0) return null;
        candidates.Sort((p, q) => q.Score.CompareTo(p.Score));
        if (candidates.Count > maxPoints) candidates.RemoveRange(maxPoints, candidates.Count - maxPoints);

        var points = new List<Point2f>(candidates.Count);
        var vectors = new List<float>(candidates.Count * dim);
        var plane = dw * dh;
        var zeroNorm = 0;
        foreach (var (_, idx) in candidates)
        {
            var y = idx / heatW;
            var x = idx % heatW;
            var cell = Math.Min(dh - 1, y * dh / heatH) * dw + Math.Min(dw - 1, x * dw / heatW);
            var norm = 0f;
            for (var d = 0; d < dim; d++) norm += desc[d * plane + cell] * desc[d * plane + cell];
            norm = (float)Math.Sqrt(norm);
            if (norm < 1e-6f) { zeroNorm++; continue; }
            var px = x * sx;
            var py = y * sy;
            if (px < 0 || py < 0 || px >= w || py >= h) continue;
            points.Add(new Point2f((float)px, (float)py));
            for (var d = 0; d < dim; d++) vectors.Add(desc[d * plane + cell] / norm);
        }
        if (Environment.GetEnvironmentVariable("AZUR_FEAT_DEBUG") == "1")
            Console.WriteLine($"[xfeat] cand={candidates.Count} pts={points.Count} dim={dim} grid={dw}x{dh} heat={heatW}x{heatH} zero={zeroNorm}");
        if (points.Count < 12) return null;
        return new RunResult(points, vectors.ToArray(), points.Count, dim);
    }

    // ---------- SuperPoint（固定 640×480 单图 → 稠密描述子）----------

    private static FeatureMatcher.Motion? SuperPointBetween(InferenceSession session, byte[] prevBgra, int w, int h, byte[] curBgra, int width, int height)
    {
        var a = RunSuperPoint(session, prevBgra, w, h);
        var b = RunSuperPoint(session, curBgra, width, height);
        if (a is null || b is null || a.Count < 12 || b.Count < 12) return null;
        return MotionFromMatches(MatchDescriptors(a, b));
    }

    private static RunResult? RunSuperPoint(InferenceSession session, byte[] bgra, int w, int h)
    {
        const int maxPoints = 512;
        var box = Letterbox(bgra, w, h, SuperPointWidth, SuperPointHeight);
        var input = new DenseTensor<float>(new[] { 1, 1, SuperPointHeight, SuperPointWidth });
        for (var i = 0; i < box.Gray.Length; i++) input[0, 0, i / SuperPointWidth, i % SuperPointWidth] = box.Gray[i];

        var inputName = session.InputMetadata.Keys.First();
        using var results = session.Run(new[] { NamedOnnxValue.CreateFromTensor(inputName, input) });

        float[]? scores = null;
        float[]? desc = null;
        var dw = 0;
        var dh = 0;
        foreach (var result in results)
        {
            var name = result.Name.ToLowerInvariant();
            if (result.AsTensor<float>() is not Tensor<float> tensor) continue;
            var dims = tensor.Dimensions.ToArray();
            if (name.Contains("desc"))
            {
                desc = tensor.ToArray();
                if (dims.Length == 4) { dh = dims[2]; dw = dims[3]; }
            }
            else if (name.Contains("score"))
            {
                scores = tensor.ToArray();
            }
        }
        if (scores is null || desc is null || dw <= 0 || dh <= 0) return null;

        var strideY = SuperPointHeight / (double)dh;
        var strideX = SuperPointWidth / (double)dw;
        var dim = desc.Length / (dw * dh);
        if (dim <= 0) return null;

        var candidates = new List<(float Score, int Index)>();
        for (var i = 0; i < scores.Length; i++)
        {
            var gy = i / SuperPointWidth;
            var gx = i % SuperPointWidth;
            if (!box.Contains(gx, gy)) continue;
            if (scores[i] <= 0.01f) continue;
            candidates.Add((scores[i], i));
        }
        if (candidates.Count == 0) return null;
        candidates.Sort((p, q) => q.Score.CompareTo(p.Score));
        if (candidates.Count > maxPoints) candidates.RemoveRange(maxPoints, candidates.Count - maxPoints);

        var points = new List<Point2f>(candidates.Count);
        var vectors = new List<float>(candidates.Count * dim);
        foreach (var (_, idx) in candidates)
        {
            var gx = idx % SuperPointWidth;
            var gy = idx / SuperPointWidth;
            var cx = Math.Min(dw - 1, (int)(gx / strideX));
            var cy = Math.Min(dh - 1, (int)(gy / strideY));
            var cell = cy * dw + cx;
            var plane = dw * dh;
            var norm = 0f;
            for (var d = 0; d < dim; d++) norm += desc[d * plane + cell] * desc[d * plane + cell];
            norm = (float)Math.Sqrt(norm);
            if (norm < 1e-6f) continue;
            var (px, py) = box.ToSource(gx, gy);
            if (px < 0 || py < 0 || px >= w || py >= h) continue;
            points.Add(new Point2f((float)px, (float)py));
            for (var d = 0; d < dim; d++) vectors.Add(desc[d * plane + cell] / norm);
        }
        if (points.Count < 12) return null;
        return new RunResult(points, vectors.ToArray(), points.Count, dim);
    }

    // ---------- LoFTR（双目输入 → 直接给匹配点）----------

    private static FeatureMatcher.Motion? LoFtrBetween(InferenceSession session, byte[] prevBgra, int w, int h, byte[] curBgra, int width, int height)
    {
        var boxA = Letterbox(prevBgra, w, h, LoFtrSize, LoFtrSize);
        var boxB = Letterbox(curBgra, width, height, LoFtrSize, LoFtrSize);
        var a = new DenseTensor<float>(new[] { 1, 1, LoFtrSize, LoFtrSize });
        var b = new DenseTensor<float>(new[] { 1, 1, LoFtrSize, LoFtrSize });
        for (var i = 0; i < boxA.Gray.Length; i++) { a[0, 0, i / LoFtrSize, i % LoFtrSize] = boxA.Gray[i]; b[0, 0, i / LoFtrSize, i % LoFtrSize] = boxB.Gray[i]; }

        var inputNames = session.InputMetadata.Keys.ToArray();
        using var results = session.Run(new[]
        {
            NamedOnnxValue.CreateFromTensor(inputNames[0], a),
            NamedOnnxValue.CreateFromTensor(inputNames[1], b),
        });

        float[]? kp0 = null;
        float[]? kp1 = null;
        float[]? conf = null;
        foreach (var result in results)
        {
            var name = result.Name.ToLowerInvariant();
            if (result.AsTensor<float>() is not Tensor<float> tensor) continue;
            var values = tensor.ToArray();
            if (name.Contains("mkpts0") || name.Contains("kpts0"))
            {
                kp0 = values;
            }
            else if (name.Contains("mkpts1") || name.Contains("kpts1"))
            {
                kp1 = values;
            }
            else if (name.Contains("conf") || name.Contains("mconf"))
            {
                conf = values;
            }
        }
        if (kp0 is null || kp1 is null) return null;
        var count = Math.Min(kp0.Length, kp1.Length) / 2;
        var matches = new List<(Point2f, Point2f)>(count);
        for (var i = 0; i < count; i++)
        {
            if (conf is not null && i < conf.Length && conf[i] < 0.2f) continue;
            var (x0, y0) = boxA.ToSource(kp0[i * 2], kp0[i * 2 + 1]);
            var (x1, y1) = boxB.ToSource(kp1[i * 2], kp1[i * 2 + 1]);
            if (x0 < 0 || y0 < 0 || x0 >= w || y0 >= h) continue;
            if (x1 < 0 || y1 < 0 || x1 >= width || y1 >= height) continue;
            matches.Add((new Point2f((float)x0, (float)y0), new Point2f((float)x1, (float)y1)));
        }
        return MotionFromMatches(matches);
    }

    // ---------- 公共 ----------

    private sealed record LetterboxResult(float[] Gray, int Width, int Height, double Scale, int PadX, int PadY)
    {
        public bool Contains(int x, int y) =>
            x >= PadX && x < Width - PadX && y >= PadY && y < Height - PadY;

        public (double X, double Y) ToSource(double x, double y) =>
            ((x - PadX) / Scale, (y - PadY) / Scale);
    }

    /// <summary>等比缩放 + 居中填充（边缘复制），保证旋转估计不被拉伸破坏。</summary>
    private static LetterboxResult Letterbox(byte[] bgra, int w, int h, int tw, int th)
    {
        var scale = Math.Min(tw / (double)w, th / (double)h);
        var rw = Math.Max(1, (int)Math.Round(w * scale));
        var rh = Math.Max(1, (int)Math.Round(h * scale));
        var padX = (tw - rw) / 2;
        var padY = (th - rh) / 2;
        var gray = new float[tw * th];
        for (var y = 0; y < th; y++)
        {
            var sy = Math.Clamp((int)((y - padY) / scale), 0, h - 1);
            for (var x = 0; x < tw; x++)
            {
                var sx = Math.Clamp((int)((x - padX) / scale), 0, w - 1);
                var p = (sy * w + sx) * 4;
                int b = bgra[p], g = bgra[p + 1], r = bgra[p + 2];
                gray[y * tw + x] = ((r * 77 + g * 150 + b * 29) >> 8) / 255f;
            }
        }
        return new LetterboxResult(gray, tw, th, scale, padX, padY);
    }

    private static FeatureMatcher.Motion? MotionFromMatches(List<(Point2f, Point2f)> matches)
    {
        if (matches.Count < 10) return new FeatureMatcher.Motion(0, 1, matches.Count, 0, false);
        var src = new Point2f[matches.Count];
        var dst = new Point2f[matches.Count];
        for (var i = 0; i < matches.Count; i++)
        {
            src[i] = matches[i].Item1;
            dst[i] = matches[i].Item2;
        }
        using var srcMat = Mat.FromArray(src);
        using var dstMat = Mat.FromArray(dst);
        using var affine = Cv2.EstimateAffinePartial2D(srcMat, dstMat);
        if (affine is null || affine.Empty()) return new FeatureMatcher.Motion(0, 1, matches.Count, 0, false);
        var r = affine.Get<double>(0, 0);
        var s = affine.Get<double>(0, 1);
        var t = affine.Get<double>(1, 0);
        var u = affine.Get<double>(1, 1);
        var rot = Math.Atan2(t, r) * 180.0 / Math.PI;
        var scale = Math.Sqrt(Math.Abs(r * u - s * t));
        if (double.IsNaN(rot) || double.IsNaN(scale) || scale <= 0.01 || scale >= 100)
            return new FeatureMatcher.Motion(0, 1, matches.Count, 0, false);
        return new FeatureMatcher.Motion(rot, scale, matches.Count, matches.Count, true);
    }

    private static List<(Point2f, Point2f)> MatchDescriptors(RunResult a, RunResult b)
    {
        var matches = new List<(Point2f, Point2f)>();
        var dim = a.Dim;
        if (dim != b.Dim || dim == 0) return matches;
        var used = new HashSet<int>();
        for (var i = 0; i < a.Count; i++)
        {
            var best = -1;
            var bestScore = 0.5f;
            for (var j = 0; j < b.Count; j++)
            {
                var dot = 0.0;
                for (var d = 0; d < dim; d++) dot += a.Descriptors[i * dim + d] * b.Descriptors[j * dim + d];
                if (dot > bestScore) { bestScore = (float)dot; best = j; }
            }
            if (best < 0 || !used.Add(best)) continue;
            matches.Add((a.Points[i], b.Points[best]));
        }
        return matches;
    }
}
