global using System;
global using System.Threading;
global using System.Threading.Tasks;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace AzurAssistant.Contracts
{
    public sealed record FrameSnapshot(long Id, TimeSpan SystemTimestamp, DateTimeOffset CapturedAt,
        int Width, int Height, long ViewportVersion, nint WindowHandle, ReadOnlyMemory<byte> Pixels,
        int ClientLeft = 0, int ClientTop = 0, int ProcessId = 0, int NativeWidth = 0, int NativeHeight = 0)
    {
        internal static readonly TimeSpan NavigationInputMaxAge = TimeSpan.FromMilliseconds(600);
        internal bool IsFreshForNavigation(TimeSpan now) => now >= SystemTimestamp && now - SystemTimestamp <= NavigationInputMaxAge;
        public int ContentWidth => NativeWidth > 0 ? NativeWidth : Width;
        public int ContentHeight => NativeHeight > 0 ? NativeHeight : Height;
        public bool SameViewport(FrameSnapshot other) => WindowHandle == other.WindowHandle && ProcessId == other.ProcessId
            && ViewportVersion == other.ViewportVersion && Width == other.Width && Height == other.Height
            && ClientLeft == other.ClientLeft && ClientTop == other.ClientTop
            && ContentWidth == other.ContentWidth && ContentHeight == other.ContentHeight;
    }

    public readonly record struct ClientPoint(int X, int Y);
    public enum FlightMotion { Forward, Backward, Climb, StrafeLeft, StrafeRight }
    public enum GameKey
    {
        Forward = 0x57, Backward = 0x53, Left = 0x41, Right = 0x44,
        Mount = 0x54, MovementMode = 0x11, Jump = 0x20, Sprint = 0x10
    }

    public class InputUnavailableException(string message) : InvalidOperationException(message);
    public sealed class ObservationInvalidatedException(bool expiredBeforeInput = false)
        : InputUnavailableException("Observation invalidated")
    {
        public bool ExpiredBeforeInput { get; } = expiredBeforeInput;
    }
    internal sealed class MovementFrameTimeoutException() : InputUnavailableException("Movement frame timed out");

    public interface IContinuousKeyHold : IDisposable
    {
        void BeginFlightCruise();
        bool CloudWatchdogReleased { get; }
        Task RefreshAsync(FrameSnapshot observation, CancellationToken token);
        Task JumpAsync(FrameSnapshot observation, CancellationToken token, bool doubleJump = false);
        Task LongPressAsync(FrameSnapshot observation, GameKey key, TimeSpan hold,
            Func<FrameSnapshot, CancellationToken, Task<FrameSnapshot>> renew, CancellationToken token);
        Task BackpedalAsync(FrameSnapshot observation, TimeSpan hold,
            Func<FrameSnapshot, CancellationToken, Task<FrameSnapshot>> renew, CancellationToken token);
    }
}

namespace AzurAssistant.CloudGame
{
    using AzurAssistant.Contracts;

    internal readonly record struct CloudKey(string Key, string Code, int VirtualKey, int Location = 0, int Modifiers = 0);
    internal static class CloudKeyMap
    {
        internal static CloudKey For(GameKey key) => key switch
        {
            GameKey.Forward => new("w", "KeyW", 87),
            GameKey.Backward => new("s", "KeyS", 83),
            GameKey.Left => new("a", "KeyA", 65),
            GameKey.Right => new("d", "KeyD", 68),
            GameKey.Mount => new("t", "KeyT", 84),
            GameKey.MovementMode => new("Control", "ControlLeft", 17, 1, 2),
            GameKey.Jump => new(" ", "Space", 32),
            GameKey.Sprint => new("Shift", "ShiftLeft", 16, 1, 8),
            _ => throw new ArgumentOutOfRangeException(nameof(key))
        };
    }

    internal enum CloudPageStage { Streaming, Reconnecting }
    internal sealed record FakeCloudStatus(CloudPageStage Stage);
    internal sealed record CloudKeyEvent(int Sequence, TimeSpan At, string Type, string Code, bool Watchdog);
    internal sealed record CloudKeyRenewal(string Code, TimeSpan At, TimeSpan Timeout);

    // This substitutes the page transport only; the linked source owns every gesture and renewal decision.
    internal sealed class CloudGameHost : IDisposable
    {
        private readonly object _gate = new();
        private readonly HashSet<string> _down = [];
        private readonly Dictionary<string, TimeSpan> _deadlines = [];
        private readonly List<CloudKeyEvent> _events = [];
        private readonly List<CloudKeyRenewal> _renewals = [];
        private readonly List<string> _logs = [];
        private readonly Timer _timer;
        private int _watchdogReleases;
        private long _frameId;
        private bool _disposed;

        internal CloudGameHost() => _timer = new Timer(_ => ExpireWatchdogs(), null, 10, 10);
        internal nint SurfaceHandle { get; set; } = (nint)41;
        internal long ViewportVersion { get; set; } = 1;
        internal bool NavigationKeyHeld;
        internal bool NetworkGuardActive { get; set; }
        internal bool NetworkPaused { get; set; }
        internal bool IsHostMinimized { get; set; }
        internal bool IsHostHidden { get; set; }
        internal bool MinimizedStreamStalled { get; set; }
        internal bool IsScaleSettling { get; set; }
        internal bool KeepAliveBusy { get; set; }
        internal bool CoexistMode { get; set; }
        internal string? FatalReason { get; set; }
        internal FakeCloudStatus Status { get; set; } = new(CloudPageStage.Streaming);
        internal int InputNotes { get; private set; }
        internal int KeyboardEnables { get; private set; }
        internal int WatchdogReleases { get { lock (_gate) { ExpireLocked(); return _watchdogReleases; } } }
        internal CloudKeyEvent[] Events { get { lock (_gate) { ExpireLocked(); return _events.ToArray(); } } }
        internal CloudKeyRenewal[] Renewals { get { lock (_gate) return _renewals.ToArray(); } }
        internal string[] HeldCodes { get { lock (_gate) { ExpireLocked(); return _down.OrderBy(code => code).ToArray(); } } }
        internal string[] Logs { get { lock (_gate) return _logs.ToArray(); } }
        private static TimeSpan Now => Stopwatch.GetElapsedTime(0);

