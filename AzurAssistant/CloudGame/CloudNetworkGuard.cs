using System.Diagnostics;
using AzurAssistant.Contracts;
using AzurAssistant.Runtime;

namespace AzurAssistant.CloudGame;

/// <summary>
/// The network pause gate of one guarded run, built on upstream's own frame-interruption
/// gate (<see cref="TaskPauseController.SetFrameInterruption"/>): while it is closed the task's clock stops and frame
/// reads, waits and inputs block; on reopening every older observation is invalid, so the task looks again. Only the
/// interruption this gate set is lifted, so the special-dungeon banner's own is left alone.
/// </summary>
internal sealed class CloudNetworkGuard : IAsyncDisposable
{
    private static TimeSpan Now => TimeSpan.FromSeconds((double)Stopwatch.GetTimestamp() / Stopwatch.Frequency);

    private readonly CloudGameHost _host;
    private readonly CapturePreviewService _preview;
    private readonly TaskPauseController _execution;
    private readonly IGameInput _input;
    private readonly string _runName;
    private readonly Func<bool>? _endExpected;
    private readonly object _gate = new();
    private readonly Timer _timer;
    private readonly CancellationTokenSource _stop = new();
    private bool _holding, _owned, _disposed;
    private CloudPauseKind _kind;
    private readonly SemaphoreSlim _transition = new(1, 1);
    private int _goodFrames;
    private long _recoveryViewport;
    private bool _userPaused;
    private TimeSpan _since, _lastTick, _countedPause;
    private TimeSpan? _clearSince;
    private bool _notified, _escalated;
    private TimeSpan _lastNotified = TimeSpan.MinValue / 2; // halved: now − MinValue would throw OverflowException
    private int _pauses;
    private Task _evaluating = Task.CompletedTask;

    /// <param name="endExpected">The run itself ends the stream now (its 关闭游戏 step started): the start page is no disconnect.</param>
    public CloudNetworkGuard(CloudGameHost host, CapturePreviewService preview, TaskPauseController execution, IGameInput input, string runName,
        Func<bool>? endExpected = null)
    {
        _endExpected = endExpected;
        _host = host;
        _preview = preview;
        _execution = execution;
        _input = input;
        _runName = runName;
        _host.EnterNetworkGuard();
        _preview.PublishingFrame += OnPublishingFrameAsync;
        _timer = new Timer(_ => Tick(), null, TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(250));
    }

    /// <summary>A stream pause reached the 90-second limit (raised once per pause, never while the user paused).</summary>
    public event Action<string>? DisconnectSuggested;
    /// <summary>The page stopped drawing for too long (window minimized or throttled): the run cannot go on.</summary>
    public event Action<string>? GiveUp;

    public bool Holding { get { lock (_gate) return _holding; } }
    public int Pauses { get { lock (_gate) return _pauses; } }
    public CloudPauseKind Kind { get { lock (_gate) return _kind; } }
    /// <summary>When the last network or render pause of this gate ended (a failure soon after it is the network's doing).</summary>
    public TimeSpan? LastReleased { get; private set; }

    private CloudNetworkThresholds T => _host.Network.Thresholds;

    private Task OnPublishingFrameAsync(FrameSnapshot frame, bool black, CancellationToken token)
    {
        if (_stop.IsCancellationRequested || token.IsCancellationRequested) return Task.CompletedTask;
        return EvaluateAsync(frame, black);
    }

    private void Tick()
    {
        if (_stop.IsCancellationRequested) return;
        lock (_gate)
        {
            if (_disposed || !_evaluating.IsCompleted) return;
            _evaluating = Task.Run(() => EvaluateAsync(null, false));
        }
    }

