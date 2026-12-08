using AzurAssistant.Contracts;

namespace AzurAssistant.Features.Lockpick;

/// <summary>
/// Scans the vertical lockpicking track on a 1920×1080 BGRA32 frame to locate the moving key shaft
/// and all remaining target white bars, including bars partially occluded by the key.
/// </summary>
public sealed class LockpickRecognizer : ILockpickRecognizer
{
    private const int KeyWindowRows = 9;
    private const double KeyPeakThreshold = 195.0;
    private const double KeyExpandThreshold = 190.0;
    private const double KeyCentroidBaseline = 170.0;

    private const double BarContrastThreshold = 45.0;
    private const double BarMinLuminance = 150.0;

    public LockpickObservation Observe(FrameSnapshot frame)
    {
        if (frame.Width != LockpickLayout.ReferenceWidth || frame.Height != LockpickLayout.ReferenceHeight)
            return new(null, 0, 0, []);

        var pixels = frame.Pixels.Span;
        var stride = frame.Stride;

        const int keyCount = LockpickLayout.KeyScanBottomY - LockpickLayout.KeyScanTopY + 1;
        Span<double> keyScores = stackalloc double[keyCount];
        Span<double> mlR = stackalloc double[keyCount];
        Span<double> mlG = stackalloc double[keyCount];
        Span<double> mlB = stackalloc double[keyCount];
        Span<double> mrR = stackalloc double[keyCount];
        Span<double> mrG = stackalloc double[keyCount];
        Span<double> mrB = stackalloc double[keyCount];
        Span<double> coreR = stackalloc double[keyCount];
        Span<double> coreG = stackalloc double[keyCount];
        Span<double> coreB = stackalloc double[keyCount];

        for (var idx = 0; idx < keyCount; idx++)
        {
            var y = LockpickLayout.KeyScanTopY + idx;
            var row = y * stride;

            AverageRgb(pixels, row, LockpickLayout.MarginLeftStartX, LockpickLayout.MarginLeftEndX,
                out mlB[idx], out mlG[idx], out mlR[idx]);
            AverageRgb(pixels, row, LockpickLayout.MarginRightStartX, LockpickLayout.MarginRightEndX,
                out mrB[idx], out mrG[idx], out mrR[idx]);
            AverageRgb(pixels, row, LockpickLayout.CoreStartX, LockpickLayout.CoreEndX,
                out coreB[idx], out coreG[idx], out coreR[idx]);
            AverageRgb(pixels, row, LockpickLayout.KeyRightStartX, LockpickLayout.KeyRightEndX,
                out var rightB, out var rightG, out var rightR);

            var shaftB = (mlB[idx] + mrB[idx] + coreB[idx]) / 3.0;
            var shaftG = (mlG[idx] + mrG[idx] + coreG[idx]) / 3.0;
            var shaftR = (mlR[idx] + mrR[idx] + coreR[idx]) / 3.0;
            var shaftMin = Math.Min(shaftB, Math.Min(shaftG, shaftR));
            var shaftMax = Math.Max(shaftB, Math.Max(shaftG, shaftR));

            if (shaftMax - shaftMin > 35.0)
            {
                keyScores[idx] = 0;
                continue;
            }

            var mlLum = (mlB[idx] + mlG[idx] + mlR[idx]) / 3.0;
            var mrLum = (mrB[idx] + mrG[idx] + mrR[idx]) / 3.0;
            var coreLum = (coreB[idx] + coreG[idx] + coreR[idx]) / 3.0;
            var rightLum = (rightB + rightG + rightR) / 3.0;
            keyScores[idx] = Math.Min(Math.Min(mlLum, mrLum), Math.Min(coreLum, rightLum));
        }

        var winCount = keyCount - KeyWindowRows + 1;
        Span<double> winAvgs = stackalloc double[winCount];
        double windowSum = 0;
        for (var i = 0; i < KeyWindowRows; i++) windowSum += keyScores[i];
        winAvgs[0] = windowSum / KeyWindowRows;
        var bestWinIdx = 0;
        var bestWinVal = winAvgs[0];
        for (var i = 1; i < winCount; i++)
        {
            windowSum += keyScores[i + KeyWindowRows - 1] - keyScores[i - 1];
            var avg = windowSum / KeyWindowRows;
            winAvgs[i] = avg;
            if (avg > bestWinVal)
            {
                bestWinVal = avg;
                bestWinIdx = i;
            }
        }

        double? keyY = null;
        var peakCenterY = LockpickLayout.KeyScanTopY + bestWinIdx + KeyWindowRows / 2;
        if (bestWinVal >= KeyPeakThreshold)
        {
            var peakIdx = peakCenterY - LockpickLayout.KeyScanTopY;
            var lo = peakIdx;
            while (lo > 0 && keyScores[lo - 1] >= KeyExpandThreshold) lo--;
            var hi = peakIdx;
            while (hi + 1 < keyCount && keyScores[hi + 1] >= KeyExpandThreshold) hi++;

            double weightedSum = 0;
            double totalWeight = 0;
            for (var i = lo; i <= hi; i++)
            {
                var w = Math.Max(1.0, keyScores[i] - KeyCentroidBaseline);
                weightedSum += (LockpickLayout.KeyScanTopY + i) * w;
                totalWeight += w;
            }
            if (totalWeight > 0) keyY = weightedSum / totalWeight;
        }

        double runnerUp = 0;
        for (var i = 0; i < winCount; i++)
        {
            var centerY = LockpickLayout.KeyScanTopY + i + KeyWindowRows / 2;
            if (keyY is null || Math.Abs(centerY - keyY.Value) > 25.0)
                if (winAvgs[i] > runnerUp) runnerUp = winAvgs[i];
        }

        var rawSegments = new List<LockpickTargetBar>();
        var segStart = -1;
        var segEnd = -1;
        for (var y = LockpickLayout.TrackTopY; y <= LockpickLayout.TrackBottomY; y++)
        {
            var idx = y - LockpickLayout.KeyScanTopY;
            var cb = coreB[idx];
            var cg = coreG[idx];
            var cr = coreR[idx];
            var coreLum = (cb + cg + cr) / 3.0;
            var marginLum = ((mlB[idx] + mlG[idx] + mlR[idx]) + (mrB[idx] + mrG[idx] + mrR[idx])) / 6.0;
            var diffLum = coreLum - marginLum;
            var cMin = Math.Min(cb, Math.Min(cg, cr));
            var cMax = Math.Max(cb, Math.Max(cg, cr));

            var isBarRow = diffLum >= BarContrastThreshold
                && coreLum >= BarMinLuminance
                && cb >= cr - 10.0
                && cMax - cMin <= 65.0;

            if (!isBarRow) continue;

            if (segStart < 0)
            {
                segStart = y;
                segEnd = y;
            }
            else if (y <= segEnd + 2)
            {
                segEnd = y;
            }
            else
            {
                rawSegments.Add(new(segStart, segEnd));
                segStart = y;
                segEnd = y;
            }
        }
        if (segStart >= 0) rawSegments.Add(new(segStart, segEnd));

        var merged = new List<LockpickTargetBar>(rawSegments.Count);
        foreach (var seg in rawSegments)
        {
            if (merged.Count > 0 && keyY is { } ky)
            {
                var prev = merged[^1];
                var gap = seg.Top - prev.Bottom - 1;
                if (gap <= 20 && prev.Bottom <= ky + 12.0 && seg.Top >= ky - 12.0)
                {
                    merged[^1] = new(prev.Top, seg.Bottom);
                    continue;
                }
            }
            merged.Add(seg);
        }

        var bars = new List<LockpickTargetBar>(merged.Count);
        foreach (var seg in merged)
        {
            var nearKey = keyY is { } ky && (Math.Abs(seg.Top - ky) <= 18.0 || Math.Abs(seg.Bottom - ky) <= 18.0);
            if (seg.Height >= 12 || (nearKey && seg.Height >= 5))
                bars.Add(seg);
        }

        return new(keyY, Math.Round(bestWinVal, 2), Math.Round(runnerUp, 2), bars);
    }

    private static void AverageRgb(ReadOnlySpan<byte> pixels, int rowOffset, int xStart, int xEnd,
        out double meanB, out double meanG, out double meanR)
    {
        var count = xEnd - xStart;
        int sumB = 0, sumG = 0, sumR = 0;
        var offset = rowOffset + xStart * 4;
        for (var x = 0; x < count; x++, offset += 4)
        {
            sumB += pixels[offset];
            sumG += pixels[offset + 1];
            sumR += pixels[offset + 2];
        }
        meanB = (double)sumB / count;
        meanG = (double)sumG / count;
        meanR = (double)sumR / count;
    }
}
