namespace AzurAssistant.Game.Navigation;

// Aim farther along a straight line without changing which waypoint must be passed.
internal sealed class CruiseSteering
{
    internal const double ArrivalRadius = 30;
    private const int MaxPacket = 192;

    private TimeSpan? _lastTurn;
    private int _turnSign;
    private double _speed;
    private MapPosition? _anchor;
    private TimeSpan _anchorAt;
    private double? _track;
    private double _pending, _command;
    private double? _observed;
    private TimeSpan _observedAt;

    internal void Reset()
    {
        _anchor = null;
        _lastTurn = null;
        _track = null;
        _turnSign = 0;
        _pending = _command = 0;
        _observed = null;
    }

    internal static bool PassedStraight(IReadOnlyList<MapPosition> points, int index, MapPosition fix)
    {
        if (index + 1 >= points.Count) return false;
        if (index == 0)
        {
            if (!StraightExit(points)) return false;
            var start = points[0];
            var next = points[1];
            if (!fix.SameMap(start)) return false;
            var length0 = start.DistanceTo(next);
            var ux = (next.X - start.X) / length0;
            var uy = (next.Y - start.Y) / length0;
            var progress = (fix.X - start.X) * ux + (fix.Y - start.Y) * uy;
            return progress >= 0 && progress <= length0 + ArrivalRadius
                && Math.Abs((fix.X - start.X) * uy - (fix.Y - start.Y) * ux) <= ArrivalRadius * 1.5;
        }
        var a = points[index - 1];
        var b = points[index];
        var c = points[index + 1];
        if (!a.SameMap(fix) || !b.SameMap(fix) || !c.SameMap(fix)) return false;
        var length = a.DistanceTo(b);
        if (length < 1 || Math.Abs(CameraSteering.Difference(CameraSteering.Bearing(a,b), CameraSteering.Bearing(b,c))) > 12) return false;
        var dx = (b.X - a.X) / length;
        var dy = (b.Y - a.Y) / length;
        var forward = (fix.X - b.X) * dx + (fix.Y - b.Y) * dy;
        var offset = Math.Abs((fix.X - b.X) * dy - (fix.Y - b.Y) * dx);
        return forward >= 0 && forward <= b.DistanceTo(c) + ArrivalRadius
            && offset <= ArrivalRadius * 1.5;
    }

    private static bool StraightExit(IReadOnlyList<MapPosition> p) =>
        p.Count >= 3 && p[0].SameMap(p[1]) && p[0].SameMap(p[2])
        && p[0].DistanceTo(p[1]) > 1 && p[1].DistanceTo(p[2]) > 1
        && Math.Abs(CameraSteering.Difference(CameraSteering.Bearing(p[0],p[1]),CameraSteering.Bearing(p[1],p[2]))) <= 12;

    internal double CommandDegrees => _command;

    // Compatibility for the original steering checks.
    internal sealed class OrbitGuard
    {
        private readonly CruiseTurnGuard _guard = new();
        internal bool Observe(int index, MapPosition target, MapPosition fix) => _guard.Observe(index,target,fix);
    }

    internal static MapPosition Aim(IReadOnlyList<MapPosition> points, int index, MapPosition fix, double pixelsPerSecond)
    {
        var target = points[index];
        var distance = fix.DistanceTo(target);
        var lookahead = Math.Clamp(pixelsPerSecond * 6, 150, 255);
        if (distance <= ArrivalRadius) return target;
        var hasIncoming = index > 0 && points[index - 1].SameMap(target) && points[index - 1].DistanceTo(target) > 1;
        var line = hasIncoming ? CameraSteering.Bearing(points[index - 1], target) : CameraSteering.Bearing(fix, target);
        var lead = Math.Clamp(pixelsPerSecond * 1.8, 45, 75);
        if (index + 1 < points.Count && fix.SameMap(target) && target.SameMap(points[index + 1]))
        {
            var next = points[index + 1];
            var length = target.DistanceTo(next);
            var exit = CameraSteering.Bearing(target, next);
            var bend = hasIncoming ? Math.Abs(CameraSteering.Difference(exit, line)) : 0;
            if (hasIncoming && distance < lead && length > ArrivalRadius && bend is >= 55 and <= 125)
            {
                // Lead the turn without advancing the waypoint or cutting a hairpin.
                var fraction = Math.Min(.5, (lead - distance) * .85 / length);
                return target with { X = target.X + (next.X - target.X) * fraction, Y = target.Y + (next.Y - target.Y) * fraction };
            }
            if (length > 1 && bend <= 12 && (hasIncoming || StraightExit(points)))
            {
                var ux = (next.X - target.X) / length;
                var uy = (next.Y - target.Y) / length;
                var along = (fix.X - target.X) * ux + (fix.Y - target.Y) * uy;
                var cross = Math.Abs((fix.X - target.X) * uy - (fix.Y - target.Y) * ux);
                if (along > 0 && along <= 650 && cross <= 200)
                {
                    // Aim ahead of the projection for a 25-degree intercept on a long straight.
                    var ahead = Math.Max(Math.Clamp(pixelsPerSecond * 4, 90, 190), cross / .466307658);
                    return AlongStraight(points, index, along + ahead, exit);
                }
            }
        }
        if (distance >= lookahead) return target;
        // A resumed slice has no incoming leg. Use the outgoing line if its next two legs agree.
        if (index == 0 && points.Count > 2 && distance < 55 && target.SameMap(points[1]) && target.SameMap(points[2]))
        {
            var exit = CameraSteering.Bearing(target, points[1]);
            if (StraightExit(points))
                line = exit;
        }
        return AlongStraight(points, index, lookahead - distance, line);
    }

