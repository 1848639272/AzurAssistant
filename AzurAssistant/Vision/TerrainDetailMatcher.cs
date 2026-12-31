using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using AzurAssistant.Contracts;
using OpenCvSharp;

namespace AzurAssistant.Vision;

/// <summary>Matches north-up terrain contrast when sparse keypoints cannot establish an absolute fix.</summary>
internal sealed class TerrainDetailMatcher : IDisposable
{
    internal const int Factor = 6;
    internal const int Size = 71;
    internal const double Scale = 2.273;
    private readonly Mat _terrain = new();
    private readonly Mat _energy = new();

    internal TerrainDetailMatcher(string path, int width, int height)
    {
        using var file = File.OpenRead(path);
        using var reader = new BinaryReader(file);
        if (!reader.ReadBytes(4).AsSpan().SequenceEqual("AZTD"u8) || reader.ReadInt32() != 1)
            throw new InvalidDataException("地形细节索引格式无效。");
        var columns = reader.ReadInt32(); var rows = reader.ReadInt32();
        if (columns != (int)Math.Round((double)width / Factor) || rows != (int)Math.Round((double)height / Factor)
            || reader.ReadInt32() != Factor) throw new InvalidDataException("地形细节索引尺寸无效。");
        using var compressed = new GZipStream(file, CompressionMode.Decompress);
        var bytes = new byte[checked(rows * columns)];
        compressed.ReadExactly(bytes);
        if (compressed.ReadByte() != -1) throw new InvalidDataException("地形细节索引长度无效。");
        using var raw = Mat.FromPixelData(rows, columns, MatType.CV_8UC1, bytes);
        raw.ConvertTo(_terrain, MatType.CV_32FC1, .25, -32);
        Cv2.Multiply(_terrain, _terrain, _energy);
    }

    internal sealed record Peak(Point2f Center, double Score, double Alternative)
    {
        internal bool IsUnique(double otherMapScore, double minimumScore = .54, double minimumMargin = .15) =>
            Score >= minimumScore && Score - Math.Max(Alternative, otherMapScore) >= minimumMargin;
    }
    internal Peak Search(Query query, CancellationToken token, Point2d? near = null, double radius = 0, int excludeBins = 7)
    {
        token.ThrowIfCancellationRequested();
        var area = new Rect(0, 0, _terrain.Cols, _terrain.Rows);
        if (near is { } point)
        {
            var nearX = (point.X + .5) / Factor - .5;
            var nearY = (point.Y + .5) / Factor - .5;
            var padding = Size / 2 + (int)Math.Ceiling(radius / Factor);
            var left = Math.Max(0, (int)Math.Floor(nearX) - padding);
            var top = Math.Max(0, (int)Math.Floor(nearY) - padding);
            var right = Math.Min(_terrain.Cols, (int)Math.Ceiling(nearX) + padding + 1);
            var bottom = Math.Min(_terrain.Rows, (int)Math.Ceiling(nearY) + padding + 1);
            if (right - left < Size || bottom - top < Size) return new(default, -1, -1);
            area = new(left, top, right - left, bottom - top);
        }
        using var terrain = new Mat(_terrain, area);
        using var energy = new Mat(_energy, area);
        using var scores = new Mat(); using var norm = new Mat();
        Cv2.MatchTemplate(terrain, query.Descriptor, scores, TemplateMatchModes.CCorr);
        Cv2.MatchTemplate(energy, query.Mask, norm, TemplateMatchModes.CCorr);
        Cv2.Max(norm, 1, norm); Cv2.Sqrt(norm, norm);
        Cv2.Divide(scores, norm, scores, 1 / query.Norm);
        Cv2.MinMaxLoc(scores, out _, out var best, out _, out var at);
        var x = (double)at.X; var y = (double)at.Y;
        if (at.X > 0 && at.Y > 0 && at.X < scores.Cols - 1 && at.Y < scores.Rows - 1)
        {
            double Offset(int dx, int dy)
            {
                var left = scores.At<float>(at.Y-dy,at.X-dx);
                var right = scores.At<float>(at.Y+dy,at.X+dx);
                return .5 * (left-right) / Math.Min(-1e-8,left-2*best+right);
            }
            x += Offset(1,0); y += Offset(0,1);
        }
        Cv2.Rectangle(scores, new Point(at.X-excludeBins,at.Y-excludeBins), new Point(at.X+excludeBins,at.Y+excludeBins), Scalar.All(-1), -1);
        Cv2.MinMaxLoc(scores, out double _, out double other);
        return new(new((float)(area.X+x+Size/2),(float)(area.Y+y+Size/2)),best,other);
    }

