using System.Runtime.InteropServices;
using System.IO;
using AzurAssistant.Contracts;
using OpenCvSharp;
using OpenCvSharp.Features2D;

namespace AzurAssistant.Vision;

/// <summary>A similarity transform from client pixels to immutable reference image pixels.</summary>
public sealed record MapImageMatch(double A, double B, double Tx, double Ty, int Inliers, int Matches,
    double MedianError, double Coverage)
{
    public bool UsesTerrainBlocks { get; init; }
    public bool UsesTerrainRegions { get; init; }
    public double Scale => Math.Sqrt(A * A + B * B);
    public Point2d Project(double x, double y) => new(A * x - B * y + Tx, B * x + A * y + Ty);
    public Point2d Unproject(double x, double y)
    {
        var divisor = A * A + B * B;
        return new((A * (x - Tx) + B * (y - Ty)) / divisor, (-B * (x - Tx) + A * (y - Ty)) / divisor);
    }
}

/// <summary>Cached reference SIFT features, ratio filtering and RANSAC reject UI overlays and unrelated images.</summary>
public sealed class MapImageMatcher : IDisposable
{
    private readonly Mat _descriptors = new();
    private readonly KeyPoint[] _keypoints;
    private readonly BFMatcher _matcher = new(NormTypes.L2);
    private readonly FlannBasedMatcher _index;
    private readonly double _referenceFactor;
    public MapImageMatcher(string featurePath, int referenceWidth, int referenceHeight)
    {
        using var reader = new BinaryReader(File.OpenRead(featurePath));
        if (reader.BaseStream.Length < 20 || new string(reader.ReadChars(4)) != "AZMF" || reader.ReadInt32() != 1)
            throw new InvalidDataException("地图特征索引版本无效：" + Path.GetFileName(featurePath));
        var count = reader.ReadInt32();
        _referenceFactor = reader.ReadDouble();
        if (count is < 100 or > 500000 || !double.IsFinite(_referenceFactor) || _referenceFactor is < 1 or > 4
            || reader.BaseStream.Length != 20L + count * (8L + 128 * sizeof(float)))
            throw new InvalidDataException("地图特征索引尺寸无效：" + Path.GetFileName(featurePath));
        _keypoints = new KeyPoint[count];
        var offset = (_referenceFactor - 1) / 2;
        for (var i = 0; i < count; i++)
        {
            var x = reader.ReadSingle(); var y = reader.ReadSingle();
            var mapX = x * _referenceFactor + offset; var mapY = y * _referenceFactor + offset;
            if (!float.IsFinite(x) || !float.IsFinite(y) || mapX < 0 || mapX >= referenceWidth || mapY < 0 || mapY >= referenceHeight)
                throw new InvalidDataException("地图特征坐标超出声明的地图尺寸：" + Path.GetFileName(featurePath));
            _keypoints[i] = new(x, y, 1);
        }
        _descriptors.Create(count, 128, MatType.CV_32FC1);
        var bytes = reader.ReadBytes(count * 128 * sizeof(float));
        Marshal.Copy(bytes, 0, _descriptors.Data, bytes.Length);
        if (!Cv2.CheckRange(_descriptors, true)) throw new InvalidDataException("地图特征描述子无效：" + Path.GetFileName(featurePath));
        _index = new(new OpenCvSharp.Flann.KDTreeIndexParams(4), new OpenCvSharp.Flann.SearchParams(96));
        _index.Add([_descriptors]); _index.Train();
    }

    public MapImageMatch? Match(FrameSnapshot frame, PixelRegion region, double resize, bool circular,
        int minimumInliers, CancellationToken token, ClientPoint? excludedCenter = null, int excludedRadius = 0,
        Point2d? nearReference = null, double referenceRadius = 650)
    {
        using var features = Extract(frame, region, resize, circular, token, excludedCenter, excludedRadius);
        return Match(features, minimumInliers, token, nearReference, referenceRadius);
    }

