using AzurAssistant.Contracts;

namespace AzurAssistant.Runtime;

/// <summary>Only an active task lease can call the underlying input adapter.</summary>
public sealed class InputCoordinator(IGameInput backend, Action<ResponseTiming>? configureTiming = null)
{
    private readonly SemaphoreSlim _owner = new(1, 1);
    public Lease Acquire(ResponseTiming? timing = null, TaskExecution? execution = null)
    {
        if (!_owner.Wait(0)) throw new InvalidOperationException("已有功能占用游戏输入。");
        try
        {
            configureTiming?.Invoke(timing ?? ResponseTiming.FromLowPerformanceMode(false));
            return new Lease(backend, _owner, execution);
        }
        catch { _owner.Release(); throw; }
    }

    public sealed class Lease(IGameInput backend, SemaphoreSlim owner, TaskExecution? execution = null) : IGameInput, IDisposable
    {
        private readonly TaskExecution _execution = execution ?? TaskExecution.Uncontrolled;
        private ForegroundRecovery? _focus;
        private TimeSpan _clickInterval, _nextClickAt;
        private readonly SemaphoreSlim _clickGate = new(1, 1);
        private TaskPauseController? _clickControl;

        private static readonly TimeSpan MenuFrameAgeLimit = TimeSpan.FromSeconds(1);
        private Func<int>? _interactionDelay;
        internal void SetInteractionDelay(Func<int> milliseconds) => _interactionDelay = milliseconds;

        internal void SetClickInterval(TaskPauseController control, TimeSpan interval)
        {
            if (interval <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(interval));
            _clickControl = control;
            _clickInterval = interval;
        }
        internal void EnableForegroundRecovery(TaskPauseController control, Action<string> log)
        {
            if (backend is IGameWindowFocus window) _focus = new(window, backend, control, log);
        }


        private bool _disposed;
        bool? IGameInput.HasObservationFocus(FrameSnapshot frame) => !_disposed ? backend.HasObservationFocus(frame) : false;
        IDisposable? IGameInput.BindEmbeddedMenu(FrameSnapshot frame, ClientPoint point)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return backend.BindEmbeddedMenu(frame, point);
        }
        public async Task ActivateAsync(CancellationToken token)
        {
            using var action = await _execution.EnterActionAsync(token);
            ObjectDisposedException.ThrowIf(_disposed, this);
            await backend.ActivateAsync(token);
        }
        public async Task<bool> TryActivateWindowAsync(nint window, int processId, CancellationToken token)
        {
            using var action = await _execution.EnterActionAsync(token);
            ObjectDisposedException.ThrowIf(_disposed, this);
            backend.ReleaseAll();
            try
            {
                return _focus is null ? await backend.TryActivateWindowAsync(window, processId, token)
                    : await _focus.RequestAsync(window, processId, token);
            }
            finally { if (_execution is TaskPauseController control) control.InvalidateObservations(); }
        }
        public async Task PrepareForObservationAsync(CancellationToken token)
        {
            using var action = await _execution.EnterActionAsync(token);
            await PrepareForResumeAsync(token);
        }
        internal Task PrepareForResumeAsync(CancellationToken token)
        { ObjectDisposedException.ThrowIf(_disposed, this); token.ThrowIfCancellationRequested(); return _focus?.PrepareForObservationAsync(token) ?? backend.ActivateAsync(token); }
        public Task ClickAsync(FrameSnapshot frame, ClientPoint point, CancellationToken token)
            => ClickAsync(frame, point, token, null);
        public Task ClickMenuAsync(FrameSnapshot frame, ClientPoint point, CancellationToken token, TimeSpan? maxAge = null)
            => ClickAsync(frame, point, token, maxAge ?? MenuFrameAgeLimit);
        public Task ClickMenuAsync(FrameSnapshot frame, ClientPoint point, CancellationToken token, TimeSpan maxAge, bool retry)
            => ClickAsync(frame, point, token, maxAge, retry);
        private Task ClickAsync(FrameSnapshot frame, ClientPoint point, CancellationToken token, TimeSpan? menuFrameAgeLimit, bool menuRetry = false)
            => frame.DeferIfObscured(point.X, point.Y, 1, 1)
                ? Task.FromException(new ObservationInvalidatedException())
                : ClickWhenReadyAsync(frame, () => backend.ClickAsync(frame, point, token), token, menuFrameAgeLimit, menuRetry);
        public Task MovePointerToAsync(FrameSnapshot frame, ClientPoint point, CancellationToken token)
            => ActAsync(frame, () => backend.MovePointerToAsync(frame, point, token), token);
        public Task HoldCurrentMouseAsync(FrameSnapshot frame, TimeSpan duration, CancellationToken token)
            => ActAsync(frame, () => backend.HoldCurrentMouseAsync(frame, duration, token), token);
        public Task ClickMiddleAsync(FrameSnapshot frame, CancellationToken token)
            => ActAsync(frame, () => backend.ClickMiddleAsync(frame, token), token);
        public bool TryReadPointerState(out DesktopPointerState state)
        {
            if (_disposed) { state = default; return false; }
            return backend.TryReadPointerState(out state);
        }
        public async Task<DesktopPointerState?> HumanClickAsync(FrameSnapshot frame, ClientPoint point, HumanClickOptions? options, CancellationToken token)
        {
            if (frame.DeferIfObscured(point.X, point.Y, 1, 1)) throw new ObservationInvalidatedException();
            DesktopPointerState? result = null;
            await ActAsync(frame, async () => result = await backend.HumanClickAsync(frame, point, options, token), token);
            return result;
        }
        public Task ClickCurrentAsync(FrameSnapshot frame, CancellationToken token)
            => ClickWhenReadyAsync(frame, () => backend.ClickCurrentAsync(frame, token), token);

