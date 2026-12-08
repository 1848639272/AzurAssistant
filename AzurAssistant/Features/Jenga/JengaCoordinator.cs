using System.Diagnostics;
using System.Runtime.InteropServices;
using AzurAssistant.Contracts;
using AzurAssistant.Features.Realtime;
using Microsoft.Win32.SafeHandles;

namespace AzurAssistant.Features.Jenga;

/// <summary>
/// High-priority realtime minigame coordinator for 祖赞卡之梯.
/// Requests expedited frames while active, tracks carried and swaying tower trajectories,
/// captures pre-release Score/Counter state, triggers drop (`F`) at sub-frame precision with late-abort safety,
/// and distinguishes Perfect/Good vs Miss from HUD digit changes without extra result templates.
/// </summary>
public sealed class JengaCoordinator(
    IJengaPageGate pageGate,
    IJengaVisionTracker tracker,
    IJengaMotionPredictor predictor,
    JengaTiming? timing = null,
    Func<TimeSpan>? clock = null,
    Func<TimeSpan, CancellationToken, Task>? delayAsync = null,
    IJengaDebugCapture? debug = null) : IRealtimeMiniGame
{
    private enum CoordinatorState
    {
        Tracking = 0,
        WaitingOutcome = 1,
        SettlingCamera = 2
    }

    private readonly JengaTiming _timing = timing ?? JengaTiming.Default;
    private readonly Func<TimeSpan> _clock = clock ?? (() => TimeSpan.FromSeconds((double)Stopwatch.GetTimestamp() / Stopwatch.Frequency));
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync = delayAsync ?? HighResolutionDelayAsync;

    private bool _inside;
    private int _exitMisses;
    private long _lastFrameId = long.MinValue;
    private TimeSpan _refreshBlockedUntil = TimeSpan.Zero;
    private string? _inputWaitReason;
    private CoordinatorState _state = CoordinatorState.Tracking;
    private TimeSpan _releasedAt = TimeSpan.MinValue;
    private TimeSpan _settleUntil = TimeSpan.MinValue;
    private JengaPiece? _lastObservedCarried;
    private TimeSpan _lastObservedCarriedAt = TimeSpan.MinValue;
    private TimeSpan _lastValidTrackingAt = TimeSpan.MinValue;
    private TimeSpan _lastIdleDebugAt = TimeSpan.MinValue;
    private TimeSpan _lastEnterFailDebugAt = TimeSpan.MinValue;
    private TimeSpan _lastActiveDebugAt = TimeSpan.MinValue;
    private TimeSpan _lastOutcomeDebugAt = TimeSpan.MinValue;
    private TimeSpan _lastStaleDebugAt = TimeSpan.MinValue;
    private TimeSpan _trackingLayerStartedAt = TimeSpan.MinValue;
    private string? _lastLoggedPlanReason;
    private bool _idleMissSnapshotSaved;
    private bool _stallSnapshotSaved;

    public string Id => "jenga";
    public string DisplayName => "祖赞卡之梯";
    public MiniGamePriority Priority => MiniGamePriority.High;
    public TimeSpan IdleProbeInterval => _timing.IdleProbeInterval;
    public bool IsActive => _inside;
    public bool WantsExpeditedFrames => _inside;

    public async Task<bool> TryHandleAsync(FrameSnapshot frame, TaskContext context, CancellationToken token)
    {
        if (!_inside)
        {
            if (debug is not null)
            {
                var nowIdle = _clock();
                var idleDue = _lastIdleDebugAt == TimeSpan.MinValue
                    || (nowIdle - _lastIdleDebugAt).TotalSeconds >= 2.0;
                if (idleDue)
                {
                    _lastIdleDebugAt = nowIdle;
                    var evidence = pageGate.Inspect(frame);
                    if (!evidence.PageHit)
                    {
                        var q = evidence.QuickCheck;
                        var templatesText = evidence.Templates.Count == 0
                            ? "tpl=none"
                            : string.Join(", ", evidence.Templates.Select(t => $"{t.Id}:{t.Score:F3}({(t.Hit ? "hit" : "miss")})"));
                        var idleMsg = $"[调试] 祖赞卡未进入：画面={frame.Width}×{frame.Height}(原生{frame.ContentWidth}×{frame.ContentHeight}) "
                            + $"Quick={q.Passed}(validDim={q.ValidDimensions}, gold={q.StarGoldRatio:F3}, white={q.StarWhiteRatio:F3}, titleW={q.TitleWhiteRatio:F3}) {templatesText}";
                        context.Log(idleMsg);

                        var nearHit = q.StarGoldRatio >= 0.08 || evidence.Templates.Any(t => t.Score >= 0.45);
                        string? snapTag = nearHit
                            ? "idle-near-hit"
                            : !_idleMissSnapshotSaved ? "idle-gate-miss" : null;
                        if (snapTag == "idle-gate-miss") _idleMissSnapshotSaved = true;
                        debug.RecordLive(nowIdle, "idle-gate-miss", idleMsg, snapTag is not null ? frame : null, snapTag);
                        return false;
                    }
                }
                else if (!pageGate.IsJengaPage(frame))
                {
                    return false;
                }
            }
            else if (!pageGate.IsJengaPage(frame))
            {
                return false;
            }

            var initial = tracker.Observe(frame);
            if (initial.Bird is null && initial.Carried is null && initial.Tower is null)
            {
                if (debug is not null)
                {
                    var nowFail = _clock();
                    if (_lastEnterFailDebugAt == TimeSpan.MinValue || (nowFail - _lastEnterFailDebugAt).TotalSeconds >= 2.0)
                    {
                        _lastEnterFailDebugAt = nowFail;
                        var failMsg = $"[调试] 祖赞卡页面已命中但视觉未检出目标：[{initial.SourceTag}]";
                        context.Log(failMsg);
                        debug.RecordLive(nowFail, "enter-no-targets", failMsg, frame, "enter-no-targets");
                    }
                }
                return false;
            }

            EnterSession(frame, initial, context);
            predictor.Update(initial, frame.SystemTimestamp, _clock());
            return true;
        }

        if (!pageGate.IsActiveFast(frame))
        {
            if (++_exitMisses < _timing.ExitConfirmMisses) return true;
            debug?.SaveOnExit(context, frame, "page-gate-exit", "已退出祖赞卡之梯界面", pageGate.Inspect(frame));
            ExitSession(context, "已退出祖赞卡之梯");
            return false;
        }
        _exitMisses = 0;

        frame = await RefreshAsync(frame, context, token).ConfigureAwait(false) ?? frame;
        if (frame.Id == _lastFrameId) return true;
        _lastFrameId = frame.Id;
        debug?.Observe(frame);

        var now = _clock();
        if (_state == CoordinatorState.SettlingCamera)
        {
            if (now < _settleUntil) return true;
            tracker.NotifyPlacementOutcome(JengaPlacementOutcome.Success);
            predictor.NotifyPlacementOutcome(JengaPlacementOutcome.Success);
            _state = CoordinatorState.Tracking;
            _settleUntil = TimeSpan.MinValue;
            _lastObservedCarried = null;
            _lastObservedCarriedAt = TimeSpan.MinValue;
            _lastValidTrackingAt = now;
            _trackingLayerStartedAt = now;
            _stallSnapshotSaved = false;
            _lastActiveDebugAt = TimeSpan.MinValue;
            _lastLoggedPlanReason = null;
            return true;
        }

        if (_state == CoordinatorState.WaitingOutcome)
        {
            var elapsed = (now - _releasedAt).TotalSeconds;
            if (elapsed < _timing.PostReleaseMinWaitSeconds) return true;

            var outcome = tracker.EvaluatePlacementOutcome(frame, elapsed, _timing.PostReleaseMissGraceSeconds);
            if (outcome == JengaPlacementOutcome.Unknown && elapsed < _timing.PostReleaseConfirmTimeoutSeconds)
            {
                if (debug is not null && (_lastOutcomeDebugAt == TimeSpan.MinValue || (now - _lastOutcomeDebugAt).TotalSeconds >= 0.8))
                {
                    _lastOutcomeDebugAt = now;
                    var waitMsg = $"[调试] 祖赞卡等待判定：elapsed={elapsed:F2}s outcome={outcome}";
                    context.Log(waitMsg);
                    debug.RecordLive(now, "waiting-outcome", waitMsg);
                }
                return true;
            }

            _lastOutcomeDebugAt = TimeSpan.MinValue;
            _lastObservedCarried = null;
            _lastObservedCarriedAt = TimeSpan.MinValue;

            var msg = outcome switch
            {
                JengaPlacementOutcome.Success => $"堆叠命中，准备下一层（用时 {elapsed:F2}s）",
                JengaPlacementOutcome.Miss => $"落空（Miss），准备下一轮（用时 {elapsed:F2}s）",
                _ => $"落块结果确认超时（{elapsed:F2}s），已重置追踪"
            };
            debug?.Record(now, "outcome", $"{outcome} elapsed={elapsed:F2}s");
            debug?.RecordLive(now, "outcome", msg, frame, $"outcome-{outcome.ToString().ToLowerInvariant()}");
            context.Log($"祖赞卡之梯：{msg}");

            if (outcome == JengaPlacementOutcome.Success && _timing.PostSuccessCameraSettleSeconds > 0)
            {
                _state = CoordinatorState.SettlingCamera;
                _settleUntil = now + TimeSpan.FromSeconds(_timing.PostSuccessCameraSettleSeconds);
            }
            else
            {
                tracker.NotifyPlacementOutcome(outcome);
                predictor.NotifyPlacementOutcome(outcome);
                _state = CoordinatorState.Tracking;
                _lastValidTrackingAt = now;
                _trackingLayerStartedAt = now;
                _stallSnapshotSaved = false;
                _lastActiveDebugAt = TimeSpan.MinValue;
                _lastLoggedPlanReason = null;
            }
            return true;
        }

        var obs = tracker.Observe(frame);
        now = _clock();
        if (obs.Bird is null && obs.Carried is null && obs.Tower is null)
        {
            if (debug is not null && (_lastActiveDebugAt == TimeSpan.MinValue || (now - _lastActiveDebugAt).TotalSeconds >= 1.0))
            {
                _lastActiveDebugAt = now;
                var trackingAge = _trackingLayerStartedAt == TimeSpan.MinValue ? 0.0 : (now - _trackingLayerStartedAt).TotalSeconds;
                FrameSnapshot? snap = null;
                string? snapTag = null;
                if (!_stallSnapshotSaved && trackingAge >= 4.0)
                {
                    _stallSnapshotSaved = true;
                    snap = frame;
                    snapTag = "tracking-stall";
                }
                var lostMsg = $"[调试] 祖赞卡追踪：bird=none carried=none tower=none [{obs.SourceTag}]";
                context.Log(lostMsg);
                debug.RecordLive(now, "tracking-missing", lostMsg, snap, snapTag);
            }

            if (_lastValidTrackingAt != TimeSpan.MinValue
                && (now - _lastValidTrackingAt).TotalSeconds >= _timing.TrackingLostResetSeconds)
            {
                tracker.Reset(clearLearned: false);
                predictor.Reset(clearOrbit: false);
                _lastValidTrackingAt = now;
                _trackingLayerStartedAt = now;
                _stallSnapshotSaved = false;
                debug?.Record(now, "tracking-lost-reset", "visual targets missing");
                debug?.RecordLive(now, "tracking-lost-reset", "visual targets missing");
            }
            return true;
        }
        _lastValidTrackingAt = now;

        var plan = predictor.Update(obs, frame.SystemTimestamp, now);
        if (debug is not null)
        {
            var reasonChanged = !string.Equals(_lastLoggedPlanReason, plan.Reason, StringComparison.Ordinal);
            var sinceLastLog = _lastActiveDebugAt == TimeSpan.MinValue ? double.PositiveInfinity : (now - _lastActiveDebugAt).TotalSeconds;
            if (sinceLastLog >= 1.0 || (reasonChanged && sinceLastLog >= 0.5))
            {
                _lastActiveDebugAt = now;
                _lastLoggedPlanReason = plan.Reason;
                var trackingAge = _trackingLayerStartedAt == TimeSpan.MinValue ? 0.0 : (now - _trackingLayerStartedAt).TotalSeconds;
                FrameSnapshot? snap = null;
                string? snapTag = null;
                if (!plan.Ready && !_stallSnapshotSaved && trackingAge >= 4.0)
                {
                    _stallSnapshotSaved = true;
                    snap = frame;
                    snapTag = "tracking-stall";
                }
                var trackMsg = $"[调试] 祖赞卡追踪：bird={FormatPiece(obs.Bird)} carried={FormatPiece(obs.Carried)} tower={FormatPiece(obs.Tower)} "
                    + $"[{obs.SourceTag}] | pred=[{predictor.DiagnosticSummary}] | plan={plan.Reason}(err={plan.WorstCaseErrorPx:F1}/{plan.AllowedMarginPx:F1}, "
                    + $"delay={plan.DelaySeconds * 1000:F0}ms, flight={plan.FlightSeconds * 1000:F0}ms)";
                context.Log(trackMsg);
                debug.RecordLive(now, "tracking", trackMsg, snap, snapTag);
            }
        }

        if (obs.Carried is { } observedCarried)
        {
            _lastObservedCarried = observedCarried;
            _lastObservedCarriedAt = now;
        }

        JengaPiece? carriedForRelease = obs.Carried;
        if (carriedForRelease is null
            && obs.Bird is { } liveBird
            && _lastObservedCarried is { } lastCarried
            && (now - _lastObservedCarriedAt).TotalSeconds <= 0.80)
        {
            carriedForRelease = lastCarried with
            {
                X = liveBird.X,
                Top = liveBird.Bottom,
                Bottom = liveBird.Bottom + lastCarried.Height,
                ReceivingFaceTop = liveBird.Bottom + (lastCarried.ReceivingFaceTop - lastCarried.Top)
            };
        }

        if (!plan.Ready || carriedForRelease is not { } carried)
            return true;

        var frameAge = (now - frame.SystemTimestamp).TotalSeconds;
        if (frameAge > _timing.MaxFrameAgeSeconds)
        {
            if (debug is not null && (_lastStaleDebugAt == TimeSpan.MinValue || (now - _lastStaleDebugAt).TotalSeconds >= 1.0))
            {
                _lastStaleDebugAt = now;
                var staleMsg = $"[调试] 祖赞卡跳过过期帧出手：age={frameAge * 1000:F0}ms > {_timing.MaxFrameAgeSeconds * 1000:F0}ms";
                context.Log(staleMsg);
                debug.RecordLive(now, "stale-frame-skip", staleMsg);
            }
            return true;
        }

        var pressAt = now + TimeSpan.FromSeconds(plan.DelaySeconds);
        tracker.CapturePreReleaseState(frame, carried);

        if (plan.DelaySeconds > 0.001)
        {
            await _delayAsync(TimeSpan.FromSeconds(plan.DelaySeconds), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
        }

        var beforeInput = _clock();
        var overshootMs = (beforeInput - pressAt).TotalMilliseconds;
        if (overshootMs > _timing.LatePressDeadlineMilliseconds)
        {
            debug?.Record(beforeInput, "late-abort", $"overshoot={overshootMs:F1}ms");
            debug?.RecordLive(beforeInput, "late-abort", $"overshoot={overshootMs:F1}ms", frame, "late-abort");
            context.Log($"祖赞卡之梯跳过延迟过高的出手时机（超时 {overshootMs:F1}ms）");
            return true;
        }

        try
        {
            try
            {
                await context.Input.PressKeysAsync(frame, [GameKey.Interact], token).ConfigureAwait(false);
            }
            catch (NotSupportedException)
            {
                await context.Input.PressKeyAsync(frame, GameKey.Interact, token).ConfigureAwait(false);
            }
        }
        catch (InputUnavailableException ex)
        {
            var reasonChanged = _inputWaitReason != ex.Message;
            if (reasonChanged)
            {
                context.Log("祖赞卡之梯等待：" + ex.Message);
                _inputWaitReason = ex.Message;
            }
            debug?.Record(beforeInput, "input-skip", ex.Message);
            debug?.RecordLive(beforeInput, "input-skip", ex.Message, reasonChanged ? frame : null, "input-skip");
            return true;
        }

        _inputWaitReason = null;
        var pressedAt = _clock();
        predictor.MarkReleased(pressedAt, carried);
        _state = CoordinatorState.WaitingOutcome;
        _releasedAt = pressedAt;

        var budgetTag = plan.IsPerfectBudget ? "Perfect" : "Good";
        var detail = $"{budgetTag} delay={plan.DelaySeconds * 1000:F1}ms, flight={plan.FlightSeconds * 1000:F0}ms, "
            + $"err={plan.WorstCaseErrorPx:F1}/{plan.AllowedMarginPx:F1}px, vRel={plan.RelativeVelocityPxPerSec:F0}px/s";
        debug?.Record(pressedAt, "drop", detail);
        debug?.RecordLive(pressedAt, "drop", detail, frame, "drop");
        context.Log($"祖赞卡之梯释放：{detail}");
        return true;
    }

    public void Invalidate()
    {
        _inside = false;
        _exitMisses = 0;
        _lastFrameId = long.MinValue;
        _refreshBlockedUntil = TimeSpan.Zero;
        _inputWaitReason = null;
        _state = CoordinatorState.Tracking;
        _releasedAt = TimeSpan.MinValue;
        _settleUntil = TimeSpan.MinValue;
        _lastObservedCarried = null;
        _lastObservedCarriedAt = TimeSpan.MinValue;
        _lastValidTrackingAt = TimeSpan.MinValue;
        _lastIdleDebugAt = TimeSpan.MinValue;
        _lastEnterFailDebugAt = TimeSpan.MinValue;
        _lastActiveDebugAt = TimeSpan.MinValue;
        _lastOutcomeDebugAt = TimeSpan.MinValue;
        _lastStaleDebugAt = TimeSpan.MinValue;
        _trackingLayerStartedAt = TimeSpan.MinValue;
        _lastLoggedPlanReason = null;
        _idleMissSnapshotSaved = false;
        _stallSnapshotSaved = false;
        tracker.Reset(clearLearned: true);
        predictor.Reset(clearOrbit: true);
        debug?.Reset();
    }

    public void Dispose()
    {
        Invalidate();
        tracker.Dispose();
    }

    private void EnterSession(FrameSnapshot frame, JengaObservation initial, TaskContext context)
    {
        var now = _clock();
        _inside = true;
        _exitMisses = 0;
        _lastFrameId = frame.Id;
        _refreshBlockedUntil = TimeSpan.Zero;
        _inputWaitReason = null;
        _state = CoordinatorState.Tracking;
        _releasedAt = TimeSpan.MinValue;
        _settleUntil = TimeSpan.MinValue;
        _lastObservedCarried = null;
        _lastObservedCarriedAt = TimeSpan.MinValue;
        _lastValidTrackingAt = now;
        _lastActiveDebugAt = TimeSpan.MinValue;
        _lastOutcomeDebugAt = TimeSpan.MinValue;
        _lastStaleDebugAt = TimeSpan.MinValue;
        _trackingLayerStartedAt = now;
        _lastLoggedPlanReason = null;
        _stallSnapshotSaved = false;

        debug?.Reset();
        debug?.Observe(frame);
        var enterDetail = $"bird={FormatPiece(initial.Bird)} carried={FormatPiece(initial.Carried)} tower={FormatPiece(initial.Tower)} [{initial.SourceTag}]";
        debug?.Record(frame.SystemTimestamp, "enter", enterDetail);
        context.Log("已进入祖赞卡之梯");
        if (debug is not null)
        {
            var debugMsg = $"[调试] 祖赞卡进入详情：画面={frame.Width}×{frame.Height} {enterDetail}";
            context.Log(debugMsg);
            debug.RecordLive(frame.SystemTimestamp, "enter", debugMsg, frame, "enter");
        }
    }

    private static string FormatPiece(JengaPiece? piece) =>
        piece is { } p ? $"({p.X:F0},{p.Top:F0}..{p.Bottom:F0},w={p.Width:F0})" : "none";

    private void ExitSession(TaskContext context, string reason)
    {
        Invalidate();
        context.Log(reason);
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

        var targetTimestamp = Stopwatch.GetTimestamp() + (long)Math.Round(delay.TotalSeconds * Stopwatch.Frequency);
        if (delay.TotalMilliseconds >= 30.0)
        {
            var coarse = delay - TimeSpan.FromMilliseconds(28.0);
            if (coarse >= TimeSpan.FromMilliseconds(1.0))
                await Task.Delay(coarse, token).ConfigureAwait(false);
        }

        var remainingTicks = targetTimestamp - Stopwatch.GetTimestamp();
        if (remainingTicks <= 0) return;
        delay = TimeSpan.FromSeconds((double)remainingTicks / Stopwatch.Frequency);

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
