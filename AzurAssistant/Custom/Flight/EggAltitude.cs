using AzurAssistant.Features.WorldMap;
using AzurAssistant.Game.Navigation;

namespace AzurAssistant.Features.Routes;

// Independent of marker deduplication. A large slant range is valid even when
// the 2D marker matcher would reject the difference from the horizontal range.
internal sealed class EggAltitude
{
    internal const double MaxSceneMeters = 100.0;
    internal readonly record struct Fix(WorldMapPoi Egg, double Range, double Horizontal);
    internal static Fix? Locate(IEnumerable<WorldMapPoi> eggs, WorldMapRegion region,
        MapPosition player, double range, IReadOnlyList<double> bearings)
    {
        if (!(range is > 0 and <= MaxSceneMeters) || bearings.Count > 1) return null;
        var (x, y) = region.ToCanvas(player.X, player.Y);
        Fix? result = null;
        foreach (var egg in eggs)
        {
            var dx = egg.X - x;
            var dy = egg.Y - y;
            var horizontal = Math.Sqrt(dx * dx + dy * dy) * region.MetersPerPixel;
            if (!double.IsFinite(horizontal) || horizontal > range + 2) continue;
            if (bearings.Count == 1 && horizontal > 1 &&
                Math.Abs(Math.IEEERemainder(Math.Atan2(dy, dx) * 180 / Math.PI - bearings[0], 360))
                    > WorldMapPoiMatch.BearingToleranceDegrees) continue;
            if (result.HasValue) return null;
            result = new(egg, range, horizontal);
        }
        return result;
    }

    // Errors relative to the estimate at capture time. For a tree, roof or
    // floating island both signs may be physically possible.
    internal readonly record struct Errors(double Above, double? Below);
    internal static Errors? Estimate(Fix fix, double ground, double estimated)
    {
        var (egg, range, horizontal) = fix;
        if (!double.IsFinite(ground) || !double.IsFinite(egg.Height) || !double.IsFinite(estimated)
            || !(horizontal >= 0 && horizontal < range && range <= MaxSceneMeters)) return null;
        var vertical = Math.Sqrt((range - horizontal) * (range + horizontal));
        if (vertical < Math.Max(8, range * .4) || egg.Height + vertical <= ground) return null;
        var lower = egg.Height - vertical;
        return new(egg.Height + vertical - estimated, lower >= ground - 3 ? lower - estimated : null);
    }

    private (string Id, TimeSpan Time, Errors Errors)? _last;
    internal void Reset() => _last = null;
    internal double? Observe(string id, TimeSpan stamp, Errors current)
    {
        var previous = _last;
        if (previous is { } old && stamp <= old.Time) return null;
        _last = (id, stamp, current);
        if (previous is not { } prior || prior.Id != id || stamp - prior.Time > TimeSpan.FromSeconds(2)) return null;
        // Only one branch may agree with the movement between the two frames.
        var above = Math.Abs(current.Above - prior.Errors.Above) <= 5;
        var below = current.Below.HasValue && prior.Errors.Below.HasValue
            && Math.Abs(current.Below.Value - prior.Errors.Below.Value) <= 5;
        if (above == below) return null;
        var correction = above ? (current.Above + prior.Errors.Above) / 2
            : (current.Below!.Value + prior.Errors.Below!.Value) / 2;
        if (Math.Abs(correction) < 4) return null;
        Reset();
        return Math.Clamp(correction, -12, 12);
    }
}