    // 每格地形覆盖 6 个地图像素。仅在已经分离的峰所在半格内按像素重采样，
    // 使用同一掩膜重新计算归一化相关度，不能从相邻格替换全图峰。
    internal Peak RefinePeak(Query query, Peak peak, CancellationToken token)
    {
        using var patch = new Mat();
        using var masked = new Mat();
        var x = MathF.Round(peak.Center.X);
        var y = MathF.Round(peak.Center.Y);
        var best = peak;
        for (var row = -Factor / 2; row <= Factor / 2; row++)
        {
            token.ThrowIfCancellationRequested();
            for (var col = -Factor / 2; col <= Factor / 2; col++)
            {
                var center = new Point2f(x + (float)col / Factor, y + (float)row / Factor);
                Cv2.GetRectSubPix(_terrain, new Size(Size, Size), center, patch);
                Cv2.Multiply(patch, query.Mask, masked);
                var score = patch.Dot(query.Descriptor) / (Math.Max(1, Cv2.Norm(masked)) * query.Norm);
                if (score > best.Score) best = new(center, score, peak.Alternative);
            }
        }
        return best;
    }

    internal MapImageMatch? Verify(Query query, Peak peak, ClientPoint center, double otherMapScore = 0)
    {
        using var window = new Mat();
        Cv2.GetRectSubPix(_terrain, new Size(Size, Size), peak.Center, window);
        var terrain = new float[Size * Size];
        Marshal.Copy(window.Data, terrain, 0, terrain.Length);
        var strict = VerifyPatches(terrain, query, peak, center, trimOcclusion: false);
        if (strict is not null || peak.Score < .67 || peak.Score - Math.Max(peak.Alternative, otherMapScore) < .23)
            return strict;
        // A high-contrast overlay may cross a patch boundary. For a clearly isolated global peak,
        // discard at most 15% of the most inconsistent pixels and require stronger patch correlation.
        return VerifyPatches(terrain, query, peak, center, trimOcclusion: true);
    }

    // Caller must independently verify both disjoint halves when a whole-disk peak alone
    // is insufficient to authorize the occlusion-resistant fit.
    internal MapImageMatch? CheckOccludedPatches(Query query, Peak peak, ClientPoint center)
    {
        using var window = new Mat();
        Cv2.GetRectSubPix(_terrain, new Size(Size, Size), peak.Center, window);
        var terrain = new float[Size * Size];
        Marshal.Copy(window.Data, terrain, 0, terrain.Length);
        return VerifyPatches(terrain, query, peak, center, trimOcclusion: true);
    }

