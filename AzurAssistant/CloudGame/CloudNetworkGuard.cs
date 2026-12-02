using System.Diagnostics;
using AzurAssistant.Contracts;
using AzurAssistant.Runtime;

namespace AzurAssistant.CloudGame;

/// <summary>
/// The network pause gate of one guarded run (docs/cloud-game-design.md), built on upstream's own frame-interruption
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
    private string _reasons = "";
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

    /// <summary>A network pause reached the 90-second limit (raised once per pause, never while the user paused).</summary>
    public event Action<string>? DisconnectSuggested;
    /// <summary>The page stopped drawing for too long (window minimized or throttled): the run cannot go on.</summary>
    public event Action<string>? GiveUp;

    public bool Holding { get { lock (_gate) return _holding; } }
    public int Pauses { get { lock (_gate) return _pauses; } }
    public CloudPauseKind Kind { get { lock (_gate) return _kind; } }
    /// <summary>When the last network or render pause of this gate ended (a failure soon after it is the network's doing).</summary>
    public TimeSpan? LastReleased { get; private set; }

    private CloudNetworkThresholds T => _host.Network.Thresholds;

    /// <summary>Before a frame is published: a frame below 1920×1080 must never become a task's observation.</summary>
    private async Task OnPublishingFrameAsync(FrameSnapshot frame, bool black, CancellationToken token)
    {
        if (_stop.IsCancellationRequested) return;
        var usable = _host.Network.IsFrameUsable(frame.Id);
        await EvaluateAsync(usable ? null : "画面低于 1920×1080，这一帧不交给任务", token).ConfigureAwait(false);
    }

    private void Tick()
    {
        if (_stop.IsCancellationRequested) return;
        lock (_gate)
        {
            // One timer evaluation at a time (outside the lock); the frame hook may still meet it, which is harmless.
            if (_disposed || !_evaluating.IsCompleted) return;
            _evaluating = Task.Run(() => EvaluateAsync(null, _stop.Token));
        }
    }

    private async Task EvaluateAsync(string? frameRefused, CancellationToken token)
    {
        try { await EvaluateCoreAsync(frameRefused, token).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _host.Log($"网络暂停判断出错：{ex.GetType().Name}：{ex.Message}"); }
    }

    private async Task EvaluateCoreAsync(string? frameRefused, CancellationToken token)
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
            kind = CloudPauseKind.Network;
            reasons = stage == CloudPageStage.Ended ? "云游戏已断开：" + (_host.FatalReason ?? _host.Status.Description) : "网页已回到首页（" + _host.Status.Description + "）";
        }
        if (frameRefused is not null && kind == CloudPauseKind.None)
        {
            kind = now - _host.LockAppliedAt < T.LockSwitchGrace ? CloudPauseKind.Switching : CloudPauseKind.Network;
            reasons = frameRefused;
        }
        bool start = false, reassert = false, release = false, notify = false, escalate = false, giveUp = false;
        TimeSpan paused;
        lock (_gate)
        {
            if (_disposed) return;
            var userPaused = _execution.IsPaused;
            if (_holding && !userPaused) _countedPause += now - _lastTick;
            _lastTick = now;
            if (kind != CloudPauseKind.None)
            {
                _clearSince = null;
                if (!_holding)
                {
                    _holding = true;
                    _since = now;
                    _countedPause = TimeSpan.Zero;
                    _notified = _escalated = false;
                    if (kind != CloudPauseKind.Switching) _pauses++;
                    start = true;
                }
                else if (kind != _kind && kind != CloudPauseKind.Switching && _kind == CloudPauseKind.Switching) _pauses++;
                _kind = kind;
                _reasons = reasons;
                reassert = true;
            }
            else if (_holding)
            {
                _clearSince ??= now;
                if (now - _clearSince.Value >= T.RecoverAfter && _host.Network.GoodFramesSince(_clearSince.Value) >= T.RecoverFrames)
                    release = true;
                else reassert = true;
            }
            paused = _countedPause;
            if (_holding && !release && !userPaused)
            {
                if (!_notified && _kind is CloudPauseKind.Network or CloudPauseKind.Render && paused >= T.NotifyPauseAfter
                    && now - _lastNotified >= TimeSpan.FromMinutes(3))
                {
                    _notified = true;
                    _lastNotified = now;
                    notify = true;
                }
                if (!_escalated && _kind == CloudPauseKind.Network && paused >= T.DisconnectAfter && !ownEnd) { _escalated = true; escalate = true; }
                if (!_escalated && _kind == CloudPauseKind.Render && paused >= T.RenderStallLimit) { _escalated = true; giveUp = true; }
            }
        }
        if (start) await StartPauseAsync(kind, reasons, token).ConfigureAwait(false);
        else if (reassert) await ReassertAsync(token).ConfigureAwait(false);
        if (release) await ReleaseAsync(now).ConfigureAwait(false);
        if (notify)
            _host.Notify(_kind == CloudPauseKind.Render ? "画面停止刷新，任务已暂停" : "网络太差，任务已暂停等待",
                $"{_runName}：{_reasons}。已等待 {paused.TotalSeconds:0} 秒" +
                (_kind == CloudPauseKind.Render ? "，请不要最小化助手窗口" : $"，恢复后自动继续；{T.DisconnectAfter.TotalSeconds:0} 秒仍未恢复会重新进入游戏"),
                CloudNotifyKind.Warning);
        if (escalate)
        {
            _host.Log($"网络严重变差已持续 {paused.TotalSeconds:0} 秒（{_reasons}），按断开处理");
            DisconnectSuggested?.Invoke($"网络严重变差超过 {T.DisconnectAfter.TotalSeconds:0} 秒（{_reasons}）");
        }
        if (giveUp) GiveUp?.Invoke($"云游戏画面停止刷新超过 {T.RenderStallLimit.TotalMinutes:0} 分钟（{_reasons}）");
    }

    private async Task StartPauseAsync(CloudPauseKind kind, string reasons, CancellationToken token)
    {
        var owned = _execution.SetFrameInterruption(true);
        lock (_gate) _owned = owned;
        _host.NetworkPaused = kind != CloudPauseKind.Switching;
        if (kind == CloudPauseKind.Switching)
            _host.Log($"等待码流切换到 1920×1080，任务暂停观察（{reasons}）");
        else
        {
            _host.Network.NotePause();
            _host.Log($"{(kind == CloudPauseKind.Render ? "画面停止刷新" : "网络变差")}，任务已暂停（{reasons}）。" +
                (kind == CloudPauseKind.Render ? "" : $"计时已停；恢复后从当前画面继续，最多等 {T.DisconnectAfter.TotalSeconds:0} 秒"));
            _host.ShowGameNotice(kind == CloudPauseKind.Render ? "画面停止刷新，任务已暂停" : $"网络较差，任务已暂停（最多 {T.DisconnectAfter.TotalSeconds:0} 秒）：{reasons}",
                CloudNoticeKind.Failure, TimeSpan.FromSeconds(30));
        }
        // Let an already dispatched short gesture finish, then release every key (no key stays held during the pause).
        if (owned) await _execution.ReleaseForInterruptionAsync(_input.ReleaseAll, token).ConfigureAwait(false);
        else _input.ReleaseAll();
    }

    /// <summary>Someone else (the special-dungeon banner) may have reopened the gate: close it again while still needed.</summary>
    private async Task ReassertAsync(CancellationToken token)
    {
        bool holding, kindSwitch;
        lock (_gate) { holding = _holding; kindSwitch = _kind == CloudPauseKind.Switching; }
        if (!holding) return;
        if (_execution.SetFrameInterruption(true))
        {
            lock (_gate) _owned = true;
            await _execution.ReleaseForInterruptionAsync(_input.ReleaseAll, token).ConfigureAwait(false);
        }
        _host.NetworkPaused = !kindSwitch;
        if (!kindSwitch) _host.ShowGameNotice($"网络较差，任务已暂停：{_reasons}", CloudNoticeKind.Failure, TimeSpan.FromSeconds(30));
    }

    private async Task ReleaseAsync(TimeSpan now)
    {
        bool owned;
        CloudPauseKind kind;
        TimeSpan held;
        lock (_gate)
        {
            if (!_holding) return;
            owned = _owned;
            kind = _kind;
            held = now - _since;
            _holding = _owned = false;
            _clearSince = null;
            _kind = CloudPauseKind.None;
        }
        if (kind != CloudPauseKind.Switching) LastReleased = Now;
        // Keys released during the outage may not have reached the game server: release the movement keys once more.
        _host.ReleaseMovementKeys();
        await Task.Delay(100).ConfigureAwait(false);
        _host.NetworkPaused = false;
        if (owned) _execution.SetFrameInterruption(false);
        if (kind == CloudPauseKind.Switching) _host.Log($"码流已是 1920×1080，继续观察（等了 {held.TotalSeconds:0.0} 秒）");
        else
        {
            _host.Log($"网络已恢复（暂停了 {held.TotalSeconds:0} 秒），任务从当前画面继续");
            _host.ShowGameNotice("网络已恢复，任务继续", CloudNoticeKind.Success, TimeSpan.FromSeconds(4));
        }
    }

    public async ValueTask DisposeAsync()
    {
        bool owned;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            owned = _holding && _owned;
            _holding = _owned = false;
        }
        _stop.Cancel();
        _preview.PublishingFrame -= OnPublishingFrameAsync;
        await _timer.DisposeAsync().ConfigureAwait(false);
        try { await _evaluating.ConfigureAwait(false); } catch { }
        if (owned) _execution.SetFrameInterruption(false);
        _host.NetworkPaused = false;
        _host.ExitNetworkGuard();
        _stop.Dispose();
    }
}
