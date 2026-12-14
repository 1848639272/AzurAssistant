using System.Diagnostics;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;

namespace AzurAssistant.Features.Routes;

/// <summary>Records numeric route data from observations already accepted by navigation.</summary>
public sealed class RouteTraceRecording
{
    internal const int MaximumSamples = 16000;
    private const int MaximumEvents = 512;
    private readonly List<Sample> _samples = [];
    private readonly List<Event> _events = [];
    private readonly Plan[] _plans;
    private readonly HashSet<int>? _routeNumbers;
    private readonly int _rounds;
    private readonly long _started = Stopwatch.GetTimestamp();
    private Sample? _lastConfirmed, _previous;
    private int _route = 1, _round = 1, _point, _segment, _droppedSamples, _droppedEvents;
    private long _intervalMs = 250;
    private bool _segmentStart = true;

    public RouteTraceRecording(IReadOnlyList<RouteDefinition> routes, int rounds, IReadOnlySet<int>? routeNumbers = null)
    {
        _rounds = rounds;
        _routeNumbers = routeNumbers?.ToHashSet();
        _plans = routes.Select((route, index) => (Route: route, Number: index + 1))
            .Where(entry => IncludesRoute(entry.Number))
            .Select(entry => BuildPlan(entry.Route, entry.Number)).ToArray();
    }

    internal bool IncludesRoute(int number) => _routeNumbers?.Contains(number) ?? true;

    internal sealed record Step(int Point, int Segment, string Kind, RouteMap Map, MapPosition? Target,
        string? TeleportId, MapPosition? Landing, double? FacingDegrees, RouteAction? Action);
    internal sealed record Plan(int Route, int Format, Step[] Steps);
    internal sealed record Cursor(int Route, int Round, int Point);
    internal sealed record Sample(Cursor At, int Segment, long ElapsedMs, MapPosition Position);
    internal sealed record Event(Cursor At, long ElapsedMs, string Kind, MapPosition? PlayerPosition);
    internal sealed record Report(int SchemaVersion, string Outcome, int Rounds, long DurationMs,
        Plan[] Plans, Sample[] Samples, Event[] Events, Cursor? FailedPoint, Sample? LastConfirmed,
        int DroppedSamples, int DroppedEvents);

    private long ElapsedMs => (long)Stopwatch.GetElapsedTime(_started).TotalMilliseconds;
    private Cursor Current => new(_route, _round, _point);

    internal void BeginRoute(int route, int round)
    {
        _route = route;
        _round = round;
        _point = 0;
        Break();
    }

    internal void BeginPoint(int point, bool teleport)
    {
        _point = point;
        if (teleport) Break();
    }

    internal void Break()
    {
        // Preserve a segment's latest confirmed fix even if it was between regular samples.
        if (!_segmentStart && _lastConfirmed is { } last && last != _previous) AddSample(last);
        _segmentStart = true;
    }

    internal void Observe(MapPosition position, long? elapsedMs = null)
    {
        var at = elapsedMs ?? ElapsedMs;
        if (!_segmentStart && _lastConfirmed is { } last
            && (!last.Position.SameMap(position) || at - last.ElapsedMs > 3000))
            Break();
        if (_segmentStart) _segment++;
        var sample = new Sample(Current, _segment, at, position);
        _lastConfirmed = sample;
        if (_segmentStart || _previous is null || _previous.At.Point != _point
            || (at - _previous.ElapsedMs >= _intervalMs && _previous.Position != position))
            AddSample(sample);
        _segmentStart = false;
    }

    internal void FoundSpecialKibo(MapPosition? position)
    {
        if (_events.Count == MaximumEvents)
        {
            _events.RemoveAt(0);
            _droppedEvents++;
        }
        _events.Add(new(Current, ElapsedMs, "specialKibo", position));
    }

    internal Report Finish(TaskResult result)
    {
        Break();
        var outcome = result.Success ? "completed" : !result.Stopped ? "failed"
            : result.Message == RouteTask.SpecialKiboStopMessage ? "specialKiboStopped" : "stopped";
        return new(1, outcome, _rounds, Math.Max(ElapsedMs, _lastConfirmed?.ElapsedMs ?? 0), _plans, _samples.ToArray(), _events.ToArray(),
            outcome == "failed" && _point > 0 ? Current : null, _lastConfirmed, _droppedSamples, _droppedEvents);
    }

    private void AddSample(Sample sample)
    {
        if (_samples.Count == MaximumSamples)
        {
            var index = 0;
            _droppedSamples += _samples.RemoveAll(_ => (index++ & 1) != 0);
            // Keep the first fix. Segment IDs remain intact when intermediate fixes are thinned.
            _intervalMs = Math.Min(8000, _intervalMs * 2);
        }
        _samples.Add(sample);
        _previous = sample;
    }

    private static Plan BuildPlan(RouteDefinition route, int index)
    {
        var segment = 0;
        RouteMap? previousMap = null;
        var steps = route.Points.Select((point, i) =>
        {
            var map = point.Map ?? route.Map;
            if (point.TeleportId is not null || previousMap != map) segment++;
            previousMap = map;
            var target = point.TeleportId is null && point.Action is null && point is { X: { } x, Y: { } y }
                ? new MapPosition(map.Id, map.Floor, map.CoordinateVersion, x, y) : null;
            var landing = point.Landing is { } l
                ? new MapPosition(l.Map.Id, l.Map.Floor, l.Map.CoordinateVersion, l.X, l.Y) : null;
            var step = new Step(i + 1, segment, point.Action?.Kind ?? (point.TeleportId is null ? "move" : "teleport"),
                map, target, point.TeleportId, landing, point.FacingDegrees, point.Action);
            if (point.TeleportId is not null) segment++;
            return step;
        }).ToArray();
        return new(index, route.SchemaVersion, steps);
    }
}
