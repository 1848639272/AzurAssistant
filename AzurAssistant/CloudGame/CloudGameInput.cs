using System.Diagnostics;
using AzurAssistant.Contracts;

namespace AzurAssistant.CloudGame;

/// <summary>Keyboard and mouse inside the embedded browser through CDP Input.* events. It never moves the system cursor
/// or needs the foreground. Frame age and viewport checks match the local backend.</summary>
internal sealed partial class CloudGameInput(CloudGameHost host) : IGameInput, IGameWindowFocus
{
    private static TimeSpan Now => TimeSpan.FromSeconds((double)Stopwatch.GetTimestamp() / Stopwatch.Frequency);
    private static readonly TimeSpan PressDuration = TimeSpan.FromMilliseconds(60);
    private readonly object _gate = new();
    private bool _leftHeld;
    private bool _middleHeld;
    private (double X, double Y) _leftAt;
    private (double X, double Y) _middleAt;
    private readonly HashSet<GameKey> _heldKeys = [];

    // IGameWindowFocus: the browser needs no foreground

    public uint? LastInputTick => null;
    public bool IsOtherProcessForeground => false;
    public bool IsTargetForeground => host.IsReadyForInput;
    public bool HasInputFocus(nint handle, int processId) => handle == host.SurfaceHandle && processId == Environment.ProcessId && host.IsReadyForInput;
    /// <summary>A changed game element or stream size invalidates the observation, so callers observe again. A panel
    /// resize in progress counts as moved until the new scale is in place.</summary>
    public bool HasMovedSince(FrameSnapshot frame) => frame.WindowHandle == host.SurfaceHandle
        && (frame.ViewportVersion != host.ViewportVersion || host.IsScaleSettling);
    public string DescribeForeground() => $"云游戏模式：键鼠在内置浏览器内部发送，不需要前台。页面状态：{host.Status.Description}。";

