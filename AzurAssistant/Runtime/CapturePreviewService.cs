using System.Diagnostics;
using AzurAssistant.Contracts;

namespace AzurAssistant.Runtime;

public enum PreviewState { Idle, Connecting, Live, Stopping, Faulted }
public sealed record PreviewSnapshot(PreviewState State, string Message, FrameSnapshot? Frame = null);

/// <summary>Owns the only capture loop. UI polls the latest snapshot, so frames never queue on the dispatcher.</summary>
public sealed class CapturePreviewService(Func<IFrameSource> sourceFactory, Action<string>? log = null,
    Action<string>? diagnostic = null) : IFrameFeed
{
    private readonly object _gate = new();
    private readonly SemaphoreSlim _captureRequested = new(0, 1);
    private CancellationTokenSource? _cancellation;
    private bool _idleLow, _taskActive;
    internal void RefreshIdleMode(bool low)
    {
        lock (_gate)
        {
            if (_idleLow && !low) WakeLocked();
            _idleLow = low;
        }
    }

    private TaskPauseController? _execution;
    private ObservationWindow? _observation;
    private bool _localConnection;

    private sealed class ObservationWindow(CapturePreviewService owner, int milliseconds, int generation) : IDisposable
    {
        internal int Milliseconds { get; } = milliseconds;
        internal int Generation { get; } = generation;
        public void Dispose()
        {
            lock (owner._gate)
            {
                if (owner._observation != this) return;
                owner._observation = null;
                owner.WakeLocked(immediate: Milliseconds == 500);
            }
        }
    }

    internal IDisposable? BeginObservation(int milliseconds)
    {
        lock (_gate)
        {
            if (!_localConnection || _execution is not { LowPerformance: true } execution ||
                milliseconds is not (300 or 450 or 500) || _observation != null) return null;
            _observation = new(this, milliseconds, execution.Generation);
            WakeLocked(immediate: false);
            return _observation;
        }
    }

    internal void SetTaskActive(bool active, TaskPauseController? execution = null)
    {
        lock (_gate)
        {
            if (active && _idleLow && !_taskActive) WakeLocked();
            if (_observation is not null) WakeLocked();
            _observation = null;
            _execution = active ? execution : null;
            _taskActive = active;
        }
    }

    internal void EndObservation()
    {
        lock (_gate) _observation?.Dispose();
    }

    private bool _readNow;
    private void WakeLocked(bool immediate = true)
    {
        if (_run.IsCompleted) return;
        _readNow |= immediate;
        if (_captureRequested.CurrentCount == 0) _captureRequested.Release();
    }

    // A change of cadence only reschedules the current wait. Input requests bypass it.
    private async Task<TimeSpan> WaitForNextAsync(TimeSpan interval, CancellationToken token)
    {
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var next = LocalInterval(interval);
            var left = next - Stopwatch.GetElapsedTime(started);
            if (left <= TimeSpan.Zero || !await _captureRequested.WaitAsync(left, token).ConfigureAwait(false))
                return next;
            lock (_gate)
            {
                if (!_readNow) continue;
                _readNow = false;
                return interval;
            }
        }
    }

    private TimeSpan LocalInterval(TimeSpan interval)
    {
        if (interval != TimeSpan.FromMilliseconds(200)) return interval;
        TaskPauseController? execution;
        ObservationWindow? window;
        lock (_gate)
        {
            if (!_taskActive)
                return _idleLow && PublishingFrame is null ? TimeSpan.FromMilliseconds(500) : interval;
            execution = _execution;
            window = _observation;
        }
        return window is not null && execution is { CanSlowObservation: true } && execution.Generation == window.Generation
            ? TimeSpan.FromMilliseconds(window.Milliseconds) : interval;
    }
    private Task _run = Task.CompletedTask;
    private PreviewSnapshot _current = new(PreviewState.Idle, "画面预览已停止");
    private FrameSnapshot? _diagnosticFrame;
    public PreviewSnapshot Current { get { lock (_gate) return _current; } }
    /// <summary>Last structurally valid captured frame, including black loading frames; for evidence only, never input.</summary>
    public FrameSnapshot? DiagnosticFrame { get { lock (_gate) return _diagnosticFrame; } }
    public bool IsRunning { get { lock (_gate) return !_run.IsCompleted; } }
    // The active input owner observes captures before a frame can reach its task. The UI still gets the original frame.
    internal event Func<FrameSnapshot, bool, CancellationToken, Task>? PublishingFrame;
    internal event Action<PreviewSnapshot>? CaptureEnded;

    public bool Start(TimeSpan? frameInterval = null)
    {
        var interval = frameInterval ?? TimeSpan.FromMilliseconds(200);
        if (interval <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(frameInterval));
        lock (_gate)
        {
            if (!_run.IsCompleted) return false;
            _readNow = false;
            _captureRequested.Wait(0);
            _cancellation?.Dispose();
            _cancellation = new CancellationTokenSource();
            _current = new(PreviewState.Connecting, "正在连接游戏窗口…");
            _diagnosticFrame = null;
            log?.Invoke(_current.Message);
            _run = Task.Run(() => RunAsync(interval, _cancellation.Token));
            return true;
        }
    }

    public async Task StopAsync()
    {
        Task run;
        lock (_gate)
        {
            if (_run.IsCompleted) { _current = new(PreviewState.Idle, "画面预览已停止"); return; }
            _current = new(PreviewState.Stopping, "正在停止画面预览…");
            _cancellation!.Cancel();
            run = _run;
        }
        await run.ConfigureAwait(false);
    }

    private async Task RunAsync(TimeSpan interval, CancellationToken cancellationToken)
    {
        WindowCaptureStatistics? statistics = null;
        int idle = 0, stable = 0, loading = 0;
        PreviewSnapshot terminal = new(PreviewState.Idle, "画面预览已停止");
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var source = sourceFactory();
            var reference = source as ReferenceSpaceFrameSource;
            var local = reference?.LocalRead;
            lock (_gate) _localConnection = local != null;
            if (local is not null && diagnostic is not null) statistics = new(diagnostic);
            long lastId = 0;
            TimeSpan lastTimestamp = TimeSpan.MinValue;
            var retryPending = false;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                lock (_gate)
                {
                    _readNow = false;
                    _captureRequested.Wait(0);
                }
                var readStart = Stopwatch.GetTimestamp();
                FrameSnapshot frame;
                try
                {
                    if (local is not null)
                    {
                        // A stalled read cannot produce a frame that would allow the next input.
                        // Only an explicitly idle or loading observer may borrow additional time.
                        var wait = LocalInterval(interval);
                        local.Limit = wait.TotalMilliseconds >= 450 && interval.TotalMilliseconds == 200
                            ? TimeSpan.FromSeconds(15) : WindowFrameRead.Budget;
                    }
                    frame = await source.ReadAsync(cancellationToken).ConfigureAwait(false);
                    while (true)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (local is { Ready: > 0 }) local.Delivery += Stopwatch.GetElapsedTime(local.Ready);
                        var now = TimeSpan.FromSeconds((double)Stopwatch.GetTimestamp() / Stopwatch.Frequency);
                        var age = now - frame.SystemTimestamp;
                        if (ValidateFrame(frame, lastId, lastTimestamp, age, readStart, local))
                        {
                            if (local is not null)
                            {
                                if (local.Remaining <= TimeSpan.Zero) throw reference!.DeliveryExpired();
                                statistics?.Record(local, age);
                            }
                            break;
                        }

                        // Keep the sequence watermark, but never publish a late frame to tasks or diagnostics.
                        lastId = frame.Id;
                        lastTimestamp = frame.SystemTimestamp;
                        frame = await reference!.ReadNextAsync(cancellationToken).ConfigureAwait(false);
                    }
                }
                catch (TimeoutException ex)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (local is not null) (diagnostic ?? log)?.Invoke($"本地取帧超时，{local.Describe()}。{ex.Message}");
                    if (retryPending)
                        throw new TimeoutException($"获取游戏画面重试 1/1 后仍未取得有效新帧；{ex.Message} 请检查游戏窗口后重新连接。", ex);
                    retryPending = true;
                    lock (_gate)
                    {
                        _current = new(PreviewState.Connecting, $"{ex.Message} 获取游戏画面重试 1/1，等待新帧…");
                        log?.Invoke(_current.Message);
                    }
                    continue;
                }
                catch (Exception ex) when (local is not null && ex is not OperationCanceledException)
                {
                    diagnostic?.Invoke($"本地取帧异常，{local.Describe()}。{ex.Message}");
                    throw;
                }
                lastId = frame.Id;
                lastTimestamp = frame.SystemTimestamp;
                lock (_gate) _diagnosticFrame = frame;
                var black = IsBlack(frame.Pixels.Span);
                if (PublishingFrame is { } observe)
                    await observe(frame, black, cancellationToken).ConfigureAwait(false);
                if (black)
                {
                    lock (_gate)
                    {
                        const string blackMessage = "画面暂时全黑，等待新画面";
                        if (_current.Message != blackMessage) log?.Invoke(blackMessage);
                        _current = new(PreviewState.Connecting, blackMessage);
                    }
                    statistics?.Flush();
                    // Loading transitions can be black. Publish no usable frame, but keep observing.
                    await _captureRequested.WaitAsync(interval, cancellationToken).ConfigureAwait(false);
                    continue;
                }
                lock (_gate)
                {
                    if (!cancellationToken.IsCancellationRequested)
                    {
                        if (retryPending) log?.Invoke("游戏画面已恢复，继续观察新帧");
                        if (_current.State != PreviewState.Live) log?.Invoke("正在获取游戏画面");
                        _current = new(PreviewState.Live, "正在获取游戏画面", frame);
                    }
                }
                retryPending = false;
                statistics?.Flush();
                if (local is null)
                {
                    await _captureRequested.WaitAsync(interval, cancellationToken).ConfigureAwait(false);
                    continue;
                }
                var next = await WaitForNextAsync(interval, cancellationToken).ConfigureAwait(false);
                if (next != interval)
                {
                    if (next.TotalMilliseconds == 500) idle++;
                    else if (next.TotalMilliseconds == 300) stable++;
                    else loading++;
                    if (idle + stable + loading == 1)
                        diagnostic?.Invoke($"本地低配取帧：首次调整等待至 {next.TotalMilliseconds:F0} ms，输入复核可提前唤醒");
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            terminal = new(PreviewState.Faulted, $"{ex.Message}（{ex.GetType().Name}）");
        }
        finally
        {
            statistics?.Flush(force: true);
            if (idle + stable + loading > 0)
                diagnostic?.Invoke($"低配取帧分段计数：空闲或长等 500ms {idle}，静止菜单 300ms {stable}，加载 450ms {loading}");
            PreviewSnapshot stopped;
            lock (_gate)
            {
                _localConnection = false;
                _observation = null;
                stopped = _current = cancellationToken.IsCancellationRequested ? new(PreviewState.Idle, "画面预览已停止") : terminal;
                log?.Invoke(_current.Message);
            }
            CaptureEnded?.Invoke(stopped);
        }
    }

    // False is reserved for a local frame that was fresh after readback and expired in transit.
    private bool ValidateFrame(FrameSnapshot frame, long lastId, TimeSpan lastTimestamp, TimeSpan age,
        long readStart, WindowFrameRead? local)
    {
        var badId = frame.Id <= lastId;
        var badTime = frame.SystemTimestamp <= lastTimestamp;
        var late = age > TimeSpan.FromSeconds(1);
        var early = age < TimeSpan.FromMilliseconds(-50);
        var badSize = frame.Width <= 0 || frame.Height <= 0 || frame.Pixels.Length != (long)frame.Width * frame.Height * 4 ||
            (local is not null && (frame.Width != local.Width || frame.Height != local.Height));
        if (!badId && !badTime && !late && !early && !badSize) return true;

        bool skip = late && !badId && !badTime && !early && !badSize &&
            local?.AgeBeforeResize is { } before && before >= TimeSpan.FromMilliseconds(-50) && before <= TimeSpan.FromSeconds(1);
        if (skip && ++local!.LateDrops > 1) return false;
        var reasons = new List<string>(5);
        if (badId) reasons.Add("帧号未递增");
        if (badTime) reasons.Add("时间戳未递增");
        if (late) reasons.Add("超龄");
        if (early) reasons.Add("超前");
        if (badSize) reasons.Add("尺寸异常");
        var delta = lastTimestamp == TimeSpan.MinValue ? "无前帧" : $"{(frame.SystemTimestamp - lastTimestamp).TotalMilliseconds:F2}ms";
        var detail = $"取帧拒绝 [{string.Join("、", reasons)}] 帧号 {lastId} → {frame.Id}，时间戳差 {delta}，帧龄 {age.TotalMilliseconds:F2}ms，读取耗时 {Stopwatch.GetElapsedTime(readStart).TotalMilliseconds:F2}ms，尺寸 {frame.Width}×{frame.Height}，字节 {frame.Pixels.Length}";
        if (local is not null) detail += $"，{local.Describe()}";
        if (skip)
        {
            (diagnostic ?? log)?.Invoke($"{detail}，在本次读取期限内等待下一帧。");
            return false;
        }
        log?.Invoke(detail);
        throw new InvalidOperationException(badId || badTime || late || early
            ? "收到过期或重复画面，请重新连接。" : "画面数据尺寸异常，请重新连接。");
    }

    private static bool IsBlack(ReadOnlySpan<byte> pixels)
    {
        for (var i = 0; i < pixels.Length; i += 4)
            if (pixels[i] > 2 || pixels[i + 1] > 2 || pixels[i + 2] > 2) return false;
        return true;
    }

    private bool IsIdleRequest()
    {
        lock (_gate) return _idleLow && !_taskActive && _localConnection;
    }

    public Task<FrameSnapshot> ReadAfterAsync(TimeSpan timestamp, CancellationToken token)
        => ReadAfterAsync(timestamp, false, token);

    public async Task<FrameSnapshot?> ReadForInputCheckAsync(TimeSpan timestamp, CancellationToken token)
        => await ReadAfterAsync(timestamp, true, token);

    internal async Task<FrameSnapshot> ReadAfterAsync(TimeSpan timestamp, bool expedite, CancellationToken token)
    {
        if (expedite) EndObservation();
        var requestedAtId = long.MinValue;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var snapshot = Current;
            if (snapshot.State is PreviewState.Faulted or PreviewState.Idle)
                throw new InvalidOperationException(snapshot.Message);
            var now = TimeSpan.FromSeconds((double)Stopwatch.GetTimestamp() / Stopwatch.Frequency);
            if (snapshot.Frame is { } frame && frame.SystemTimestamp > timestamp && now - frame.SystemTimestamp <= TimeSpan.FromSeconds(1)) return frame;
            if ((expedite || IsIdleRequest()) && requestedAtId != (snapshot.Frame?.Id ?? -1))
            {
                requestedAtId = snapshot.Frame?.Id ?? -1;
                lock (_gate) WakeLocked();
            }
            await Task.Delay(expedite ? 3 : 30, token).ConfigureAwait(false);
        }
    }
}
