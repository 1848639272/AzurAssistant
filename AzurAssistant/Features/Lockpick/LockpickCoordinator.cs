using System.Diagnostics;
using System.Runtime.InteropServices;
using AzurAssistant.Contracts;
using AzurAssistant.Features.Realtime;
using Microsoft.Win32.SafeHandles;

namespace AzurAssistant.Features.Lockpick;

/// <summary>
/// High-priority realtime minigame coordinator for 宝箱开锁.
/// Requests expedited frames while active, tracks key velocity with direction-reversal reset,
/// predicts target bar intersection with press-lead compensation, and clicks at sub-frame precision.
/// </summary>
public sealed class LockpickCoordinator(ILockpickPageGate pageGate, ILockpickRecognizer recognizer,
    LockpickTiming? timing = null, Func<TimeSpan>? clock = null,
    Func<TimeSpan, CancellationToken, Task>? delayAsync = null,
    ILockpickDebugCapture? debug = null) : IRealtimeMiniGame
{
    private sealed class TrackedBar(int top, int bottom)
    {
        public int Top { get; set; } = top;
        public int Bottom { get; set; } = bottom;
        public int Height => Bottom - Top + 1;
        public double Center => (Top + Bottom) * 0.5;
        public int MissingFrames { get; set; }
        public TimeSpan SuppressedUntil { get; set; } = TimeSpan.MinValue;
    }

    private readonly LockpickTiming _timing = timing ?? LockpickTiming.Default;
    private readonly Func<TimeSpan> _clock = clock ?? (() => TimeSpan.FromSeconds((double)Stopwatch.GetTimestamp() / Stopwatch.Frequency));
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync = delayAsync ?? HighResolutionDelayAsync;

    private bool _inside;
    private int _exitMisses;
    private bool _clearedReported;
    private TimeSpan _refreshBlockedUntil;
    private TimeSpan _lastClickStartedAt = TimeSpan.MinValue;
    private string? _inputWaitReason;
    private readonly List<TrackedBar> _trackedBars = [];
    private readonly List<(TimeSpan At, double Y)> _keySamples = [];

    public string Id => "lockpick";
    public string DisplayName => "宝箱开锁";
    public MiniGamePriority Priority => MiniGamePriority.High;
    public TimeSpan IdleProbeInterval => _timing.IdleProbeInterval;
    public bool IsActive => _inside;
    public bool WantsExpeditedFrames => _inside;

    public async Task<bool> TryHandleAsync(FrameSnapshot frame, TaskContext context, CancellationToken token)
    {
        if (!_inside)
        {
            if (!pageGate.IsLockpickPage(frame)) return false;
            var initial = recognizer.Observe(frame);
            if (initial.KeyY is null || initial.Bars.Count == 0) return false;

            EnterSession(frame, initial, context);
            return true;
        }

        if (!pageGate.IsActiveFast(frame))
        {
            if (++_exitMisses < _timing.ExitConfirmMisses) return true;
            if (debug is not null)
                debug.SaveOnExit(context, frame, "page-gate-exit", "已退出宝箱开锁界面", pageGate.Inspect(frame));
            ExitSession(context, "已退出宝箱开锁");
            return false;
        }
        _exitMisses = 0;

        frame = await RefreshAsync(frame, context, token).ConfigureAwait(false) ?? frame;
        debug?.Observe(frame);

        var obs = recognizer.Observe(frame);
        SyncTrackedBars(obs, context, frame.SystemTimestamp);

        if (_trackedBars.Count == 0)
        {
            if (!_clearedReported)
            {
                _clearedReported = true;
                context.Log("所有白条已消除，等待开锁完成");
            }
            return true;
        }
        _clearedReported = false;

        if (obs.KeyY is not { } keyY) return true;

        var velocity = UpdateKeyMotion(frame.SystemTimestamp, keyY);
        var now = _clock();
        if (!TryPickTarget(frame.SystemTimestamp, now, keyY, velocity, out var targetBar, out var waitMs)
            || targetBar is null)
            return true;

        if (waitMs > 1.0)
        {
            await _delayAsync(TimeSpan.FromMilliseconds(waitMs), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
        }

        var clickStarted = _clock();
        try
        {
            try
            {
                await context.Input.ClickAsync(frame, LockpickLayout.SafeClickPoint, token).ConfigureAwait(false);
            }
            catch (InputUnavailableException ex) when (ex.Message.Contains("限制鼠标移动范围", StringComparison.Ordinal))
            {
                await context.Input.ClickCurrentAsync(frame, token).ConfigureAwait(false);
            }
        }
        catch (InputUnavailableException ex)
        {
            if (_inputWaitReason != ex.Message)
            {
                context.Log("宝箱开锁等待：" + ex.Message);
                _inputWaitReason = ex.Message;
            }
            debug?.Record(clickStarted, "input-skip", ex.Message);
            return true;
        }

        _inputWaitReason = null;
        var finishedAt = _clock();
        targetBar.SuppressedUntil = finishedAt + TimeSpan.FromMilliseconds(_timing.SameBarSuppressMilliseconds);
        _lastClickStartedAt = clickStarted;
        _keySamples.Clear();

        var vText = velocity is { } v ? $"{v:F0}px/s" : "静止";
        var detail = $"keyY={keyY:F1}, v={vText}, bar={targetBar.Top}..{targetBar.Bottom}(c={targetBar.Center:F1}), wait={waitMs:F1}ms";
        debug?.Record(clickStarted, "click", detail);
        context.Log($"自动开锁点击：{detail}");
        return true;
    }

    public void Invalidate()
    {
        _inside = false;
        _exitMisses = 0;
        _clearedReported = false;
        _refreshBlockedUntil = TimeSpan.Zero;
        _lastClickStartedAt = TimeSpan.MinValue;
        _inputWaitReason = null;
        _trackedBars.Clear();
        _keySamples.Clear();
        debug?.Reset();
    }

    public void Dispose() => Invalidate();

    private void EnterSession(FrameSnapshot frame, LockpickObservation initial, TaskContext context)
    {
        _inside = true;
        _exitMisses = 0;
        _clearedReported = false;
        _refreshBlockedUntil = TimeSpan.Zero;
        _lastClickStartedAt = TimeSpan.MinValue;
        _inputWaitReason = null;
        _trackedBars.Clear();
        foreach (var bar in initial.Bars)
            _trackedBars.Add(new TrackedBar(bar.Top, bar.Bottom));
        _keySamples.Clear();
        if (initial.KeyY is { } ky)
            _keySamples.Add((frame.SystemTimestamp, ky));

        debug?.Reset();
        debug?.Observe(frame);
        debug?.Record(frame.SystemTimestamp, "enter", $"keyY={initial.KeyY:F1}, bars={_trackedBars.Count}");
        context.Log($"已进入宝箱开锁，识别到 {_trackedBars.Count} 个目标白条");
    }

    private void ExitSession(TaskContext context, string reason)
    {
        _inside = false;
        _exitMisses = 0;
        _clearedReported = false;
        _refreshBlockedUntil = TimeSpan.Zero;
        _lastClickStartedAt = TimeSpan.MinValue;
        _inputWaitReason = null;
        _trackedBars.Clear();
        _keySamples.Clear();
        debug?.Reset();
        context.Log(reason);
    }

    private void SyncTrackedBars(LockpickObservation obs, TaskContext context, TimeSpan timestamp)
    {
        var matchedObserved = new bool[obs.Bars.Count];
        var matchedTracked = new bool[_trackedBars.Count];

        // Greedy closest-center matching within radius.
        for (var t = 0; t < _trackedBars.Count; t++)
        {
            var tracked = _trackedBars[t];
            var bestIdx = -1;
            var bestDist = double.MaxValue;
            for (var o = 0; o < obs.Bars.Count; o++)
            {
                if (matchedObserved[o]) continue;
                var dist = Math.Abs(obs.Bars[o].Center - tracked.Center);
                if (dist <= _timing.SameBarMatchRadiusPixels && dist < bestDist)
                {
                    bestDist = dist;
                    bestIdx = o;
                }
            }

            if (bestIdx >= 0)
            {
                matchedObserved[bestIdx] = true;
                matchedTracked[t] = true;
                tracked.MissingFrames = 0;
                var observed = obs.Bars[bestIdx];
                // Preserve canonical bounds while the key shaft overlaps or borders the bar.
                var keyClear = obs.KeyY is not { } ky
                    || ky < tracked.Top - 20.0
                    || ky > tracked.Bottom + 20.0;
                if (keyClear)
                {
                    tracked.Top = observed.Top;
                    tracked.Bottom = observed.Bottom;
                }
            }
        }

        for (var t = _trackedBars.Count - 1; t >= 0; t--)
        {
            if (matchedTracked[t]) continue;
            _trackedBars[t].MissingFrames++;
            if (_trackedBars[t].MissingFrames >= _timing.BarLostConfirmFrames)
            {
                var removed = _trackedBars[t];
                _trackedBars.RemoveAt(t);
                debug?.Record(timestamp, "bar-cleared", $"{removed.Top}..{removed.Bottom}, remaining={_trackedBars.Count}");
                context.Log($"已命中白条（剩余 {_trackedBars.Count} 个）");
            }
        }

        for (var o = 0; o < obs.Bars.Count; o++)
        {
            if (matchedObserved[o]) continue;
            var observed = obs.Bars[o];
            if (observed.Height >= 12)
                _trackedBars.Add(new TrackedBar(observed.Top, observed.Bottom));
        }
    }

    private double? UpdateKeyMotion(TimeSpan timestamp, double keyY)
    {
        if (_keySamples.Count > 0 && timestamp <= _keySamples[^1].At)
            return EstimateVelocity();

        _keySamples.Add((timestamp, keyY));

        if (_keySamples.Count >= 3)
        {
            var prevPrev = _keySamples[^3].Y;
            var prev = _keySamples[^2].Y;
            var curr = _keySamples[^1].Y;
            var d1 = prev - prevPrev;
            var d2 = curr - prev;
            if (d1 * d2 < 0 && Math.Abs(d1) >= 2.5 && Math.Abs(d2) >= 2.5)
            {
                var keepPrev = _keySamples[^2];
                var keepCurr = _keySamples[^1];
                _keySamples.Clear();
                _keySamples.Add(keepPrev);
                _keySamples.Add(keepCurr);
            }
        }

        var window = TimeSpan.FromMilliseconds(_timing.VelocityWindowMilliseconds);
        while (_keySamples.Count > 2 && timestamp - _keySamples[0].At > window)
            _keySamples.RemoveAt(0);

        return EstimateVelocity();
    }

    private double? EstimateVelocity()
    {
        if (_keySamples.Count < 2) return null;
        var spanSeconds = (_keySamples[^1].At - _keySamples[0].At).TotalSeconds;
        if (spanSeconds < 0.008) return null;

        var n = _keySamples.Count;
        var origin = _keySamples[0].At;
        double sumT = 0, sumY = 0;
        for (var i = 0; i < n; i++)
        {
            sumT += (_keySamples[i].At - origin).TotalSeconds;
            sumY += _keySamples[i].Y;
        }
        var meanT = sumT / n;
        var meanY = sumY / n;
        double denom = 0, numer = 0;
        for (var i = 0; i < n; i++)
        {
            var dt = (_keySamples[i].At - origin).TotalSeconds - meanT;
            var dy = _keySamples[i].Y - meanY;
            denom += dt * dt;
            numer += dt * dy;
        }
        if (denom <= 1e-9) return null;
        var velocity = numer / denom;
        return Math.Abs(velocity) <= _timing.MaxValidSpeedPixelsPerSecond ? velocity : null;
    }

    private bool TryPickTarget(TimeSpan frameTimestamp, TimeSpan now, double keyY, double? velocity,
        out TrackedBar? targetBar, out double waitMs)
    {
        targetBar = null;
        waitMs = 0;

        if (_lastClickStartedAt != TimeSpan.MinValue
            && (now - _lastClickStartedAt).TotalMilliseconds < _timing.MinGlobalClickGapMilliseconds)
            return false;

        var frameAge = Math.Clamp((now - frameTimestamp).TotalSeconds, 0.0, 0.12);
        var leadSec = _timing.PressLeadMilliseconds / 1000.0;

        if (velocity is { } v && Math.Abs(v) >= _timing.MinMotionSpeedPixelsPerSecond)
        {
            var yPredNow = keyY + v * (frameAge + leadSec);

            TrackedBar? bestImmediate = null;
            var bestImmediateDist = double.MaxValue;
            TrackedBar? bestScheduled = null;
            var bestScheduledWait = double.MaxValue;

            foreach (var bar in _trackedBars)
            {
                if (now < bar.SuppressedUntil) continue;
                var inset = Math.Min(_timing.BarEdgeInsetPixels, bar.Height * 0.15);
                var safeTop = bar.Top + inset;
                var safeBottom = bar.Bottom - inset;
                var tToCenter = (bar.Center - keyY) / v;
                var clickAt = frameTimestamp + TimeSpan.FromSeconds(tToCenter - leadSec);
                var candidateWaitMs = (clickAt - now).TotalMilliseconds;

                if (yPredNow >= safeTop && yPredNow <= safeBottom && candidateWaitMs <= 2.0)
                {
                    var dist = Math.Abs(yPredNow - bar.Center);
                    if (dist < bestImmediateDist)
                    {
                        bestImmediateDist = dist;
                        bestImmediate = bar;
                    }
                }
                else if (candidateWaitMs > 2.0
                    && candidateWaitMs <= _timing.MaxIntraFrameWaitMilliseconds
                    && tToCenter > 0
                    && (bar.Center - keyY) * v > 0)
                {
                    if (candidateWaitMs < bestScheduledWait)
                    {
                        bestScheduledWait = candidateWaitMs;
                        bestScheduled = bar;
                    }
                }
            }

            if (bestImmediate is not null)
            {
                targetBar = bestImmediate;
                waitMs = 0;
                return true;
            }
            if (bestScheduled is not null)
            {
                targetBar = bestScheduled;
                waitMs = bestScheduledWait;
                return true;
            }
            return false;
        }

        if (_keySamples.Count < 2) return false;

        foreach (var bar in _trackedBars)
        {
            if (now < bar.SuppressedUntil) continue;
            var inset = Math.Min(_timing.BarEdgeInsetPixels, bar.Height * 0.15);
            if (keyY >= bar.Top + inset && keyY <= bar.Bottom - inset)
            {
                targetBar = bar;
                waitMs = 0;
                return true;
            }
        }
        return false;
    }

    private async Task<FrameSnapshot?> RefreshAsync(FrameSnapshot frame, TaskContext context, CancellationToken token)
    {
        var now = _clock();
        if (now - frame.SystemTimestamp < TimeSpan.FromMilliseconds(_timing.StaleFrameMilliseconds)
            || now < _refreshBlockedUntil)
            return null;

        using var deadline = context.Execution.CreateDeadline(token);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(_timing.RefreshDeadlineMilliseconds));
        try
        {
            var fresh = await context.Frames.ReadForInputCheckAsync(frame.SystemTimestamp, deadline.Token).ConfigureAwait(false);
            if (fresh is not { } newer || newer.Id <= frame.Id || !newer.SameViewport(frame)) return null;
            if (_clock() - newer.SystemTimestamp >= TimeSpan.FromMilliseconds(_timing.StaleFrameMilliseconds))
                _refreshBlockedUntil = _clock() + TimeSpan.FromMilliseconds(_timing.RefreshBackoffMilliseconds);
            return newer;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            _refreshBlockedUntil = _clock() + TimeSpan.FromMilliseconds(_timing.RefreshBackoffMilliseconds);
            return null;
        }
    }

    private static async Task HighResolutionDelayAsync(TimeSpan delay, CancellationToken token)
    {
        if (delay <= TimeSpan.Zero) return;
        token.ThrowIfCancellationRequested();
        if (delay.TotalMilliseconds >= 16.0)
        {
            var coarse = delay - TimeSpan.FromMilliseconds(15.0);
            if (coarse >= TimeSpan.FromMilliseconds(1.0))
                await Task.Delay(coarse, token).ConfigureAwait(false);
            delay = TimeSpan.FromMilliseconds(15.0);
        }

        const uint createHighRes = 0x00000002;
        const uint timerAllAccess = 0x1F0003;
        var handle = OperatingSystem.IsWindows()
            ? CreateWaitableTimerEx(0, null, createHighRes, timerAllAccess)
            : 0;
        if (handle == 0)
        {
            await Task.Delay(delay, token).ConfigureAwait(false);
            return;
        }

        using var safeHandle = new SafeWaitHandle(handle, ownsHandle: true);
        using var waitEvent = new ManualResetEvent(false) { SafeWaitHandle = safeHandle };
        var dueTime = -Math.Max(1L, delay.Ticks);
        if (!SetWaitableTimer(handle, ref dueTime, 0, 0, 0, false))
        {
            await Task.Delay(delay, token).ConfigureAwait(false);
            return;
        }

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registration = token.Register(static state => ((TaskCompletionSource)state!).TrySetCanceled(), tcs);
        var waitRegistration = ThreadPool.RegisterWaitForSingleObject(waitEvent,
            static (state, _) => ((TaskCompletionSource)state!).TrySetResult(), tcs, -1, executeOnlyOnce: true);
        try
        {
            await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            waitRegistration.Unregister(null!);
            await registration.DisposeAsync().ConfigureAwait(false);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern nint CreateWaitableTimerEx(nint lpTimerAttributes, string? lpTimerName, uint dwFlags, uint dwDesiredAccess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetWaitableTimer(nint hTimer, ref long pDueTime, int lPeriod,
        nint pfnCompletionRoutine, nint lpArgToCompletionRoutine, bool fResume);
}