    public static MapQueryFeatures Extract(FrameSnapshot frame, PixelRegion region, double resize, bool circular,
        CancellationToken token, ClientPoint? excludedCenter = null, int excludedRadius = 0, bool detailedMinimap = false)
    {
        token.ThrowIfCancellationRequested();
        region.Validate(frame.Width, frame.Height);
        using var image = ReadRegion(frame, region);
        using var gray = new Mat();
        Cv2.CvtColor(image, gray, ColorConversionCodes.BGRA2GRAY);
        using var query = new Mat();
        Cv2.Resize(gray, query, new Size(), resize, resize, detailedMinimap ? InterpolationFlags.Linear : InterpolationFlags.Area);
        using var mask = new Mat(query.Size(), MatType.CV_8UC1, Scalar.All(255));
        if (circular)
        {
            mask.SetTo(Scalar.All(0));
            var center = new Point(query.Width / 2, query.Height / 2 - 1);
            var radius = detailedMinimap ? Math.Min(89, Math.Min(region.Width, region.Height) / 2) : 67;
            Cv2.Circle(mask, center, (int)(radius * resize), Scalar.All(255), -1);
            Cv2.Circle(mask, center, (int)(14 * resize), Scalar.All(0), -1);
        }
        if (excludedCenter is { } excluded && excludedRadius > 0)
            Cv2.Circle(mask, new Point((int)((excluded.X - region.X) * resize), (int)((excluded.Y - region.Y) * resize)),
                (int)Math.Ceiling(excludedRadius * resize), Scalar.All(0), -1);
        var descriptors = new Mat();
        try
        {
            using var sift = SIFT.Create(12000, 3, detailedMinimap ? .012 : .02);
            sift.DetectAndCompute(query, mask, out var points, descriptors);
            token.ThrowIfCancellationRequested();
            return new(region, resize, circular, query.Width, query.Height, points, descriptors);
        }
        catch { descriptors.Dispose(); throw; }
    }

    public MapImageMatch? Match(MapQueryFeatures query, int minimumInliers, CancellationToken token,
        Point2d? nearReference = null, double referenceRadius = 650, double descriptorRatio = .72, double minimumInlierRatio = .60)
    {
        token.ThrowIfCancellationRequested();
        var descriptors = query.Descriptors;
        var points = query.Points;
        if (descriptors.Rows < minimumInliers) return null;
        var indexes = nearReference is { } near ? Enumerable.Range(0, _keypoints.Length)
            .Where(i => Math.Abs(_keypoints[i].Pt.X * _referenceFactor - near.X) < referenceRadius
                && Math.Abs(_keypoints[i].Pt.Y * _referenceFactor - near.Y) < referenceRadius).ToArray() : null;
        using var local = new Mat();
        DMatch[][] pairs;
        if (indexes is not null)
        {
            if (indexes.Length < minimumInliers) return null;
            local.Create(indexes.Length, 128, MatType.CV_32FC1);
            unsafe
            {
                for (var i = 0; i < indexes.Length; i++)
                    new ReadOnlySpan<byte>((void*)_descriptors.Ptr(indexes[i]), 512).CopyTo(new Span<byte>((void*)local.Ptr(i), 512));
            }
            pairs = _matcher.KnnMatch(descriptors, local, 2);
        }
        else pairs = _index.KnnMatch(descriptors, 2);
        var matches = pairs
            .Where(pair => pair.Length == 2 && pair[0].Distance < descriptorRatio * pair[1].Distance)
            .Select(pair => pair[0]).GroupBy(pair => pair.TrainIdx).Select(group => group.MinBy(pair => pair.Distance)).ToArray();
        if (matches.Length < minimumInliers) return null;
        var source = matches.Select(m => points[m.QueryIdx].Pt).ToArray();
        var target = matches.Select(m => _keypoints[indexes is null ? m.TrainIdx : indexes[m.TrainIdx]].Pt).ToArray();
        using var input = InputArray.Create(source);
        using var reference = InputArray.Create(target);
        using var inliers = new Mat();
        using var affine = Cv2.EstimateAffinePartial2D(input, reference, inliers, RobustEstimationAlgorithms.RANSAC, 3);
        token.ThrowIfCancellationRequested();
        if (affine is null || affine.Empty()) return null;
        var a = affine.At<double>(0, 0); var b = affine.At<double>(1, 0);
        var tx = affine.At<double>(0, 2); var ty = affine.At<double>(1, 2);
        var accepted = Enumerable.Range(0, matches.Length).Where(i => inliers.At<byte>(i) != 0).ToArray();
        if (accepted.Length < minimumInliers || accepted.Length < matches.Length * minimumInlierRatio) return null;
        var spanX = accepted.Max(i => source[i].X) - accepted.Min(i => source[i].X);
        var spanY = accepted.Max(i => source[i].Y) - accepted.Min(i => source[i].Y);
        var coverage = Math.Min(spanX / query.Width, spanY / query.Height);
        if (coverage < (query.Circular ? .28 : .35)) return null;
        var cells = accepted.Select(i => (Math.Min(2, (int)(source[i].X * 3 / query.Width)),
            Math.Min(2, (int)(source[i].Y * 3 / query.Height)))).Distinct().Count();
        if (cells < 3) return null;
        var errors = accepted.Select(i => Math.Sqrt(Math.Pow(a * source[i].X - b * source[i].Y + tx - target[i].X, 2)
            + Math.Pow(b * source[i].X + a * source[i].Y + ty - target[i].Y, 2))).Order().ToArray();
        if (errors[errors.Length / 2] > 1.7) return null;
        // Resize uses pixel-center alignment; restore the transform to full client coordinates.
        var resize = query.Resize;
        var region = query.Region;
        var offset = (resize - 1) / 2;
        tx += a * (offset - resize * region.X) - b * (offset - resize * region.Y);
        ty += b * (offset - resize * region.X) + a * (offset - resize * region.Y);
        return new(a * resize * _referenceFactor, b * resize * _referenceFactor,
            tx * _referenceFactor + (_referenceFactor - 1) / 2, ty * _referenceFactor + (_referenceFactor - 1) / 2,
            accepted.Length, matches.Length, errors[errors.Length / 2] * _referenceFactor, coverage);
    }

