using System.Diagnostics;
using AzurAssistant.Contracts;
using AzurAssistant.Features.StartJourney;
using AzurAssistant.Runtime;

namespace AzurAssistant.CloudGame;

/// <summary>
/// Cloud replacement for <c>JourneyRestartConnection</c>: after the game's own restart the browser window stays the same,
/// so this waits for the stream to come back, with one more 「开始游戏」 if the page went back to its start page.
/// </summary>
internal sealed class CloudJourneyReconnect(CloudGameHost host, CapturePreviewService preview, CloudGameLauncher launcher, Action<string> log)
{
    private readonly Action<string> _log = CloudLog.WithPrefix(log);

    public async Task<FrameSnapshot> ReconnectAsync(FrameSnapshot previous, TaskContext context, CancellationToken token)
    {
        context.Input.ReleaseAll();
        var limit = StartJourneyTask.RestartTimeout;
        host.ExpectStreamEnd("游戏重启", limit + TimeSpan.FromSeconds(30));
        await preview.StopAsync();
        var startUid = host.Viewport?.Uid;
        var watch = Stopwatch.StartNew();
        TimeSpan? goneSince = null;
        var relaunched = false;
        try
        {
            while (true)
            {
                await context.Execution.WaitAsync(token);
                var elapsed = watch.Elapsed;
                if (host.IsStreaming)
                {
                    var newElement = host.Viewport?.Uid != startUid;
                    if (goneSince is not null || newElement)
                    {
                        _log($"进入游戏：游戏重启后画面已恢复（{(newElement ? "新的串流画面" : "同一串流")}，用时 {elapsed.TotalSeconds:0} 秒）");
                        break;
                    }
                    // The game restarted inside the same stream (the picture never went away): observe it again.
                    if (elapsed > TimeSpan.FromSeconds(10))
                    {
                        _log("进入游戏：游戏重启期间串流一直保持，继续观察画面");
                        break;
                    }
                }
                else goneSince ??= elapsed;
                if (!host.IsStreaming && !relaunched && goneSince is { } gone && elapsed - gone > TimeSpan.FromSeconds(8)
                    && host.Status.Stage == CloudPageStage.NotInGame)
                {
                    relaunched = true;
                    _log("进入游戏：游戏重启后网页回到了首页，再点一次「开始游戏」");
                    host.ClearExpectedStreamEnd();
                    await launcher.RunAsync(token);
                    continue;
                }
                if (elapsed > limit)
                    throw new InvalidOperationException($"游戏重启后 {limit.TotalMinutes:0} 分钟内云游戏画面没有恢复（{host.Status.Description}），请在右侧面板查看。");
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(250), token);
            }
        }
        finally { host.ClearExpectedStreamEnd(); }
        await context.Input.PrepareForObservationAsync(token);
        if (!preview.Start()) throw new InputUnavailableException("游戏重启后未能重新开始捕获。");
        return await context.Frames.ReadAfterAsync(previous.SystemTimestamp, token);
    }
}
