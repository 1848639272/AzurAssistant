using AzurAssistant.Contracts;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.Rhythm;

internal sealed record RhythmBadgeEvidence(string Id, double Score, bool Hit);
internal sealed record RhythmRowEvidence(string MarkerId, string Color, double MarkerScore,
    bool PrimaryMarkerHit, bool FallbackShapeHit, bool MarkerHit, bool BadgeHit, bool RowHit,
    RhythmColorThresholds.MarkerShapeResult Shape, IReadOnlyList<RhythmBadgeEvidence> Badges);
internal sealed record RhythmPageEvidence(bool PageHit, bool PauseHit, double PauseScore,
    double PrimaryThreshold, double FallbackThreshold, int MinimumShapePixels,
    IReadOnlyList<RhythmRowEvidence> Rows);

/// <summary>
/// Strict page gate: the top-right pause button and all three labelled rows must match.
/// A row needs either the primary template, or the fallback template plus colour/shape validation,
/// and its A/D key badge templates must also hit.
/// </summary>
public sealed class RhythmPageGate(TemplateCatalog templates)
{
    private sealed record RowDefinition(string MarkerId, RhythmNoteColor Color, string[] BadgeIds);
    private const double PrimaryThreshold = 0.85;
    private const double FallbackThreshold = 0.80;
    private const int MinimumShapePixels = 300;

    private static readonly RowDefinition[] Rows =
    [
        new("rhythm-marker-blue", RhythmNoteColor.Blue, ["rhythm-badge-a-blue"]),
        new("rhythm-marker-pink", RhythmNoteColor.Pink, ["rhythm-badge-d-pink"]),
        new("rhythm-marker-purple", RhythmNoteColor.Purple, ["rhythm-badge-a-purple", "rhythm-badge-d-purple"])
    ];

    public bool QuickCheck(FrameSnapshot frame) => RhythmColorThresholds.IsLegendVisible(frame);

    public bool IsRhythmPage(FrameSnapshot frame) => QuickCheck(frame) && Evaluate(frame, null, out _, out _);

    /// <summary>Fast active check while already inside the rhythm interface.</summary>
    internal bool IsActiveFast(FrameSnapshot frame) => QuickCheck(frame);

    internal RhythmPageEvidence Inspect(FrameSnapshot frame)
    {
        var rows = new List<RhythmRowEvidence>();
        var page = Evaluate(frame, rows, out var pauseHit, out var pauseScore);
        return new(page, pauseHit, pauseScore, PrimaryThreshold, FallbackThreshold, MinimumShapePixels, rows);
    }

    private bool Evaluate(FrameSnapshot frame, List<RhythmRowEvidence>? diagnostics,
        out bool pauseHit, out double pauseScore)
    {
        pauseHit = false;
        pauseScore = 0;
        if (frame.Width != RhythmTiming.ReferenceWidth || frame.Height != RhythmTiming.ReferenceHeight) return false;
        pauseHit = templates.Match(frame, "rhythm-pause", out pauseScore) is not null;
        var page = pauseHit;
        foreach (var row in Rows)
        {
            var primaryMatch = templates.Match(frame, row.MarkerId, out var markerScore);
            var primaryHit = primaryMatch is not null;
            var shape = RhythmColorThresholds.InspectMarker(frame, templates.SearchRegion(row.MarkerId), row.Color);
            var markerHit = primaryHit || markerScore >= FallbackThreshold && shape.Hit;
            var badgeHit = true;
            List<RhythmBadgeEvidence>? badges = diagnostics is null ? null : [];
            foreach (var badgeId in row.BadgeIds)
            {
                var badgeMatch = templates.Match(frame, badgeId, out var badgeScore);
                var hit = badgeMatch is not null;
                badgeHit &= hit;
                badges?.Add(new(badgeId, badgeScore, hit));
            }
            var rowHit = markerHit && badgeHit;
            page &= rowHit;
            diagnostics?.Add(new(row.MarkerId, row.Color.ToString(), markerScore, primaryHit, shape.Hit,
                markerHit, badgeHit, rowHit, shape, badges ?? []));
        }
        return page;
    }
}
