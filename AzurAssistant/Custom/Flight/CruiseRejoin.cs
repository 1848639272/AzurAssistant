namespace AzurAssistant.Game.Navigation;

// Only receives the continuous, action-free slice selected by CaptureRouteTask.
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
            direction = CaptureCameraSteering.Bearing(points[current-1],first);
        // Compare actual projections, not just vertices. Limit path length rather than point count:
        // the terrain planner may put many height samples on one short straight.
        for (int i=current; i+1<points.Count && along<650; i++)
        {
            var a=points[i]; var b=points[i+1];
            if (!a.SameMap(fix) || !b.SameMap(fix)) break;
            var length=a.DistanceTo(b);
            if (!double.IsFinite(length)) break;
            if (length < .01) continue;
            var heading=CaptureCameraSteering.Bearing(a,b);
            if (direction is { } prior) bends+=Math.Abs(CaptureCameraSteering.Difference(heading,prior));
            if (bends > (straightOnly ? 12 : 60)) break;
            direction=heading;
            var hit=Project(fix,a,b,out var t);
            var progress=along+t*length;
            along+=length;
            if (t<=0 || progress>650) continue;
            var distance=fix.DistanceTo(hit);
            if (distance > (straightOnly ? CruiseSteering.ArrivalRadius : 240)) continue;
            if (distance+.5 < best.Distance) best=new(i+1,hit,distance);
        }
        return best;
    }

    private static MapPosition Project(MapPosition point, MapPosition a, MapPosition b, out double t)
    {
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        var squared = dx * dx + dy * dy;
        t = squared <= 1e-12 ? 0 : Math.Clamp(((point.X-a.X)*dx + (point.Y-a.Y)*dy)/squared, 0, 1);
        return t <= 0 ? a : t >= 1 ? b : a with { X = a.X + t*dx, Y = a.Y + t*dy };
    }

    // Cut the first segment at departure so a detour cannot select travelled ground.
    internal static Match? RejoinRemaining(IReadOnlyList<MapPosition> line, MapPosition origin,
        MapPosition fix, Func<MapPosition,bool>? reachable)
    {
        if (line.Count < 2 || !origin.SameMap(fix) || !origin.SameMap(line[0])) return null;
        var start = Project(origin,line[0],line[1],out _);
        var candidates = new List<Match>();
        for (var i=1; i<line.Count && fix.SameMap(line[i]); i++)
        {
            var hit = Project(fix,start,line[i],out _);
            candidates.Add(new(i,hit,fix.DistanceTo(hit)));
            start = line[i];
        }
        Match? best = null;
        var limit = double.PositiveInfinity;
        foreach (var hit in candidates.DistinctBy(c => c.Projection).OrderBy(c => c.Distance))
        {
            if (hit.Distance > limit) break;
            if (best is {} earlier && earlier.Index <= hit.Index) continue;
            if (reachable?.Invoke(hit.Projection) == false) continue;
            if (best is null) limit = hit.Distance + .5;
            best = hit;
        }
        if (best is not {} chosen) return null;
        var next = chosen.Index;
        while (next+1 < line.Count && line[next] == chosen.Projection && fix.SameMap(line[next+1])) next++;
        return chosen with { Index = next };
    }

    internal static MapPosition MergeAim(IReadOnlyList<MapPosition> line, MapPosition here,
        double pixelsPerSecond, Func<MapPosition,bool> reachable)
    {
        var anchor = line[0];
        if (line.Count < 2) return anchor;
        var heading = CaptureCameraSteering.Bearing(anchor,line[1]);
        for (var lead = CruiseSteering.InterceptLead(pixelsPerSecond,here.DistanceTo(anchor)); lead > 1; lead *= .5)
        {
            var aim = CruiseSteering.AlongStraight(line,0,lead,heading);
            if (reachable(aim)) return aim;
        }
        return anchor;
    }

    internal static bool OnTurnExit(IReadOnlyList<MapPosition> points, int index, MapPosition fix)
    {
        double travelled = 0;
        for (int i = index - 1; i > 0 && travelled <= 90; i--)
        {
            var a = points[i-1]; var b = points[i]; var c = points[i+1];
            if (!a.SameMap(fix) || !b.SameMap(fix) || !c.SameMap(fix)) break;
            if (b.DistanceTo(fix) <= 120 && b.DistanceTo(c) > .01 && a.DistanceTo(b) > .01
                && Math.Abs(CaptureCameraSteering.Difference(CaptureCameraSteering.Bearing(b,c), CaptureCameraSteering.Bearing(a,b))) >= 30)
                return true;
            travelled += a.DistanceTo(b);
        }
        return false;
    }

    internal static bool NeedsIntercept(double along, double cross, double bend) =>
        along is > 0 and <= 650 && cross > CruiseSteering.ArrivalRadius && cross <= 200 && bend <= 12;

    internal static int PassedIndex(IReadOnlyList<MapPosition> points,int current,MapPosition fix)
    {
        if (current+1>=points.Count || !fix.SameMap(points[current])) return current;
        var a=points[current]; var b=points[current+1];
        if ((fix.X-a.X)*(b.X-a.X)+(fix.Y-a.Y)*(b.Y-a.Y)<=0) return current;
        if (current==0 && (points.Count<3 || !fix.SameMap(points[2]) || a.DistanceTo(b)<1 || b.DistanceTo(points[2])<1
            || Math.Abs(CaptureCameraSteering.Difference(CaptureCameraSteering.Bearing(a,b),CaptureCameraSteering.Bearing(b,points[2])))>12))
            return current;
        return Nearest(points,current,fix,straightOnly:true).Index;
    }
}