    // Two opposite parts of the disk each search the complete reachable neighborhood.
    // Leave a gap between them so a single icon or contour at the center cannot vote twice.
    internal MapImageMatch? VerifyTrackedRegions(Query query, Peak peak, ClientPoint center,
        Point2d near, double radius, CancellationToken token, double minimumScore = .60, double minimumMargin = .16, bool includeDiagonals = false, bool refine = false)
    {
        for (int axis = 0; axis < (includeDiagonals ? 4 : 2); axis++)
        {
            var divideX = axis % 2 == 0;
            var diagonal = axis >= 2;
            using var first = new Query(query, divideX, false, gap: 5, diagonal: diagonal);
            using var second = new Query(query, divideX, true, gap: 5, diagonal: diagonal);
            if (first.Norm < 14 || second.Norm < 14 || first.Used.Count(v => v) < 240 || second.Used.Count(v => v) < 240) continue;
            var error1 = Error(first);
            if (error1 > 8) continue;
            var error2 = Error(second);
            var mean = (error1 + error2) / 2;
            if (error2 > 8 || mean > 4.5) continue;
            double Centroid(Query half)
            {
                double sum = 0; var count = 0;
                for (var i = 0; i < half.Used.Length; i++)
                    if (half.Used[i]) { sum += ProjectAxis(i % Size, i / Size, divideX, diagonal); count++; }
                return sum / count;
            }
            var span = (Centroid(second) - Centroid(first)) / Size;
            if (span < .38) continue;
            return new(Scale, 0, (peak.Center.X + .5) * Factor - .5 - center.X * Scale,
                (peak.Center.Y + .5) * Factor - .5 - center.Y * Scale, 2, 2, mean, span)
            { UsesTerrainBlocks = true, UsesTerrainRegions = true };
        }
        return null;

        double Error(Query half)
        {
            var own = Search(half, token, near, radius, excludeBins: 4);
            if (refine && own.IsUnique(0, .54, minimumMargin)) own = RefinePeak(half, own, token);
            return own.Score >= minimumScore && own.Score - own.Alternative >= minimumMargin
                ? Factor * double.Hypot(own.Center.X - peak.Center.X, own.Center.Y - peak.Center.Y)
                : double.PositiveInfinity;
        }
    }

    private static MapImageMatch? VerifyPatches(float[] terrain, Query query, Peak peak, ClientPoint center, bool trimOcclusion)
    {
        var residuals = new List<double>();
        var quadrants = new HashSet<(bool, bool)>();
        var centers = new List<Point>();
        Span<int> pixels = stackalloc int[81];
        Span<double> errors = stackalloc double[81];
        var tested = 0;
        for (var y = 3; y < Size - 9; y += 9)
        for (var x = 3; x < Size - 9; x += 9)
        {
            var count = 0;
            for (var row = y; row < y + 9; row++)
            for (var col = x; col < x + 9; col++)
            {
                var i = row * Size + col;
                if (query.Used[i]) pixels[count++] = i;
            }
            if (count < 30) continue;
            var contrast = Contrast.Fit(terrain, query.Values, pixels[..count]);
            if (Math.Min(contrast.AtlasEnergy, contrast.HudEnergy) < 1.69 * count) continue;
            tested++;
            if (contrast.Cross <= 0) continue;
            if (trimOcclusion)
            {
                for (var i = 0; i < count; i++)
                    errors[i] = Math.Abs(contrast.Error(terrain[pixels[i]], query.Values[pixels[i]]));
                errors[..count].Sort();
                var limit = errors[(int)Math.Ceiling(count * .85) - 1];
                var kept = 0;
                for (var i = 0; i < count; i++)
                {
                    var pixel = pixels[i];
                    if (Math.Abs(contrast.Error(terrain[pixel], query.Values[pixel])) <= limit)
                        pixels[kept++] = pixel;
                }
                count = kept;
                contrast = Contrast.Fit(terrain, query.Values, pixels[..count]);
                if (Math.Min(contrast.AtlasEnergy, contrast.HudEnergy) < count) continue;
            }
            var requiredCorrelation = trimOcclusion ? .75 : .63;
            if (contrast.Cross < requiredCorrelation * Math.Sqrt(contrast.AtlasEnergy * contrast.HudEnergy)) continue;
            var residual = TranslationResidual(terrain, query.Values, pixels[..count], contrast);
            if (residual > 7) continue;
            residuals.Add(residual);
            centers.Add(new(x + 4, y + 4));
            quadrants.Add((x + 4 > Size / 2, y + 4 > Size / 2));
        }
        if (residuals.Count < 14 || residuals.Count < .60 * tested || quadrants.Count < 3) return null;
        residuals.Sort();
        var median = residuals[residuals.Count / 2];
        var span = Math.Min(centers.Max(p => p.X) - centers.Min(p => p.X), centers.Max(p => p.Y) - centers.Min(p => p.Y)) / (double)Size;
        if (median > 4 || span < .38) return null;
        return new(Scale, 0, (peak.Center.X + .5) * Factor - .5 - center.X * Scale,
            (peak.Center.Y + .5) * Factor - .5 - center.Y * Scale, residuals.Count, tested, median, span)
        { UsesTerrainBlocks = true };
    }

