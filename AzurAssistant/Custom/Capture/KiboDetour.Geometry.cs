using AzurAssistant.Contracts;
using AzurAssistant.Features.WorldMap;
using AzurAssistant.Game.Navigation;

namespace AzurAssistant.Features.Routes;

internal sealed partial class KiboDetour
{
    internal static double Meters(MapPosition a, MapPosition b) => a.DistanceTo(b) * CoordinateMover.MetersPerPixel(a);
    internal static bool Valid(MapPosition from, MapPosition target) => from.SameMap(target) && target.Floor == 0
        && WorldMapRegion.ByMapId(target.MapId) is { } region
        && target.X >= 0 && target.Y >= 0 && target.X < region.ImageSize && target.Y < region.ImageSize
        && Meters(from, target) is > 0 and <= 115;

    internal static MapPosition Approach(MapPosition here, MapPosition target, double standOff = 11)
    {
        var distance = Meters(here, target);
        if (distance <= standOff) return here;
        var stop = standOff / distance;
        return target with { X = target.X + (here.X - target.X) * stop, Y = target.Y + (here.Y - target.Y) * stop };
    }

    internal static double Bearing(MapPosition from, MapPosition to)
        => (Math.Atan2(to.X-from.X,from.Y-to.Y)*180/Math.PI+360)%360;
}