    public async Task PrepareForObservationAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        await WaitThroughReconnectAsync(token);
        host.EnsureInputReady();
        host.RunTouchedGame = true;
        // Focus emulation on before any key is sent; the window ends automatic mode once no task runs.
        await host.EnterRunModeAsync();
    }

    /// <summary>A short 「网络重连中」 between two tasks must not end the whole run: wait up to a minute for the stream to
    /// come back before the readiness check.</summary>
    private async Task WaitThroughReconnectAsync(CancellationToken token)
    {
        if (host.Status.Stage != CloudPageStage.Reconnecting || host.FatalReason is not null) return;
        // A guarded run waits as long as the page reconnects; the network pause gate decides when it is too long.
        var guarded = host.NetworkGuardActive;
        host.Log(guarded ? "网络重连中，任务开始前等待恢复（由网络暂停处理）" : "网络重连中，任务开始前最多等待 60 秒");
        var started = Stopwatch.GetTimestamp();
        while (host.Status.Stage == CloudPageStage.Reconnecting && host.FatalReason is null
            && (guarded && host.NetworkGuardActive || Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(60)))
            await Task.Delay(250, token);
        host.Log(host.IsStreaming ? "网络重连已恢复" : $"等待重连结束：{host.Status.Description}");
    }

    public async Task ActivateAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ReleaseAll();
        // Continuing the user's pause while the stream is down in a guarded run must not end the run; the run supervisor
        // re-enters the game (or the network pause waits) right after.
        if (host.NetworkGuardActive && (host.FatalResumable || host.Status.Stage is CloudPageStage.NotInGame or CloudPageStage.Reconnecting)) return;
        host.EnsureInputReady();
        await host.EnterRunModeAsync();
    }

    public Task<bool> TryActivateWindowAsync(nint window, int processId, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Task.FromResult(HasInputFocus(window, processId));
    }

    private (double X, double Y) Map(FrameSnapshot frame, ClientPoint point, TimeSpan maxAge, bool refreshOnExpiry = false)
    {
        host.EnsureInputReady();
        if (frame.WindowHandle != host.SurfaceHandle || frame.ProcessId != Environment.ProcessId)
            throw new InvalidOperationException("观察帧不是来自当前云游戏画面，已停止输入。");
        if (host.MinimizedStreamStalled) throw new ObservationInvalidatedException();
        var age = Now - frame.SystemTimestamp;
        if (age < TimeSpan.Zero || age > maxAge)
        {
            if (refreshOnExpiry) throw new ObservationInvalidatedException(expiredBeforeInput: true);
            throw new ExpiredInputFrameException();
        }
        if (host.IsScaleSettling) throw new InputUnavailableException("云游戏画面大小正在变化，等待重新观察。");
        if (host.KeepAliveBusy) throw new InputUnavailableException("防挂机按键进行中，等待重新观察。");
        var viewport = host.Viewport;
        if (viewport is null || frame.ViewportVersion != host.ViewportVersion)
            throw new InputUnavailableException("云游戏画面区域已变化，等待重新观察。");
        if (!CloudGameOptions.HasReferenceAspect(viewport.CssWidth, viewport.CssHeight)
            || host.Is1080pApplied && (!CloudGameOptions.IsFullStream(viewport) || !host.Network.IsFrameUsable(frame)))
            throw new InputUnavailableException("云游戏分辨率或画面比例异常，等待新画面。");
        if (host.NetworkGuardActive && host.NetworkPaused) throw new ObservationInvalidatedException();
        if (point.X < 0 || point.Y < 0 || point.X >= frame.Width || point.Y >= frame.Height)
            throw new InvalidOperationException("点击位置超出游戏画面。");
        // Reference pixel centre → CSS pixel inside the game element (object-fit: fill, so the mapping is linear).
        return (viewport.X + (point.X + 0.5) * viewport.CssWidth / frame.Width,
            viewport.Y + (point.Y + 0.5) * viewport.CssHeight / frame.Height);
    }

    private (double X, double Y) Approach((double X, double Y) target)
    {
        var viewport = host.Viewport!;
        // The Welink player ignores mouse moves without movement; arrive from a few view pixels away (the page is
        // scaled down, so 3 view pixels are about 9 page pixels at a 0.32 scale), staying inside the element.
        var offset = Math.Max(2, 3 / host.InputScale);
        var x = target.X - offset >= viewport.X ? target.X - offset : target.X + offset;
        return (x, target.Y);
    }

    public async Task ClickAsync(FrameSnapshot frame, ClientPoint point, CancellationToken token)
    {
        CloudKeyHold? mountSelection;
        lock (_gate)
        {
            mountSelection = _continuous is { Key: GameKey.Mount } hold ? hold : null;
            if (mountSelection is null) RequireNoHeldInput();
        }
        token.ThrowIfCancellationRequested();
        var target = Map(frame, point, TimeSpan.FromSeconds(1));
        var modifiers = Coexist(CloudAssistAction.Click);
        var from = Approach(target);
        await host.MouseAsync("mouseMoved", from.X, from.Y, modifiers: modifiers);
        await host.MouseAsync("mouseMoved", target.X, target.Y, modifiers: modifiers);
        token.ThrowIfCancellationRequested();
        target = Map(frame, point, TimeSpan.FromSeconds(1));
        // The user may have pressed Alt or a mouse button since the moves; check again right before pressing.
        modifiers = Coexist(CloudAssistAction.Click);
        await PressLeftAsync(target, modifiers, PressDuration, token, mountSelection);
    }

    public async Task MovePointerToAsync(FrameSnapshot frame, ClientPoint point, CancellationToken token)
    {
        RequireNoHeldInput();
        token.ThrowIfCancellationRequested();
        RequireDrivenByAssistant("移动光标");
        var target = Map(frame, point, TimeSpan.FromSeconds(1));
        var modifiers = Coexist(CloudAssistAction.Click);
        await host.MouseAsync("mouseMoved", target.X, target.Y, modifiers: modifiers);
        host.NoteInput();
    }

    public async Task ClickCurrentAsync(FrameSnapshot frame, CancellationToken token)
    {
        RequireNoHeldInput();
        token.ThrowIfCancellationRequested();
        Map(frame, new ClientPoint(0, 0), TimeSpan.FromSeconds(1));
        var pointer = host.LastPointer ?? throw new InputUnavailableException("云游戏中还没有鼠标位置，无法原位点击。");
        await PressLeftAsync(pointer, Coexist(CloudAssistAction.Click), PressDuration, token);
    }

    public async Task HoldCurrentMouseAsync(FrameSnapshot frame, TimeSpan duration, CancellationToken token)
    {
        if (duration < TimeSpan.FromMilliseconds(10) || duration > TimeSpan.FromSeconds(1))
            throw new ArgumentOutOfRangeException(nameof(duration));
        RequireDrivenByAssistant("原位按住鼠标");
        token.ThrowIfCancellationRequested();
        var centre = Map(frame, new ClientPoint(frame.Width / 2, frame.Height / 2), TimeSpan.FromSeconds(1));
        // The last pointer may still be over a menu or a skill button after teleporting.
        await PressLeftAsync(centre, 0, duration, token, heldObservation: frame);
    }

    public async Task ClickMiddleAsync(FrameSnapshot frame, CancellationToken token)
    {
        RequireDrivenByAssistant("鼠标中键");
        token.ThrowIfCancellationRequested();
        var at = Map(frame, new ClientPoint(frame.Width / 2, frame.Height / 2), TimeSpan.FromSeconds(1));
        var registered = false;
        try
        {
            Task press;
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                RequireNoHeldInput();
                _middleHeld = registered = true;
                _middleAt = at;
                press = host.MouseAsync("mousePressed", at.X, at.Y, "middle", 4, 1);
            }
            await press;
            host.NoteInput();
            await Task.Delay(PressDuration, token);
            ValidateHeld(frame);
        }
        finally
        {
            Task? release = null;
            lock (_gate)
                if (registered && _middleHeld)
                {
                    _middleHeld = false;
                    release = host.MouseAsync("mouseReleased", at.X, at.Y, "middle", 0, 1);
                }
            if (release is not null) await release;
        }
        await FluctuationSettleAsync(token);
    }

    private (double X, double Y) PointerInGameOr((double X, double Y) centre)
    {
        var viewport = host.Viewport!;
        return host.LastPointer is { } pointer && pointer.X >= viewport.X && pointer.Y >= viewport.Y
            && pointer.X < viewport.X + viewport.CssWidth && pointer.Y < viewport.Y + viewport.CssHeight ? pointer : centre;
    }

    private async Task PressLeftAsync((double X, double Y) at, int modifiers, TimeSpan duration, CancellationToken token,
        CloudKeyHold? mountSelection = null, FrameSnapshot? heldObservation = null)
    {
        token.ThrowIfCancellationRequested();
        var registered = false;
        try
        {
            Task press;
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                if (mountSelection is not null && _continuous != mountSelection) throw new ObservationInvalidatedException();
                if (_leftHeld || _heldKeys.Count != (mountSelection is null ? 0 : 1))
                    throw new InvalidOperationException("上一次云游戏输入尚未释放。");
                _leftHeld = registered = true;
                _leftAt = at;
                press = host.MouseAsync("mousePressed", at.X, at.Y, "left", 1, 1, modifiers);
            }
            await press;
            host.NoteInput();
            if (heldObservation is null) await Task.Delay(duration, token);
            else
            {
                var started = Stopwatch.GetTimestamp();
                while (duration - Stopwatch.GetElapsedTime(started) is var remaining && remaining > TimeSpan.Zero)
                {
                    await Task.Delay(remaining > TimeSpan.FromMilliseconds(25) ? TimeSpan.FromMilliseconds(25) : remaining, token);
                    if (host.NetworkGuardActive && host.NetworkPaused) throw new ObservationInvalidatedException();
                    ValidateHeld(heldObservation);
                    lock (_gate) if (!_leftHeld) throw new ObservationInvalidatedException();
                }
            }
        }
        finally { if (registered) await ReleaseLeftAsync(); }
        await FluctuationSettleAsync(token);
    }

    private async Task ReleaseLeftAsync()
    {
        (double X, double Y) at;
        lock (_gate)
        {
            if (!_leftHeld) return;
            _leftHeld = false;
            at = _leftAt;
        }
        // In coexist mode the release carries the user's modifier state of this moment, like every other event.
        await host.MouseAsync("mouseReleased", at.X, at.Y, "left", 0, 1, host.CoexistMode ? host.PhysicalInput().CdpModifiers : 0);
    }

    /// <summary>Still time before a drag releases. The game derives list inertia from the release speed and over the stream
    /// the last moves can arrive bunched, so the cloud holds longer than the local backend's 120 ms.</summary>
    private static readonly TimeSpan DragEndHold = TimeSpan.FromMilliseconds(400);

    public Task DragAsync(FrameSnapshot frame, ClientPoint from, ClientPoint to, CancellationToken token)
        => DragAsync(frame, from, to, DragPace.Standard, token);

    public async Task DragAsync(FrameSnapshot frame, ClientPoint from, ClientPoint to, DragPace pace, CancellationToken token)
    {
        RequireNoHeldInput();
        token.ThrowIfCancellationRequested();
        var start = Map(frame, from, TimeSpan.FromSeconds(1));
        Map(frame, to, TimeSpan.FromSeconds(1));
        Coexist(CloudAssistAction.Click);
        var approach = Approach(start);
        await host.MouseAsync("mouseMoved", approach.X, approach.Y);
        await host.MouseAsync("mouseMoved", start.X, start.Y);
        token.ThrowIfCancellationRequested();
        start = Map(frame, from, TimeSpan.FromSeconds(1));
        var watch = Stopwatch.StartNew();
        var completed = false;
        lock (_gate) { _leftHeld = true; _leftAt = start; }
        try
        {
            await host.MouseAsync("mousePressed", start.X, start.Y, "left", 1, 1);
            host.NoteInput();
            var steps = DragMotion.Steps(pace);
            for (var i = 1; i <= steps; i++)
            {
                await Task.Delay(DragMotion.StepMilliseconds, token);
                var eased = 1 - Math.Pow(1 - i / (double)steps, 3);
                var point = new ClientPoint(from.X + (int)Math.Round((to.X - from.X) * eased), from.Y + (int)Math.Round((to.Y - from.Y) * eased));
                var at = Map(frame, point, TimeSpan.FromSeconds(3));
                lock (_gate) _leftAt = at;
                await host.MouseAsync("mouseMoved", at.X, at.Y, "left", 1);
            }
            var moved = watch.Elapsed;
            // Hold still before release so inertial lists do not skip the next visible items.
            await Task.Delay(DragEndHold, token);
            completed = true;
            host.Log($"拖动：({from.X},{from.Y})→({to.X},{to.Y})，移动 {moved.TotalMilliseconds:0} ms，松开前停顿 {(watch.Elapsed - moved).TotalMilliseconds:0} ms");
        }
        catch (InputUnavailableException error) { throw new InterruptedDragException("拖动中云游戏画面失效，已松开鼠标。", error); }
        finally
        {
            await ReleaseLeftAsync();
            if (!completed) host.Log($"拖动中断：({from.X},{from.Y})→({to.X},{to.Y})，{watch.Elapsed.TotalMilliseconds:0} ms 时已松开");
        }
        await FluctuationSettleAsync(token);
    }

    public Task PressKeyAsync(FrameSnapshot frame, GameKey key, CancellationToken token)
    {
        RequireNoHeldInput();
        return TapKeyAsync(frame, key, token, settle: true);
    }

    public Task TapSlotKeyAsync(FrameSnapshot frame, int slot, CancellationToken token)
    {
        if (slot is < 1 or > 3) throw new ArgumentOutOfRangeException(nameof(slot));
        return TapKeyAsync(frame, GameKey.Slot1 + (slot - 1), token, settle: false);
    }

    private async Task TapKeyAsync(FrameSnapshot frame, GameKey key, CancellationToken token, bool settle)
    {
        token.ThrowIfCancellationRequested();
        var mapped = CloudKeyMap.For(key);
        Map(frame, new ClientPoint(0, 0), TimeSpan.FromSeconds(1));
        var coexist = host.CoexistMode;
        if (coexist) Coexist(CloudAssistAction.Key);
        // The page drops keys unless its input layer was just focused (see CloudGameHost.EnableKeyboardAsync). While the
        // user plays, the layer is never blurred (that would release the keys the user holds) and a text field keeps focus.
        if (!await host.EnableKeyboardAsync(keepUserFocus: coexist || !settle))
        {
            const string typing = "你正在输入文字（聊天框或输入法）";
            host.CountCoexistWait(typing);
            throw new InputUnavailableException(typing);
        }
        token.ThrowIfCancellationRequested();
        int? modifiers = coexist ? Coexist(CloudAssistAction.Key) : null;
        // Upstream presses Space once at every route start and after teleports, then waits three seconds; that press also
        // measures the input-to-picture latency (CloudLatencyProbe).
        var baseline = key == GameKey.Jump && !coexist ? await host.Latency.CaptureBaselineAsync(token) : null;
        lock (_gate) _heldKeys.Add(key);
        try
        {
            var downAt = Now;
            try { await host.KeyAsync("keyDown", mapped, modifiers: modifiers); }
            catch { if (baseline is not null) host.Latency.Cancel(); throw; }
            if (baseline is not null) host.Latency.Start(baseline, downAt, "跳跃");
            host.NoteInput();
            if (key == GameKey.Interact) host.NoteInteractPressed(frame);
            await Task.Delay(PressDuration, token);
        }
        finally
        {
            // Key-up carries the user's modifiers too: a release saying "no Shift" while Shift is held makes the SDK release Shift.
            await host.KeyAsync("keyUp", mapped, modifiers: coexist ? host.PhysicalInput().CdpModifiers : null);
            lock (_gate) _heldKeys.Remove(key);
        }
        if (settle && !coexist) await FluctuationSettleAsync(token);
    }

    // Short steps and relative turns: CloudGameInput.Navigation.cs. Holding W and its JumpAsync: CloudKeyHold.cs.

    /// <summary>While the network fluctuates, a guarded run waits a little longer after each input so that upstream's own
    /// waits start once the effect can be on screen. Zero otherwise.</summary>
    private Task FluctuationSettleAsync(CancellationToken token)
    {
        if (!host.NetworkGuardActive || host.CoexistMode) return Task.CompletedTask;
        var extra = host.Network.ExtraSettle();
        return extra > TimeSpan.Zero ? Task.Delay(extra, token) : Task.CompletedTask;
    }

    /// <summary>Coexist mode only: throws when the user's own input does not allow sending now (nothing has been sent),
    /// otherwise returns the CDP modifier bits of the keys the user holds.</summary>
    private int Coexist(CloudAssistAction action)
    {
        if (!host.CoexistMode) return 0;
        var input = host.PhysicalInput();
        var refusal = CloudCoexistGuard.Refusal(action, host.UserAtGame, host.UserTyping, host.PointerLockedForAssist, input);
        if (refusal is null) return input.CdpModifiers;
        host.CountCoexistWait(refusal);
        throw new InputUnavailableException(refusal);
    }

    /// <summary>One wheel notch at the pointer, like the local backend's ±120 WM_MOUSEWHEEL (positive = away from the
    /// user). CDP and DOM wheel deltas count the other way (positive = scroll down), so a notch is sent as deltaY −120.</summary>
    public async Task ScrollAsync(FrameSnapshot frame, int notches, CancellationToken token)
    {
        if (notches is not (-1 or 1)) throw new ArgumentOutOfRangeException(nameof(notches));
        token.ThrowIfCancellationRequested();
        RequireNoHeldInput();
        var centre = Map(frame, new ClientPoint(frame.Width / 2, frame.Height / 2), TimeSpan.FromSeconds(1), refreshOnExpiry: true);
        var at = PointerInGameOr(centre);
        // Coexist mode: like a key (no pointer-lock or mouse-button check), carrying the modifiers the user holds.
        await host.WheelAsync(at.X, at.Y, -120 * notches, Coexist(CloudAssistAction.Key));
        host.NoteInput();
    }

    private void RequireNoHeldInput()
    {
        lock (_gate)
            if (_leftHeld || _middleHeld || _heldKeys.Count > 0) throw new InvalidOperationException("上一次云游戏输入尚未释放。");
    }

    public void ReleaseAll()
    {
        bool left, middle;
        (double X, double Y) at, middleAt;
        GameKey[] keys;
        lock (_gate)
        {
            left = _leftHeld;
            at = _leftAt;
            middle = _middleHeld;
            middleAt = _middleAt;
            keys = [.. _heldKeys];
            _leftHeld = _middleHeld = false;
            _heldKeys.Clear();
            _continuous?.Stop();
            _continuous = null;
        }
        host.NavigationKeyHeld = false;
        if (!left && !middle && keys.Length == 0) return;
        host.DisarmKeyWatchdogs();
        host.PostRelease(calls =>
        {
            if (left) calls.Add(host.MouseReleaseCall(at.X, at.Y));
            if (middle) calls.Add(host.MouseReleaseCall(middleAt.X, middleAt.Y, "middle"));
            foreach (var key in keys) calls.Add(CloudGameHost.KeyUpCall(CloudKeyMap.For(key)));
        });
    }
}
