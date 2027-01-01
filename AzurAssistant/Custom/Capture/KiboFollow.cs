namespace AzurAssistant.Features.Routes;

// Camera control uses the newest observation. OCR and throw authorization have separate gates.
internal sealed class KiboFollow
{
    private (int X, int Y, TimeSpan Stamp)? _last;
    private (int X, int Y)? _sentAt;
    private TimeSpan _sent;
    private int _unanswered;
    internal bool Continuous { get; private set; }
    internal int Moves { get; private set; }
    internal bool Stalled => _unanswered >= 2;

    internal void Lost()
    {
        _last = null;
        _sentAt = null;
        _unanswered = 0;
        Continuous = false;
    }

    internal (int X,int Y) TrackRoute(int x, int y, TimeSpan stamp, bool centered, bool approach)
    {
        if (_last is { } previous && stamp <= previous.Stamp) return default;
        if (Stalled && stamp - _sent >= TimeSpan.FromMilliseconds(450))
        {
            _sentAt = null;
            _unanswered = 0;
        }
        var before = _last;
        var cross = before is { } last && (x-960)*(last.X-960)<0;
        var move = Update(x, approach ? 540 : y, stamp, centered || (approach && cross), 28, 1200);
        return (move.X, approach ? 0 : Math.Clamp(move.Y,-12,12));
    }

    internal (int X, int Y) Update(int x, int y, TimeSpan stamp, bool centered, int limit = 30, int maxGapMs = 320)
    {
        var previous = _last;
        Continuous = false;
        if (previous is { } last && stamp <= last.Stamp) return default;
        _last = (x, y, stamp);
        if (previous is not { } p) return default;
        var ms = (stamp - p.Stamp).TotalMilliseconds;
        var dx = x - p.X;
        var dy = y - p.Y;
        if (ms > maxGapMs || Math.Abs(dx) > 155 || Math.Abs(dy) > 130) return default;
        Continuous = true;
        if (centered)
        {
            _sentAt = null;
            _unanswered = 0;
            return default;
        }
        if (_sentAt is { } old)
        {
            if ((stamp - _sent).TotalMilliseconds < 32) return default;
            if (Math.Abs(old.X - x) <= 3 && Math.Abs(old.Y - y) <= 3)
            {
                if ((stamp - _sent).TotalMilliseconds < 100 || Stalled) return default;
                if (++_unanswered >= 2) return default;
            }
            else _unanswered = 0;
        }
        int Axis(int error, int motion)
        {
            if (Math.Abs(error) <= 16) return 0;
            // Lead only outward motion. An approaching target or a direction reversal uses current error.
            var lead = Math.Sign(error) == Math.Sign(motion) ? Math.Clamp(motion * 32 / Math.Max(16,ms), -22,22) : 0;
            return Math.Clamp((int)Math.Round((error + lead) / 5.5), -limit, limit);
        }
        var move = (Axis(x - 960,dx), Axis(y - 540,dy));
        if (move == default) return default;
        _sent = stamp;
        _sentAt = (x,y);
        Moves++;
        return move;
    }
}
