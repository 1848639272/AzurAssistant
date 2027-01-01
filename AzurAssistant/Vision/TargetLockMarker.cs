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
            var right = y < 105 ? 1245 : y >= 920 ? 1410 : y < 520 || y > 595 ? 1650 : 1880;
            for (var x = left; x < right; x += 2)
            {
                var center = y * stride + 4 * x;
                if (!BrightCore(pixels, center)) continue;
                if (!BrightCore(pixels, center - 4) || !BrightCore(pixels, center + 4) ||
                    !BrightCore(pixels, center - stride) || !BrightCore(pixels, center + stride)) continue;

                // A thin arm is brighter than the glow on both sides. A uniformly pink surface is not a star.
                var leftArm = ArmContrast(pixels, center, -4, stride);
                if (leftArm < 34) continue;
                var rightArm = ArmContrast(pixels, center, 4, stride);
                var upperArm = ArmContrast(pixels, center, -stride, 4);
                var lowerArm = ArmContrast(pixels, center, stride, 4);
                if (rightArm < 34 || upperArm < 34 || lowerArm < 34 ||
                    leftArm + rightArm + upperArm + lowerArm < 250) continue;
                var diagonal = 6 * stride;
                var corners = Glow(pixels, center, -diagonal - 24) + Glow(pixels, center, -diagonal + 24)
                    + Glow(pixels, center, diagonal - 24) + Glow(pixels, center, diagonal + 24);
                if (corners < 3 || !HasOuterGlow(pixels, center, stride)) continue;
                // 首领槽的刻度和下方状态图标也有白色亮心和红晕。仅在槽框可见时
                // 跳过其占用的区域，继续寻找同帧中实际目标上的锁星。
                if (x is >= 646 and <= 1280 && y is >= 86 and <= 162 && EnemyHealthBars.BossGauge(frame))
                    continue;
                return new(x, y);
            }
        }
        return null;
    }

    // 树枝等场景光点也会形成白色十字。真锁星的红晕会跨越亮心外的多个象限。
    internal static bool HasOuterGlow(ReadOnlySpan<byte> pixels, int center, int stride)
    {
        int quadrants = 0;
        for (int y = -1; y <= 1; y += 2)
        for (int x = -1; x <= 1; x += 2)
        {
            int count = 0;
            foreach (var (dx, dy) in HaloOffsets)
            {
                int i = center + dy * y * stride + dx * x * 4;
                int r = pixels[i + 2], g = pixels[i + 1], b = pixels[i];
                if (r >= 110 && r - g >= 23 && r - b >= 14) count++;
            }
            if (count >= 2) quadrants++;
        }
        return quadrants >= 3;
    }

    private static readonly (int X, int Y)[] HaloOffsets = [(5, 11), (11, 5), (9, 9), (10, 12), (12, 10)];

    internal static bool Nearby(ClientPoint first, ClientPoint second) =>
        Math.Abs(first.X - second.X) <= 85 && Math.Abs(first.Y - second.Y) <= 85;

    private static int ArmContrast(ReadOnlySpan<byte> pixels, int center, int step, int cross)
    {
        var tip = center + 7 * step;
        var peak = Math.Max(pixels[tip + 1], Math.Max(pixels[tip - cross + 1], pixels[tip + cross + 1]));
        var side = Math.Max(pixels[tip - 4 * cross + 1], pixels[tip + 4 * cross + 1]);
        return peak - side;
    }

    private static bool BrightCore(ReadOnlySpan<byte> pixels, int i) =>
        pixels[i + 2] >= 195 && pixels[i + 1] >= 190 && pixels[i] >= 190 && pixels[i + 2] - pixels[i + 1] <= 22;

    private static int Glow(ReadOnlySpan<byte> pixels, int center, int offset)
    {
        var i = center + offset;
        var red = pixels[i + 2];
        return red >= 110 && red - pixels[i + 1] >= 23 && red - pixels[i] >= 14 &&
            pixels[center + 1] - pixels[i + 1] >= 50 ? 1 : 0;
    }
}
