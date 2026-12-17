using AzurAssistant.Contracts;
using AzurAssistant.Vision;

namespace AzurAssistant.Game.Navigation;

// Measurements are relative to an independent registration. Only the movement reader can accept them.
internal readonly record struct TerrainSample(string Reason, int Support = 0, MapPosition? Estimate = null,
    long? AnchorId = null, double? AgeMs = null);

internal sealed class TerrainComparison(ClientPoint center, IReadOnlyList<NavigationMap> maps)
{
    private const double ComparisonTolerance = 2.2;
    private sealed record Anchor(long Id, TimeSpan Time, MapPosition Origin, MapImageMatch Transform,
        TerrainPatchTracker.Reference Reference, NavigationMap Map);

    private Anchor? _anchor;
    internal MapImageMatch? Basis => _anchor?.Transform;

    internal static bool UsableForMovement(MapPosition point, MapPosition goal, double arrivalRadius) =>
        point.SameMap(goal) && Math.Abs(point.DistanceTo(goal) - arrivalRadius) > ComparisonTolerance;
    private FrameSnapshot? _previous;
    private byte[]? _lastGray;
    private byte[]? _gray;

    internal void Reset()
    {
        _anchor = null;
        _previous = null;
        _gray = _lastGray = null;
    }

    // Capture IDs and timestamps alone cannot prove that a remote video advanced.
    internal TerrainSample Measure(FrameSnapshot frame, bool worldVisible, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _gray = null;
        if (!worldVisible)
        {
            Reset();
            return new("no_hud");
        }
        if (_previous is { } last)
        {
            if (!frame.SameViewport(last))
            {
                Reset();
                return new("viewport");
            }
            if (frame.Id <= last.Id || frame.SystemTimestamp <= last.SystemTimestamp)
            {
                _anchor = null;
                return new("repeat");
            }
        }

        _previous = frame with { Pixels = default, DeferRegion = null };
        var gray = TerrainPatchTracker.Read(frame, center);
        if (_lastGray is not null && _lastGray.AsSpan().SequenceEqual(gray))
        {
            _anchor = null;
            return new("unchanged_pixels");
        }
        _gray = _lastGray = gray;
        if (_anchor is not { } anchor) return new("no_anchor");
        var age = frame.SystemTimestamp - anchor.Time;
        if (age <= TimeSpan.Zero || age > TimeSpan.FromMilliseconds(1200))
        {
            _anchor = null;
            return new("anchor_expired", AnchorId: anchor.Id, AgeMs: age.TotalMilliseconds);
        }

        var shift = TerrainPatchTracker.Track(anchor.Reference, gray, age, token);
        var sample = new TerrainSample(shift.Reason, shift.Support, null, anchor.Id, age.TotalMilliseconds);
        if (shift.Reason != "fast") return sample;

        var origin = anchor.Transform.Project(center.X, center.Y);
        var inverse = anchor.Transform.Project(center.X - shift.X, center.Y - shift.Y);
        double x = anchor.Origin.X + (inverse.X - origin.X), y = anchor.Origin.Y + (inverse.Y - origin.Y);
        if (!(x >= 0 && x < anchor.Map.Width && y >= 0 && y < anchor.Map.Height))
            return sample with { Reason = "out_of_bounds" };
        return sample with { Estimate = anchor.Origin with { X = x, Y = y } };
    }

    // A fast sample cannot refresh the anchor, even though the shadow run also computed a normal fix.
    internal TerrainSample Compare(TerrainSample sample, NavigationObservation actual)
    {
        var gray = _gray;
        _gray = null;
        if (gray is null) return sample;
        if (_previous is not { } last || actual.Frame.Id != last.Id || !last.SameViewport(actual.Frame)
            || actual.Frame.SystemTimestamp != last.SystemTimestamp)
        {
            Reset();
            return new("stale_result");
        }
        var fix = actual.Position;
        if (actual.IsInHome || actual.Page is not (NavigationPage.Unknown or NavigationPage.World)
            || (fix is not null && _anchor is not null && !fix.SameMap(_anchor.Origin)))
        {
            Reset();
            return sample with { Reason = "map_changed", Estimate = null };
        }
        if (sample.Estimate is { } estimated)
        {
            if (fix is not null && estimated.DistanceTo(fix) > ComparisonTolerance)
            {
                _anchor = null;
                return sample with { Reason = "divergence" };
            }
            return sample;
        }
        _anchor = null;
        if (actual.Page != NavigationPage.World || fix is null || actual.IsAnchorRelative || actual.HasPendingPosition
            || actual.Registration is not { } transform || transform.Inliers < 14 || !(transform.Coverage >= .20)
            || !(transform.Scale is >= 2.15 and <= 2.39) || Math.Abs(Math.Atan2(transform.B, transform.A)) > .035)
            return sample;
        var map = maps.FirstOrDefault(m => m.Contains(fix));
        if (map is not null && fix.X >= 0 && fix.X < map.Width && fix.Y >= 0 && fix.Y < map.Height
            && TerrainPatchTracker.Select(gray) is { } reference)
            _anchor = new(last.Id, last.SystemTimestamp, fix, transform, reference, map);
        return sample;
    }
}