    private readonly record struct Contrast(double AtlasMean, double HudMean, double AtlasEnergy, double HudEnergy, double Cross)
    {
        internal double Error(double atlas, double hud) => hud - HudMean - Cross / AtlasEnergy * (atlas - AtlasMean);

        internal static Contrast Fit(float[] atlas, float[] hud, ReadOnlySpan<int> pixels)
        {
            double sumA = 0, sumB = 0, aa = 0, bb = 0, ab = 0;
            foreach (var pixel in pixels)
            {
                double a = atlas[pixel], b = hud[pixel];
                sumA += a; sumB += b; aa += a * a; bb += b * b; ab += a * b;
            }
            var meanA = sumA / pixels.Length;
            var meanB = sumB / pixels.Length;
            return new(meanA, meanB, aa - sumA * meanA, bb - sumB * meanB, ab - sumA * meanB);
        }
    }

    // Linearize the local translation on gradients of the independently matched reference patch.
    private static double TranslationResidual(float[] atlas, float[] hud, ReadOnlySpan<int> pixels, Contrast contrast)
    {
        var gain = contrast.Cross / contrast.AtlasEnergy;
        double xx = 0, yy = 0, xy = 0, xe = 0, ye = 0, sx = 0, sy = 0;
        foreach (var pixel in pixels)
        {
            var dx = (atlas[pixel + 1] - atlas[pixel - 1]) * .5;
            var dy = (atlas[pixel + Size] - atlas[pixel - Size]) * .5;
            var e = contrast.Error(atlas[pixel], hud[pixel]) / gain;
            xx += dx * dx; yy += dy * dy; xy += dx * dy; xe += dx * e; ye += dy * e;
            sx += dx; sy += dy;
        }
        xx -= sx * sx / pixels.Length;
        yy -= sy * sy / pixels.Length;
        xy -= sx * sy / pixels.Length;
        var determinant = xx * yy - xy * xy;
        if (determinant <= 1e-4 * xx * yy || determinant <= 1e-5) return double.PositiveInfinity;
        return Factor * double.Hypot((yy * xe - xy * ye) / determinant, (xx * ye - xy * xe) / determinant);
    }

    // 两块地形之间的留白和质心间距均按垂直于分割线的距离计算。
    private static double ProjectAxis(int x, int y, bool divideX, bool diagonal)
    {
        x -= Size / 2;
        y -= Size / 2;
        if (!diagonal) return divideX ? x : y;
        return (divideX ? x + y : x - y) / Math.Sqrt(2);
    }

    internal sealed class Query : IDisposable
    {
        public Mat Descriptor { get; } = new();
        public Mat Mask { get; } = new();
        internal bool[] Used { get; } = new bool[Size*Size];
        internal float[] Values { get; } = new float[Size*Size];
        public double Norm { get; }

        internal Query(Query source, bool divideX, bool positive, int gap = 0, bool diagonal = false)
        {
            var mask = new float[Size * Size];
            for (var y = 0; y < Size; y++)
            for (var x = 0; x < Size; x++)
            {
                var i = y * Size + x;
                var axis = ProjectAxis(x, y, divideX, diagonal);
                if (!source.Used[i] || (positive ? axis < gap : axis >= -gap)) continue;
                Used[i] = true;
                Values[i] = source.Values[i];
                mask[i] = 1;
            }
            Descriptor.Create(Size, Size, MatType.CV_32FC1);
            Mask.Create(Size, Size, MatType.CV_32FC1);
            Marshal.Copy(Values, 0, Descriptor.Data, Values.Length);
            Marshal.Copy(mask, 0, Mask.Data, mask.Length);
            Norm = Cv2.Norm(Descriptor);
        }

