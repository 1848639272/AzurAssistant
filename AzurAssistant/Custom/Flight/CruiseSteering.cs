namespace AzurAssistant.Game.Navigation;

// Aim farther along a straight line without changing which waypoint must be passed.
internal sealed class CruiseSteering
{
    internal const double ArrivalRadius = 30;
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
        if (length < 1 || Math.Abs(CaptureCameraSteering.Difference(CaptureCameraSteering.Bearing(a,b), CaptureCameraSteering.Bearing(b,c))) > 12) return false;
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
        && Math.Abs(CaptureCameraSteering.Difference(CaptureCameraSteering.Bearing(p[0],p[1]),CaptureCameraSteering.Bearing(p[1],p[2]))) <= 12;

    internal double CommandDegrees => _command;

    // Compatibility for the original steering checks.
    internal sealed class OrbitGuard
    {
        private readonly CaptureCruiseTurnGuard _guard = new();
        internal bool Observe(int index, MapPosition target, MapPosition fix) => _guard.Observe(index,target,fix);
    }

    internal static MapPosition Aim(IReadOnlyList<MapPosition> points, int index, MapPosition fix, double pixelsPerSecond)
    {
        var target = points[index];
        var distance = fix.DistanceTo(target);
        var lookahead = Math.Clamp(pixelsPerSecond * 6, 150, 255);
        if (distance <= ArrivalRadius) return target;
        if (index+1 < points.Count && fix.SameMap(target) && target.SameMap(points[index+1]))
        {
            var next = points[index+1];
            var length = target.DistanceTo(next);
            if (length > 1)
            {
                var ux = (next.X-target.X)/length;
                var uy = (next.Y-target.Y)/length;
                var along = (fix.X-target.X)*ux+(fix.Y-target.Y)*uy;
                var cross = Math.Abs((fix.X-target.X)*uy-(fix.Y-target.Y)*ux);
                var incoming = index > 0 && points[index-1].SameMap(target) && points[index-1].DistanceTo(target)>1
                    ? CaptureCameraSteering.Bearing(points[index-1],target) : (double?)null;
                var bend = incoming.HasValue ? Math.Abs(CaptureCameraSteering.Difference(CaptureCameraSteering.Bearing(target,next),incoming.Value)) : 0;
                // Keep the preview inside the arrival disk. A reversal must reach the vertex first.
                var lead = Math.Clamp(pixelsPerSecond * 1.8, 45, 75);
                if (incoming.HasValue && bend is >= 25 and < 165 && distance < lead && length > ArrivalRadius)
                {
                    var fraction = Math.Min(.5, Math.Min(ArrivalRadius, (lead-distance)*.85) / length);
                    return target with { X=target.X+(next.X-target.X)*fraction, Y=target.Y+(next.Y-target.Y)*fraction };
                }
                if (along is > 0 and <= 650 && cross <= 200 && bend <= 12 && (incoming.HasValue || StraightExit(points)))
                {
                    // tan(25 degrees) ~= 0.466. Keep the intercept ahead even when the old target is behind.
                    var ahead = InterceptLead(pixelsPerSecond,cross);
                    return AlongStraight(points,index,along+ahead,CaptureCameraSteering.Bearing(target,next));
                }
            }
        }
        if (distance >= lookahead) return target;
        var line = index > 0 && points[index - 1].SameMap(target) && points[index - 1].DistanceTo(target) > 1
            ? CaptureCameraSteering.Bearing(points[index - 1], target) : CaptureCameraSteering.Bearing(fix, target);
        // A resumed slice has no incoming leg. Use the outgoing line if its next two legs agree.
        if (index == 0 && points.Count > 2 && distance < 55 && target.SameMap(points[1]) && target.SameMap(points[2]))
        {
            var exit = CaptureCameraSteering.Bearing(target, points[1]);
            if (StraightExit(points))
                line = exit;
        }
        return AlongStraight(points,index,lookahead-distance,line);
    }

    internal static double InterceptLead(double pixelsPerSecond,double cross) =>
        Math.Max(Math.Clamp(pixelsPerSecond * 4, 90, 190), cross / .466307658);

