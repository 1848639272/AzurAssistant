using System.IO;
using AzurAssistant.Contracts;
using OpenCvSharp;

namespace AzurAssistant.CloudGame;

/// <summary>Cloud mode only: the character's facing from the minimap arrow on the video stream. Upstream fits a solid
/// silhouette to strictly orange pixels, but on the stream the 15-pixel arrow is soft and pale and rarely passes. Here the
/// colour picture is compared with a template averaged from real stream arrows (assets/cloud/minimap-arrow.png), turned
/// in 3° steps; the best rotation is the heading. A reading needs a score ≥ 0.45 and a margin ≥ 0.10 over every rotation
/// more than 45° away; otherwise there is no reading and upstream waits and falls back as before.</summary>
internal static class CloudFacingReader
{
    private const int Size = 41, Half = 20, Search = 4, Steps = 120, StepDegrees = 3;
    internal const double MinimumScore = .45, MinimumMargin = .10;
    private static readonly Lazy<CloudTemplateMatch[]?> Rotations = new(Load);

    /// <summary>North-clockwise degrees in the picture (minimap north up), or null when the arrow cannot be read.</summary>
    public static double? Read(FrameSnapshot frame, ClientPoint center, out string detail)
    {
        detail = "";
        var rotations = Rotations.Value;
        if (rotations is null) { detail = "缺少箭头模板"; return null; }
        var side = Size + 2 * Search;
        int left = center.X - Half - Search, top = center.Y - Half - Search;
        if (left < 0 || top < 0 || left + side > frame.Width || top + side > frame.Height) { detail = "区域越界"; return null; }
        var area = CloudTemplateMatch.Window(frame, left, top, side, side);
        var scores = new double[Steps];
        var shifts = new Point[Steps];
        for (var i = 0; i < Steps; i++)
        {
            var (score, x, y) = rotations[i].Best(area, side, side);
            scores[i] = score;
            shifts[i] = new(x - Search, y - Search);
        }
        var best = Array.IndexOf(scores, scores.Max());
        var other = scores.Where((_, i) => Math.Min(Math.Abs(i - best), Steps - Math.Abs(i - best)) > 45 / StepDegrees).Max();
        var margin = scores[best] - other;
        double left1 = scores[(best + Steps - 1) % Steps], right1 = scores[(best + 1) % Steps], mid = scores[best];
        var denominator = left1 - 2 * mid + right1;
        var offset = Math.Abs(denominator) < 1e-9 ? 0 : Math.Clamp(.5 * (left1 - right1) / denominator, -.5, .5);
        var heading = ((best + offset) * StepDegrees % 360 + 360) % 360;
        var shift = shifts[best];
        detail = $"得分 {scores[best]:F2}，差距 {margin:F2}，偏移 ({shift.X},{shift.Y})";
        if (scores[best] < MinimumScore || margin < MinimumMargin) { detail = $"箭头不确定（{heading:0}°，{detail}）"; return null; }
        if (Math.Abs(shift.X) >= Search || Math.Abs(shift.Y) >= Search) { detail = $"箭头不在小地图中心（{detail}）"; return null; }
        return heading;
    }

    /// <summary>The north-up template turned to every 3°, with the mask of the arrow body and outline.</summary>
    private static CloudTemplateMatch[]? Load()
    {
        var path = Path.Combine(CloudGameOptions.AssetDirectory, "minimap-arrow.png");
        if (!File.Exists(path)) return null;
        using var image = Cv2.ImDecode(File.ReadAllBytes(path), ImreadModes.Color);
        if (image.Width != Size || image.Height != Size) return null;
        using var template = new Mat(); image.ConvertTo(template, MatType.CV_32FC3);
        // Mask: bright orange-yellow body (R ≥ 170, R − B ≥ 60), widened by 2 px to take in its dark outline and mark.
        using var mask = new Mat(Size, Size, MatType.CV_8UC1, Scalar.All(0));
        for (var y = 0; y < Size; y++)
            for (var x = 0; x < Size; x++)
            {
                var p = image.At<Vec3b>(y, x);
                if (p.Item2 >= 170 && p.Item2 - p.Item0 >= 60) mask.Set(y, x, (byte)255);
            }
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(5, 5));
        Cv2.Dilate(mask, mask, kernel);
        var rotations = new CloudTemplateMatch[Steps];
        for (var i = 0; i < Steps; i++)
        {
            // A negative angle turns the picture clockwise: the north-up arrow then points at i·3° (north-clockwise).
            using var m = Cv2.GetRotationMatrix2D(new Point2f(Half, Half), -i * StepDegrees, 1);
            using var t = new Mat(); using var k = new Mat();
            Cv2.WarpAffine(template, t, m, new Size(Size, Size), InterpolationFlags.Linear, BorderTypes.Replicate);
            Cv2.WarpAffine(mask, k, m, new Size(Size, Size), InterpolationFlags.Nearest);
            rotations[i] = new CloudTemplateMatch(t, k);
        }
        return rotations;
    }
}
