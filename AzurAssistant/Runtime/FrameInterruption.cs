using AzurAssistant.Contracts;
using System.Drawing;

namespace AzurAssistant.Runtime;

/// <summary>Describes a transient game overlay that clears itself without input.</summary>
public sealed record FrameInterruptionPolicy(Func<FrameSnapshot, bool> IsVisible, TimeSpan MinimumWait, string Message)
{
    public Func<FrameSnapshot, Rectangle?>? Locate { get; init; }
}

/// <summary>One run's observation gate. Called serially by the capture loop, independently of task reads and delays.</summary>
internal sealed class FrameInterruption(FrameInterruptionPolicy policy, TaskPauseController execution,
    Action releaseInput, Action<string> log, Action<string> fail)
{
    private static readonly TimeSpan ClearInterval = TimeSpan.FromMilliseconds(200);
    private readonly object _gate = new();
    private TimeSpan? _checkAt;
    private TimeSpan? _blackSince;
    private Rectangle? _required;
    private bool _releasePending;
    private FrameSnapshot? _firstClear;

    public FrameSnapshot ForObservation(FrameSnapshot frame)
    {
        if (policy.Locate is not { } locate) return frame;
        var bounds = new Lazy<Rectangle?>(() => locate(frame));
        return frame with { DeferRegion = area =>
        {
            if (bounds.Value is not { } banner || !banner.IntersectsWith(area)) return false;
            lock (_gate)
            {
                if (execution.IsObservationCurrent(frame)) Start(frame, area);
                return true;
            }
        } };
    }

    private void Start(FrameSnapshot frame, Rectangle? area)
    {
        if (!execution.SetFrameInterruption(true)) return;
        _required = area;
        _checkAt = frame.SystemTimestamp + policy.MinimumWait;
        _firstClear = null;
        _blackSince = null;
        _releasePending = true;
        log(policy.Message);
    }

    public async Task ObserveAsync(FrameSnapshot frame, bool black, CancellationToken token)
    {
        bool release;
        lock (_gate)
        {
            if (_checkAt is null && policy.Locate is null && !black && policy.IsVisible(frame)) Start(frame, null);
            if (_checkAt is not { } due) return;
            release = _releasePending;
            _releasePending = false;
            var now = frame.SystemTimestamp;
            if (black) _blackSince ??= now;
            else _blackSince = null;
            if (_blackSince.HasValue && now - _blackSince.Value >= TimeSpan.FromSeconds(45))
            {
                Stop("等待提示期间画面持续全黑，无法重新观察当前目标");
                return;
            }
            if (black || now < due) _firstClear = null;
            else if (_required is { } area ? policy.Locate!(frame)?.IntersectsWith(area) == true : policy.IsVisible(frame))
            {
                _firstClear = null;
                _checkAt = now + policy.MinimumWait;
            }
            else if (_firstClear is null || !_firstClear.SameViewport(frame)) _firstClear = frame;
            else if (frame.Id > _firstClear.Id && now - _firstClear.SystemTimestamp >= ClearInterval)
            {
                _firstClear = null;
                _checkAt = null;
                if (execution.SetFrameInterruption(false)) log("提示遮挡已解除，重新观察当前步骤");
            }
        }
        if (release) await execution.ReleaseForInterruptionAsync(releaseInput, token).ConfigureAwait(false);
    }

    public void CaptureEnded(PreviewSnapshot terminal)
    {
        lock (_gate)
            if (_checkAt.HasValue) Stop($"等待提示消失期间画面采集已结束：{terminal.Message}");
    }

    private void Stop(string reason)
    {
        _checkAt = null;
        _firstClear = null;
        // Cancel before lifting the gate so an old observation can never trigger cleanup input.
        fail(reason);
        execution.SetFrameInterruption(false);
    }
}
