using AzurAssistant.Contracts;
using AzurAssistant.Vision;
using OpenCvSharp;

namespace AzurAssistant.Features.Rhythm;

/// <summary>Colour arithmetic shared by note detection and the three page-marker checks.</summary>
internal static class RhythmColorThresholds
{
    public static readonly Scalar PinkLower = new(130, 95, 205);
    public static readonly Scalar PinkUpper = new(255, 215, 255);
    public static readonly Scalar PurpleLower = new(185, 105, 135);
    public static readonly Scalar PurpleUpper = new(255, 215, 245);
    public static readonly Scalar BlueLower = new(185, 115, 0);
    public static readonly Scalar BlueUpper = new(255, 255, 155);

    public const int PinkRedMinusBlue = 12;
    public const int PurpleBlueMinusRed = 12;
    public const int PurpleBlueMinusGreen = 25;
    public const int BlueBlueMinusRed = 65;
    public const int BlueGreenMinusRed = 30;

    public static int Count(FrameSnapshot frame, PixelRegion region, RhythmNoteColor color)
    {
        region.Validate(frame.Width, frame.Height);
        var pixels = frame.Pixels.Span;
        var count = 0;
        for (var y = region.Y; y < region.Y + region.Height; y++)
        {
            var row = y * frame.Stride;
            for (var x = region.X; x < region.X + region.Width; x++)
            {
                var offset = row + x * 4;
                if (Matches(color, pixels[offset], pixels[offset + 1], pixels[offset + 2])) count++;
            }
        }
        return count;
    }

    public readonly record struct MarkerShapeResult(bool Hit, int ColorPixels, int Area,
        int X, int Y, int Width, int Height, double CenterX, double CenterY, int WhitePixels);

    /// <summary>Largest target-colour component plus its size, position and inner white glyph.</summary>
    public static MarkerShapeResult InspectMarker(FrameSnapshot frame, PixelRegion region, RhythmNoteColor color)
    {
        region.Validate(frame.Width, frame.Height);
        var pixels = frame.Pixels.Span;
        var width = region.Width;
        var height = region.Height;
        var mask = new bool[width * height];
        var colorPixels = 0;
        for (var y = 0; y < height; y++)
        {
            var row = (region.Y + y) * frame.Stride;
            for (var x = 0; x < width; x++)
            {
                var offset = row + (region.X + x) * 4;
                if (!Matches(color, pixels[offset], pixels[offset + 1], pixels[offset + 2])) continue;
                mask[y * width + x] = true;
                colorPixels++;
            }
        }
        if (colorPixels == 0) return new(false, 0, 0, 0, 0, 0, 0, 0, 0, 0);

        var visited = new bool[mask.Length];
        var stack = new Stack<int>();
        var bestArea = 0;
        int bestLeft = 0, bestTop = 0, bestRight = 0, bestBottom = 0;
        for (var start = 0; start < mask.Length; start++)
        {
            if (!mask[start] || visited[start]) continue;
            var area = 0;
            int left = width, top = height, right = -1, bottom = -1;
            stack.Push(start);
            visited[start] = true;
            while (stack.Count > 0)
            {
                var index = stack.Pop();
                var x = index % width;
                var y = index / width;
                area++;
                if (x < left) left = x;
                if (x > right) right = x;
                if (y < top) top = y;
                if (y > bottom) bottom = y;
                if (x > 0) Visit(index - 1);
                if (x + 1 < width) Visit(index + 1);
                if (y > 0) Visit(index - width);
                if (y + 1 < height) Visit(index + width);
            }
            if (area <= bestArea) continue;
            bestArea = area;
            bestLeft = left;
            bestTop = top;
            bestRight = right;
            bestBottom = bottom;

            void Visit(int next)
            {
                if (mask[next] && !visited[next]) { visited[next] = true; stack.Push(next); }
            }
        }

        var componentWidth = bestRight - bestLeft + 1;
        var componentHeight = bestBottom - bestTop + 1;
        var centerX = region.X + (bestLeft + bestRight) / 2d;
        var centerY = region.Y + (bestTop + bestBottom) / 2d;
        var regionCenterX = region.X + region.Width / 2d;
        var regionCenterY = region.Y + region.Height / 2d;
        var aspect = componentWidth / (double)Math.Max(1, componentHeight);
        var white = 0;
        for (var y = region.Y + bestTop; y <= region.Y + bestBottom; y++)
        {
            var row = y * frame.Stride;
            for (var x = region.X + bestLeft; x <= region.X + bestRight; x++)
            {
                var offset = row + x * 4;
                if (pixels[offset] >= 225 && pixels[offset + 1] >= 225 && pixels[offset + 2] >= 225) white++;
            }
        }
        var hit = colorPixels >= 300 && bestArea >= 250
            && componentWidth is >= 24 and <= 42 && componentHeight is >= 22 and <= 42
            && aspect is >= 0.7 and <= 1.5
            && Math.Abs(centerX - regionCenterX) <= 10 && Math.Abs(centerY - regionCenterY) <= 10
            && white >= 40;
        return new(hit, colorPixels, bestArea, region.X + bestLeft, region.Y + bestTop,
            componentWidth, componentHeight, centerX, centerY, white);
    }

