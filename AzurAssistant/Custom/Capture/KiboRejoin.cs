using AzurAssistant.Game.Navigation;

namespace AzurAssistant.Features.Routes;

internal static class KiboRejoin
{
    // 距离差在半个地图像素内时，优先保留更多未走的航线。
    private const double TieDistance = .5;

    internal static (MapPosition Position, int Index)? Nearest(RouteDefinition route, int index,
        MapPosition origin, MapPosition current, Func<MapPosition, bool>? reachable = null)
    {
        var points = route.Points;
        if (index < 0 || index >= points.Count || !origin.SameMap(current)
            || !double.IsFinite(origin.X) || !double.IsFinite(origin.Y)
            || !double.IsFinite(current.X) || !double.IsFinite(current.Y)) return null;

        MapPosition? At(int i)
        {
            if (i < 0 || i >= points.Count) return null;
            var p = points[i];
            if (p.Action is not null || p.TeleportId is not null || p.Landing is not null
                || (i >= index && p.EscapeStep is not null) || p.X is not { } x || p.Y is not { } y
                || !double.IsFinite(x) || !double.IsFinite(y)) return null;
            var map = p.Map ?? route.Map;
            return (map.Id, map.Floor, map.CoordinateVersion) == (origin.MapId, origin.Floor, origin.CoordinateVersion)
                ? origin with { X = x, Y = y } : null;
        }

        // 暂离时可能偏离航线。用真实航段投影裁掉已走部分，避免沿偏移后的斜线折返。
        var start = points[index].Terrain is { } leg && double.IsFinite(leg.FromX) && double.IsFinite(leg.FromY)
            ? origin with { X = leg.FromX, Y = leg.FromY } : At(index - 1) ?? origin;
        var candidates = new List<(MapPosition Position, int Index, double Distance)>();
        for (var i = index; At(i) is { } end; i++)
        {
            if (i == index) start = Project(origin, start, end);
            var position = Project(current, start, end);
            candidates.Add((position, i, current.DistanceTo(position)));
            start = end;
        }

        // 可达性可能需要地形规划，按距离检查，共用顶点只试一次。
        (MapPosition Position, int Index)? best = null;
        var limit = double.PositiveInfinity;
        foreach (var candidate in candidates.DistinctBy(c => c.Position).OrderBy(c => c.Distance))
        {
            if (candidate.Distance > limit) break;
            if (best is { } prior && candidate.Index >= prior.Index) continue;
            if (reachable?.Invoke(candidate.Position) == false) continue;
            if (best is null) limit = candidate.Distance + TieDistance;
            best = (candidate.Position, candidate.Index);
        }
        if (best is not { } hit) return null;

        // 已在顶点则直接跟随下一段。保留巡航末点，让正常到达逻辑衔接后续动作。
        var next = hit.Index;
        while (At(next) == hit.Position && At(next + 1) is not null) next++;
        return (hit.Position, next);
    }

    internal static MapPosition MergeAim(RouteDefinition route, (MapPosition Position,int Index) join,
        MapPosition here, double speed, Func<MapPosition,bool> reachable)
    {
        var anchor = join.Position;
        var line = new List<MapPosition> {anchor};
        for (int i=join.Index;i<route.Points.Count;i++)
        {
            var p=route.Points[i];
            var m=p.Map ?? route.Map;
            if (p is not { X:{ } x, Y:{ } y, Action:null, TeleportId:null, Landing:null, EscapeStep:null }
                || (m.Id,m.Floor,m.CoordinateVersion)!=(anchor.MapId,anchor.Floor,anchor.CoordinateVersion)
                || !double.IsFinite(x) || !double.IsFinite(y)) break;
            var next=anchor with {X=x,Y=y};
            if(line[^1].DistanceTo(next)>.01) line.Add(next);
            if(p.PreciseLanding || KiboDetour.Meters(anchor,next)>=155) break;
        }
        if (line.Count<2) return anchor;
        var heading=CameraSteering.Bearing(anchor,line[1]);
        var lead=CruiseSteering.InterceptLead(speed/CoordinateMover.MetersPerPixel(here),here.DistanceTo(anchor));
        for (;lead>1;lead*=.5)
        {
            var aim=CruiseSteering.AlongStraight(line,0,lead,heading);
            if (reachable(aim)) return aim;
        }
        return anchor;
    }

    private static MapPosition Project(MapPosition point, MapPosition start, MapPosition end)
    {
        var dx = end.X - start.X;
        var dy = end.Y - start.Y;
        var lengthSquared = dx * dx + dy * dy;
        if (lengthSquared <= 1e-12) return end;
        var dot = (point.X - start.X) * dx + (point.Y - start.Y) * dy;
        if (dot <= 0) return start;
        if (dot >= lengthSquared) return end;
        var t = dot / lengthSquared;
        return start with { X = start.X + t * dx, Y = start.Y + t * dy };
    }
}
