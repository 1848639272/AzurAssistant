using AzurAssistant.Contracts;

namespace AzurAssistant.CloudGame;

/// <summary>
/// The real-time assist in cloud mode: same Id and name as upstream's run, with upstream's actions running inside it
/// unchanged. 「隐藏 UID」 is drawn inside the page, because upstream's UidOverlayTask follows a native game window.
/// </summary>
internal sealed class CloudRealtimeTask(IGameTask? actions, bool hideUid, CloudGameHost host, CloudRealtimeDiagnostics? diagnostics) : IGameTask
{
    private static readonly TimeSpan ReportInterval = TimeSpan.FromSeconds(30);
    public string Id => "realtime-assist";
    public string Name => "实时辅助";

    public async Task<TaskResult> ExecuteAsync(TaskContext context, CancellationToken token)
    {
        using var reports = CancellationTokenSource.CreateLinkedTokenSource(token);
        var reporting = ReportLoopAsync(context, reports.Token);
        host.TakeCoexistWaits();
        diagnostics?.Begin();
        if (hideUid)
        {
            await host.SetUidMaskAsync(true);
            context.Log("已启用 UID 遮罩（云游戏：画在网页里的游戏画面上；截图和识别仍读取原始画面）");
        }
        try
        {
            if (actions is not null) return await actions.ExecuteAsync(context, token);
            // Only the UID mask: keep the run alive like upstream's UidOverlayTask until it is stopped.
            var after = TimeSpan.Zero;
            while (true)
            {
                var frame = await context.Frames.ReadAfterAsync(after, token);
                after = frame.SystemTimestamp;
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(100), token);
            }
        }
        finally
        {
            reports.Cancel();
            try { await reporting; } catch (OperationCanceledException) { }
            if (hideUid)
            {
                try { await host.SetUidMaskAsync(false); }
                catch (InvalidOperationException) { }
            }
            Report(context, final: true);
        }
    }

    private async Task ReportLoopAsync(TaskContext context, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            await Task.Delay(ReportInterval, token);
            Report(context, final: false);
        }
    }

    private void Report(TaskContext context, bool final)
    {
        host.LogRealtimePerformance(final);
        var waits = host.TakeCoexistWaits();
        if (waits.Length > 0)
            context.Log(CloudLog.Prefix + "实时辅助因你的操作而等待：" + string.Join("，", waits.Select(w => $"{w.Reason} {w.Count} 次")));
        diagnostics?.Report(final);
    }
}
