using AzurAssistant.Features.WorldMap;

namespace AzurAssistant.Game.Navigation;

internal readonly partial record struct FlightBypass
{
    static partial void CheckPath(IReadOnlyList<(double X, double Y)> points, string mapId, ref bool clear)
        => clear = AirWallZones.IsClearPath(points, mapId);
}
