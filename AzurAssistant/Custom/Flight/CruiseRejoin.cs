namespace AzurAssistant.Game.Navigation;

// Only receives the continuous, action-free slice selected by RouteTask.
internal static class CruiseRejoin
{
    internal readonly record struct Match(int Index, MapPosition Projection, double Distance);

    internal static Match Nearest(IReadOnlyList<MapPosition> points, int current, MapPosition fix,
        bool straightOnly = false)
    {
        var first = points[current];
        var best = new Match(current,first,double.PositiveInfinity);
        if (!fix.SameMap(first) || !double.IsFinite(fix.X) || !double.IsFinite(fix.Y)) return best;
        best = best with { Distance = fix.DistanceTo(first) };
        var along = 0d;
        var bends = 0d;
        double? direction = null;
        if (current > 0 && points[current-1].SameMap(first) && points[current-1].DistanceTo(first) > 1)
            direction = CameraSteering.Bearing(points[current-1],first);
        // Compare actual projections, not just vertices. Limit path length rather than point count:
        // the terrain planner may put many height samples on one short straight.
        for (int i=current; i+1<points.Count && along<650; i++)
        {
            var a=points[i]; var b=points[i+1];
            if (!a.SameMap(fix) || !b.SameMap(fix)) break;
            var length=a.DistanceTo(b);
            if (!double.IsFinite(length)) break;
            if (length < .01) continue;
            var heading=CameraSteering.Bearing(a,b);
            if (direction is { } prior) bends+=Math.Abs(CameraSteering.Difference(heading,prior));
            if (bends > (straightOnly ? 12 : 60)) break;
            direction=heading;
            var dx=b.X-a.X; var dy=b.Y-a.Y;
            var t=Math.Clamp(((fix.X-a.X)*dx+(fix.Y-a.Y)*dy)/(length*length),0,1);
            var progress=along+t*length;
            along+=length;
            if (t<=0 || progress>650) continue;
            var hit=a with {X=a.X+t*dx,Y=a.Y+t*dy};
            var distance=fix.DistanceTo(hit);
            if (distance > (straightOnly ? CoordinateMover.FlightCruiseArrivalRadius : 240)) continue;
            if (distance+.5 < best.Distance) best=new(i+1,hit,distance);
        }
        return best;
    }

    internal static bool OnTurnExit(IReadOnlyList<MapPosition> points, int index, MapPosition fix)
    {
        double travelled = 0;
        for (int i = index - 1; i > 0 && travelled <= 90; i--)
        {
            var a = points[i-1]; var b = points[i]; var c = points[i+1];
            if (!a.SameMap(fix) || !b.SameMap(fix) || !c.SameMap(fix)) break;
            if (b.DistanceTo(fix) <= 120 && b.DistanceTo(c) > .01 && a.DistanceTo(b) > .01
                && Math.Abs(CameraSteering.Difference(CameraSteering.Bearing(b,c), CameraSteering.Bearing(a,b))) >= 30)
                return true;
            travelled += a.DistanceTo(b);
        }
        return false;
    }

    internal static bool NeedsIntercept(double along, double cross, double bend) =>
        along is > 0 and <= 650 && cross > CoordinateMover.FlightCruiseArrivalRadius && cross <= 200 && bend <= 12;

    internal static int PassedIndex(IReadOnlyList<MapPosition> points,int current,MapPosition fix)
    {
        if (current+1>=points.Count || !fix.SameMap(points[current])) return current;
        var a=points[current]; var b=points[current+1];
        if ((fix.X-a.X)*(b.X-a.X)+(fix.Y-a.Y)*(b.Y-a.Y)<=0) return current;
        if (current==0 && (points.Count<3 || !fix.SameMap(points[2]) || a.DistanceTo(b)<1 || b.DistanceTo(points[2])<1
            || Math.Abs(CameraSteering.Difference(CameraSteering.Bearing(a,b),CameraSteering.Bearing(b,points[2])))>12))
            return current;
        return Nearest(points,current,fix,straightOnly:true).Index;
    }
}
