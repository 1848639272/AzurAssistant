using AzurAssistant.Contracts;
using AzurAssistant.Vision;

namespace AzurAssistant.Game.Combat;

/// <summary>连续性仅属于一次遭遇和同一视口。待确认的目标既不授权攻击，也不代表已清场。</summary>
internal enum FieldTargetState { Absent, Pending, Present }

internal sealed class FieldTargetTracker
{
    private bool _lost;
    private ClientPoint? _marker;
    private TimeSpan? _lastMarkerAt, _lockOnlySince;

    internal void Reset()
    {
        _lost = false;
        _marker = null;
        _lastMarkerAt = _lockOnlySince = null;
    }

    internal FieldTargetState Observe(TimeSpan stamp, bool hasBar, ClientPoint? marker)
    {
        if (hasBar)
        {
            var pending = _lost;
            Reset();
            return pending ? FieldTargetState.Pending : FieldTargetState.Present;
        }
        if (marker is null)
        {
            _marker = null;
            _lost = true;
            return FieldTargetState.Absent;
        }

        var continuous = _lastMarkerAt is { } previous && stamp > previous &&
            stamp - previous <= TimeSpan.FromMilliseconds(500) && _marker is { } last &&
            TargetLockMarker.Nearby(last, marker.Value);
        _lastMarkerAt = stamp;
        _marker = marker;
        _lost = false;
        _lockOnlySince ??= stamp;

        // 长时间仅见锁星时留出安静窗口，避免技能特效不断重新触发攻击。
        var elapsed = stamp - _lockOnlySince.Value;
        if (elapsed >= TimeSpan.FromSeconds(2))
        {
            if (elapsed >= TimeSpan.FromMilliseconds(2600) && continuous) _lockOnlySince = stamp;
            return FieldTargetState.Pending;
        }
        return continuous ? FieldTargetState.Present : FieldTargetState.Pending;
    }
}
