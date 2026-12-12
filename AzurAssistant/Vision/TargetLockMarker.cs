using AzurAssistant.Contracts;

namespace AzurAssistant.Vision;

/// <summary>Reads the lock reticle's white star and surrounding red glow in the normalized viewport.</summary>
internal static class TargetLockMarker
{
    public static ClientPoint? Find(FrameSnapshot frame)
    {
        if (frame.Width != 1920 || frame.Height != 1080) return null;
        var pixels = frame.Pixels.Span;
        var stride = frame.Stride;
        // The reticle moves with the target. Skip fixed HUD regions, including party and interaction controls.
        for (var y = 30; y < 985; y += 2)
        {
            var left = y < 425 ? 270 : 28;
            var right = y < 105 ? 1245 : y < 520 || y > 595 ? 1650 : 1880;
            for (var x = left; x < right; x += 2)
            {
                var center = y * stride + 4 * x;
                if (!BrightCore(pixels, center) || !White(pixels, center - 8) || !White(pixels, center + 8) ||
                    !White(pixels, center - 2 * stride) || !White(pixels, center + 2 * stride)) continue;
                // The horizontal and vertical points reach much farther than the white core's corners.
                if (!Axis(pixels, center, 4, stride) || !Axis(pixels, center, stride, 4)) continue;
                var diagonal = 8 * stride;
                var corners = Mark(pixels, center - diagonal - 32) + Mark(pixels, center - diagonal + 32)
                    + Mark(pixels, center + diagonal - 32) + Mark(pixels, center + diagonal + 32);
                if (corners < 3) continue;
                // The four narrow tips are surrounded by red, including beside the thin vertical arm.
                if (Mark(pixels, center + 7 * stride - 20) + Mark(pixels, center + 7 * stride + 20) +
                    Mark(pixels, center - 7 * stride - 20) + Mark(pixels, center - 7 * stride + 20) < 3) continue;
                return new(x, y);
            }
        }
        return null;
    }

    private static bool Axis(ReadOnlySpan<byte> pixels, int center, int step, int perpendicular)
        => Tip(pixels, center, step, perpendicular) && Tip(pixels, center, -step, perpendicular);

    private static bool Tip(ReadOnlySpan<byte> pixels, int center, int step, int perpendicular)
    {
        if (!Glow(pixels, center + 12 * step) && !Glow(pixels, center + 10 * step)) return false;
        for (var distance = 5; distance <= 6; distance++)
        {
            var sample = center + distance * step;
            if (White(pixels, sample) || White(pixels, sample - perpendicular) || White(pixels, sample + perpendicular))
                return true;
        }
        return false;
    }

    private static int Mark(ReadOnlySpan<byte> pixels, int i) => Glow(pixels, i) ? 1 : 0;

    private static bool White(ReadOnlySpan<byte> pixels, int i) =>
        pixels[i + 2] >= 211 && pixels[i + 1] >= 182 && pixels[i] >= 185;

    private static bool BrightCore(ReadOnlySpan<byte> pixels, int i)
        => pixels[i + 2] >= 235 && pixels[i + 1] >= 223 && pixels[i] >= 220;

    private static bool Glow(ReadOnlySpan<byte> pixels, int i)
        => pixels[i + 2] >= 115 && pixels[i + 2] - pixels[i + 1] >= 29 && pixels[i + 2] - pixels[i] >= 22;
}
