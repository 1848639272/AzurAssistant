using AzurAssistant.Contracts;

namespace AzurAssistant.Features.Commissions;

internal readonly record struct DungeonMove(int X = 0, int Y = 0, int ForwardMs = 0);

/// <summary>Steers by changes in the on-screen bearing, never by treating the bearing as a camera yaw.</summary>
internal sealed class DungeonSteering
{
    private int _pitch, _misses, _turns, _steps, _searches, _stalled, _farther;
    private int _sign = 1, _lastTurn;
    private int? _meters;
    private double? _bearing, _response;
    private int _stepsAtProgress;
    private int? _lastY;
    private int _frontFrames, _rimCorrections, _rimWait;
    private int? _rimDistance;
    private bool _checkProgress;
    internal bool NeedsDistance => _checkProgress || _steps % 3 == 0;

    internal DungeonMove Next(DungeonGuide guide, bool investigating = false)
    {
        if (guide.Prompt) { _frontFrames = 0; return default; }
        // 屏幕边缘的投影不代表真实朝向。先抬镜头，仍居中时只探测一小步，随后必须看到距离缩短。
        if (investigating && guide.Marker is { Center.Y: <= 200 } rim && Math.Abs(rim.Center.X - 960) <= 52)
        {
            _pitch = 2;
            _lastTurn = 0;
            _bearing = null;
            if (_rimCorrections++ < 2)
            {
                _frontFrames = 0;
                _checkProgress = true;
                return new(Y: -120);
            }
            if (guide.Meters is not > 0 || _rimDistance is int last && guide.Meters >= last)
            {
                _frontFrames = 0;
                if (++_rimWait > 3) throw new CommissionStepException("调查标记贴边，未确认靠近目标，停止移动", false);
                return default;
            }
            if (++_frontFrames < 2) return default;
            _frontFrames = _rimWait = 0;
            _meters = _rimDistance = guide.Meters;
            _steps++;
            _stepsAtProgress = _steps;
            _checkProgress = true;
            return new(ForwardMs: 120);
        }
        if (_pitch < 2)
        {
            _pitch++;
            return new(Y: 105);
        }
        if (guide.Marker is not { Center: var point })
        {
            _frontFrames = 0;
            _bearing = null;
            _lastTurn = 0;
            if (++_misses <= 2) return default;
            if (_misses > 10) throw new CommissionStepException("副本目标图标丢失，停止移动", false);
            return new(X: _misses < 6 ? 65 : -65);
        }

        _misses = 0;
        var dx = point.X - 960;
        var ahead = 540 - point.Y;
        var bearing = Math.Atan2(dx, ahead) * 180 / Math.PI;
        if (_bearing is double prior && _lastTurn != 0)
        {
            var change = Math.IEEERemainder(prior - bearing, 360);
            if (Math.Abs(change) is >= 2 and < 85)
            {
                var observed = change / _lastTurn;
                var sign = Math.Sign(observed);
                var response = Math.Clamp(Math.Abs(observed), .06, 1.5);
                _response = _sign == sign && _response is double old ? (old + response) / 2 : response;
                _sign = sign;
                _stalled = 0;
            }
            else if (++_stalled > 7) throw new CommissionStepException("转向后目标方位没有可靠变化", false);
        }
        _bearing = bearing;
        _lastTurn = 0;

        if (Math.Abs(dx) < 55 && Math.Abs(ahead) < 65)
        {
            _frontFrames = 0;
            if (++_turns > 8) throw new CommissionStepException("目标被角色遮挡，未能确认前方", false);
            return new(Y: 50);
        }
        if (ahead < 65 || Math.Abs(dx) > 52 || Math.Abs(bearing) > 10)
        {
            _frontFrames = 0;
            if (++_turns > 35) throw new CommissionStepException("副本转向未能收敛，停止移动", false);
            var size = _response is double gain ? Math.Clamp((int)(.65 * Math.Abs(bearing) / gain), 12, 180)
                : _turns == 1 ? 55 : 90;
            _lastTurn = (dx < 0 ? -1 : 1) * _sign * size;
            return new(X: _lastTurn);
        }

        _rimDistance = null;
        _rimWait = 0;
        if (guide.Meters is int meters)
        {
            if (investigating && _checkProgress && _meters is int previous && meters > previous + 1)
            {
                if (++_farther >= 2) throw new CommissionStepException("调查目标距离连续增大，停止移动", false);
                _frontFrames = 0;
                return default;
            }
            _checkProgress = false;
            if (_meters is null || meters < _meters) { _stepsAtProgress = _steps; _farther = 0; }
            else if (meters > _meters && ++_farther >= 2) return Reacquire();
            _meters = meters;
        }
        // A centered marker can stay on the screen rim for several meters. Bound steps even without a distance reading.
        if (_meters is null && _lastY is int y && point.Y > y + 10) _stepsAtProgress = _steps;
        _lastY = point.Y;
        if (_steps - _stepsAtProgress >= 12) return Reacquire();
        if (++_frontFrames < 2) return default;
        _turns = 0;
        _steps++;
        _checkProgress = investigating;
        return new(ForwardMs: _meters is <= 3 ? 95 : 210);
    }

    private DungeonMove Reacquire()
    {
        if (++_searches > 1) throw new CommissionStepException("副本目标距离未缩短，停止移动", false);
        _frontFrames = _farther = 0;
        _stepsAtProgress = _steps;
        _meters = null;
        return new(Y: 70);
    }
}
