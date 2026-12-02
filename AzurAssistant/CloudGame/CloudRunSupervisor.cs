using AzurAssistant.Contracts;
using AzurAssistant.Runtime;

namespace AzurAssistant.CloudGame;

internal enum CloudRunKind { Daily, Route, Navigation }

/// <summary>
/// Wraps a 一条龙, a route run or a navigation test in cloud mode (docs/cloud-game-design.md): upstream's tasks run
/// unchanged under the network pause gate. When the stream ends, or the network stays very bad past the gate's limit,
/// the run stops at once with a clear reason and a notification instead of running into upstream's time limits.
/// </summary>
internal sealed class CloudRunSupervisor : IGameTask
{
    private readonly CloudGameComposition _owner;
    private readonly CloudGameHost _host;
    private readonly CapturePreviewService _preview;
    private readonly CloudRunKind _kind;
    private readonly IGameTask _first;
    private readonly Action<string> _log;
    private volatile bool _exitStarted;

    public CloudRunSupervisor(CloudGameComposition owner, CloudGameHost host, CapturePreviewService preview, CloudRunKind kind, IGameTask first,
        Action<string> log)
    {
        _owner = owner;
        _host = host;
        _preview = preview;
        _kind = kind;
        _first = first;
        _log = log;
    }

    public string Id => _first.Id;
    public string Name => _first.Name;
    /// <summary>A notification about the end of this run was already sent (the 一条龙 completion does not send another).</summary>
    public bool StopNotified { get; private set; }

    private string KindName => _kind switch { CloudRunKind.Daily => "一条龙", CloudRunKind.Route => "路线", _ => "导航测试" };

    public async Task<TaskResult> ExecuteAsync(TaskContext context, CancellationToken token)
    {
        // Only the task runner's own execution can be paused; anything else runs as it is.
        if (context.ExecutionControl is not TaskPauseController execution) return await _first.ExecuteAsync(context, token);
        var observed = new TaskContext(context.Frames, context.Input, message => { Observe(message); _log(message); },
            context.Failures, context.ExecutionControl).ForTask(Name);
        _owner.BeginRun(this);
        try
        {
            var result = await RunAsync(observed, execution, token);
            if (!result.Success && _kind != CloudRunKind.Daily && !StopNotified)
                Notify($"{KindName}已停止", $"{Name}：{result.Message}", CloudNotifyKind.Critical);
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
        {
            if (_kind != CloudRunKind.Daily && !StopNotified) Notify($"{KindName}已停止", $"{Name}：{ex.Message}", CloudNotifyKind.Critical);
            throw;
        }
        finally
        {
            // The run is over, so a simulated outage must not keep the page looking disconnected.
            _host.Simulator.EndSimulatedDisconnect();
        }
    }

    /// <summary>Upstream's 关闭游戏 logs 「开始：关闭游戏」: from then on the run ends the stream itself.</summary>
    private void Observe(string message)
    {
        if (message.StartsWith("[关闭游戏] 开始", StringComparison.Ordinal)) _exitStarted = true;
    }

    /// <summary>The run under the pause gate, watching for a disconnect.</summary>
    private async Task<TaskResult> RunAsync(TaskContext context, TaskPauseController execution, CancellationToken token)
    {
        var guard = new CloudNetworkGuard(_host, _preview, execution, context.Input, KindName, () => _exitStarted);
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var watching = new CancellationTokenSource();
        string? stopped = null;
        void Interrupt(string reason)
        {
            lock (watching) { if (stopped is not null) return; stopped = reason; }
            try { attempt.Cancel(); } catch (ObjectDisposedException) { }
        }
        guard.DisconnectSuggested += Interrupt;
        guard.GiveUp += Interrupt;
        var watcher = WatchAsync(execution, Interrupt, watching.Token);
        try
        {
            var result = await _first.ExecuteAsync(context, attempt.Token);
            if (result.Success) return result;
            // A failure that the stream ending caused is not upstream's own failure.
            return (stopped ?? Disconnection()) is { } ended ? Stop(ended) : result;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && stopped is not null) { return Stop(stopped); }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is not OperationCanceledException && (stopped ?? Disconnection()) is { } cause)
        { return Stop(cause); }
        finally
        {
            watching.Cancel();
            try { await watcher; } catch (OperationCanceledException) { }
            await guard.DisposeAsync();
        }
    }

    private async Task WatchAsync(TaskPauseController execution, Action<string> interrupt, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            await Task.Delay(250, token);
            if (execution.IsPaused || _exitStarted) continue;
            if (Disconnection() is { } cause) { interrupt(cause); return; }
        }
    }

    /// <summary>The stream ended (failure text, picture gone, page back home), unless the assistant ends it itself.</summary>
    private string? Disconnection()
    {
        if (_exitStarted) return null;
        if (_host.Simulator.DisconnectReason is { } simulated) return simulated;
        if (_host.IsExpectingStreamEnd) return null;
        if (_host.FatalReason is { } fatal) return "云游戏已断开：" + fatal;
        if (_host.Status.Stage == CloudPageStage.NotInGame) return "网页回到了首页（" + _host.Status.Description + "）";
        return null;
    }

    private TaskResult Stop(string reason)
    {
        Notify($"{KindName}已停止", $"{Name}：{reason}", CloudNotifyKind.Critical);
        Log($"{Name}停止：{reason}");
        return new TaskResult(false, $"{Name}停止：{reason}");
    }

    private void Notify(string title, string body, CloudNotifyKind kind)
    {
        if (kind == CloudNotifyKind.Critical && title.EndsWith("已停止", StringComparison.Ordinal)) StopNotified = true;
        _host.Notify(title, body, kind);
    }

    private void Log(string message) => _log(CloudLog.Prefix + message);
}
