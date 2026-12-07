namespace AzurAssistant.CloudGame;

/// <summary>How sharp one game frame is. <see cref="Blur"/> is the no-reference re-blur measure (Crété-Roffet et al., 2007):
/// the share of neighbour differences that survive another 9-pixel box blur (high = already soft). <see cref="Texture"/> is
/// the mean difference of pixels 8 apart (0–255), which blur hardly changes; <see cref="Luma"/> is the mean brightness.</summary>
internal readonly record struct CloudFrameMetrics(double Blur, double Texture, double Luma)
{
    /// <summary>Below this coarse difference a frame is too flat to judge (calibrated with OfflineReplay network-blur).</summary>
    public const double MinTexture = 3;
    /// <summary>Darker than this the frame is a black or nearly black screen.</summary>
    public const double MinLuma = 16;

    public bool Judgeable => Texture >= MinTexture && Luma >= MinLuma;

    public override string ToString() => Judgeable ? $"模糊度 {Blur:0.000}（细节 {Texture:0.0}）" : $"无法判断（细节 {Texture:0.0}，亮度 {Luma:0}）";
}

internal static class CloudFrameQuality
{
    private const int Radius = 4; // 9-pixel box filter
    private const int CoarseStep = 8;

    /// <summary>Measures a BGRA frame at full resolution, every <paramref name="step"/>-th row and column (an upscaled 720p
    /// stream must still look soft, so the frame is never downscaled). About 1–2 ms for 1920×1080 with step 4.</summary>
    public static CloudFrameMetrics Measure(byte[] bgra, int width, int height, int step = 4)
    {
        if (width < 2 * Radius + 2 || height < 2 * Radius + 2 || bgra.Length < width * height * 4) return new(0, 0, 0);
        var line = new int[Math.Max(width, height)];
        var sums = new int[line.Length + 1];
        long lumaSum = 0, lumaCount = 0;
        long hDiff = 0, hKept = 0, hCount = 0, coarse = 0, coarseCount = 0;
        for (var y = step / 2; y < height; y += step)
        {
            var row = y * width * 4;
            for (var x = 0; x < width; x++)
            {
                var i = row + x * 4;
                line[x] = (bgra[i] * 29 + bgra[i + 1] * 150 + bgra[i + 2] * 77) >> 8;
                lumaSum += line[x];
            }
            lumaCount += width;
            Accumulate(line, sums, width, ref hDiff, ref hKept, ref hCount, ref coarse, ref coarseCount);
        }
        long vDiff = 0, vKept = 0, vCount = 0;
        for (var x = step / 2; x < width; x += step)
        {
            for (var y = 0; y < height; y++)
            {
                var i = (y * width + x) * 4;
                line[y] = (bgra[i] * 29 + bgra[i + 1] * 150 + bgra[i + 2] * 77) >> 8;
            }
            Accumulate(line, sums, height, ref vDiff, ref vKept, ref vCount, ref coarse, ref coarseCount);
        }
        var blurH = hDiff > 0 ? (double)(hDiff - hKept) / hDiff : 1;
        var blurV = vDiff > 0 ? (double)(vDiff - vKept) / vDiff : 1;
        var texture = coarseCount > 0 ? (double)coarse / coarseCount : 0;
        return new(Math.Max(blurH, blurV), texture, lumaCount > 0 ? (double)lumaSum / lumaCount : 0);
    }

    /// <summary>One line: Σ|ΔF| and Σ max(0, |ΔF| − |ΔB|), both ×9, where B is the 9-pixel box blur of F; plus Σ|F(i) − F(i−8)|.</summary>
    private static void Accumulate(int[] line, int[] sums, int length, ref long diff, ref long kept, ref long count,
        ref long coarse, ref long coarseCount)
    {
        sums[0] = 0;
        for (var i = 0; i < length; i++) sums[i + 1] = sums[i] + line[i];
        int Box(int i)
        {
            var from = i - Radius;
            var to = i + Radius;
            if (from >= 0 && to < length) return sums[to + 1] - sums[from];
            // Edges: clamp to the line (repeat the end pixels).
            var total = 0;
            for (var k = from; k <= to; k++) total += line[Math.Clamp(k, 0, length - 1)];
            return total;
        }
        var previous = Box(0);
        for (var i = 1; i < length; i++)
        {
            var current = Box(i);
            var f = Math.Abs(line[i] - line[i - 1]) * 9;
            var b = Math.Abs(current - previous);
            diff += f;
            if (f > b) kept += f - b;
            previous = current;
        }
        count += length - 1;
        for (var i = CoarseStep; i < length; i++) coarse += Math.Abs(line[i] - line[i - CoarseStep]);
        coarseCount += length - CoarseStep;
    }
}