    private const int LegendCenterX = 1860;
    private const int LegendRadius = 14;
    private static readonly (RhythmNoteColor Color, int CenterY)[] LegendMarkers =
    [
        (RhythmNoteColor.Blue, 678),
        (RhythmNoteColor.Pink, 726),
        (RhythmNoteColor.Purple, 774)
    ];

    /// <summary>
    /// Zero-allocation HSV + white-glyph check on the three fixed right-hand legend icons in 1920×1080 space.
    /// Rejects non-rhythm frames in microseconds without invoking OpenCV template matching.
    /// </summary>
    public static bool IsLegendVisible(FrameSnapshot frame)
    {
        if (frame.Width != RhythmTiming.ReferenceWidth || frame.Height != RhythmTiming.ReferenceHeight
            || frame.Pixels.Length != checked(frame.Width * frame.Height * 4))
            return false;
        var pixels = frame.Pixels.Span;
        const int side = LegendRadius * 2;
        const int total = side * side;
        foreach (var (color, centerY) in LegendMarkers)
        {
            var x0 = LegendCenterX - LegendRadius;
            var y0 = centerY - LegendRadius;
            if (x0 < 0 || y0 < 0 || x0 + side > frame.Width || y0 + side > frame.Height)
                return false;
            var colorCount = 0;
            var whiteCount = 0;
            for (var dy = 0; dy < side; dy++)
            {
                var row = (y0 + dy) * frame.Stride;
                for (var dx = 0; dx < side; dx++)
                {
                    var offset = row + (x0 + dx) * 4;
                    var b = pixels[offset];
                    var g = pixels[offset + 1];
                    var r = pixels[offset + 2];
                    BgrToOpenCvHsv(b, g, r, out var h, out var s, out var v);
                    if (MatchesLegendHsv(color, h, s, v)) colorCount++;
                    if (s <= 45 && v >= 225) whiteCount++;
                }
            }
            if (colorCount < total * 0.30 || whiteCount < total * 0.025)
                return false;
        }
        return true;
    }

    private static bool MatchesLegendHsv(RhythmNoteColor color, int h, int s, int v)
    {
        if (s is < 45 or > 220 || v < 150) return false;
        return color switch
        {
            RhythmNoteColor.Blue => h is >= 85 and <= 112,
            RhythmNoteColor.Pink => h is >= 155 and <= 179,
            RhythmNoteColor.Purple => h is >= 113 and <= 145,
            _ => false
        };
    }

    private static void BgrToOpenCvHsv(byte b, byte g, byte r, out int h, out int s, out int v)
    {
        int max = Math.Max(r, Math.Max(g, b));
        int min = Math.Min(r, Math.Min(g, b));
        v = max;
        int diff = max - min;
        if (max == 0 || diff == 0)
        {
            s = 0;
            h = 0;
            return;
        }
        s = (255 * diff + (max >> 1)) / max;
        double hue = max == r ? 60.0 * (g - b) / diff
            : max == g ? 120.0 + 60.0 * (b - r) / diff
            : 240.0 + 60.0 * (r - g) / diff;
        if (hue < 0) hue += 360.0;
        h = (int)Math.Round(hue * 0.5);
        if (h >= 180) h = 0;
    }

    private static bool Matches(RhythmNoteColor color, int b, int g, int r) => color switch
    {
        RhythmNoteColor.Pink => b is >= 130 and <= 255 && g is >= 95 and <= 215 && r is >= 205 and <= 255
            && r - b >= PinkRedMinusBlue,
        RhythmNoteColor.Purple => b is >= 185 and <= 255 && g is >= 105 and <= 215 && r is >= 135 and <= 245
            && b - r >= PurpleBlueMinusRed && b - g >= PurpleBlueMinusGreen,
        RhythmNoteColor.Blue => b is >= 185 and <= 255 && g is >= 115 and <= 255 && r is >= 0 and <= 155
            && b - r >= BlueBlueMinusRed && g - r >= BlueGreenMinusRed,
        _ => false
    };
}
