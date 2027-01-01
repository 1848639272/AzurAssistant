namespace AzurAssistant.Features.WorldMap;

/// <summary>Session-only predicted ground footprint, published by explicit terrain-route scan triggers.</summary>
public static class WorldMapFlightCoverage
{
    private static readonly object Gate = new();
    private static Session? _current;
    private static string? _mapId;
    private static double? _radius;
    private static bool _recordEnabled = true;

    public static void SetRecordingEnabled(bool enabled)
    {
        lock (Gate) _recordEnabled = enabled;
    }

    public static Session Begin()
    {
        lock (Gate)
        {
            _current = new Session();
            _recordEnabled = new WorldMapStateStore().RangeRing;
            _mapId = null;
            _radius = null;
            foreach (var region in WorldMapRegion.All) WorldMapSweep.Shared.Break(region.Key);
            return _current;
        }
    }

    /// <summary>True means terrain mode is active. Null or zero radius means no predicted disk is available.</summary>
    public static bool TryGetRadius(string mapId, out double? radiusMeters)
    {
        lock (Gate)
        {
            radiusMeters = _mapId == mapId ? _radius : null;
            return _current is not null;
        }
    }

    public sealed class Session : IDisposable
    {
        internal Session() { }

        public void Publish(string mapId, double? radiusMeters)
        {
            lock (Gate)
            {
                if (!ReferenceEquals(_current, this)) return;
                _mapId = mapId;
                _radius = radiusMeters is { } r && double.IsFinite(r) && r > 0 ? r : null;
                if (_radius is null) BreakScan(mapId);
            }
        }

        public void RecordScan(string mapId, double canvasX, double canvasY, double radiusMeters)
        {
            lock (Gate)
            {
                if (!ReferenceEquals(_current, this)) return;
                var region = WorldMapRegion.ByMapId(mapId);
                if (region is null || !double.IsFinite(canvasX) || !double.IsFinite(canvasY)
                    || !double.IsFinite(radiusMeters) || radiusMeters <= 0)
                {
                    BreakScan(mapId);
                    return;
                }
                if (!_recordEnabled)
                {
                    BreakScan(mapId);
                    _mapId = mapId;
                    _radius = radiusMeters;
                    return;
                }
                WorldMapSweep.Shared.Break(region.Key);
                WorldMapSweep.Shared.Record(region.Key, canvasX, canvasY, radiusMeters);
                _mapId = mapId;
                _radius = radiusMeters;
            }
        }

        private void BreakScan(string mapId)
        {
            if (WorldMapRegion.ByMapId(mapId) is { } region) WorldMapSweep.Shared.Break(region.Key);
        }

        public void Dispose()
        {
            lock (Gate)
            {
                if (!ReferenceEquals(_current, this)) return;
                foreach (var region in WorldMapRegion.All) WorldMapSweep.Shared.Break(region.Key);
                _current = null;
                _mapId = null;
                _radius = null;
            }
        }
    }
}
