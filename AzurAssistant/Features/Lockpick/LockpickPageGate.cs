using AzurAssistant.Contracts;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.Lockpick;

/// <summary>
/// Two-stage page gate for 宝箱开锁:
/// 1) Microsecond pixel probe (QuickCheck) verifying title, prompt text, and track bottom diamond.
/// 2) Strict 3-template match (title, prompt, track bottom ornament).
/// </summary>
public sealed class LockpickPageGate(TemplateCatalog templates) : ILockpickPageGate
{
    private static readonly string[] RequiredTemplates =
    [
        "lockpick-title",
        "lockpick-prompt",
        "lockpick-track-bottom"
    ];

    public static LockpickQuickCheckEvidence InspectQuickCheck(FrameSnapshot frame)
    {
        if (frame.Width != LockpickLayout.ReferenceWidth || frame.Height != LockpickLayout.ReferenceHeight)
            return new(false, false, 0, 0, 0);

        var pixels = frame.Pixels.Span;
        var stride = frame.Stride;

        var titleWhite = NeutralWhiteRatio(pixels, stride, 88, 196, 33, 58, step: 2, minChannel: 210);
        var promptWhite = NeutralWhiteRatio(pixels, stride, 920, 1036, 108, 132, step: 2, minChannel: 210);

        int bottomDiamondCount = 0;
        for (var y = 840; y < 866; y++)
        {
            var row = y * stride;
            for (var x = 1320; x < 1330; x++)
            {
                var i = row + x * 4;
                int b = pixels[i], g = pixels[i + 1], r = pixels[i + 2];
                if (b > 200 && g > 200 && r > 200) bottomDiamondCount++;
            }
        }

        var passed = titleWhite is >= 0.08 and <= 0.85
            && promptWhite is >= 0.10 and <= 0.75
            && bottomDiamondCount is >= 10 and <= 200;
        return new(passed, true, Math.Round(titleWhite, 4), Math.Round(promptWhite, 4), bottomDiamondCount);
    }

    public bool QuickCheck(FrameSnapshot frame) => InspectQuickCheck(frame).Passed;

    public bool IsLockpickPage(FrameSnapshot frame)
    {
        if (!QuickCheck(frame)) return false;
        foreach (var id in RequiredTemplates)
            if (templates.Match(frame, id) is null) return false;
        return true;
    }

    public bool IsActiveFast(FrameSnapshot frame) => QuickCheck(frame);

    public LockpickPageEvidence Inspect(FrameSnapshot frame)
    {
        var quick = InspectQuickCheck(frame);
        if (!quick.ValidDimensions) return new(false, quick, []);
        var results = new List<LockpickTemplateEvidence>(RequiredTemplates.Length);
        var allHit = quick.Passed;
        foreach (var id in RequiredTemplates)
        {
            var hit = templates.Match(frame, id, out var score) is not null;
            allHit &= hit;
            results.Add(new(id, Math.Round(score, 4), hit));
        }
        return new(allHit, quick, results);
    }

    private static double NeutralWhiteRatio(ReadOnlySpan<byte> pixels, int stride,
        int xStart, int xEnd, int yStart, int yEnd, int step, int minChannel)
    {
        int hits = 0, total = 0;
        for (var y = yStart; y < yEnd; y += step)
        {
            var row = y * stride;
            for (var x = xStart; x < xEnd; x += step)
            {
                var i = row + x * 4;
                int b = pixels[i], g = pixels[i + 1], r = pixels[i + 2];
                var min = Math.Min(b, Math.Min(g, r));
                var max = Math.Max(b, Math.Max(g, r));
                if (min > minChannel && max - min <= 35) hits++;
                total++;
            }
        }
        return (double)hits / Math.Max(1, total);
    }
}