    private static MapPosition AlongStraight(IReadOnlyList<MapPosition> points, int index, double remaining, double line)
    {
        var target = points[index];
        var aim = target;
        for (var i = index + 1; i < points.Count && remaining > 0; i++)
        {
            var next = points[i];
            if (!aim.SameMap(next)) break;
            var length = aim.DistanceTo(next);
            if (length < .01) continue;
            if (Math.Abs(CameraSteering.Difference(CameraSteering.Bearing(aim, next), line)) > 12) break;
            var fraction = Math.Min(1, remaining / length);
            aim = target with { X = aim.X + (next.X - aim.X) * fraction, Y = aim.Y + (next.Y - aim.Y) * fraction };
            remaining -= length;
        }
        return aim;
    }

    internal int Plan(IReadOnlyList<MapPosition> points, int index, MapPosition fix, TimeSpan stamp,
        double? arrow, double? nominalSpeed, double? gain, out double error, out double aimDistance)
    {
        if (_anchor is null || !_anchor.SameMap(fix) || stamp <= _anchorAt || (stamp - _anchorAt).TotalSeconds > 1.5)
        {
            _anchor = fix;
            _anchorAt = stamp;
            _track = null;
        }
        else if ((stamp - _anchorAt).TotalSeconds >= .55)
        {
            var moved = fix.DistanceTo(_anchor);
            var rate = moved / (stamp - _anchorAt).TotalSeconds;
            _track = moved >= 8 && rate <= 180 ? CameraSteering.Bearing(_anchor, fix) : null;
            if (_track.HasValue) _speed = _speed == 0 ? rate : .8 * _speed + .2 * rate;
            _anchor = fix;
            _anchorAt = stamp;
        }
        var speed = nominalSpeed is > 0 ? nominalSpeed.Value : _speed > 0 ? _speed : 32;
        var aim = Aim(points, index, fix, speed);
        var bearing = CameraSteering.Bearing(fix, aim);
        aimDistance = fix.DistanceTo(aim);
        var heading = arrow ?? _track ?? bearing;
        if (_track is { } track && arrow.HasValue && Math.Abs(CameraSteering.Difference(track, heading)) <= 22)
            heading += .4 * CameraSteering.Difference(track, heading);
        if (_lastTurn is { } last && (stamp - last).TotalSeconds > .8) _pending = 0;
        if (arrow is { } measured && _observed is { } before && stamp > _observedAt)
        {
            var change = CameraSteering.Difference(measured, before);
            if (Math.Sign(change) == Math.Sign(_pending))
                _pending -= Math.CopySign(Math.Min(Math.Abs(_pending), Math.Abs(change)), change);
        }
        _observed = arrow;
        _observedAt = stamp;
        var raw = CameraSteering.Difference(bearing, heading);
        error = raw - Math.Clamp(_pending, -20, 20);
        var angle = Math.Abs(error);
        var distance = fix.DistanceTo(points[index]);
        if (!double.IsFinite(error) || distance <= ArrivalRadius || raw * error <= 0) return 0;
        var direct = CameraSteering.Difference(CameraSteering.Bearing(fix, points[index]), heading);
        var directMiss = Math.Abs(direct) >= 90 || Math.Abs(Math.Sin(direct * Math.PI / 180)) * distance > 26;
        if (!directMiss && (angle <= 10 || angle < 90 && Math.Sin(angle * Math.PI / 180) * aimDistance < 24)) return 0;
        if (angle < 3) return 0;
        var pause = angle >= 45 ? .28 : angle >= 26 ? .36 : .85;
        if (Math.Sign(error) != _turnSign && angle < 35) pause = .95;
        if (_lastTurn is { } sent && (stamp - sent).TotalSeconds < pause) return 0;
        var tightBend = aim == points[index] && distance < 60 && Math.Abs(raw) > 40;
        var limit = angle >= 45 ? (tightBend ? 18 : 16) : angle >= 26 ? 12 : 9;
        var degrees = Math.Min(limit, angle * .62);
        var response = gain ?? .125;
        var delta = Math.Clamp(CameraSteering.MouseDelta(Math.CopySign(degrees, error), response), -MaxPacket, MaxPacket);
        _command = delta * response;
        return delta;
    }

    internal void Sent(TimeSpan at, double error)
    {
        _lastTurn = at;
        _turnSign = Math.Sign(error);
        _pending = Math.Clamp(_pending + _command, -150, 150);
    }
}
