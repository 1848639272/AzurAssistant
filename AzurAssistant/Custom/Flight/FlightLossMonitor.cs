using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;

namespace AzurAssistant.Features.Routes;

// Only route travel observes this signal. Takeoff, menus and ordinary walking never arm it.
internal sealed class FlightInterrupted(MountHud.State state, MapPosition? position) : Exception
{
    internal MountHud.State State => state;
    internal MapPosition? Position => position;
}

internal sealed class FlightLossMonitor
{
    private TimeSpan? _last, _since;
    private MountHud.State _candidate;
    private int _count;
    private MapPosition? _anchor;
    private bool _sawFlight;

    internal void Reset()
    {
        _since = _last = null;
        _count = 0;
        _anchor = null;
        _sawFlight = false;
    }

    internal bool Due(TimeSpan stamp) => !_last.HasValue || stamp - _last.Value >= TimeSpan.FromMilliseconds(280);

    internal bool Observe(MountHud.State state, TimeSpan stamp, MapPosition? position)
    {
        if (!Due(stamp)) return false;
        if (_last is { } last && stamp - last > TimeSpan.FromSeconds(1.5)) _since = null;
        _last = stamp;
        if (state == MountHud.State.Flying) _sawFlight = true;
        if (state is not (MountHud.State.OnFoot or MountHud.State.Ground or MountHud.State.Unknown))
        {
            _since = null;
            return false;
        }
        if (_since is null || state != _candidate
            || (state == MountHud.State.Unknown && (_anchor is null || position is null || !_anchor.SameMap(position))))
        {
            _candidate = state;
            _since = stamp;
            _anchor = position;
            _count = 1;
            return false;
        }
        _count++;
        var elapsed = (stamp - _since.Value).TotalSeconds;
        if (state != MountHud.State.Unknown) return _count >= 3 && elapsed >= .8;
        // Swimming may hide both the riding prompt and the mount bar. A blank HUD alone is inconclusive.
        if (!_sawFlight || _anchor is null || position is null || !_anchor.SameMap(position)) return false;
        var speed = _anchor.DistanceTo(position) * CaptureCoordinateMover.MetersPerPixel(position) / elapsed;
        if (speed > 3.5) { _since = stamp; _anchor = position; _count = 1; return false; }
        return _count >= 5 && elapsed >= 1.7;
    }
}
