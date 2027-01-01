using AzurAssistant.Game.Navigation;

namespace AzurAssistant.Features.Routes;

internal static class KiboRejoin
{
    private static MapPosition? At(RouteDefinition route, int i, MapPosition origin, bool past = false)
    {
        if (i < 0 || i >= route.Points.Count) return null;
        var p = route.Points[i];
        var map = p.Map ?? route.Map;
        if (p.Action is not null || p.TeleportId is not null || p.Landing is not null
            || !past && p.EscapeStep is not null || p.X is not {} x || p.Y is not {} y
            || !double.IsFinite(x) || !double.IsFinite(y)
            || (map.Id,map.Floor,map.CoordinateVersion)!=(origin.MapId,origin.Floor,origin.CoordinateVersion)) return null;
        return origin with { X=x, Y=y };
    }

    internal static (MapPosition Position, int Index)? Nearest(RouteDefinition route, int index,
        MapPosition origin, MapPosition current, Func<MapPosition,bool>? reachable = null)
    {
        if (index < 0 || index >= route.Points.Count || !origin.SameMap(current)
            || !double.IsFinite(origin.X) || !double.IsFinite(origin.Y)
            || !double.IsFinite(current.X) || !double.IsFinite(current.Y)) return null;
        var start = route.Points[index].Terrain is {} leg && double.IsFinite(leg.FromX) && double.IsFinite(leg.FromY)
            ? origin with { X=leg.FromX, Y=leg.FromY } : At(route,index-1,origin,true) ?? origin;
        var line = new List<MapPosition> { start };
        for (var i=index; At(route,i,origin) is {} point; i++)
        {
            line.Add(point);
            if (route.Points[i].PreciseLanding) break;
        }
        var match = CruiseRejoin.RejoinRemaining(line,origin,current,reachable);
        return match is {} hit ? (hit.Projection,index+hit.Index-1) : null;
    }

    internal static MapPosition MergeAim(RouteDefinition route, (MapPosition Position,int Index) join,
        MapPosition here, double speed, Func<MapPosition,bool> reachable)
    {
        var line = new List<MapPosition> { join.Position };
        for (var i=join.Index; At(route,i,join.Position) is {} point; i++)
        {
            if (line[^1].DistanceTo(point) > .01) line.Add(point);
            if (route.Points[i].PreciseLanding || KiboDetour.Meters(join.Position,point)>=155) break;
        }
        return CruiseRejoin.MergeAim(line,here,speed/CaptureCoordinateMover.MetersPerPixel(here),reachable);
    }
}