    // Publish and timer callbacks can overlap. In particular, do not open the gate between a new fault and its frame.
    private async Task EvaluateAsync(FrameSnapshot? frame, bool black)
    {
        await _transition.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_stop.IsCancellationRequested)
                await EvaluateCoreAsync(frame, black, _stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception ex) { _host.Log($"串流暂停判断出错：{ex.GetType().Name}：{ex.Message}"); }
        finally { _transition.Release(); }
    }

    private static bool RenderWait(CloudPauseKind kind) => kind is CloudPauseKind.Minimized or CloudPauseKind.Render;

    private async Task EvaluateCoreAsync(FrameSnapshot? frame, bool black, CancellationToken token)
    {
        var now = Now;
        var verdict = _host.Network.Evaluate();
        var stage = _host.Status.Stage;
        CloudPauseKind kind = verdict.Pause;
        var reasons = verdict.Reasons;
        // Back on the start page or ended: freeze the run at once and let the supervisor decide, unless the assistant ends
        // or restarts the stream itself (关闭游戏, the restart in 进入游戏).
        var ownEnd = _host.IsExpectingStreamEnd || _endExpected?.Invoke() == true;
        if (ownEnd && verdict.Pause == CloudPauseKind.Network && stage is not CloudPageStage.Streaming) { kind = CloudPauseKind.None; reasons = ""; }
        if (!ownEnd && stage is CloudPageStage.Ended or CloudPageStage.NotInGame)
        {
            kind = CloudPauseKind.Disconnected;
            reasons = stage == CloudPageStage.Ended ? "云游戏已断开：" + (_host.FatalReason ?? _host.Status.Description) : "网页已回到首页（" + _host.Status.Description + "）";
        }
        if (frame is not null && kind == CloudPauseKind.None && !_host.Network.IsFrameUsable(frame))
        {
            kind = _host.Is1080pApplied && now - _host.LockAppliedAt < T.LockSwitchGrace
                ? CloudPauseKind.Switching : CloudPauseKind.Resolution;
            reasons = "截图或码流尺寸已变化，等待合格的新画面";
        }
        var changed = false;
        var release = false;
        var notify = false;
        var escalate = false;
        var userPaused = _execution.IsPaused;
        TimeSpan paused;
        lock (_gate)
        {
            if (_disposed) return;
            if (_holding && !_userPaused && !userPaused && _clearSince is null) _countedPause += now - _lastTick;
            _userPaused = userPaused;
            _lastTick = now;
            if (kind != CloudPauseKind.None)
            {
                _clearSince = null;
                _goodFrames = 0;
                changed = !_holding || kind != _kind;
                if (!_holding) _since = now;
                if (!_holding || RenderWait(_kind) != RenderWait(kind))
                {
                    _countedPause = TimeSpan.Zero;
                    _notified = _escalated = false;
                }
                if ((!_holding || _kind == CloudPauseKind.Switching) && kind != CloudPauseKind.Switching)
                {
                    _pauses++;
                    _host.Network.NotePause();
                }
                _holding = true;
                _kind = kind;
            }
            else if (_holding)
            {
                if (_clearSince is null || _recoveryViewport != _host.ViewportVersion)
                {
                    _clearSince = now;
                    _goodFrames = 0;
                    _recoveryViewport = _host.ViewportVersion;
                }
                if (frame is not null)
                {
                    if (black || !_host.Network.IsFrameUsable(frame, recovering: true))
                    {
                        _clearSince = now;
                        _goodFrames = 0;
                    }
                    else _goodFrames++;
                }
                release = frame?.ViewportVersion == _recoveryViewport && _goodFrames >= T.RecoverFrames
                    && now - _clearSince.Value >= T.RecoverAfter;
            }
            else return;

            paused = _countedPause;
            if (!userPaused && !ownEnd && kind is not (CloudPauseKind.None or CloudPauseKind.Switching or CloudPauseKind.Disconnected))
            {
                if (!_notified && paused >= T.NotifyPauseAfter && now - _lastNotified >= TimeSpan.FromMinutes(3))
                {
                    _notified = true;
                    _lastNotified = now;
                    notify = true;
                }
                if (!_escalated && paused >= (RenderWait(kind) ? T.RenderStallLimit : T.DisconnectAfter))
                    _escalated = escalate = true;
            }
        }
        if (release)
        {
            await ReleaseAsync(token).ConfigureAwait(false);
            return;
        }

        _host.NetworkPaused = true;
        // Another frame interruption may have reopened the gate. Reassert only while the fault persists.
        if (_execution.SetFrameInterruption(true))
        {
            lock (_gate) _owned = true;
            await _execution.ReleaseForInterruptionAsync(_input.ReleaseAll, token).ConfigureAwait(false);
        }
        else if (changed) _input.ReleaseAll();

        var name = CloudNetworkVerdict.PauseName(kind);
        if (changed)
        {
            var message = $"{name}，任务已暂停。{reasons}";
            _host.Log(message);
            _host.ShowGameNotice(message, kind == CloudPauseKind.Switching ? CloudNoticeKind.Info : CloudNoticeKind.Failure,
                TimeSpan.FromSeconds(30));
        }
        if (notify)
        {
            var action = RenderWait(kind) ? "请还原云游戏窗口，恢复刷新后自动继续"
                : $"恢复后会重新观察，持续 {T.DisconnectAfter.TotalSeconds:0} 秒将按断线处理";
            _host.Notify($"{name}，任务已暂停", $"{_runName}：{reasons}。已等待 {paused.TotalSeconds:0} 秒，{action}", CloudNotifyKind.Warning);
        }
        if (escalate)
        {
            var message = $"{name}已持续 {paused.TotalSeconds:0} 秒（{reasons}）";
            if (RenderWait(kind)) GiveUp?.Invoke(message);
            else
            {
                _host.Log(message + "，按断开处理");
                DisconnectSuggested?.Invoke(message);
            }
        }
    }

    private async Task ReleaseAsync(CancellationToken token)
    {
        // Keys released during the outage may not have reached the game server.
        _host.ReleaseMovementKeys();
        await Task.Delay(100, token).ConfigureAwait(false);
        if (!_host.IsStreaming || _host.ViewportVersion != _recoveryViewport || _host.Network.Evaluate().Pause != CloudPauseKind.None) return;
        bool owned;
        CloudPauseKind kind;
        TimeSpan held;
        lock (_gate)
        {
            if (_disposed || !_holding) return;
            owned = _owned;
            kind = _kind;
            held = Now - _since;
            _holding = _owned = false;
            _clearSince = null;
            _kind = CloudPauseKind.None;
        }
        if (kind != CloudPauseKind.Switching) LastReleased = Now;
        _host.NetworkPaused = false;
        var lifted = owned && _execution.SetFrameInterruption(false);
        var next = _execution.IsPaused ? "仍处于手动暂停" : lifted ? "任务重新观察后继续" : "等待其他暂停解除";
        var restored = kind switch
        {
            CloudPauseKind.Network => "网络异常已解除，画面已恢复",
            CloudPauseKind.Resolution or CloudPauseKind.Switching => $"分辨率已恢复（{_host.Viewport?.Width}×{_host.Viewport?.Height}）",
            _ => "画面已恢复"
        };
        _host.Log($"{restored}，{next}（暂停 {held.TotalSeconds:0.0} 秒）");
        _host.ShowGameNotice($"{restored}，{next}", CloudNoticeKind.Success, TimeSpan.FromSeconds(4));
    }

    public async ValueTask DisposeAsync()
    {
        bool owned;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _stop.Cancel();
        _preview.PublishingFrame -= OnPublishingFrameAsync;
        await _timer.DisposeAsync().ConfigureAwait(false);
        try { await _evaluating.ConfigureAwait(false); } catch { }
        await _transition.WaitAsync().ConfigureAwait(false);
        lock (_gate)
        {
            owned = _holding && _owned;
            _holding = _owned = false;
        }
        _transition.Release();
        if (owned) _execution.SetFrameInterruption(false);
        _host.NetworkPaused = false;
        _host.ExitNetworkGuard();
        _stop.Dispose();
    }
}