    internal Point2d? ProposeNorthUpPatch(MapQueryFeatures query, ClientPoint center, double mapScale, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (query.Descriptors.Rows < 6) return null;
        // North-up and scale are fixed by the HUD. Each distinct atlas feature votes for the map centre
        // implied by its screen location. Votes select a patch only; a separate affine fit authorizes the position.
        var votes = new Dictionary<(int X, int Y), Dictionary<int, Point2d>>();
        foreach (var pair in _index.KnnMatch(query.Descriptors, 2))
        {
            if (pair.Length != 2 || pair[0].Distance >= .85 * pair[1].Distance) continue;
            var match = pair[0];
            var observed = query.Points[match.QueryIdx].Pt;
            var reference = _keypoints[match.TrainIdx].Pt;
            var x = reference.X * _referenceFactor + (_referenceFactor-1)/2
                - ((observed.X + .5)/query.Resize - .5 + query.Region.X - center.X) * mapScale;
            var y = reference.Y * _referenceFactor + (_referenceFactor-1)/2
                - ((observed.Y + .5)/query.Resize - .5 + query.Region.Y - center.Y) * mapScale;
            // Overlapping 8 px windows prevent bin boundaries from separating otherwise agreeing votes.
            var cellX = (int)Math.Floor(x / 4);
            var cellY = (int)Math.Floor(y / 4);
            for (var dx = 0; dx <= 1; dx++)
            for (var dy = 0; dy <= 1; dy++)
            {
                var cell = (cellX - dx, cellY - dy);
                if (!votes.TryGetValue(cell, out var cluster)) votes[cell] = cluster = new();
                cluster.TryAdd(match.TrainIdx, new(x,y));
            }
        }
        var best = votes.Values.MaxBy(v => v.Count);
        return best is {Count: >= 6} ? new(best.Values.Average(p => p.X), best.Values.Average(p => p.Y)) : null;
    }

    public static Mat ReadRegion(FrameSnapshot frame, PixelRegion region)
    {
        region.Validate(frame.Width, frame.Height);
        var pixels = new byte[checked(region.Width * region.Height * 4)];
        for (var row = 0; row < region.Height; row++)
            frame.Pixels.Span.Slice((region.Y + row) * frame.Stride + region.X * 4, region.Width * 4)
                .CopyTo(pixels.AsSpan(row * region.Width * 4));
        var image = new Mat(region.Height, region.Width, MatType.CV_8UC4);
        Marshal.Copy(pixels, 0, image.Data, pixels.Length);
        return image;
    }
    public void Dispose() { _index.Dispose(); _matcher.Dispose(); _descriptors.Dispose(); }
}

/// <summary>One frame's feature extraction shared across reference maps and nearby/global searches.</summary>
public sealed class MapQueryFeatures(PixelRegion region, double resize, bool circular, int width, int height,
    KeyPoint[] points, Mat descriptors) : IDisposable
{
    internal PixelRegion Region { get; } = region;
    internal double Resize { get; } = resize;
    internal bool Circular { get; } = circular;
    internal int Width { get; } = width;
    internal int Height { get; } = height;
    internal KeyPoint[] Points { get; } = points;
    internal Mat Descriptors { get; } = descriptors;
    internal static MapQueryFeatures MergeScales(params MapQueryFeatures[] samples)
    {
        if (samples.Length == 0) throw new ArgumentException("需要至少一个采样尺度。", nameof(samples));
        var first = samples[0];
        var points = new List<KeyPoint>();
        var rows = new List<Mat>();
        foreach (var sample in samples)
        {
            if (sample.Region != first.Region || sample.Circular != first.Circular)
                throw new ArgumentException("只能合并同一画面区域的特征。");
            if (sample.Descriptors.Empty()) continue;
            var offset = (sample.Resize - 1) / 2;
            foreach (var key in sample.Points)
                points.Add(new((float)((key.Pt.X - offset) / sample.Resize),
                    (float)((key.Pt.Y - offset) / sample.Resize), 1));
            rows.Add(sample.Descriptors);
        }
        var combined = new Mat();
        try
        {
            if (rows.Count > 0) Cv2.VConcat(rows, combined);
            // Match() retains just one query per reference descriptor across all octaves.
            return new(first.Region, 1, first.Circular, first.Region.Width, first.Region.Height, points.ToArray(), combined);
        }
        catch { combined.Dispose(); throw; }
    }
    public void Dispose() => Descriptors.Dispose();
}
