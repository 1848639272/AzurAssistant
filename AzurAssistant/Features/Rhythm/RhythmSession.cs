using System.Runtime.InteropServices;
using AzurAssistant.Contracts;
using AzurAssistant.Platform;
using Microsoft.Win32.SafeHandles;

namespace AzurAssistant.Features.Rhythm;

internal sealed record RhythmTrackSnapshot(string Color, string Kind, double X, double TailX, double Y,
    double Speed, bool Pressed, bool HeadClipped, bool TailClipped, bool TailVisible, double AgeMilliseconds);
internal sealed record RhythmSessionSnapshot(int TrackCount, int ActiveHolds,
    IReadOnlyList<string> ActiveHoldColors, IReadOnlyList<string> ActiveHoldKeys,
    IReadOnlyList<RhythmTrackSnapshot> Tracks);

/// <summary>
/// Stateful note tracker and intra-frame deadline scheduler shared by the realtime task.
/// Note tracks are fitted with multi-frame linear regression in the clear region (1000..1400px),
/// aligned across lanes with shared speed/residual correction, and triggered between frames at exact deadlines.
/// </summary>
public sealed class RhythmSession : IDisposable
{
    private static readonly GameKey[] LeftKeys = [GameKey.Left];
    private static readonly GameKey[] RightKeys = [GameKey.Right];
    private static readonly GameKey[] BothKeys = [GameKey.Left, GameKey.Right];

    private const double MinRegressionVelocity = 75;
    private const double MaxRegressionVelocity = 4000;
    private static readonly TimeSpan MaximumHoldDuration = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan MaxFrameAgeForTimerInput = TimeSpan.FromMilliseconds(480);

    private readonly RhythmTiming _config;
    private readonly Func<TimeSpan> _clock;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly SemaphoreSlim _sessionGate = new(1, 1);
    private readonly object _snapshotGate = new();
    private readonly List<NoteTrack> _tracks = [];
    private readonly List<ActiveHold> _holds = [];
    private double _speed;
    private TimeSpan _lastHitAt = TimeSpan.MinValue;
    private string _warning = "";

    private CancellationTokenSource? _deadlineCts;
    private Task _deadlineTask = Task.CompletedTask;
    private long _epoch;
    private FrameSnapshot? _latestFrame;
    private TaskContext? _latestContext;
    private CancellationToken _hostToken;

