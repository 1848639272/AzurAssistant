namespace AzurAssistant.Game.Navigation;

// One instance per cruise. Angle budgets follow the selected waypoint, not a moving lookahead.
internal sealed class CruiseTurnGuard
{
    private int _index=-1;
    private MapPosition? _last;
    private double _best, _arc, _commands;
    private double? _course;
    private double _turn;
    private int _packets;

    internal bool Observe(int index, MapPosition target, MapPosition fix)
    {
        if (!fix.SameMap(target) || !double.IsFinite(fix.X) || !double.IsFinite(fix.Y)) return false;
        var distance=target.DistanceTo(fix);
        if (_index!=index || _last is null || !_last.SameMap(fix))
        {
            _bestCross = double.PositiveInfinity;
            _furthest = 0;
            _index=index; _last=fix; _best=distance; _arc=_turn=_commands=0; _course=null; _packets=0;
            return false;
        }
        if (distance < _best-6)
        {
            _best=distance;
            _turn=_commands=0;
            _packets=0;
        }
        if (_last.DistanceTo(fix)>=5)
        {
            var bearing=CameraSteering.Bearing(target,fix);
            _arc+=CameraSteering.Difference(bearing,CameraSteering.Bearing(target,_last));
            var heading=CameraSteering.Bearing(_last,fix);
            if (_course is { } previous) _turn+=CameraSteering.Difference(heading,previous);
            _course=heading;
            _last=fix;
        }
        return Math.Abs(_arc)>=210 || Math.Abs(_turn)>=150 || _commands>=180 || _packets>=16;
    }

    private double _bestCross = double.PositiveInfinity, _furthest;

    internal bool ObserveLeg(IReadOnlyList<MapPosition> points, int index, MapPosition fix)
    {
        var target = points[index];
        var exhausted = Observe(index, target, fix);
        if (index + 1 >= points.Count || !fix.SameMap(target) || !fix.SameMap(points[index + 1])) return exhausted;
        var next = points[index + 1];
        var length = target.DistanceTo(next);
        if (length < 1 || !double.IsFinite(length)) return exhausted;
        var ux = (next.X - target.X) / length;
        var uy = (next.Y - target.Y) / length;
        var along = (fix.X - target.X) * ux + (fix.Y - target.Y) * uy;
        var cross = Math.Abs((fix.X - target.X) * uy - (fix.Y - target.Y) * ux);
        if (!(along > _furthest && along <= 650 && cross <= 200)) return exhausted;
        _furthest = along;
        if (cross + 4 >= _bestCross || Math.Abs(_arc) >= 210) return exhausted;

        // Closing on the outgoing leg earns a fresh turn budget, but preserves the orbit arc.
        _bestCross = cross;
        _turn = _commands = 0;
        _packets = 0;
        return false;
    }

    internal void Sent(double degrees)
    {
        _commands+=Math.Abs(degrees);
        _packets++;
    }
}
