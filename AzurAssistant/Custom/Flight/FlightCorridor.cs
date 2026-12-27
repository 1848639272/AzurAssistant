using AzurAssistant.Game.Navigation.Terrain;

namespace AzurAssistant.Game.Navigation;

internal static class FlightCorridor
{
    internal static bool InBounds(IReadOnlyList<(double X, double Y)> points, string mapId) =>
        FlightRegion.ByMapId(mapId) is { } region && points.Count > 0 &&
        points.All(p => p.X >= 0 && p.Y >= 0 && p.X < region.ImageSize && p.Y < region.ImageSize);

    internal static bool CanJoin(MapPosition from, MapPosition to, Func<MapPosition, bool> clear)
    {
        if (!from.SameMap(to) || FlightRegion.ByMapId(from.MapId) is not { } region ||
            !InBounds([(from.X,from.Y),(to.X,to.Y)],from.MapId)) return false;
        var steps = Math.Max(1, (int)Math.Ceiling(from.DistanceTo(to) * region.MetersPerPixel / 2));
        for (var i = 0; i <= steps; i++)
        {
            var t = (double)i / steps;
            var sample = new MapPosition(from.MapId, from.Floor, from.CoordinateVersion,
                from.X + (to.X - from.X) * t, from.Y + (to.Y - from.Y) * t);
            if (!clear(sample)) return false;
        }
        return true;
    }
}