    public RhythmSession(RhythmTiming config, Func<TimeSpan>? clock = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
    {
        _config = config;
        _clock = clock ?? (() => WindowsGraphicsFrameSource.SystemNow);
        _delayAsync = delayAsync ?? HighResolutionDelayAsync;
        _speed = config.DefaultSpeed;
    }

    /// <summary>Debug hook: receives (event, detail, frame) for press/release/skip decisions when DebugMode is enabled.</summary>
    internal Action<string, string, FrameSnapshot>? Trace { get; set; }

    private void Note(string kind, string detail, FrameSnapshot frame) => Trace?.Invoke(kind, detail, frame);

    /// <summary>Handles one confirmed rhythm frame without blocking the outer realtime loop.</summary>
    public async Task HandleAsync(FrameSnapshot frame, IReadOnlyList<RhythmNote> notes,
        TaskContext context, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        CancelDeadlineTimer();
        await _sessionGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            var epoch = Volatile.Read(ref _epoch);
            _latestFrame = frame;
            _latestContext = context;
            _hostToken = token;

            await RefreshActiveHoldsAsync(frame, context, token).ConfigureAwait(false);
            var observedAt = frame.SystemTimestamp;
            var now = _clock();
            UpdateTracks(notes, observedAt, now);
            await StepDeadlinesAsync(frame, context, now, token).ConfigureAwait(false);
            PruneTracks(now);

            if (epoch == Volatile.Read(ref _epoch))
                ArmDeadlineTimer(epoch, token);
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    /// <summary>Synchronously processes an already-observed frame (useful for deterministic unit tests).</summary>
    internal async Task StepAsync(FrameSnapshot frame, IReadOnlyList<RhythmNote> notes,
        TaskContext context, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        await _sessionGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var now = _clock();
            await RefreshActiveHoldsAsync(frame, context, token).ConfigureAwait(false);
            UpdateTracks(notes, frame.SystemTimestamp, now);
            await StepDeadlinesAsync(frame, context, now, token).ConfigureAwait(false);
            PruneTracks(now);
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    /// <summary>Called when pause, exit, generation or viewport changes invalidate observations.</summary>
    public void Invalidate()
    {
        Interlocked.Increment(ref _epoch);
        CancelDeadlineTimer();
        _sessionGate.Wait();
        try
        {
            ReleaseAll();
            lock (_snapshotGate)
            {
                _tracks.Clear();
            }
            _latestFrame = null;
            _latestContext = null;
            _lastHitAt = TimeSpan.MinValue;
            _warning = "";
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    public void Dispose()
    {
        Invalidate();
        _sessionGate.Dispose();
    }

    internal RhythmSessionSnapshot Snapshot(TimeSpan now)
    {
        lock (_snapshotGate)
        {
            return new(_tracks.Count, _holds.Count,
                _holds.Select(hold => hold.Color.ToString()).ToArray(),
                _holds.Select(hold => KeyText(hold.Color)).ToArray(),
                _tracks.Select(track => new RhythmTrackSnapshot(track.Color.ToString(), track.Kind.ToString(),
                    track.FittedHead, track.Note.TailX, track.Note.Y, track.Speed, track.Hit,
                    track.Note.HeadClipped, track.Note.TailClipped, track.Note.TailVisible,
                    Math.Max(0, (now - track.Seen).TotalMilliseconds))).ToArray());
        }
    }

    internal TimeSpan NextDeadline()
    {
        var leadSeconds = _config.PressLeadMilliseconds / 1000.0;
        var minHitInterval = TimeSpan.FromMilliseconds(_config.MinHitIntervalMilliseconds);
        var earliest = TimeSpan.MaxValue;
        foreach (var track in _tracks)
        {
            if (track.Hit || !track.Fitted) continue;
            var deadline = track.JudgeAt - TimeSpan.FromSeconds(leadSeconds);
            if (_lastHitAt != TimeSpan.MinValue && _lastHitAt + minHitInterval > deadline)
                deadline = _lastHitAt + minHitInterval;
            foreach (var hold in _holds)
            {
                if (hold.ReleaseAt < TimeSpan.MaxValue && hold.ReleaseAt > deadline)
                    deadline = hold.ReleaseAt;
            }
            if (deadline < earliest) earliest = deadline;
        }
        foreach (var hold in _holds)
        {
            if (hold.ReleaseAt < earliest) earliest = hold.ReleaseAt;
        }
        return earliest;
    }

    private void CancelDeadlineTimer()
    {
        var cts = Interlocked.Exchange(ref _deadlineCts, null);
        if (cts is null) return;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private void ArmDeadlineTimer(long epoch, CancellationToken hostToken)
    {
        var deadline = NextDeadline();
        if (deadline == TimeSpan.MaxValue) return;
        var frame = _latestFrame;
        if (frame is not null && deadline - frame.SystemTimestamp > MaxFrameAgeForTimerInput) return;

        var linked = CancellationTokenSource.CreateLinkedTokenSource(hostToken);
        var previous = Interlocked.Exchange(ref _deadlineCts, linked);
        if (previous is not null)
        {
            try { previous.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        _deadlineTask = Task.Run(() => RunDeadlineLoopAsync(epoch, linked, hostToken), CancellationToken.None);
    }

    private async Task RunDeadlineLoopAsync(long epoch, CancellationTokenSource timerCts, CancellationToken hostToken)
    {
        var ct = timerCts.Token;
        try
        {
            while (!ct.IsCancellationRequested && epoch == Volatile.Read(ref _epoch))
            {
                TimeSpan delay;
                await _sessionGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (ct.IsCancellationRequested || epoch != Volatile.Read(ref _epoch)) return;
                    var frame = _latestFrame;
                    var context = _latestContext;
                    if (frame is null || context is null) return;
                    var now = _clock();
                    if (now - frame.SystemTimestamp > MaxFrameAgeForTimerInput) return;

                    var deadline = NextDeadline();
                    if (deadline == TimeSpan.MaxValue) return;
                    if (deadline - frame.SystemTimestamp > MaxFrameAgeForTimerInput) return;
                    delay = deadline - now;
                    if (delay <= TimeSpan.Zero)
                    {
                        // Holds created here outlive this per-frame timer, so bind them to hostToken, never ct.
                        await StepDeadlinesAsync(frame, context, now, hostToken).ConfigureAwait(false);
                        PruneTracks(now);
                        if (NextDeadline() <= _clock())
                            delay = TimeSpan.FromMilliseconds(10);
                        else
                            continue;
                    }
                }
                finally
                {
                    _sessionGate.Release();
                }

                await _delayAsync(delay, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested || epoch != Volatile.Read(ref _epoch)) return;

                await _sessionGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (ct.IsCancellationRequested || epoch != Volatile.Read(ref _epoch)) return;
                    var frame = _latestFrame;
                    var context = _latestContext;
                    if (frame is null || context is null) return;
                    var now = _clock();
                    if (now - frame.SystemTimestamp > MaxFrameAgeForTimerInput) return;
                    await StepDeadlinesAsync(frame, context, now, hostToken).ConfigureAwait(false);
                    PruneTracks(now);
                }
                finally
                {
                    _sessionGate.Release();
                }
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            Interlocked.CompareExchange(ref _deadlineCts, null, timerCts);
            timerCts.Dispose();
        }
    }

    private async Task RefreshActiveHoldsAsync(FrameSnapshot frame, TaskContext context, CancellationToken token)
    {
        foreach (var hold in _holds.ToArray())
        {
            if (frame.SystemTimestamp <= hold.LastRefreshedTimestamp) continue;
            try
            {
                await hold.Hold.RefreshAsync(frame, token).ConfigureAwait(false);
                hold.LastRefreshedTimestamp = frame.SystemTimestamp;
            }
            catch (InvalidOperationException error)
            {
                hold.Hold.Dispose();
                lock (_snapshotGate) { _holds.Remove(hold); }
                Warn(context, "长按观察失效，已松开：" + error.Message);
            }
        }
    }

    private void UpdateTracks(IReadOnlyList<RhythmNote> notes, TimeSpan observedAt, TimeSpan now)
    {
        var leadSeconds = _config.PressLeadMilliseconds / 1000.0;
        var expire = TimeSpan.FromMilliseconds(_config.TrackExpireMilliseconds);
        lock (_snapshotGate)
        {
            _tracks.RemoveAll(track => now - track.Seen >= expire);
        }

        var available = new List<NoteTrack>(_tracks);
        var predictions = _tracks.ToDictionary(track => track, track => track.Predict(observedAt));
        var residuals = new List<double>();
        var observed = new HashSet<NoteTrack>();

        foreach (var note in notes)
        {
            if (note.HeadX < RhythmTiming.JudgeX + 220) continue;

            NoteTrack? match = null;
            var bestDistance = double.MaxValue;
            foreach (var candidate in available)
            {
                if (candidate.Color != note.Color) continue;
                var predicted = predictions[candidate];
                var dt = Math.Max(0, (observedAt - candidate.Seen).TotalSeconds);
                var threshold = Math.Max(38, Math.Max(candidate.Speed * 0.1,
                    candidate.Speed * dt * (candidate.Fitted ? 0.35 : 2.0)));
                var gap = Math.Abs(note.HeadX - predicted);
                if (gap < threshold && gap < bestDistance)
                {
                    match = candidate;
                    bestDistance = gap;
                }
            }

            if (match is null)
            {
                if (note.HeadX < _config.ClearTrackMinX || note.HeadX > _config.ClearTrackMaxX)
                    continue;
                match = new NoteTrack(note, observedAt, _speed);
                match.Observe(note, observedAt, _config);
                lock (_snapshotGate) { _tracks.Add(match); }
            }
            else
            {
                available.Remove(match);
                if (match.Fitted) residuals.Add(note.HeadX - predictions[match]);
                match.Observe(note, observedAt, _config);
            }
            observed.Add(match);
        }

        if (_tracks.Any(track => track.Fitted && observed.Contains(track)))
        {
            var speeds = _tracks.Where(track => track.Fitted).Select(track => track.MeasuredSpeed).ToArray();
            if (speeds.Length > 0) _speed = Median(speeds);
        }

        var correction = residuals.Count > 0 ? Median(residuals) : 0.0;
        foreach (var track in _tracks)
        {
            track.Speed = _speed;
            track.FittedHead = observed.Contains(track)
                ? track.Note.HeadX
                : predictions[track] + correction;
            track.ModelAt = observedAt;
        }

        // Update active hold tail estimates only from stable unclipped detections.
        foreach (var hold in _holds)
        {
            hold.Speed = _speed;
            var bodies = notes.Where(note => note.Color == hold.Color
                && note.Kind == RhythmNoteKind.Hold
                && !note.TailClipped
                && note.HeadX <= RhythmTiming.JudgeX + 220
                && note.TailX > RhythmTiming.JudgeX).ToList();
            if (bodies.Count == 0) continue;

            var tail = bodies.Max(note => note.TailX);
            var releaseAt = observedAt + TimeSpan.FromSeconds((tail - RhythmTiming.JudgeX) / hold.Speed - leadSeconds);
            var matchesEstimate = (hold.Uncertain && releaseAt >= hold.EstimatedRelease - TimeSpan.FromMilliseconds(100))
                || Math.Abs((releaseAt - hold.EstimatedRelease).TotalSeconds) <= 0.2;
            if (!matchesEstimate) continue;

            if (hold.TailSamples.Count == 0 || observedAt > hold.TailSamples[^1].At)
            {
                hold.TailSamples.Add((observedAt, releaseAt));
                hold.TailSamples.RemoveAll(sample => (observedAt - sample.At).TotalSeconds > 1.2);
                hold.LastBodySeen = observedAt;
            }
            if (hold.TailSamples.Count >= 3 && (observedAt - hold.TailSamples[0].At).TotalSeconds >= 0.12)
            {
                var minEnd = hold.TailSamples.Min(sample => sample.ReleaseAt);
                var maxEnd = hold.TailSamples.Max(sample => sample.ReleaseAt);
                if ((maxEnd - minEnd).TotalSeconds < 0.08)
                {
                    hold.ReleaseAt = MedianTime(hold.TailSamples.Select(sample => sample.ReleaseAt));
                    hold.EstimatedRelease = hold.ReleaseAt;
                    hold.Uncertain = false;
                }
            }
        }
    }

    private async Task StepDeadlinesAsync(FrameSnapshot frame, TaskContext context, TimeSpan now, CancellationToken token)
    {
        var leadSeconds = _config.PressLeadMilliseconds / 1000.0;
        ClampReleases(leadSeconds);

        foreach (var hold in _holds.ToArray())
        {
            var overrun = now - hold.StartedAt > MaximumHoldDuration;
            var uncertainLost = hold.Uncertain && (now - hold.LastBodySeen).TotalMilliseconds > 500
                && now >= hold.EstimatedRelease;
            if (!overrun && !uncertainLost && now < hold.ReleaseAt) continue;

            if (overrun) Warn(context, "长按超时，已强制松开");
            var reason = overrun ? "overrun" : uncertainLost ? "uncertain-lost" : "tail-at-ring";
            Note("hold-release", $"{hold.Color} keys={KeyText(hold.Color)} tail={hold.Track.Note.TailX:F0} reason={reason}", frame);
            try { await hold.Hold.ReleaseAsync(frame, token).ConfigureAwait(false); }
            catch (InputUnavailableException error)
            {
                hold.Hold.Dispose();
                Warn(context, "松开失败，已强制释放：" + error.Message);
            }
            catch (InvalidOperationException error)
            {
                hold.Hold.Dispose();
                Warn(context, "松开失败，已强制释放：" + error.Message);
            }
            lock (_snapshotGate) { _holds.Remove(hold); }
        }

        now = _clock();
        var minHitInterval = TimeSpan.FromMilliseconds(_config.MinHitIntervalMilliseconds);
        var maxLateness = TimeSpan.FromMilliseconds(_config.MaxHitLatenessMilliseconds);
        var maxAge = TimeSpan.FromMilliseconds(_config.MaxPredictionAgeMilliseconds);

        var candidates = new List<(TimeSpan Deadline, NoteTrack Track, double PredictedX)>();
        foreach (var track in _tracks)
        {
            var predicted = track.Predict(now);
            var oldestHead = RhythmTiming.JudgeX - track.Speed * maxLateness.TotalSeconds;
            if (predicted < oldestHead)
            {
                if (!track.Hit)
                {
                    track.Hit = true;
                    Note("note-late", $"{track.Color} {track.Kind} x={predicted:F0} age={(now - track.Seen).TotalMilliseconds:F0}", frame);
                }
                continue;
            }

            if (!track.Hit
                && track.Fitted
                && (_lastHitAt == TimeSpan.MinValue || now >= _lastHitAt + minHitInterval)
                && now - track.Seen < maxAge
                && predicted <= RhythmTiming.JudgeX + leadSeconds * track.Speed
                && _holds.Count == 0)
            {
                candidates.Add((track.JudgeAt, track, predicted));
            }
        }

        if (candidates.Count == 0) return;
        var selected = candidates.OrderBy(item => item.Deadline).First();
        var chosen = selected.Track;
        var keys = Keys(chosen.Color);

        try
        {
            if (chosen.Kind == RhythmNoteKind.Tap)
            {
                await context.Input.PressKeysAsync(frame, keys, token).ConfigureAwait(false);
                chosen.Hit = true;
                _lastHitAt = _clock();
                Note("tap-press", $"{chosen.Color} x={selected.PredictedX:F0} speed={chosen.Speed:F0}"
                    + $" age={(now - chosen.Seen).TotalMilliseconds:F0}", frame);
            }
            else
            {
                var holdHandle = await context.Input.BeginRhythmHoldAsync(frame, keys, token).ConfigureAwait(false);
                chosen.Hit = true;
                _lastHitAt = _clock();
                var displacement = chosen.Note.HeadX - selected.PredictedX;
                var liveTail = chosen.Note.TailX - displacement;
                var rawRelease = now + TimeSpan.FromSeconds(
                    Math.Max(0, (liveTail - RhythmTiming.JudgeX) / chosen.Speed - leadSeconds));
                var releaseAt = chosen.Note.TailClipped ? TimeSpan.MaxValue : rawRelease;
                var activeHold = new ActiveHold(holdHandle, chosen.Color, chosen, now, releaseAt, rawRelease,
                    chosen.Note.TailClipped, chosen.Speed, chosen.Seen, frame.SystemTimestamp);
                lock (_snapshotGate) { _holds.Add(activeHold); }
                ClampReleases(leadSeconds);
                Note("hold-start", $"{chosen.Color} keys={KeyText(chosen.Color)} x={selected.PredictedX:F0}"
                    + $" tail={liveTail:F0} speed={chosen.Speed:F0} age={(now - chosen.Seen).TotalMilliseconds:F0}"
                    + $" clip={chosen.Note.TailClipped} releaseIn={(activeHold.ReleaseAt == TimeSpan.MaxValue ? -1 : (activeHold.ReleaseAt - now).TotalMilliseconds):F0}ms", frame);
            }
            _warning = "";
        }
        catch (InputUnavailableException error) { Warn(context, error.Message); }
        catch (InvalidOperationException error)
        {
            chosen.Hit = true;
            Warn(context, "跳过音符：" + error.Message);
        }
    }

    private void ClampReleases(double leadSeconds)
    {
        var gap = TimeSpan.FromMilliseconds(_config.ConflictReleaseGapMilliseconds);
        var lead = TimeSpan.FromSeconds(leadSeconds);
        TimeSpan? earliestUpcoming = null;
        foreach (var track in _tracks)
        {
            if (track.Hit || !track.Fitted) continue;
            var hitAt = track.JudgeAt - lead;
            if (earliestUpcoming is null || hitAt < earliestUpcoming.Value)
                earliestUpcoming = hitAt;
        }
        if (earliestUpcoming is not { } nextHit) return;
        var clampAt = nextHit - gap;
        foreach (var hold in _holds)
        {
            if (clampAt < hold.ReleaseAt)
                hold.ReleaseAt = clampAt;
        }
    }

    private void PruneTracks(TimeSpan now)
    {
        var expire = TimeSpan.FromMilliseconds(_config.TrackExpireMilliseconds);
        lock (_snapshotGate)
        {
            _tracks.RemoveAll(track =>
            {
                if (now - track.Seen > expire) return true;
                var tailOrHead = track.Kind == RhythmNoteKind.Hold
                    ? track.Note.TailX - track.Speed * Math.Max(0, (now - track.ModelAt).TotalSeconds)
                    : track.Predict(now);
                return tailOrHead < RhythmTiming.JudgeX - 80;
            });
        }
    }

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        if (sorted.Length == 0) return 0;
        var mid = sorted.Length / 2;
        return sorted.Length % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2.0;
    }

    private static TimeSpan MedianTime(IEnumerable<TimeSpan> values)
    {
        var ticks = values.Select(t => t.Ticks).Order().ToArray();
        var mid = ticks.Length / 2;
        return TimeSpan.FromTicks(ticks.Length % 2 == 1 ? ticks[mid] : (ticks[mid - 1] + ticks[mid]) / 2);
    }

    private static GameKey[] Keys(RhythmNoteColor colour) => colour switch
    {
        RhythmNoteColor.Blue => LeftKeys,
        RhythmNoteColor.Pink => RightKeys,
        _ => BothKeys
    };

    private static string KeyText(RhythmNoteColor colour) => colour switch
    {
        RhythmNoteColor.Blue => "A",
        RhythmNoteColor.Pink => "D",
        _ => "A+D"
    };

    private void Warn(TaskContext context, string message)
    {
        if (_warning == message) return;
        _warning = message;
        context.Log("音游等待：" + message);
    }

    private void ReleaseAll()
    {
        lock (_snapshotGate)
        {
            foreach (var hold in _holds) hold.Hold.Dispose();
            _holds.Clear();
        }
    }

    private static async Task HighResolutionDelayAsync(TimeSpan delay, CancellationToken token)
    {
        if (delay <= TimeSpan.Zero) return;
        token.ThrowIfCancellationRequested();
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

    private sealed class NoteTrack(RhythmNote note, TimeSpan seen, double speed)
    {
        public RhythmNoteColor Color { get; } = note.Color;
        public RhythmNoteKind Kind => Note.Kind;
        public RhythmNote Note { get; set; } = note;
        public TimeSpan Seen { get; set; } = seen;
        public TimeSpan ModelAt { get; set; } = seen;
        public bool Hit { get; set; }
        public List<(TimeSpan At, double HeadX)> History { get; } = [];
        public double Speed { get; set; } = speed;
        public double MeasuredSpeed { get; set; } = speed;
        public double FittedHead { get; set; } = note.HeadX;
        public bool Fitted { get; set; }
        public List<bool> LongVotes { get; } = [];
        public bool? LongDecided { get; set; }
        public List<(TimeSpan At, double Length)> LengthSamples { get; } = [];
        public double? Length { get; set; }

        public double Predict(TimeSpan at) => FittedHead - Speed * (at - ModelAt).TotalSeconds;

        public TimeSpan JudgeAt => ModelAt + TimeSpan.FromSeconds((FittedHead - RhythmTiming.JudgeX) / Speed);

        public void Observe(RhythmNote note, TimeSpan at, RhythmTiming config)
        {
            if (History.Count > 0 && at <= Seen) return;

            if (note.HeadX >= config.ClearTrackMinX)
            {
                LongVotes.Add(note.Kind == RhythmNoteKind.Hold);
                if (LongVotes.Count > 3) LongVotes.RemoveAt(0);
                if (LongVotes.Count >= 3)
                {
                    if (LongDecided is null) LongDecided = LongVotes.Count(v => v) >= 2;
                    else if (!LongDecided.Value && LongVotes.All(v => v)) LongDecided = true;
                }
            }

            if (note.Kind == RhythmNoteKind.Hold && (!note.TailClipped || note.TailX < 1600))
            {
                LengthSamples.Add((at, note.TailX - note.HeadX));
                LengthSamples.RemoveAll(sample => (at - sample.At).TotalSeconds > 0.6);
                var tolerance = Math.Max(8, Speed * 0.02);
                List<(TimeSpan At, double Length)>? bestGroup = null;
                double bestSpan = -1;
                foreach (var (_, center) in LengthSamples)
                {
                    var group = LengthSamples.Where(s => Math.Abs(s.Length - center) < tolerance).ToList();
                    var span = group.Count > 0 ? (group[^1].At - group[0].At).TotalSeconds : 0;
                    if (bestGroup is null || group.Count > bestGroup.Count
                        || group.Count == bestGroup.Count && span > bestSpan)
                    {
                        bestGroup = group;
                        bestSpan = span;
                    }
                }
                if (bestGroup is not null && bestGroup.Count >= 3 && bestSpan >= 0.12)
                {
                    var medianLength = Median(bestGroup.Select(s => s.Length));
                    if (Length is null || medianLength > Length.Value || !note.TailClipped)
                        Length = medianLength;
                }
            }

            if (LongDecided is { } decided)
            {
                if (decided && note.Kind != RhythmNoteKind.Hold)
                {
                    note = note with
                    {
                        Kind = RhythmNoteKind.Hold,
                        TailX = note.HeadX + (Note.TailX - Note.HeadX),
                        TailClipped = Note.TailClipped
                    };
                }
                else if (!decided && note.Kind != RhythmNoteKind.Tap)
                {
                    note = note with { Kind = RhythmNoteKind.Tap, TailX = note.HeadX, TailClipped = false };
                }
            }

            if (note.Kind == RhythmNoteKind.Hold && Length is { } knownLength)
                note = note with { TailX = note.HeadX + knownLength, TailClipped = false };

            Note = note;
            Seen = at;
            ModelAt = at;
            History.Add((at, note.HeadX));
            History.RemoveAll(point => (at - point.At).TotalSeconds > 0.7);
            FittedHead = note.HeadX;

            if (History.Count >= config.MinFitSamples
                && (at - History[0].At).TotalMilliseconds >= config.MinFitSpanMilliseconds)
            {
                var n = History.Count;
                double sumT = 0, sumX = 0;
                for (var i = 0; i < n; i++)
                {
                    sumT += (History[i].At - at).TotalSeconds;
                    sumX += History[i].HeadX;
                }
                var meanT = sumT / n;
                var meanX = sumX / n;
                double denom = 0, numer = 0;
                for (var i = 0; i < n; i++)
                {
                    var dt = (History[i].At - at).TotalSeconds - meanT;
                    var dx = History[i].HeadX - meanX;
                    denom += dt * dt;
                    numer += dt * dx;
                }
                if (denom > 1e-9)
                {
                    var velocity = -numer / denom;
                    if (velocity is > MinRegressionVelocity and < MaxRegressionVelocity)
                    {
                        Speed = velocity;
                        MeasuredSpeed = velocity;
                        FittedHead = meanX + velocity * meanT;
                        Fitted = true;
                    }
                }
            }
        }
    }

    private sealed class ActiveHold(IRhythmHold hold, RhythmNoteColor color, NoteTrack track, TimeSpan startedAt,
        TimeSpan releaseAt, TimeSpan estimatedRelease, bool uncertain, double speed, TimeSpan lastBodySeen,
        TimeSpan lastRefreshedTimestamp)
    {
        public IRhythmHold Hold { get; } = hold;
        public RhythmNoteColor Color { get; } = color;
        public NoteTrack Track { get; } = track;
        public TimeSpan StartedAt { get; } = startedAt;
        public TimeSpan ReleaseAt { get; set; } = releaseAt;
        public TimeSpan EstimatedRelease { get; set; } = estimatedRelease;
        public bool Uncertain { get; set; } = uncertain;
        public double Speed { get; set; } = speed;
        public TimeSpan LastBodySeen { get; set; } = lastBodySeen;
        public TimeSpan LastRefreshedTimestamp { get; set; } = lastRefreshedTimestamp;
        public List<(TimeSpan At, TimeSpan ReleaseAt)> TailSamples { get; } = [];
    }
}