        internal Query(FrameSnapshot frame, ClientPoint center, int outerRadius = 83, bool maskOverlays = false, int overlaySize = 25,
            bool preserveDimBlue = false)
        {
            using var input=MapImageMatcher.ReadRegion(frame,new(center.X-92,center.Y-92,185,185));
            using var gray=new Mat(); Cv2.CvtColor(input,gray,ColorConversionCodes.BGRA2GRAY);
            Cv2.GaussianBlur(gray,gray,new Size(),.9);
            using var color=new Mat(); using var hsv=new Mat();
            Cv2.CvtColor(input,color,ColorConversionCodes.BGRA2BGR); Cv2.CvtColor(color,hsv,ColorConversionCodes.BGR2HSV);
            using var bright=new Mat(); using var blue=new Mat();
            Cv2.InRange(color,Scalar.All(181),Scalar.All(255),bright);
            // 半透明小地图下方的暗蓝背景可能连片染色。仅独立遮挡复核可保留这部分地形。
            Cv2.InRange(hsv,new Scalar(87,113,maskOverlays && preserveDimBlue ? 128 : 0),new Scalar(144,255,255),blue);
            Cv2.BitwiseOr(bright,blue,bright);
            // 亮色图标周围的描边和阴影也会进入地形对比度。仅在遮挡复核时扩大排除区。
            if (maskOverlays)
            {
                using var icons = new Mat();
                Cv2.InRange(hsv, new Scalar(0, 0, 148), new Scalar(179, 255, 255), icons);
                Cv2.BitwiseOr(bright, icons, bright);
            }
            var size = maskOverlays ? overlaySize : 9;
            using var kernel=Cv2.GetStructuringElement(MorphShapes.Rect,new Size(size,size));
            Cv2.Dilate(bright,bright,kernel);
            using var affine=new Mat(2,3,MatType.CV_64FC1,Scalar.All(0));
            var inverse=Factor/Scale;
            affine.Set(0,0,inverse);affine.Set(1,1,inverse);
            affine.Set(0,2,92-Size/2*inverse);affine.Set(1,2,92-Size/2*inverse);
            using var reduced=new Mat();using var excluded=new Mat();
            Cv2.WarpAffine(gray,reduced,affine,new Size(Size,Size),InterpolationFlags.Linear|InterpolationFlags.WarpInverseMap);
            Cv2.WarpAffine(bright,excluded,affine,new Size(Size,Size),InterpolationFlags.Nearest|InterpolationFlags.WarpInverseMap);
            reduced.ConvertTo(reduced,MatType.CV_32FC1);
            using var smooth=new Mat(); using var background=new Mat();
            Cv2.GaussianBlur(reduced,smooth,new Size(),.65); Cv2.GaussianBlur(reduced,background,new Size(),2.4);
            Cv2.Subtract(smooth,background,Descriptor);
            Mask.Create(Size,Size,MatType.CV_32FC1);
            for (var y=0;y<Size;y++)
            for (var x=0;x<Size;x++)
            {
                var distance=double.Hypot(x-Size/2,y-Size/2)*inverse;
                var use=distance > 16 && distance < outerRadius && excluded.At<byte>(y,x)==0;
                Used[y*Size+x]=use;
                Mask.Set(y,x,use?1f:0f);
                if (!use) Descriptor.Set(y,x,0f);
            }
            Marshal.Copy(Descriptor.Data,Values,0,Values.Length);
            Norm=Cv2.Norm(Descriptor);
        }
        public void Dispose() { Descriptor.Dispose(); Mask.Dispose(); }
    }
    public void Dispose() { _terrain.Dispose(); _energy.Dispose(); }
}