        internal FrameSnapshot NewFrame() => new(Interlocked.Increment(ref _frameId), Now, DateTimeOffset.UtcNow,
            1920, 1080, ViewportVersion, SurfaceHandle, ReadOnlyMemory<byte>.Empty, ProcessId: Environment.ProcessId);

        internal Task<bool> EnableKeyboardAsync()
        {
            KeyboardEnables++;
            return Task.FromResult(true);
        }

        internal void EnsureInputReady()
        {
            if (_disposed || FatalReason is not null || IsHostMinimized || Status.Stage != CloudPageStage.Streaming)
                throw new InputUnavailableException("Fake cloud host is unavailable");
        }

        internal Task KeyAsync(string type, CloudKey key)
        {
            lock (_gate)
            {
                ExpireLocked();
                if (type == "keyDown") _down.Add(key.Code);
                else if (type == "keyUp") { _down.Remove(key.Code); _deadlines.Remove(key.Code); }
                else throw new ArgumentOutOfRangeException(nameof(type));
                _events.Add(new(_events.Count + 1, Now, type, key.Code, false));
            }
            return Task.CompletedTask;
        }

        internal Task ArmKeyWatchdogAsync(CloudKey key, TimeSpan ttl)
        {
            lock (_gate)
            {
                ExpireLocked();
                var now = Now;
                _deadlines[key.Code] = now + ttl;
                _renewals.Add(new(key.Code, now, ttl));
            }
            return Task.CompletedTask;
        }

        internal Task DisarmKeyWatchdogAsync(CloudKey key)
        {
            lock (_gate) _deadlines.Remove(key.Code);
            return Task.CompletedTask;
        }

        internal void DisarmKeyWatchdogs() { lock (_gate) _deadlines.Clear(); }
        internal void NoteInput() => InputNotes++;
        internal void Log(string message) { lock (_gate) _logs.Add(message); }
        internal bool IsDown(string code) { lock (_gate) { ExpireLocked(); return _down.Contains(code); } }
        private void ExpireWatchdogs() { lock (_gate) { if (!_disposed) ExpireLocked(); } }
        private void ExpireLocked()
        {
            var now = Now;
            foreach (var code in _deadlines.Where(pair => pair.Value <= now).Select(pair => pair.Key).ToArray())
            {
                _deadlines.Remove(code);
                if (!_down.Remove(code)) continue;
                _watchdogReleases++;
                _events.Add(new(_events.Count + 1, now, "keyUp", code, true));
            }
        }

        public void Dispose()
        {
            lock (_gate) { _disposed = true; _deadlines.Clear(); }
            _timer.Dispose();
        }
    }

    internal sealed partial class CloudGameInput(CloudGameHost host)
    {
        private readonly object _gate = new();
        private bool _leftHeld;
        private readonly HashSet<GameKey> _heldKeys = [];
        private static TimeSpan Now => Stopwatch.GetElapsedTime(0);

        private (double X, double Y) Map(FrameSnapshot frame, ClientPoint point, TimeSpan maxAge)
        {
            host.EnsureInputReady();
            if (frame.WindowHandle != host.SurfaceHandle || frame.ProcessId != Environment.ProcessId)
                throw new InvalidOperationException("Observation belongs to another cloud surface");
            var age = Now - frame.SystemTimestamp;
            if (age < TimeSpan.Zero || age > maxAge) throw new InputUnavailableException("Observation is stale");
            if (host.IsScaleSettling || host.KeepAliveBusy || frame.ViewportVersion != host.ViewportVersion)
                throw new InputUnavailableException("Viewport changed");
            if (host.NetworkGuardActive && host.NetworkPaused) throw new ObservationInvalidatedException();
            if (point.X < 0 || point.Y < 0 || point.X >= frame.Width || point.Y >= frame.Height)
                throw new InvalidOperationException("Input point is outside the observation");
            return (point.X, point.Y);
        }

        private void RequireDrivenByAssistant(string what)
        {
            if (host.CoexistMode) throw new InvalidOperationException("Assistant input is inactive: " + what);
        }

        private void RequireNoHeldInput()
        {
            lock (_gate)
                if (_leftHeld || _heldKeys.Count > 0) throw new InvalidOperationException("Previous input is still held");
        }

        public void ReleaseAll()
        {
            GameKey[] keys;
            lock (_gate)
            {
                keys = _heldKeys.ToArray();
                _leftHeld = false;
                _heldKeys.Clear();
                _continuous?.Stop();
                _continuous = null;
            }
            host.NavigationKeyHeld = false;
            if (keys.Length == 0) return;
            host.DisarmKeyWatchdogs();
            foreach (var key in keys) _ = host.KeyAsync("keyUp", CloudKeyMap.For(key));
        }
    }
}
