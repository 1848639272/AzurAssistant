using AzurAssistant.Contracts;

namespace AzurAssistant.Runtime;

/// <summary>Describes a transient game overlay that clears itself without input.</summary>
public sealed record FrameInterruptionPolicy(Func<FrameSnapshot, bool> IsVisible, TimeSpan MinimumWait, string Message);

/// <summary>One run's observation gate. Called serially by the capture loop, independently of task reads and delays.</summary>
internal sealed class FrameInterruption(FrameInterruptionPolicy policy, TaskPauseController execution,
    Action releaseInput, Action<string> log, Action<string> fail)
{
    private static readonly TimeSpan ClearInterval = TimeSpan.FromMilliseconds(200);
    private TimeSpan? _started;
    private TimeSpan _lastFrame, _observedWait;
    private FrameSnapshot? _firstClear;

    public async Task ObserveAsync(FrameSnapshot frame, bool black, CancellationToken token)
    {
        var visible = !black && policy.IsVisible(frame);
        var now = frame.SystemTimestamp;
        if (_started is null)
        {
            if (!visible || !execution.SetFrameInterruption(true)) return;
            _started = _lastFrame = now;
            _observedWait = TimeSpan.Zero;
            _firstClear = null;
            log(policy.Message);
            await execution.ReleaseForInterruptionAsync(releaseInput, token).ConfigureAwait(false);
            return;
        }
        if (!execution.IsPaused) _observedWait += now - _lastFrame;
        _lastFrame = now;
        if (black || visible || now - _started < policy.MinimumWait)
            _firstClear = null;
        else if (_firstClear is null || !_firstClear.SameViewport(frame))
            _firstClear = frame;
        else if (frame.Id > _firstClear.Id && now - _firstClear.SystemTimestamp >= ClearInterval)
        {
            _firstClear = null;
            _started = null;
            if (execution.SetFrameInterruption(false)) log("提示已消失，重新观察当前步骤");
            return;
        }
        if (_observedWait >= policy.MinimumWait + TimeSpan.FromSeconds(45))
            Stop("持续未能确认提示消失，已停止当前任务");
    }

    public void CaptureEnded(PreviewSnapshot terminal)
    {
        if (_started is not null) Stop($"等待提示消失期间画面采集已结束：{terminal.Message}");
    }

    private void Stop(string reason)
    {
        _started = null;
        _firstClear = null;
        // Cancel before lifting the gate so an old observation can never trigger cleanup input.
        fail(reason);
        execution.SetFrameInterruption(false);
    }
}