        private async Task ClickWhenReadyAsync(FrameSnapshot frame, Func<Task> click, CancellationToken token, TimeSpan? menuFrameAgeLimit = null, bool menuRetry = false)
        {
            if (_clickControl is null) { await ActAsync(frame, click, token, menuFrameAgeLimit, menuRetry: menuRetry); return; }
            await _clickGate.WaitAsync(token);
            try
            {
                var remaining = _nextClickAt - _execution.Elapsed;
                if (remaining > TimeSpan.Zero)
                {
                    await _execution.DelayAsync(remaining, token);
                    _clickControl.InvalidateObservations(changeGeneration: false);
                    throw new ObservationInvalidatedException();
                }
                await ActAsync(frame, async () =>
                {
                    var started = _execution.Elapsed;
                    await click();
                    _nextClickAt = started + _clickInterval;
                }, token, menuFrameAgeLimit, menuRetry: menuRetry);
            }
            finally { _clickGate.Release(); }
        }
        public Task DragAsync(FrameSnapshot frame, ClientPoint from, ClientPoint to, CancellationToken token)
            => DragAsync(frame, from, to, DragPace.Standard, token);
        public Task DragAsync(FrameSnapshot frame, ClientPoint from, ClientPoint to, DragPace pace, CancellationToken token)
            => DragAsync(frame, from, to, pace, token, null);
        public Task DragMenuAsync(FrameSnapshot frame, ClientPoint from, ClientPoint to, CancellationToken token, TimeSpan? maxAge = null)
            => DragAsync(frame, from, to, DragPace.Standard, token, maxAge ?? MenuFrameAgeLimit);
        private Task DragAsync(FrameSnapshot frame, ClientPoint from, ClientPoint to, DragPace pace, CancellationToken token, TimeSpan? menuFrameAgeLimit)
            => frame.DeferIfObscured(from.X, from.Y, 1, 1) ? Task.FromException(new ObservationInvalidatedException())
            : ActAsync(frame, async () =>
            {
                try { await backend.DragAsync(frame, from, to, pace, token); }
                catch (InterruptedDragException error) when (_focus is not null)
                {
                    // The mouse was already down. Let the caller observe the resulting list without replaying the gesture.
                    if (!await _focus.ReobserveIfChangedAsync(frame, token, error.InnerException is ForegroundLostException)) throw;
                }
            }, token, menuFrameAgeLimit);
        public Task PressMenuKeyAsync(FrameSnapshot frame, GameKey key, CancellationToken token)
            => ActAsync(frame, () => backend.PressKeyAsync(frame, key, token), token, MenuFrameAgeLimit);
        public Task ScrollMenuAsync(FrameSnapshot frame, int notches, CancellationToken token)
            => ActAsync(frame, () => backend.ScrollAsync(frame, notches, token), token, MenuFrameAgeLimit);
        public Task MoveMenuPointerToAsync(FrameSnapshot frame, ClientPoint point, CancellationToken token)
            => ActAsync(frame, () => backend.MovePointerToAsync(frame, point, token), token, MenuFrameAgeLimit);
        public Task MoveMenuPointerAsync(FrameSnapshot frame, ClientPoint point, CancellationToken token)
            => frame.DeferIfObscured(point.X, point.Y, 1, 1) ? Task.FromException(new ObservationInvalidatedException())
                : ActAsync(frame, () => backend.MovePointerAsync(frame, point, token), token, MenuFrameAgeLimit);
        public Task PressKeyAsync(FrameSnapshot frame, GameKey key, CancellationToken token)
            => ActAsync(frame, () => backend.PressKeyAsync(frame, key, token), token);
        public Task PressKeysAsync(FrameSnapshot frame, IReadOnlyList<GameKey> keys, CancellationToken token)
            => ActAsync(frame, () => backend.PressKeysAsync(frame, keys, token), token);
        public Task TapSlotKeyAsync(FrameSnapshot frame, int slot, CancellationToken token)
            => ActAsync(frame, () => backend.TapSlotKeyAsync(frame, slot, token), token);
        public Task HoldKeyAsync(FrameSnapshot frame, GameKey key, TimeSpan duration, CancellationToken token)
            => ActAsync(frame, () => backend.HoldKeyAsync(frame, key, duration, token), token);
        public Task ScrollAsync(FrameSnapshot frame, int notches, CancellationToken token)
            => ActAsync(frame, () => backend.ScrollAsync(frame, notches, token), token);
        public Task MovePointerAsync(FrameSnapshot frame, ClientPoint point, CancellationToken token)
            => frame.DeferIfObscured(point.X, point.Y, 1, 1) ? Task.FromException(new ObservationInvalidatedException())
                : ActAsync(frame, () => backend.MovePointerAsync(frame, point, token), token);
        public Task MovePointerRelativeAsync(FrameSnapshot frame, int horizontal, int vertical, CancellationToken token)
            => ActAsync(frame, () => backend.MovePointerRelativeAsync(frame, horizontal, vertical, token), token);
        public async Task<IContinuousKeyHold> BeginKeyHoldAsync(FrameSnapshot frame, GameKey key, CancellationToken token)
        {
            var generation = _execution.Generation;
            IContinuousKeyHold? hold = null;
            await ActAsync(frame, async () => hold = await backend.BeginKeyHoldAsync(frame, key, token), token);
            return new ContinuousLease(this, hold!, generation);
        }
        public async Task<IRhythmHold> BeginRhythmHoldAsync(FrameSnapshot frame, IReadOnlyList<GameKey> keys, CancellationToken token)
        {
            var generation = _execution.Generation;
            IRhythmHold? hold = null;
            await ActAsync(frame, async () => hold = await backend.BeginRhythmHoldAsync(frame, keys, token), token);
            return new RhythmLease(this, hold!, generation);
        }
        private sealed class RhythmLease(Lease owner, IRhythmHold backendHold, int generation) : IRhythmHold
        {
            private bool _disposed;
            public Task RefreshAsync(FrameSnapshot frame, CancellationToken token)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return owner.ActAsync(frame, () => backendHold.RefreshAsync(frame, token), token, holdGeneration: generation);
            }
            public async Task ReleaseAsync(FrameSnapshot frame, CancellationToken token)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                try
                {
                    await owner.ActAsync(frame, () => backendHold.ReleaseAsync(frame, token), token, holdGeneration: generation);
                }
                catch
                {
                    backendHold.Dispose();
                    throw;
                }
            }
            public void Dispose() { if (_disposed) return; _disposed = true; backendHold.Dispose(); }
        }
        private sealed class ContinuousLease(Lease owner, IContinuousKeyHold backendHold, int generation) : IContinuousKeyHold
        {
            private bool _disposed;
            public Task SetFlightMotionAsync(FrameSnapshot frame, FlightMotion motion, CancellationToken token)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return owner.ActAsync(frame, () => backendHold.SetFlightMotionAsync(frame, motion, token), token, holdGeneration: generation);
            }
            public void BeginFlightCruise() => backendHold.BeginFlightCruise();
            public bool CloudWatchdogReleased => backendHold.CloudWatchdogReleased;
            public void VerifyActive()
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (owner._execution.Generation != generation) throw new ObservationInvalidatedException();
                backendHold.VerifyActive();
            }
            public Task JumpAsync(FrameSnapshot frame, CancellationToken token, bool doubleJump = false)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return owner.ActAsync(frame, () => backendHold.JumpAsync(frame, token, doubleJump), token, holdGeneration: generation);
            }
            /// <summary>按住 W 期间补按一下 Shift（飞行加速）——必须转发到后端，否则会落到接口默认的「不支持」。</summary>
            public Task TapAsync(FrameSnapshot frame, GameKey key, CancellationToken token, TimeSpan? hold = null)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return owner.ActAsync(frame, () => backendHold.TapAsync(frame, key, token, hold), token, holdGeneration: generation);
            }
            /// <summary>按住 W 期间长按另一个键（飞行受阻抬升）——必须转发到后端。</summary>
            public Task LongPressAsync(FrameSnapshot frame, GameKey key, TimeSpan hold,
                Func<FrameSnapshot, CancellationToken, Task<FrameSnapshot>> renew, CancellationToken token)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return owner.ActAsync(frame, () => backendHold.LongPressAsync(frame, key, hold, renew, token), token,
                    holdGeneration: generation);
            }
            /// <summary>松开 W、单独按住 S 后退脱离拐角再恢复 W——必须转发到后端。</summary>
            public Task BackpedalAsync(FrameSnapshot frame, TimeSpan hold,
                Func<FrameSnapshot, CancellationToken, Task<FrameSnapshot>> renew, CancellationToken token)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return owner.ActAsync(frame, () => backendHold.BackpedalAsync(frame, hold, renew, token), token,
                    holdGeneration: generation);
            }
            public Task RefreshAsync(FrameSnapshot frame, CancellationToken token)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return owner.ActAsync(frame, () => backendHold.RefreshAsync(frame, token), token, holdGeneration: generation);
            }
            public void Dispose() { if (_disposed) return; _disposed = true; backendHold.Dispose(); }
        }
        private async Task ActAsync(FrameSnapshot frame, Func<Task> action, CancellationToken token, TimeSpan? menuFrameAgeLimit = null, int? holdGeneration = null, bool menuRetry = false)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var generation = holdGeneration ?? _execution.Generation;
            if (!menuRetry && menuFrameAgeLimit.HasValue && _interactionDelay is { } sample)
                await _execution.DelayAsync(TimeSpan.FromMilliseconds(sample()), token);
            using var entered = await _execution.EnterActionAsync(token);
            ObjectDisposedException.ThrowIf(_disposed, this);
            token.ThrowIfCancellationRequested();
            if (generation != _execution.Generation || !_execution.IsObservationCurrent(frame))
                throw new ObservationInvalidatedException();
            if (_focus is not null && await _focus.ReobserveIfChangedAsync(frame, token)) throw new ObservationInvalidatedException();
            if (!_execution.IsObservationCurrent(frame)) throw new ObservationInvalidatedException();
            // 等待、排队或恢复焦点都可能耗尽原画面的有效期。在实际发送前按调用方的时限复核。
            if (menuFrameAgeLimit is { } maxAge && (menuRetry || _interactionDelay is not null))
            {
                var age = System.Diagnostics.Stopwatch.GetElapsedTime(0) - frame.SystemTimestamp;
                if (age < TimeSpan.Zero || age > maxAge) throw new ObservationInvalidatedException(expiredBeforeInput: true);
            }
            try { await action(); _focus?.InputCompleted(); }
            catch (InputUnavailableException error) when (_focus is not null && error is not UserContentionException)
            {
                if (await _focus.ReobserveIfChangedAsync(frame, token, error is ForegroundLostException)) throw new ObservationInvalidatedException();
                throw;
            }
        }
        public void ReleaseAll() { if (!_disposed) backend.ReleaseAll(); }
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { backend.ReleaseAll(); } finally { owner.Release(); }
        }
    }
}
