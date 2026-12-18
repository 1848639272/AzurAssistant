using System.Runtime.InteropServices;
using AzurAssistant.Contracts;
using OpenCvSharp;

namespace AzurAssistant.Vision;

// Translation in minimap pixels, relative to a fixed reference, never to a previous estimate.
internal static class TerrainPatchTracker
{
    private const int Size = 161, Middle = Size / 2, Radius = 10, Side = 2 * Radius + 1;
    private static readonly int[] Grid = [25, 43, 61, 80, 99, 117, 135];

    internal sealed record Reference(byte[] Gray, Point[] Centers);
    internal readonly record struct Shift(string Reason, int Support, double X = 0, double Y = 0);
    private readonly record struct Vote(Point Center, double X, double Y, double Quality)
    {
        public double Distance(Vote other) => double.Hypot(X - other.X, Y - other.Y);
    }

    internal static byte[] Read(FrameSnapshot frame, ClientPoint center)
    {
        var pixels = new byte[Size * Size];
        var region = new PixelRegion(center.X - Middle, center.Y - Middle, Size, Size);
        region.Validate(frame.Width, frame.Height);
        using var gray = Gray(pixels);
        // Read the immutable crop directly when the frame owns an array. Avoid a large BGRA allocation per sample.
        if (MemoryMarshal.TryGetArray(frame.Pixels, out var data) && data.Offset == 0 && data.Array is not null
            && data.Count == frame.Height * frame.Stride)
        {
            using var full = Mat.FromPixelData(frame.Height, frame.Width, MatType.CV_8UC4, data.Array);
            using var crop = new Mat(full, new Rect(region.X, region.Y, Size, Size));
            Cv2.CvtColor(crop, gray, ColorConversionCodes.BGRA2GRAY);
        }
        else
        {
            using var crop = MapImageMatcher.ReadRegion(frame, region);
            Cv2.CvtColor(crop, gray, ColorConversionCodes.BGRA2GRAY);
        }
        Cv2.GaussianBlur(gray, gray, new Size(3, 3), .65);
        return pixels;
    }

    // Only managed grayscale data survives the call. No retained full frames or native handles.
    private static Mat Gray(byte[] pixels) => Mat.FromPixelData(Size, Size, MatType.CV_8UC1, pixels);
    private static Rect Tile(Point p) => new(p.X - Radius, p.Y - Radius, Side, Side);

    internal static Reference? Select(byte[] pixels)
    {
        using var image = Gray(pixels);
        var ranked = new List<(Point Center, double Contrast)>();
        foreach (int y in Grid)
        foreach (int x in Grid)
        {
            if (double.Hypot(x - Middle, y - Middle) is < 28 or > 56) continue;
            Point center = new(x, y);
            using var tile = new Mat(image, Tile(center));
            Cv2.MeanStdDev(tile, out _, out var sd);
            if (sd.Val0 >= 4.8) ranked.Add((center, sd.Val0));
        }
        return ranked.Count < 4 ? null : new(pixels, ranked.OrderByDescending(t => t.Contrast)
            .Take(18).Select(t => t.Center).ToArray());
    }

    internal static Shift Track(Reference reference, byte[] current, TimeSpan elapsed, CancellationToken token)
    {
        int reach = Math.Clamp((int)Math.Ceiling(3 + elapsed.TotalSeconds * 21), 7, 28);
        using var source = Gray(reference.Gray);
        using var image = Gray(current);
        using var scores = new Mat();
        var votes = new List<Vote>(reference.Centers.Length);
        foreach (var center in reference.Centers)
        {
            token.ThrowIfCancellationRequested();
            if (Find(source, image, center, reach, scores) is { } vote) votes.Add(vote);
        }

        var groups = votes.Select(v => votes.Where(u => u.Distance(v) <= 1.1).ToArray())
            .OrderByDescending(g => g.Length).ThenByDescending(g => g.Sum(v => v.Quality)).ToArray();
        var agree = groups.FirstOrDefault() ?? [];
        int count = agree.Length;
        if (count < 4) return new("insufficient_votes", count);
        if (count * 1.6 < votes.Count || agree.Max(v => v.Center.X) - agree.Min(v => v.Center.X) < 31
            || agree.Max(v => v.Center.Y) - agree.Min(v => v.Center.Y) < 31)
            return new("disagreement", count);
        if (groups.Any(g => g.Length >= count - 1 && g[0].Distance(agree[0]) > 2.5))
            return new("ambiguous", count);
        double dx = Median(agree.Select(v => v.X)), dy = Median(agree.Select(v => v.Y));
        return double.Hypot(dx, dy) > reach - 1 ? new("edge", count) : new("fast", count, dx, dy);
    }

    private static Vote? Find(Mat source, Mat image, Point center, int reach, Mat scores)
    {
        int left = Math.Max(0, center.X - Radius - reach), top = Math.Max(0, center.Y - Radius - reach);
        int w = Math.Min(Size, center.X + Radius + reach + 1) - left;
        int h = Math.Min(Size, center.Y + Radius + reach + 1) - top;
        using var tile = new Mat(source, Tile(center));
        using var search = new Mat(image, new Rect(left, top, w, h));
        Cv2.MatchTemplate(search, tile, scores, TemplateMatchModes.CCoeffNormed);
        Cv2.MinMaxLoc(scores, out _, out var peak, out _, out var at);
        if (!double.IsFinite(peak) || peak < .83 || at.X < 1 || at.Y < 1
            || at.X >= scores.Cols - 1 || at.Y >= scores.Rows - 1) return null;

        double Offset(int x, int y)
        {
            double a = scores.At<float>(at.Y - y, at.X - x), b = scores.At<float>(at.Y + y, at.X + x);
            double divisor = 2 * peak - a - b;
            return divisor > 1e-6 ? Math.Clamp(.5 * (b - a) / divisor, -.5, .5) : 0;
        }
        double dx = left + at.X + Radius + Offset(1, 0) - center.X;
        double dy = top + at.Y + Radius + Offset(0, 1) - center.Y;
        Cv2.Rectangle(scores, new Point(at.X - 4, at.Y - 4), new Point(at.X + 4, at.Y + 4), Scalar.All(-1), -1);
        Cv2.MinMaxLoc(scores, out double _, out double next);
        return peak - next < .055 ? null : new(center, dx, dy, peak);
    }

    private static double Median(IEnumerable<double> samples)
    {
        var values = samples.Order().ToArray();
        return (values[values.Length / 2] + values[(values.Length - 1) / 2]) / 2;
    }
}
