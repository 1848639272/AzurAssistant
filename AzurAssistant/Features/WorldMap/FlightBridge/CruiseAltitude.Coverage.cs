using AzurAssistant.Contracts;
using AzurAssistant.Features.WorldMap;
using AzurAssistant.Game.Navigation;

namespace AzurAssistant.Features.Routes;

internal sealed partial class CruiseAltitude
{
    private readonly WorldMapFlightCoverage.Session? _coverage = temporaryMapId is null ? WorldMapFlightCoverage.Begin() : null;
    private readonly object _scanGate = new();
    private sealed record Footprint(MapPosition Position, double Radius, TimeSpan Stamp, int Generation);
    private Footprint? _lastScan;
    private AzurAssistant.Runtime.TaskPauseController? _pause;

    partial void OnCoverageCleared()
    {
        lock (_scanGate)
        {
            if (_lastScan is not { } fix) return;
            _lastScan = null;
            _coverage?.Publish(fix.Position.MapId, null);
        }
    }

    partial void PublishCoverage(MapPosition position, double radius, FrameSnapshot frame)
    {
        if (_coverage is null) return;
        lock (_scanGate)
        {
            if (_pause is null && context.Execution is AzurAssistant.Runtime.TaskPauseController pause)
            {
                _pause = pause;
                pause.ObservationInterrupted += ClearCoverage;
            }
            if (!double.IsFinite(radius) || radius <= 0 || !double.IsFinite(position.X) || !double.IsFinite(position.Y)
                || _pause?.IsPaused == true || _generation != context.Execution.Generation || !context.Execution.IsObservationCurrent(frame))
            {
                ClearCoverage();
                return;
            }
            _lastScan = new(position, radius, context.Execution.Elapsed, _generation);
            _coverage.Publish(position.MapId, radius);
        }
    }

    partial void OnScan()
    {
        lock (_scanGate)
        {
            if (_coverage is null || _lastScan is not { } fix) return;
            var age = context.Execution.Elapsed - fix.Stamp;
            if (age < TimeSpan.Zero || age > TimeSpan.FromMilliseconds(600) || _pause?.IsPaused == true
                || context.Execution.Generation != fix.Generation || WorldMapRegion.ByMapId(fix.Position.MapId) is not { } region)
            {
                ClearCoverage();
                return;
            }
            var canvas = region.ToCanvas(fix.Position.X, fix.Position.Y);
            _coverage.RecordScan(fix.Position.MapId, canvas.X, canvas.Y, fix.Radius);
        }
    }

    partial void DetachObservation()
    {
        if (_pause is not null) _pause.ObservationInterrupted -= ClearCoverage;
    }

    partial void DisposeCoverage() => _coverage?.Dispose();
}
