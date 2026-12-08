using AzurAssistant.Contracts;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.LinkGame;

public sealed record LinkGameQuickCheckEvidence(bool Passed, bool ValidDimensions, double TealRatio, double WoodRatio, double TitleWhiteRatio);
public sealed record LinkGameTemplateEvidence(string Id, double Score, bool Hit);
public sealed record LinkGamePageEvidence(bool PageHit, LinkGameQuickCheckEvidence QuickCheck, IReadOnlyList<LinkGameTemplateEvidence> Templates);

/// <summary>
/// Two-stage page gate for 奇波好伙伴 (Lianliankan):
/// 1) Microsecond color probe (QuickCheck) independent of the top timer bar color.
/// 2) Strict 4-template match (title, reset button, wooden board bottom notch, remaining label).
/// </summary>
public sealed class LinkGamePageGate(TemplateCatalog templates)
{
    private static readonly string[] RequiredTemplates =
    [
        "linkgame-title",
        "linkgame-reset",
        "linkgame-board-bottom",
        "linkgame-remaining-label"
    ];

    /// <summary>
    /// Rejects non-linkgame frames in microseconds without calling OpenCV.
    /// Deliberately avoids the top timer bar because its color changes as remaining time drops.
    /// </summary>
    public static bool QuickCheck(FrameSnapshot frame) => InspectQuickCheck(frame).Passed;

    public static LinkGameQuickCheckEvidence InspectQuickCheck(FrameSnapshot frame)
    {
        if (frame.Width != LinkGameLayout.ReferenceWidth || frame.Height != LinkGameLayout.ReferenceHeight)
            return new(false, false, 0, 0, 0);

        var pixels = frame.Pixels.Span;
        var stride = frame.Stride;

        // 1. Right-side teal circular reset button (x: 1535..1615, y: 490..580).
        int tealHits = 0, tealTotal = 0;
        for (var y = 490; y < 580; y += 3)
        {
            var row = y * stride;
            for (var x = 1535; x < 1615; x += 3)
            {
                var i = row + x * 4;
                int b = pixels[i], g = pixels[i + 1], r = pixels[i + 2];
                if (g > 140 && b > 120 && g - r > 35) tealHits++;
                tealTotal++;
            }
        }
        var tealRatio = (double)tealHits / Math.Max(1, tealTotal);

        // 2. Wooden board bottom frame bar (x: 600..900, y: 910..935).
        int woodHits = 0, woodTotal = 0;
        for (var y = 910; y < 935; y += 4)
        {
            var row = y * stride;
            for (var x = 600; x < 900; x += 6)
            {
                var i = row + x * 4;
                int b = pixels[i], g = pixels[i + 1], r = pixels[i + 2];
                if (r is >= 150 and <= 210 && g is >= 125 and <= 185 && b is >= 80 and <= 135 && r > g && g > b)
                    woodHits++;
                woodTotal++;
            }
        }
        var woodRatio = (double)woodHits / Math.Max(1, woodTotal);

        // 3. Top-left white title & icon region ("奇波好伙伴", x: 50..222, y: 28..62).
        int whiteHits = 0, whiteTotal = 0;
        for (var y = 28; y < 62; y += 2)
        {
            var row = y * stride;
            for (var x = 50; x < 222; x += 2)
            {
                var i = row + x * 4;
                int b = pixels[i], g = pixels[i + 1], r = pixels[i + 2];
                if (r > 225 && g > 225 && b > 220) whiteHits++;
                whiteTotal++;
            }
        }
        var whiteRatio = (double)whiteHits / Math.Max(1, whiteTotal);
        var passed = tealRatio >= 0.45 && woodRatio >= 0.70 && whiteRatio is >= 0.12 and <= 0.48;
        return new(passed, true, Math.Round(tealRatio, 4), Math.Round(woodRatio, 4), Math.Round(whiteRatio, 4));
    }

    /// <summary>Full entry gate requiring QuickCheck plus all 4 UI anchors.</summary>
    public bool IsLinkGamePage(FrameSnapshot frame)
    {
        if (!QuickCheck(frame)) return false;
        foreach (var id in RequiredTemplates)
            if (templates.Match(frame, id) is null) return false;
        return true;
    }

    /// <summary>Inspects both QuickCheck metrics and every template match score for debug diagnostics.</summary>
    public LinkGamePageEvidence Inspect(FrameSnapshot frame)
    {
        var quick = InspectQuickCheck(frame);
        if (!quick.ValidDimensions) return new(false, quick, []);
        var results = new List<LinkGameTemplateEvidence>(RequiredTemplates.Length);
        var allHit = quick.Passed;
        foreach (var id in RequiredTemplates)
        {
            var hit = templates.Match(frame, id, out var score) is not null;
            allHit &= hit;
            results.Add(new(id, Math.Round(score, 4), hit));
        }
        return new(allHit, quick, results);
    }

    /// <summary>Fast active check while already inside the link game.</summary>
    public bool IsActiveFast(FrameSnapshot frame) => QuickCheck(frame);
}
