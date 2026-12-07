using AzurAssistant.Contracts;

namespace AzurAssistant.CloudGame;

/// <summary>Continuous W hold and the forward jump inside the browser, with the local backend's rules: only W, one
/// key-down, renewed by fresh frames of the same viewport, released when no new frame arrives within 800 ms, and no other
/// input while held except a camera turn. The page also releases W by itself if the assistant's UI thread stalls, and W
/// is released while the page shows 「网络重连中」.</summary>
internal sealed partial class CloudGameInput
{
    private static readonly TimeSpan HoldWatchdog = TimeSpan.FromMilliseconds(800);
    /// <summary>The page releases W by itself this long after the last renewal (the assistant's own watchdog is 800 ms).</summary>
    private static readonly TimeSpan PageHoldWatchdog = TimeSpan.FromMilliseconds(1200);
    /// <summary>Double jump as in upstream's WindowsGameInput: each Space tap is held 25 ms, key-downs 50 ms apart.</summary>
    private static readonly TimeSpan JumpPress = TimeSpan.FromMilliseconds(25);
    private static readonly TimeSpan JumpInterval = TimeSpan.FromMilliseconds(50);
    private CloudKeyHold? _continuous;
    private CloudGameHost Host => host;

    public async Task<IContinuousKeyHold> BeginKeyHoldAsync(FrameSnapshot frame, GameKey key, CancellationToken token)
    {
        if (key != GameKey.Forward) throw new ArgumentOutOfRangeException(nameof(key), "持续移动当前只允许W。");
        token.ThrowIfCancellationRequested();
        RequireNoHeldInput();
        ValidateHoldFrame(frame);
        await host.EnableKeyboardAsync();
        token.ThrowIfCancellationRequested();
        var hold = new CloudKeyHold(this, frame, token);
        lock (_gate)
        {
            if (_leftHeld || _heldKeys.Count > 0 || _continuous is not null) throw new InvalidOperationException("开始长按前必须释放原有输入。");
            _heldKeys.Add(key);
            _continuous = hold;
        }
        host.NavigationKeyHeld = true;
        try
        {
            await host.ArmKeyWatchdogAsync(CloudKeyMap.For(key), PageHoldWatchdog);
            await host.KeyAsync("keyDown", CloudKeyMap.For(key));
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

    private sealed class CloudKeyHold(CloudGameInput owner, FrameSnapshot frame, CancellationToken token) : IContinuousKeyHold
    {
        private FrameSnapshot _frame = frame;
        private volatile bool _stopped;
        private Exception? _fault;

        public void Start() => _ = Task.Run(WatchAsync);
        public void Stop() => _stopped = true;
        private bool Current { get { lock (owner._gate) return !_stopped && owner._continuous == this; } }

        /// <summary>A double jump as the local backend does it; each tap re-checks that the hold and the observation are
        /// still current.</summary>
        public async Task JumpAsync(FrameSnapshot observation, CancellationToken cancellation)
        {
            var firstDown = await TapJumpAsync(observation, cancellation);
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
            lock (owner._gate)
            {
                if (_stopped || owner._continuous != this || owner._heldKeys.Contains(GameKey.Jump))
                    throw new InvalidOperationException("云游戏拒绝向前跳跃：长按已结束或空格仍未松开。");
                owner._heldKeys.Add(GameKey.Jump);
            }
            long pressedAt;
            // No keyboard re-focus here: the input layer was focused when W went down and must keep W held.
            try
            {
                await owner.Host.KeyAsync("keyDown", space);
                pressedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                owner.Host.NoteInput();
                await Task.Delay(JumpPress, cancellation);
            }
            finally
            {
                bool release;
                lock (owner._gate) release = owner._continuous == this && owner._heldKeys.Remove(GameKey.Jump);
                // After ReleaseAll the key-up was already posted together with W.
                if (release) await owner.Host.KeyAsync("keyUp", space);
            }
            return pressedAt;
        }

        public Task RefreshAsync(FrameSnapshot observation, CancellationToken cancellation)
        {
            try
            {
                cancellation.ThrowIfCancellationRequested();
                token.ThrowIfCancellationRequested();
                if (_fault is ObservationInvalidatedException) throw new ObservationInvalidatedException();
                if (_fault is MovementFrameTimeoutException) throw new MovementFrameTimeoutException();
                if (_fault is not null) throw new InputUnavailableException(_fault.Message);
                if (!Current) throw new ObservationInvalidatedException();
                owner.ValidateHoldFrame(observation);
                if (observation.WindowHandle != _frame.WindowHandle || observation.ProcessId != _frame.ProcessId
                    || observation.ViewportVersion != _frame.ViewportVersion || observation.SystemTimestamp <= _frame.SystemTimestamp)
                    throw new InputUnavailableException("持续移动必须由同一视口的新定位帧续期。");
                _frame = observation;
                _renewals++;
                // Renew the page's own watchdog too (fire and forget; a stalled UI thread is exactly what it guards).
                _ = owner.Host.ArmKeyWatchdogAsync(CloudKeyMap.For(GameKey.Forward), PageHoldWatchdog);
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
                    if (owner.Host.Status.Stage == CloudPageStage.Reconnecting) throw new InputUnavailableException("云游戏网络重连中，已自动松开W。");
                    if (_frame.ViewportVersion != owner.Host.ViewportVersion) throw new InputUnavailableException("云游戏画面区域已变化，已自动松开W。");
                    if (Now - _frame.SystemTimestamp > HoldWatchdog) throw new MovementFrameTimeoutException();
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
            owner.Host.Log($"松开 W：按住 {System.Diagnostics.Stopwatch.GetElapsedTime(_started).TotalMilliseconds:0} 毫秒，续期 {_renewals} 次");
        }
    }
}
