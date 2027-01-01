using AzurAssistant.Contracts;
using AzurAssistant.Features.WorldMap;
using AzurAssistant.Game.Navigation;

namespace AzurAssistant.Features.Routes;

// 候选和冷却跟随路线任务，捕获会话只存在于单次出访期间。
internal sealed partial class KiboDetour
{
    internal sealed class Pending
    {
        private RouteMarkerFound? _found;
        private long _generation;
        internal bool Active => _found is not null;
        internal void Set(RouteMarkerFound found, long generation)
        {
            _found = found;
            _generation = generation;
        }
        internal RouteMarkerFound? Take(NavigationObservation current, long generation, bool available)
        {
            if (_found is not { } saved) return null;
            var age = current.Frame.SystemTimestamp - saved.Detected.SystemTimestamp;
            if (_generation != generation || age > TimeSpan.FromSeconds(2) || age < TimeSpan.Zero
                || !current.Frame.SameViewport(saved.Detected)
                || current.Position is { } here && saved.DetectedPosition is { } seen && !here.SameMap(seen))
            {
                _found = null;
                return null;
            }
            if (!available || current is not { Page: NavigationPage.World, Position: not null,
                IsAnchorRelative: false, HasPendingPosition: false }) return null;
            _found = null;
            return ReferenceEquals(current, saved.World) ? saved : new RouteMarkerFound(current, saved.Detected,
                saved.Egg, saved.Kibo, saved.DetectedPosition, eggSceneMeters: saved.EggSceneMeters,
                kiboSceneMeters: saved.KiboSceneMeters, eggMatches: saved.EggMatches, kiboMatches: saved.KiboMatches)
                { CatchTargets = saved.CatchTargets };
        }
    }

    private readonly List<(MapPosition Target, TimeSpan Time)> _attempts = [];
    internal MapPosition? Select(RouteMarkerFound found, TimeSpan now, Func<MapPosition,bool>? excluded = null)
    {
        if (!found.Kibo || found.World is not { Page: NavigationPage.World, Position: { } from,
                IsAnchorRelative: false, HasPendingPosition: false } || found.DetectedPosition is not { } seen
            || !from.SameMap(seen) || !found.World.Frame.SameViewport(found.Detected)
            || found.World.Frame.SystemTimestamp < found.Detected.SystemTimestamp
            || found.World.Frame.SystemTimestamp - found.Detected.SystemTimestamp > TimeSpan.FromSeconds(2)) return null;
        _attempts.RemoveAll(t => now - t.Time > TimeSpan.FromMinutes(5));
        var target = found.CatchTargets.Where(t => Valid(from,t) && Valid(seen,t) && excluded?.Invoke(t) != true
                && !_attempts.Any(a => t.SameMap(a.Target) && Meters(t,a.Target) <= 22))
            .MinBy(from.DistanceTo);
        if (target is not null) _attempts.Add((target, now));
        return target;
    }

    internal static Task<bool> RoundTripAsync(TaskContext context, Func<CancellationToken,Task<bool>> capture,
        Func<CancellationToken,Task> returnHome, CancellationToken token, bool hasRoute = true)
        => KiboCaptureModule.RoundTripAsync(context, capture, hasRoute ? returnHome : null, token);
}
