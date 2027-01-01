using System.Runtime.ExceptionServices;
using AzurAssistant.Contracts;

namespace AzurAssistant.Runtime;

public sealed record TaskRunOptions(TimeSpan? Timeout, Func<CancellationToken, Task>? PrepareAsync = null,
    bool RequiresGameInput = true, ResponseTiming? ResponseTiming = null,
    Func<TaskExecution, IGameInput, CancellationToken, Task>? PrepareWithExecutionAsync = null, bool RecoverForeground = false,
    TimeSpan? MinimumClickInterval = null, TimeSpan? CaptureInterval = null, bool RandomInteractionDelay = false)
{
    internal DailyRunReport? DailyReport { get; init; }
}

public sealed class TaskRunner(CapturePreviewService preview, InputCoordinator input, DailyLogStore log,
    IFailureScreenshotStore? failureScreenshots = null, FrameInterruptionPolicy? frameInterruption = null)
{
    private readonly object _gate = new();
    private readonly IFailureScreenshotStore _failureScreenshots = failureScreenshots ?? new FailureScreenshotStore(log);
    private RunSession? _session;
    private Task<TaskResult> _run = Task.FromResult(new TaskResult(false, "尚未运行"));
    private bool _running;
    public bool IsRunning { get { lock (_gate) return _running; } }
    internal string? PauseReason { get { lock (_gate) return _session?.Execution.PauseReason; } }
    public bool IsPaused { get { lock (_gate) return _running && _session?.Execution.IsPaused == true; } }
    public string Status { get; private set; } = "等待开始";
    public TaskResult? LastResult { get; private set; }
    public DailyRunReport? DailyReport { get; set; }
    public bool RequiresElevation { get; private set; }
    public Task<TaskResult> Completion { get { lock (_gate) return _run; } }

    public bool Start(IGameTask task, TaskRunOptions? options = null)
    {
        lock (_gate)
        {
            if (_running) return false;
            options ??= new TaskRunOptions(TimeSpan.FromSeconds(90));
            if (options.Timeout is { } requestedTimeout
                && (requestedTimeout < TimeSpan.Zero || requestedTimeout.TotalMilliseconds > uint.MaxValue - 1))
                throw new ArgumentOutOfRangeException(nameof(options), "运行时限必须是有效的非负时长，或为空表示不限时。");
            if (options.PrepareAsync is not null && options.PrepareWithExecutionAsync is not null)
                throw new ArgumentException("运行准备只能配置一种回调。", nameof(options));
            var report = DailyReport ?? options.DailyReport;
            report?.BeginRun();
            _session?.Cancellation.Dispose();
            DailyReport = null;
            var session = _session = new RunSession(report, options.ResponseTiming?.LowPerformanceMode == true, preview);
            _running = true;
            preview.SetTaskActive(true, session.Execution);
            LastResult = null;
            RequiresElevation = false;
            _run = RunAsync(task, options, session);
            return true;
        }
    }

    public async Task StopAsync()
    {
        Task run;
        lock (_gate)
        {
            if (!_running) return;
            SignalStop(_session!, null, null);
            run = _run;
        }
        await run.ConfigureAwait(false);
    }

    private bool SignalStop(RunSession session, string? reason, Action? afterStop)
    {
        lock (_gate)
        {
            if (!_running || !ReferenceEquals(_session, session) || session.RunToken.IsCancellationRequested) return false;
            session.StopMessage = reason;
            session.AfterStop = afterStop;
            Status = reason ?? "正在取消…";
            session.Cancellation.Cancel();
            return true;
        }
    }

    public async Task<PauseToggleResult> TogglePauseAsync()
    {
        RunSession session;
        CancellationToken runToken;
        lock (_gate)
        {
            if (!_running || _session is null || _session.RunToken.IsCancellationRequested) return PauseToggleResult.None;
            session = _session;
            runToken = session.RunToken;
        }
        try
        {
            if (session.Execution.LowPerformance) preview.EndObservation();
            var result = await session.Execution.ToggleAsync(
                () => session.Lease?.ReleaseAll(),
                token => session.HasActivated && (!session.HasStartedPreview || preview.IsRunning) && session.Lease is { } lease
                    ? lease.PrepareForResumeAsync(token) : Task.CompletedTask,
                runToken);
            lock (_gate)
            {
                if (!ReferenceEquals(_session, session) || !_running || runToken.IsCancellationRequested)
                    return PauseToggleResult.None;
                if (result == PauseToggleResult.Paused && session.Execution.IsPaused) SetStatus("功能已暂停");
                else if (result == PauseToggleResult.Resumed && !session.Execution.IsPaused) SetStatus("功能已继续，重新观察游戏画面");
            }
            return result;
        }
        catch (OperationCanceledException) when (runToken.IsCancellationRequested) { return PauseToggleResult.None; }
        catch (Exception ex)
        {
            lock (_gate)
            {
                if (!ReferenceEquals(_session, session) || !_running || runToken.IsCancellationRequested)
                    return PauseToggleResult.None;
                session.PauseFailure = ex;
                session.Cancellation.Cancel();
                log.Write($"暂停/继续失败，已停止当前功能：{ex.Message}", LogLevel.Error);
            }
            return PauseToggleResult.None;
        }
    }

    private async Task<TaskResult> RunAsync(IGameTask task, TaskRunOptions options, RunSession session)
    {
        var execution = session.Execution;
        using var deadline = execution.CreateDeadline(CancellationToken.None);
        if (options.Timeout is { } timeout) deadline.CancelAfter(timeout);
        using var runCancellation = CancellationTokenSource.CreateLinkedTokenSource(session.Cancellation.Token, deadline.Token);
        var token = runCancellation.Token;
        session.RunToken = token;
        var failures = new FailureDiagnosticSession(preview, _failureScreenshots, log, task.Id, task.Name);
        FrameInterruption? interruption = null;
        TaskResult? taskResult = null;
        Exception? taskError = null;
        TaskResult completedResult;
        try
        {
            try
            {
                session.Lease = input.Acquire(options.ResponseTiming, execution);
                if (options.RandomInteractionDelay) session.Lease.SetInteractionDelay(() => Random.Shared.Next(101));
                if (options.MinimumClickInterval is { } interval) session.Lease.SetClickInterval(execution, interval);
                if (options.RecoverForeground) session.Lease.EnableForegroundRecovery(execution, message => log.Write(message));
                await preview.StopAsync();
                if (frameInterruption is not null)
                {
                    interruption = new FrameInterruption(frameInterruption, execution, session.Lease.ReleaseAll,
                        message => log.Write(message), reason =>
                        {
                            lock (_gate)
                            {
                                if (!_running || _session != session || token.IsCancellationRequested) return;
                                session.InterruptionFailure = reason;
                                session.Cancellation.Cancel();
                            }
                        });
                    preview.PublishingFrame += interruption.ObserveAsync;
                    preview.CaptureEnded += interruption.CaptureEnded;
                }
                await execution.WaitAsync(token);
                var preparation = options.PrepareWithExecutionAsync != null || options.PrepareAsync != null
                    ? session.Report?.Preparation() : null;
                preparation?.Start();
                if (options.PrepareWithExecutionAsync is { } controlledPrepare)
                {
                    SetStatus($"{task.Name}：正在准备");
                    await controlledPrepare(execution, session.Lease, token);
                }
                else if (options.PrepareAsync is { } prepare)
                {
                    SetStatus($"{task.Name}：正在准备");
                    await prepare(token);
                }
                await execution.WaitAsync(token);
                preparation?.Finish("success");
                if (options.RequiresGameInput)
                {
                    SetStatus(options.RecoverForeground ? $"{task.Name}：正在准备游戏窗口" : $"{task.Name}：正在将游戏置于前台");
                    await session.Lease.PrepareForObservationAsync(token);
                    session.HasActivated = true;
                    await execution.WaitAsync(token);
                    preview.Start(options.CaptureInterval);
                    session.HasStartedPreview = true;
                    SetStatus($"{task.Name}：正在观察游戏画面");
                }
                await execution.WaitAsync(token);
                var frames = new ExecutionFrameFeed(preview, execution, interruption);
                var context = new TaskContext(frames, session.Lease, message => log.Write(message), failures, execution)
                { StopRequest = (message, afterStop) => SignalStop(session, message, afterStop), Diagnostic = log.WriteDiagnostic };
                taskResult = await Task.Run(() => task.ExecuteAsync(context.ForTask(task.Name), token), token);
            }
            catch (Exception ex) { taskError = ex; }

            // A completed observation or an error cannot advance finalization while the user has paused.
            await execution.CompleteAsync(token);
            token.ThrowIfCancellationRequested();
            if (taskError is not null) ExceptionDispatchInfo.Capture(taskError).Throw();
            LastResult = taskResult ?? new(false, "未取得任务结果");
            await ReleaseBeforeDiagnosticsAsync();
            if (!LastResult.Success && !LastResult.FailureReported)
                await failures.ReportAsync(LastResult.Message);
            SetStatus(LastResult.Message, LastResult.Success ? LogLevel.Info : LogLevel.Error);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            LastResult = CancellationResult();
            await ReleaseBeforeDiagnosticsAsync();
            SetStatus(LastResult.Message, session.PauseFailure is not null || session.InterruptionFailure is not null
                || deadline.Token.IsCancellationRequested ? LogLevel.Error : LogLevel.Warning);
            if (session.PauseFailure is { } pauseFailure)
            {
                RequiresElevation = pauseFailure is ElevationRequiredException;
                log.Write($"异常详情：{pauseFailure}", LogLevel.Error);
                await failures.ReportAsync(LastResult.Message, pauseFailure);
            }
            else if (deadline.Token.IsCancellationRequested || session.InterruptionFailure is not null) await failures.ReportAsync(LastResult.Message);
        }
        catch (Exception ex)
        {
            RequiresElevation = ex is ElevationRequiredException;
            LastResult = new(false, $"功能停止：{ex.Message}");
            await ReleaseBeforeDiagnosticsAsync();
            SetStatus(LastResult.Message, LogLevel.Error);
            log.Write($"异常详情：{ex}", LogLevel.Error);
            await failures.ReportAsync(LastResult.Message, ex);
        }
        finally
        {
            execution.End();
            if (interruption is not null)
            {
                preview.PublishingFrame -= interruption.ObserveAsync;
                preview.CaptureEnded -= interruption.CaptureEnded;
            }
            // Resume activation runs outside the feature body; finish its bounded action before returning input ownership.
            await execution.DrainActionsAsync();
            var released = false;
            try { session.Lease?.Dispose(); released = true; }
            catch (Exception ex)
            {
                if (LastResult?.Success != false) LastResult = new(false, $"功能停止：输入清理失败：{ex.Message}");
                log.Write($"输入清理异常：{ex}", LogLevel.Error);
            }
            lock (_gate)
            {
                if (token.IsCancellationRequested) LastResult = CancellationResult();
                completedResult = LastResult ?? new TaskResult(false, "未取得任务结果");
                session.Report?.FinishRun(completedResult, deadline.Token.IsCancellationRequested, released, taskError);
                log.Write($"最终结果：{(completedResult.Success ? "成功" : "失败")}；任务={task.Name} ({task.Id})；{completedResult.Message}",
                    completedResult.Success ? LogLevel.Info : LogLevel.Error,
                    isUserCancellation: session.Cancellation.IsCancellationRequested && !deadline.Token.IsCancellationRequested
                        && session.PauseFailure is null && session.InterruptionFailure is null);
                preview.SetTaskActive(false);
                _running = false;
            }
        }
        if (session.AfterStop is { } afterStop) _ = Task.Run(() =>
        {
            try { afterStop(); }
            catch (Exception ex) { log.Write($"停止后的保存失败：{ex.Message}", LogLevel.Warning); }
        });
        return completedResult;

        TaskResult CancellationResult()
        {
            if (session.StopMessage is { } message) return new(false, message) { Stopped = true, AllowPageRecovery = false };
            if (session.PauseFailure is { } pauseFailure) return new(false, $"功能停止：暂停/继续失败：{pauseFailure.Message}");
            if (session.InterruptionFailure is { } interruptionReason) return new(false, interruptionReason);
            if (deadline.Token.IsCancellationRequested) return new(false, "功能已达到运行时限");
            return new(false, "功能已取消") { Stopped = true, AllowPageRecovery = false };
        }

        async Task ReleaseBeforeDiagnosticsAsync()
        {
            execution.End();
            await execution.DrainActionsAsync();
            try { session.Lease?.ReleaseAll(); }
            catch (Exception ex)
            {
                if (LastResult?.Success != false) LastResult = new(false, $"功能停止：输入清理失败：{ex.Message}");
                log.Write($"输入清理异常：{ex}", LogLevel.Error);
            }
        }
    }

    private void SetStatus(string message, LogLevel level = LogLevel.Info) { Status = message; log.Write(message, level); }

    private sealed class RunSession(DailyRunReport? report, bool low, CapturePreviewService preview)
    {
        public readonly CancellationTokenSource Cancellation = new();
        // 汇总只记录准备与各组结果。子任务自行绑定各自的明细，收尾动作不混入最后一组。
        public readonly DailyRunReport? Report = report;
        public readonly TaskPauseController Execution = new()
        {
            DailyReport = report?.IsRotation == true ? null : report, LowPerformance = low,
            ObserveAtInterval = low ? preview.BeginObservation : null
        };
        public volatile InputCoordinator.Lease? Lease;
        public volatile bool HasActivated;
        public volatile bool HasStartedPreview;
        public CancellationToken RunToken;
        public Exception? PauseFailure;
        public string? InterruptionFailure;
        public string? StopMessage;
        public Action? AfterStop;
    }

    private sealed class ExecutionFrameFeed(CapturePreviewService frames, TaskExecution execution, FrameInterruption? interruption) : IFrameFeed
    {
        public Task<FrameSnapshot> ReadAfterAsync(TimeSpan timestamp, CancellationToken token)
            => ReadAsync(timestamp, false, token);
        public async Task<FrameSnapshot?> ReadForInputCheckAsync(TimeSpan timestamp, CancellationToken token)
            => await ReadAsync(timestamp, true, token);

        private async Task<FrameSnapshot> ReadAsync(TimeSpan timestamp, bool expedite, CancellationToken token)
        {
            while (true)
            {
                await execution.WaitAsync(token);
                var generation = execution.Generation;
                FrameSnapshot observation;
                try { observation = await frames.ReadAfterAsync(timestamp, expedite, token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch { await execution.WaitAsync(token); throw; }
                await execution.WaitAsync(token);
                if (generation == execution.Generation && execution.IsObservationCurrent(observation))
                    return interruption?.ForObservation(observation) ?? observation;
                if (observation.SystemTimestamp > timestamp) timestamp = observation.SystemTimestamp;
            }
        }
    }
}
