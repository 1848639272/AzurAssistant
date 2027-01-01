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

        public Task TapAsync(FrameSnapshot observation, GameKey key, CancellationToken cancellation, TimeSpan? hold = null)
            => key is GameKey.Left or GameKey.Right
                ? TapLateralAsync(observation, key, cancellation, hold)
                : TapKeyAsync(observation, key, hold ?? TimeSpan.FromMilliseconds(120), cancellation);

        private Task<long> TapJumpAsync(FrameSnapshot observation, CancellationToken cancellation)
            => TapKeyAsync(observation, GameKey.Jump, JumpPress, cancellation);

        private async Task<long> TapKeyAsync(FrameSnapshot observation, GameKey tapKey, TimeSpan duration, CancellationToken cancellation)
        {
            if (duration < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(duration));
            cancellation.ThrowIfCancellationRequested();
            token.ThrowIfCancellationRequested();
            if (!Current || !_frame.SameViewport(observation)) throw new ObservationInvalidatedException();
            owner.ValidateHoldFrame(observation);
            var mapped = CloudKeyMap.For(tapKey);
            var registered = false;
            long pressedAt;
            try
            {
                Task press;
                lock (owner._gate)
                {
                    cancellation.ThrowIfCancellationRequested();
                    token.ThrowIfCancellationRequested();
                    if (_stopped || owner._continuous != this || owner._heldKeys.Contains(tapKey))
                        throw new InvalidOperationException($"云游戏拒绝补按 {mapped.Code}：长按已结束或按键仍未松开。");
                    registered = owner._heldKeys.Add(tapKey);
                    press = owner.Host.KeyAsync("keyDown", mapped);
                }
                await press;
                pressedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                owner.Host.NoteInput();
                await Task.Delay(duration, cancellation);
            }
            finally
            {
                bool release;
                lock (owner._gate) release = registered && owner._continuous == this && owner._heldKeys.Remove(tapKey);
                // After ReleaseAll the key-up was already posted together with W.
                if (release) await owner.Host.KeyAsync("keyUp", mapped);
            }
            return pressedAt;
        }

        /// <summary>Keep W (and Space when climbing) down while tapping a single lateral key.</summary>
        private async Task TapLateralAsync(FrameSnapshot observation, GameKey key, CancellationToken cancellation, TimeSpan? hold = null)
        {
            if (key is not (GameKey.Left or GameKey.Right))
                throw new NotSupportedException("云游戏持续前进期间仅支持短按 A/D。");
            var duration = hold ?? TimeSpan.FromMilliseconds(120);
            if (duration <= TimeSpan.Zero || duration > HoldWatchdog)
                throw new ArgumentOutOfRangeException(nameof(hold));

            void Validate()
            {
                cancellation.ThrowIfCancellationRequested();
                token.ThrowIfCancellationRequested();
                if (_stopped || owner._continuous != this || Key != GameKey.Forward ||
                    _motion is not (FlightMotion.Forward or FlightMotion.Climb) ||
                    !owner._heldKeys.Contains(GameKey.Forward) || owner.Host.WatchdogReleases != _pageReleases ||
                    !observation.SameViewport(_frame) || observation.SystemTimestamp < _frame.SystemTimestamp)
                    throw new ObservationInvalidatedException();
                owner.ValidateHoldFrame(observation);
            }

            var mapped = CloudKeyMap.For(key);
            try
            {
                lock (owner._gate) Validate();
                await owner.Host.ArmKeyWatchdogAsync(mapped, PageHoldWatchdog);
                Task down;
                lock (owner._gate)
                {
                    Validate();
                    if (owner._heldKeys.Contains(GameKey.Left) || owner._heldKeys.Contains(GameKey.Right))
                        throw new ObservationInvalidatedException();
                    owner._heldKeys.Add(key);
                    down = owner.Host.KeyAsync("keyDown", mapped);
                }
                await down;
                owner.Host.NoteInput();
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, cancellation);
                await Task.Delay(duration, linked.Token);
                Task up;
                lock (owner._gate)
                {
                    Validate();
                    up = owner.Host.KeyAsync("keyUp", mapped);
                }
                await up;
                lock (owner._gate)
                {
                    Validate();
                    owner._heldKeys.Remove(key);
                }
                await owner.Host.DisarmKeyWatchdogAsync(mapped);
            }
            catch { if (Current) owner.ReleaseAll(); throw; }
        }


        private FlightMotion _motion;
        public async Task SetFlightMotionAsync(FrameSnapshot observation, FlightMotion motion, CancellationToken cancellation)
        {
            // Press/release transitions stay inside this hold. Never restore W after cancellation or focus loss.
            void Validate()
            {
                cancellation.ThrowIfCancellationRequested();
                token.ThrowIfCancellationRequested();
                if (_stopped || owner._continuous != this || key != GameKey.Forward || CloudWatchdogReleased ||
                    !observation.SameViewport(_frame) || observation.SystemTimestamp < _frame.SystemTimestamp)
                    throw new ObservationInvalidatedException();
                owner.ValidateHoldFrame(observation);
            }
            async Task ReleaseAsync(GameKey released)
            {
                var mapped = CloudKeyMap.For(released);
                Task up;
                lock (owner._gate)
                {
                    Validate();
                    if (!owner._heldKeys.Contains(released)) throw new ObservationInvalidatedException();
                    up = owner.Host.KeyAsync("keyUp", mapped);
                }
                await up;
                lock (owner._gate)
                {
                    Validate();
                    owner._heldKeys.Remove(released);
                }
                await owner.Host.DisarmKeyWatchdogAsync(mapped);
            }
            async Task PressAsync(GameKey pressed)
            {
                var mapped = CloudKeyMap.For(pressed);
                await owner.Host.ArmKeyWatchdogAsync(mapped, PageHoldWatchdog);
                Task down;
                lock (owner._gate)
                {
                    Validate();
                    if (!owner._heldKeys.Add(pressed)) throw new ObservationInvalidatedException();
                    down = owner.Host.KeyAsync("keyDown", mapped);
                }
                await down;
                owner.Host.NoteInput();
            }
            try
            {
                switch (_motion, motion)
                {
                    case (FlightMotion.Forward, FlightMotion.Backward):
                        await ReleaseAsync(GameKey.Forward);
                        await PressAsync(GameKey.Backward);
                        break;
                    case (FlightMotion.Backward, FlightMotion.StrafeLeft or FlightMotion.StrafeRight):
                        await ReleaseAsync(GameKey.Backward);
                        await PressAsync(motion == FlightMotion.StrafeLeft ? GameKey.Left : GameKey.Right);
                        break;
                    case (FlightMotion.StrafeLeft or FlightMotion.StrafeRight, FlightMotion.Forward):
                        await ReleaseAsync(_motion == FlightMotion.StrafeLeft ? GameKey.Left : GameKey.Right);
                        await PressAsync(GameKey.Forward);
                        break;
                    case (FlightMotion.Backward, FlightMotion.Forward):
                        await ReleaseAsync(GameKey.Backward);
                        await PressAsync(GameKey.Forward);
                        break;
                    case (FlightMotion.Forward, FlightMotion.Climb):
                        await PressAsync(GameKey.Jump);
                        break;
                    case (FlightMotion.Climb, FlightMotion.Forward):
                        await ReleaseAsync(GameKey.Jump);
                        break;
                    default: throw new InvalidOperationException("飞行脱困按键顺序无效。");
                }
                lock (owner._gate) { Validate(); _motion = motion; }
            }
            catch { if (Current) owner.ReleaseAll(); throw; }
        }

        /// <summary>按住前进键期间长按另一个键（飞行受阻抬升）：按住期间每 60 ms 取新帧续期，到时长再松开。</summary>
        public async Task LongPressAsync(FrameSnapshot observation, GameKey key, TimeSpan hold,
            Func<FrameSnapshot, CancellationToken, Task<FrameSnapshot>> renew, CancellationToken cancellation)
        {
            try
            {
                cancellation.ThrowIfCancellationRequested();
                token.ThrowIfCancellationRequested();
                if (!Current || !_frame.SameViewport(observation)) throw new ObservationInvalidatedException();
                owner.ValidateHoldFrame(observation);
                if (Key != GameKey.Forward) throw new InvalidOperationException("需要保持向前移动才能长按抬升。");
                if (key == GameKey.Forward) throw new InvalidOperationException("长按补键不能是前进键。");
                var mapped = CloudKeyMap.For(key);
                Task press;
                lock (owner._gate)
                {
                    cancellation.ThrowIfCancellationRequested();
                    token.ThrowIfCancellationRequested();
                    if (_stopped || owner._continuous != this || owner._heldKeys.Contains(key))
                        throw new InvalidOperationException($"云游戏拒绝长按 {mapped.Code}：长按已结束或按键仍未松开。");
                    owner._heldKeys.Add(key);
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
                cancellation.ThrowIfCancellationRequested();
                token.ThrowIfCancellationRequested();
                Task up;
                lock (owner._gate)
                {
                    if (_stopped || owner._continuous != this) throw new ObservationInvalidatedException();
                    up = owner.Host.KeyAsync("keyUp", mapped);
                }
                await up;
                lock (owner._gate)
                {
                    if (_stopped || owner._continuous != this) throw new ObservationInvalidatedException();
                    owner._heldKeys.Remove(key);
                }
                await owner.Host.DisarmKeyWatchdogAsync(mapped);
            }
            catch { if (Current) owner.ReleaseAll(); throw; }
        }

        /// <summary>松开 W、单独按住 S 后退一段时间再恢复 W（卡在拐角时抬升/侧移都过不去，必须先退出来）。</summary>
        public async Task BackpedalAsync(FrameSnapshot observation, TimeSpan hold,
            Func<FrameSnapshot, CancellationToken, Task<FrameSnapshot>> renew, CancellationToken cancellation)
        {
            try
            {
                cancellation.ThrowIfCancellationRequested();
                token.ThrowIfCancellationRequested();
                if (!Current || !_frame.SameViewport(observation)) throw new ObservationInvalidatedException();
                owner.ValidateHoldFrame(observation);
                if (key != GameKey.Forward) throw new InvalidOperationException("后退脱离需要前进键长按。");
                var forward = CloudKeyMap.For(GameKey.Forward);
                var backward = CloudKeyMap.For(GameKey.Backward);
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
                    release = owner.Host.KeyAsync("keyUp", forward);
                    press = owner.Host.KeyAsync("keyDown", backward);
                }
                await release;
                // 后退期间只续期 S。已松开的 W 若仍在网页计时，会把正常后退误判为断帧。
                await owner.Host.DisarmKeyWatchdogAsync(forward);
                await owner.Host.ArmKeyWatchdogAsync(backward, PageHoldWatchdog);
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
                lock (owner._gate)
                {
                    if (_stopped || owner._continuous != this) throw new ObservationInvalidatedException();
                    release = owner.Host.KeyAsync("keyUp", backward);
                }
                await release;
                await owner.Host.DisarmKeyWatchdogAsync(backward);
                lock (owner._gate)
                {
                    cancellation.ThrowIfCancellationRequested();
                    token.ThrowIfCancellationRequested();
                    if (_stopped || owner._continuous != this) throw new ObservationInvalidatedException();
                    owner._heldKeys.Remove(GameKey.Backward);
                    if (!owner._heldKeys.Add(GameKey.Forward)) throw new ObservationInvalidatedException();
                    _ = owner.Host.ArmKeyWatchdogAsync(forward, PageHoldWatchdog);
                    press = owner.Host.KeyAsync("keyDown", forward);
                }
                await press;
            }
            catch { if (Current) owner.ReleaseAll(); throw; }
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
                // Renew the page's own watchdog too (fire and forget; a stalled UI thread is exactly what it guards).
                lock (owner._gate)
                {
                    if (_stopped || owner._continuous != this) throw new ObservationInvalidatedException();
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
                    if (owner.Host.MinimizedStreamStalled) throw new ObservationInvalidatedException();
                    if (owner.Host.IsHostHidden || _frame.ViewportVersion != owner.Host.ViewportVersion)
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
