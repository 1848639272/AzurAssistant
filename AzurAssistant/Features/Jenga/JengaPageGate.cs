using AzurAssistant.Contracts;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.Jenga;

/// <summary>
/// Two-stage page gate for 祖赞卡之梯:
/// 1) Microsecond pixel probe (QuickCheck) verifying the bottom-left golden/white star and top-left badge.
/// 2) Template verification of the top-right counter divider (language-independent, visible even on retry/flip)
///    paired with the title template (with a high-confidence divider fallback for localized clients).
/// </summary>
public sealed class JengaPageGate(TemplateCatalog templates) : IJengaPageGate
{
    private const string TitleTemplateId = "jenga-title";
    private const string CounterDividerTemplateId = "jenga-counter-divider";
    private const double LocalizedDividerFallbackThreshold = 0.94;

    public static JengaQuickCheckEvidence InspectQuickCheck(FrameSnapshot frame)
    {
        if (frame.Width != JengaLayout.ReferenceWidth || frame.Height != JengaLayout.ReferenceHeight)
            return new(false, false, 0, 0, 0);

        var pixels = frame.Pixels.Span;
        var stride = frame.Stride;

        MeasureStarRatios(pixels, stride, JengaLayout.StarRegion, out var goldRatio, out var whiteRatio);
        var titleWhite = NeutralWhiteRatio(pixels, stride, JengaLayout.TitleQuickRegion, step: 2, minChannel: 190);

        var passed = goldRatio >= 0.18
            && whiteRatio >= 0.025
            && titleWhite is >= 0.04 and <= 0.85;
        return new(passed, true, Math.Round(goldRatio, 4), Math.Round(whiteRatio, 4), Math.Round(titleWhite, 4));
    }

    public bool QuickCheck(FrameSnapshot frame) => InspectQuickCheck(frame).Passed;

    public bool IsJengaPage(FrameSnapshot frame)
    {
        if (!QuickCheck(frame)) return false;
        var dividerHit = templates.Match(frame, CounterDividerTemplateId, out var dividerScore) is not null;
        if (!dividerHit) return false;
        var titleHit = templates.Match(frame, TitleTemplateId) is not null;
        return titleHit || dividerScore >= LocalizedDividerFallbackThreshold;
    }

    public bool IsActiveFast(FrameSnapshot frame) => QuickCheck(frame);

    public JengaPageEvidence Inspect(FrameSnapshot frame)
    {
        var quick = InspectQuickCheck(frame);
        if (!quick.ValidDimensions) return new(false, quick, []);

        var dividerHit = templates.Match(frame, CounterDividerTemplateId, out var dividerScore) is not null;
        var titleHit = templates.Match(frame, TitleTemplateId, out var titleScore) is not null;
        var pageHit = quick.Passed && dividerHit && (titleHit || dividerScore >= LocalizedDividerFallbackThreshold);

        return new(pageHit, quick,
        [
            new(CounterDividerTemplateId, Math.Round(dividerScore, 4), dividerHit),
            new(TitleTemplateId, Math.Round(titleScore, 4), titleHit)
        ]);
    }

    private static void MeasureStarRatios(ReadOnlySpan<byte> pixels, int stride, PixelRegion region,
        out double goldRatio, out double whiteRatio)
    {
        int gold = 0, white = 0, total = 0;
        var yEnd = region.Y + region.Height;
        var xEnd = region.X + region.Width;
        for (var y = region.Y; y < yEnd; y += 2)
        {
            var row = y * stride;
            for (var x = region.X; x < xEnd; x += 2)
            {
                var i = row + x * 4;
                int b = pixels[i], g = pixels[i + 1], r = pixels[i + 2];
                RgbToOpenCvHsv(r, g, b, out var h, out var s, out var v);
                if (h is >= 15 and <= 42 && s >= 100 && v >= 180) gold++;
                if (s <= 85 && v >= 215) white++;
                total++;
            }
        }
        goldRatio = (double)gold / Math.Max(1, total);
        whiteRatio = (double)white / Math.Max(1, total);
    }

    private static double NeutralWhiteRatio(ReadOnlySpan<byte> pixels, int stride, PixelRegion region,
        int step, int minChannel)
    {
        int hits = 0, total = 0;
        var yEnd = region.Y + region.Height;
        var xEnd = region.X + region.Width;
        for (var y = region.Y; y < yEnd; y += step)
        {
            var row = y * stride;
            for (var x = region.X; x < xEnd; x += step)
            {
                var i = row + x * 4;
                int b = pixels[i], g = pixels[i + 1], r = pixels[i + 2];
                var min = Math.Min(b, Math.Min(g, r));
                var max = Math.Max(b, Math.Max(g, r));
                if (min > minChannel && max - min <= 45) hits++;
                total++;
            }
        }
        return (double)hits / Math.Max(1, total);
    }

    internal static void RgbToOpenCvHsv(int r, int g, int b, out int h, out int s, out int v)
    {
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var delta = max - min;
        v = max;
        s = max == 0 ? 0 : delta * 255 / max;
        if (delta == 0) { h = 0; return; }
        double hue;
        if (max == r) hue = 60.0 * (((g - b) / (double)delta) % 6.0);
        else if (max == g) hue = 60.0 * ((b - r) / (double)delta + 2.0);
        else hue = 60.0 * ((r - g) / (double)delta + 4.0);
        if (hue < 0) hue += 360.0;
        h = (int)Math.Round(hue * 0.5);
    }
}