    internal static MapPosition AlongStraight(IReadOnlyList<MapPosition> points, int index, double remaining, double line)
    {
        var target = points[index];
        var aim = target;
        for (var i = index + 1; i < points.Count && remaining > 0; i++)
        {
            var next = points[i];
            if (!aim.SameMap(next)) break;
            var length = aim.DistanceTo(next);
            if (length < .01) continue;
            if (Math.Abs(CaptureCameraSteering.Difference(CaptureCameraSteering.Bearing(aim, next), line)) > 12) break;
            var fraction = Math.Min(1, remaining / length);
            aim = target with { X = aim.X + (next.X - aim.X) * fraction, Y = aim.Y + (next.Y - aim.Y) * fraction };
            remaining -= length;
        }
        return aim;
    }

    internal int Plan(IReadOnlyList<MapPosition> points, int index, MapPosition fix, TimeSpan stamp,
        double? arrow, double? nominalSpeed, double? gain, out double error, out double aimDistance)
    {
        var continuing = _anchor is not null && _anchor.SameMap(fix) && stamp > _anchorAt && (stamp - _anchorAt).TotalSeconds <= 1.5;
        if (!continuing)
        {
            _anchor = fix;
            _anchorAt = stamp;
            _track = null;
        }
        else if (_anchor is not null && (stamp - _anchorAt).TotalSeconds >= .55)
        {
            var moved = fix.DistanceTo(_anchor);
            var rate = moved / (stamp - _anchorAt).TotalSeconds;
            _track = moved >= 8 && rate <= 180 ? CaptureCameraSteering.Bearing(_anchor, fix) : null;
            if (_track.HasValue) _speed = _speed == 0 ? rate : .8 * _speed + .2 * rate;
            _anchor = fix;
            _anchorAt = stamp;
        }
        var speed = nominalSpeed is > 0 ? nominalSpeed.Value : _speed > 0 ? _speed : 32;
        var aim = Aim(points, index, fix, speed);
        var bearing = CaptureCameraSteering.Bearing(fix, aim);
        aimDistance = fix.DistanceTo(aim);
        var heading = arrow ?? _track ?? bearing;
        if (_track is { } track && arrow.HasValue && Math.Abs(CaptureCameraSteering.Difference(track, heading)) <= 22)
            heading += .4 * CaptureCameraSteering.Difference(track, heading);
        if (_lastTurn is { } last && (stamp - last).TotalSeconds > .8) _pending = 0;
        if (arrow is { } measured && _observed is { } before && stamp > _observedAt)
        {
            var change = CaptureCameraSteering.Difference(measured, before);
            if (Math.Sign(change) == Math.Sign(_pending))
                _pending -= Math.CopySign(Math.Min(Math.Abs(_pending), Math.Abs(change)), change);
        }
        _observed = arrow;
        _observedAt = stamp;
        var raw = CaptureCameraSteering.Difference(bearing, heading);
        error = CaptureCameraSteering.Difference(raw, _pending);
        var angle = Math.Abs(error);
        var distance = fix.DistanceTo(points[index]);
        if (!double.IsFinite(error) || distance <= ArrivalRadius || raw * error <= 0) return 0;
        var direct = CaptureCameraSteering.Difference(CaptureCameraSteering.Bearing(fix, points[index]), heading);
        var directMiss = Math.Abs(direct) >= 90 || Math.Abs(Math.Sin(direct * Math.PI / 180)) * distance > 26;
        var corner = CruiseRejoin.OnTurnExit(points,index,fix);
        var preview = aim != points[index] && distance < 85 && aim.DistanceTo(points[index]) <= 30.01;
        var turning = corner || preview;
        if (!turning && !directMiss && (angle <= 10 || angle < 90 && Math.Sin(angle * Math.PI / 180) * aimDistance < 24)) return 0;
        if (angle < (turning ? 5 : 3)) return 0;
        var pause = turning ? (angle >= 20 ? .09 : .25) : angle >= 45 ? .14 : angle >= 26 ? .32 : .85;
        if (Math.Sign(error) != _turnSign && angle < 35) pause = turning ? .32 : .95;
        if (_lastTurn is { } sent && (stamp - sent).TotalSeconds < pause) return 0;
        var limit = turning && continuing ? 24 : angle >= 45 ? 18 : angle >= 26 ? 14 : 9;
        var degrees = Math.Min(limit, angle * .62);
        var response = gain ?? .125;
        var delta = Math.Clamp(CaptureCameraSteering.MouseDelta(Math.CopySign(degrees, error), response), -192, 192);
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
