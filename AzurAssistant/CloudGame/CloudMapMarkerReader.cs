using System.IO;
using AzurAssistant.Game.Navigation;
using AzurAssistant.Vision;
using OpenCvSharp;

namespace AzurAssistant.CloudGame;

/// <summary>Cloud mode only: the player's arrow on the region map when upstream cannot find it on the stream, where the
/// arrow's thin brown outline loses its colour. Places with the arrow's bright yellow fill are candidates; around each,
/// upstream's arrow image (masked to its outline) is compared in 5° turns. Accepted only when exactly one place scores
/// ≥ 0.60 and no other ≥ 0.50; position and facing then follow upstream (GroundAnchor).</summary>
internal static class CloudMapMarkerReader
{
    private static readonly Rect Area = new(30, 95, 1750, 855);
    internal const double MinimumScore = .60, RivalScore = .50;
    private static readonly Lazy<Assets?> Loaded = new(Load);

    private sealed record Assets(double ArrowAngle, CloudTemplateMatch[] Rotations);

    /// <summary>The marker's client point and its picture angle (upstream's ImageAngle), or null.</summary>
    public static (Point2d Point, double ImageAngle)? Find(Contracts.FrameSnapshot frame, out string detail)
    {
        detail = "";
        if (Loaded.Value is not { } assets) { detail = "缺少地图角色箭头图"; return null; }
        if (frame.Width < Area.Right || frame.Height < Area.Bottom) { detail = "画面太小"; return null; }
        using var yellow = new Mat(Area.Height, Area.Width, MatType.CV_8UC1, Scalar.All(0));
        var span = frame.Pixels.Span;
        for (var y = 0; y < Area.Height; y++)
            for (var x = 0; x < Area.Width; x++)
            {
                var i0 = ((Area.Y + y) * frame.Width + Area.X + x) * 4;
                int b = span[i0], g = span[i0 + 1], r = span[i0 + 2];
                if (r >= 225 && g is >= 165 and <= 235 && b <= 120) yellow.Set(y, x, (byte)255);
            }
        using var labels = new Mat(); using var stats = new Mat(); using var centroids = new Mat();
        var count = Cv2.ConnectedComponentsWithStats(yellow, labels, stats, centroids);
        var found = new List<(double Score, Point2d Point, double Angle)>();
        var checkedPlaces = 0;
        for (var i = 1; i < count; i++)
        {
            var area = stats.At<int>(i, 4);
            int w = stats.At<int>(i, 2), h = stats.At<int>(i, 3);
            if (area is < 15 or > 500 || w > 45 || h > 45) continue;
            int cx = (int)Math.Round(centroids.At<double>(i, 0)), cy = (int)Math.Round(centroids.At<double>(i, 1));
            if (found.Any(f => Math.Abs(f.Point.X - Area.X - cx) <= 12 && Math.Abs(f.Point.Y - Area.Y - cy) <= 12)) continue;
            int x0 = cx - 32, y0 = cy - 32;
            if (x0 < 0 || y0 < 0 || x0 + 65 > Area.Width || y0 + 65 > Area.Height) continue;
            if (++checkedPlaces > 40) break;
            var window = CloudTemplateMatch.Window(frame, Area.X + x0, Area.Y + y0, 65, 65);
            double best = -1; var bestIndex = 0; var at = default(Point);
            double Score(int index)
            {
                index = (index % assets.Rotations.Length + assets.Rotations.Length) % assets.Rotations.Length;
                var (s, px, py) = assets.Rotations[index].Best(window, 65, 65);
                if (s > best) { best = s; bestIndex = index; at = new(px, py); }
                return s;
            }
            // Coarse 15° turns, then the 5° neighbours of the best one (as upstream's coarse-then-adjacent search).
            for (var index = 0; index < assets.Rotations.Length; index += 3) Score(index);
            var coarse = bestIndex;
            Score(coarse - 1); Score(coarse + 1);
            found.Add((best, new(Area.X + x0 + at.X + 24, Area.Y + y0 + at.Y + 24), assets.ArrowAngle - 5 * bestIndex));
        }
        var ranked = found.OrderByDescending(f => f.Score).ToList();
        var top = ranked.FirstOrDefault();
        var second = ranked.Skip(1).FirstOrDefault();
        detail = ranked.Count == 0 ? "没有黄色箭头候选" : $"候选 {ranked.Count}，最高 {top.Score:F2}" + (ranked.Count > 1 ? $"，第二 {second.Score:F2}" : "");
        if (ranked.Count == 0 || top.Score < MinimumScore || ranked.Count > 1 && second.Score >= RivalScore) return null;
        return (top.Point, top.Angle);
    }

    /// <summary>Upstream's GroundAnchor (NavigationRecognizer): the marker's ground point from its image centre and facing.</summary>
    public static MapPosition? GroundAnchor(NavigationMap map, Point2d center, double scale, double degrees)
    {
        const double forward = 2.9, right = -.75;
        var (sin, cos) = Math.SinCos(degrees * Math.PI / 180);
        double x = center.X - .5 + scale * (forward * sin + right * cos), y = center.Y + 2.8 + scale * (-forward * cos + right * sin);
        return x >= 0 && y >= 0 && x < map.Width && y < map.Height ? map.Position(x, y) : null;
    }

    private static Assets? Load()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "assets", "navigation", "map-player-arrow.png");
        if (!File.Exists(path)) return null;
        using var arrow = Cv2.ImDecode(File.ReadAllBytes(path), ImreadModes.Color);
        // The arrow image comes from the local client: upstream's own outline test and hull, unchanged.
        int rows = arrow.Rows, cols = arrow.Cols;
        using var outline = new Mat(rows, cols, MatType.CV_8UC1, Scalar.All(0));
        for (var y = 0; y < rows; y++)
            for (var x = 0; x < cols; x++)
            {
                var p = arrow.At<Vec3b>(y, x); int b = p.Item0, g = p.Item1, r = p.Item2;
                if (r is >= 100 and <= 220 && g is >= 65 and <= 180 && b <= 145 && r - g is >= 20 and <= 90 && g - b is >= 15 and <= 80)
                    outline.Set(y, x, (byte)255);
            }
        Cv2.FindContours(outline, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        if (contours.Length == 0) return null;
        using var hull = new Mat(outline.Size(), MatType.CV_8UC1, Scalar.All(0));
        Cv2.FillConvexPoly(hull, Cv2.ConvexHull(contours.MaxBy(c => Cv2.ContourArea(c))!), Scalar.All(255));
        if (ArrowOrientation.Read(hull) is not { } arrowAngle) return null;
        using var color = new Mat(); arrow.ConvertTo(color, MatType.CV_32FC3);
        var rotations = new CloudTemplateMatch[72];
        for (var i = 0; i < 72; i++)
        {
            using var m = Cv2.GetRotationMatrix2D(new Point2f(24, 24), i * 5, 1);
            using var t = new Mat(); using var k = new Mat();
            Cv2.WarpAffine(color, t, m, arrow.Size(), InterpolationFlags.Linear, BorderTypes.Replicate);
            Cv2.WarpAffine(hull, k, m, arrow.Size(), InterpolationFlags.Nearest);
            rotations[i] = new CloudTemplateMatch(t, k);
        }
        return new(arrowAngle, rotations);
    }
}

