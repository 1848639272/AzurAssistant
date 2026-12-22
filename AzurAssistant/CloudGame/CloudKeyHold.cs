using AzurAssistant.Contracts;

namespace AzurAssistant.CloudGame;

/// <summary>Continuous route holds for forward movement, mount selection and flying altitude. Fresh frames renew the hold.
/// The browser releases stranded keys if the assistant stops renewing them.</summary>
internal sealed partial class CloudGameInput
{
    private static readonly TimeSpan HoldWatchdog = TimeSpan.FromMilliseconds(800);
    /// <summary>The page releases the key this long after the last renewal.</summary>
    private static readonly TimeSpan PageHoldWatchdog = TimeSpan.FromMilliseconds(1200);
    /// <summary>Double jump as in upstream's WindowsGameInput: each Space tap is held 25 ms, key-downs 50 ms apart.</summary>
    private static readonly TimeSpan JumpPress = TimeSpan.FromMilliseconds(25);
    private static readonly TimeSpan JumpInterval = TimeSpan.FromMilliseconds(50);
    private CloudKeyHold? _continuous;
    private CloudGameHost Host => host;

    public async Task<IContinuousKeyHold> BeginKeyHoldAsync(FrameSnapshot frame, GameKey key, CancellationToken token)
    {
        if (key is not (GameKey.Forward or GameKey.Mount or GameKey.Jump or GameKey.MovementMode))
            throw new ArgumentOutOfRangeException(nameof(key));
        token.ThrowIfCancellationRequested();
        RequireDrivenByAssistant("路线长按");
        RequireNoHeldInput();
        ValidateHoldFrame(frame);
        await host.EnableKeyboardAsync();
        token.ThrowIfCancellationRequested();
        var mapped = CloudKeyMap.For(key);
        var hold = new CloudKeyHold(this, frame, key, token);
        lock (_gate)
        {
            if (_leftHeld || _heldKeys.Count > 0 || _continuous is not null) throw new InvalidOperationException("开始长按前必须释放原有输入。");
            _heldKeys.Add(key);
            _continuous = hold;
        }
        host.NavigationKeyHeld = true;
        try
        {
            await host.ArmKeyWatchdogAsync(mapped, PageHoldWatchdog);
            Task press;
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                if (_continuous != hold) throw new ObservationInvalidatedException();
                press = host.KeyAsync("keyDown", mapped);
            }
            await press;
            host.NoteInput();
        }
        catch { ReleaseAll(); throw; }
        hold.Start();
        return hold;
    }

    private void ValidateHoldFrame(FrameSnapshot frame)
    {
        Map(frame, new ClientPoint(0, 0), FrameSnapshot.NavigationInputMaxAge);
    }

    private sealed class CloudKeyHold(CloudGameInput owner, FrameSnapshot frame, GameKey key, CancellationToken token) : IContinuousKeyHold
    {
        private FrameSnapshot _frame = frame;
        private volatile bool _stopped;
        private Exception? _fault;
        public GameKey Key => key;
        private volatile bool _cruising;
        private readonly int _pageReleases = owner.Host.WatchdogReleases;
        public void BeginFlightCruise() => _cruising = key == GameKey.Forward;
        public bool CloudWatchdogReleased => _fault is MovementFrameTimeoutException ||
            (_cruising && owner.Host.WatchdogReleases != _pageReleases);

        public void Start() => _ = Task.Run(WatchAsync);
        public void Stop() => _stopped = true;
        private bool Current { get { lock (owner._gate) return !_stopped && owner._continuous == this; } }

        public async Task JumpAsync(FrameSnapshot observation, CancellationToken cancellation, bool doubleJump = false)
        {
            if (Key != GameKey.Forward) throw new InvalidOperationException("需要保持向前移动才能跳跃。");
            var firstDown = await TapJumpAsync(observation, cancellation);
            if (!doubleJump) return;
            while (System.Diagnostics.Stopwatch.GetElapsedTime(firstDown) < JumpInterval)
            {
                var remaining = JumpInterval - System.Diagnostics.Stopwatch.GetElapsedTime(firstDown);
                await Task.Delay(Math.Max(1, (int)Math.Ceiling(remaining.TotalMilliseconds)), cancellation);
            }
            await TapJumpAsync(observation, cancellation);
        }

        private async Task<long> TapJumpAsync(FrameSnapshot observation, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            token.ThrowIfCancellationRequested();
            if (!Current || !_frame.SameViewport(observation)) throw new ObservationInvalidatedException();
            owner.ValidateHoldFrame(observation);
            var space = CloudKeyMap.For(GameKey.Jump);
            var registered = false;
            long pressedAt;
            // No keyboard re-focus here: the input layer was focused when W went down and must keep W held.
            try
            {
                Task press;
                lock (owner._gate)
                {
                    cancellation.ThrowIfCancellationRequested();
                    token.ThrowIfCancellationRequested();
                    if (_stopped || owner._continuous != this || owner._heldKeys.Contains(GameKey.Jump))
                        throw new InvalidOperationException("云游戏拒绝向前跳跃：长按已结束或空格仍未松开。");
                    registered = owner._heldKeys.Add(GameKey.Jump);
                    press = owner.Host.KeyAsync("keyDown", space);
                }
                await press;
                pressedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                owner.Host.NoteInput();
                await Task.Delay(JumpPress, cancellation);
            }
            finally
            {
                bool release;
                lock (owner._gate) release = registered && owner._continuous == this && owner._heldKeys.Remove(GameKey.Jump);
                // After ReleaseAll the key-up was already posted together with W.
                if (release) await owner.Host.KeyAsync("keyUp", space);
            }
            return pressedAt;
        }

        /// <summary>按住前进键期间长按另一个键（飞行受阻抬升）：按住期间每 60 ms 取新帧续期，到时长再松开。</summary>
        public async Task LongPressAsync(FrameSnapshot observation, GameKey key, TimeSpan hold,
            Func<FrameSnapshot, CancellationToken, Task<FrameSnapshot>> renew, CancellationToken cancellation)
        {
            var mapped = CloudKeyMap.For(key);
            var registered = false;
            try
            {
                cancellation.ThrowIfCancellationRequested();
                token.ThrowIfCancellationRequested();
                if (!Current || !_frame.SameViewport(observation)) throw new ObservationInvalidatedException();
                owner.ValidateHoldFrame(observation);
                if (Key != GameKey.Forward) throw new InvalidOperationException("需要保持向前移动才能长按抬升。");
                if (key == GameKey.Forward) throw new InvalidOperationException("长按补键不能是前进键。");
                Task press;
                lock (owner._gate)
                {
                    cancellation.ThrowIfCancellationRequested();
                    token.ThrowIfCancellationRequested();
                    if (_stopped || owner._continuous != this || owner._heldKeys.Contains(key))
                        throw new InvalidOperationException($"云游戏拒绝长按 {mapped.Code}：长按已结束或按键仍未松开。");
                    registered = owner._heldKeys.Add(key);
                    press = owner.Host.KeyAsync("keyDown", mapped);
                }
                await press;
                _ = owner.Host.ArmKeyWatchdogAsync(mapped, PageHoldWatchdog);
                owner.Host.NoteInput();
                var started = System.Diagnostics.Stopwatch.GetTimestamp();
                var current = observation;
                while (System.Diagnostics.Stopwatch.GetElapsedTime(started) < hold)
                {
                    await Task.Delay(60, cancellation);
                    if (System.Diagnostics.Stopwatch.GetElapsedTime(started) >= hold) break;
                    current = await renew(current, cancellation);
                    await RefreshAsync(current, cancellation);
                }
            }
            catch { owner.ReleaseAll(); throw; }
            finally
            {
                bool release;
                lock (owner._gate) release = registered && owner._continuous == this && owner._heldKeys.Remove(key);
                // After ReleaseAll the key-up was already posted together with W.
                if (release) await owner.Host.KeyAsync("keyUp", mapped);
            }
        }

        /// <summary>松开 W、单独按住 S 后退一段时间再恢复 W（卡在拐角时抬升/侧移都过不去，必须先退出来）。</summary>
        public async Task BackpedalAsync(FrameSnapshot observation, TimeSpan hold,
            Func<FrameSnapshot, CancellationToken, Task<FrameSnapshot>> renew, CancellationToken cancellation)
        {
            var forward = CloudKeyMap.For(GameKey.Forward);
            var backward = CloudKeyMap.For(GameKey.Backward);
            var pressed = false;
            try
            {
                cancellation.ThrowIfCancellationRequested();
                token.ThrowIfCancellationRequested();
                if (!Current || !_frame.SameViewport(observation)) throw new ObservationInvalidatedException();
                owner.ValidateHoldFrame(observation);
                if (key != GameKey.Forward) throw new InvalidOperationException("后退脱离需要前进键长按。");
                Task release, press;
                lock (owner._gate)
                {
                    cancellation.ThrowIfCancellationRequested();
                    token.ThrowIfCancellationRequested();
                    if (_stopped || owner._continuous != this || !owner._heldKeys.Contains(GameKey.Forward)
                        || owner._heldKeys.Contains(GameKey.Backward))
                        throw new InvalidOperationException("云游戏拒绝后退脱离：长按已结束或按键状态异常。");
                    owner._heldKeys.Remove(GameKey.Forward);
                    owner._heldKeys.Add(GameKey.Backward);
                    pressed = true;
                    release = owner.Host.KeyAsync("keyUp", forward);
                    press = owner.Host.KeyAsync("keyDown", backward);
                }
                await release;
                _ = owner.Host.ArmKeyWatchdogAsync(backward, PageHoldWatchdog);
                await press;
                owner.Host.NoteInput();
                var started = System.Diagnostics.Stopwatch.GetTimestamp();
                var current = observation;
                while (System.Diagnostics.Stopwatch.GetElapsedTime(started) < hold)
                {
                    await Task.Delay(60, cancellation);
                    if (System.Diagnostics.Stopwatch.GetElapsedTime(started) >= hold) break;
                    current = await renew(current, cancellation);
                    await RefreshAsync(current, cancellation);
                }
            }
            catch { owner.ReleaseAll(); throw; }
            finally
            {
                bool releaseBack, pressForward;
                lock (owner._gate)
                {
                    releaseBack = pressed && owner._continuous == this && owner._heldKeys.Remove(GameKey.Backward);
                    pressForward = pressed && !_stopped && owner._continuous == this && owner._heldKeys.Add(GameKey.Forward);
                }
                // After ReleaseAll the key-ups were already posted together with W.
                if (releaseBack) await owner.Host.KeyAsync("keyUp", backward);
                if (pressForward)
                {
                    _ = owner.Host.ArmKeyWatchdogAsync(forward, PageHoldWatchdog);
                    await owner.Host.KeyAsync("keyDown", forward);
                }
            }
        }

        public Task RefreshAsync(FrameSnapshot observation, CancellationToken cancellation)
        {
            try
            {
                cancellation.ThrowIfCancellationRequested();
                token.ThrowIfCancellationRequested();
                if (_fault is ObservationInvalidatedException) throw new ObservationInvalidatedException();
                if (CloudWatchdogReleased) throw new MovementFrameTimeoutException();
                if (_fault is not null) throw new InputUnavailableException(_fault.Message);
                if (!Current) throw new ObservationInvalidatedException();
                owner.ValidateHoldFrame(observation);
                if (observation.WindowHandle != _frame.WindowHandle || observation.ProcessId != _frame.ProcessId
                    || observation.ViewportVersion != _frame.ViewportVersion || observation.SystemTimestamp < _frame.SystemTimestamp)
                    throw new InputUnavailableException("持续移动必须由同一视口的新定位帧续期。");
                // 同一帧（时间戳相等）是合法续期（另一路续期方已把水位推到这一帧），只有更旧的帧才算失效。
                if (observation.SystemTimestamp > _frame.SystemTimestamp) _frame = observation;
                _renewals++;
                lock (owner._gate)
                {
                    if (_stopped || owner._continuous != this) throw new ObservationInvalidatedException();
                    // Backpedal replaces W with S; altitude adds Space. Renew the actual held set.
                    foreach (var heldKey in owner._heldKeys)
                        _ = owner.Host.ArmKeyWatchdogAsync(CloudKeyMap.For(heldKey), PageHoldWatchdog);
                }
                return Task.CompletedTask;
            }
            catch { if (Current) owner.ReleaseAll(); throw; }
        }

        private async Task WatchAsync()
        {
            while (true)
            {
                await Task.Delay(20).ConfigureAwait(false);
                if (!Current) return;
                try
                {
                    token.ThrowIfCancellationRequested();
                    if (owner.Host.FatalReason is { } fatal) throw new InputUnavailableException("云游戏已中断：" + fatal);
                    if (owner.Host.Status.Stage == CloudPageStage.Reconnecting) throw new InputUnavailableException("云游戏网络重连中，已自动松开按键。");
                    if (owner.Host.NetworkGuardActive && owner.Host.NetworkPaused) throw new ObservationInvalidatedException();
                    if (owner.Host.IsHostMinimized || _frame.ViewportVersion != owner.Host.ViewportVersion)
                        throw new InputUnavailableException("云游戏画面区域已失效，已自动松开按键。");
                    if (CloudWatchdogReleased || Now - _frame.SystemTimestamp > (_cruising ? TimeSpan.FromMilliseconds(1100) : HoldWatchdog))
                        throw new MovementFrameTimeoutException();
                }
                catch (Exception error)
                {
                    // In a guarded run a network pause is like the user's pause: the route observes again and goes on.
                    var host = owner.Host;
                    _fault = host.NetworkGuardActive && (host.NetworkPaused || host.Status.Stage == CloudPageStage.Reconnecting)
                        ? new ObservationInvalidatedException() : error;
                    owner.Host.Log(error.Message);
                    if (Current) owner.ReleaseAll();
                    return;
                }
            }
        }

        private readonly long _started = System.Diagnostics.Stopwatch.GetTimestamp();
        private int _renewals;
        public void Dispose()
        {
            if (!Current) return;
            owner.ReleaseAll();
            owner.Host.Log($"松开 {CloudKeyMap.For(Key).Code}：按住 {System.Diagnostics.Stopwatch.GetElapsedTime(_started).TotalMilliseconds:0} 毫秒，续期 {_renewals} 次");
        }
    }
}
