using System.Diagnostics;
using System.Text.Json;

namespace AzurAssistant.CloudGame;

/// <summary>
/// 「关闭游戏」 in cloud mode: ends the session the way a player does (floating ball → 「退出游戏」 → 「确认」) and logs the
/// remaining time. If the buttons cannot be found the page is reloaded, which cuts the stream.
/// </summary>
internal sealed class CloudGameCloser(CloudGameHost host, Action<string> log, Func<Task>? forceDisconnect = null)
{
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(400);
    private readonly Action<string> _log = CloudLog.WithPrefix(log);
    private readonly CloudPageDriver _page = new(host, log);
    private long _endedRun = -1;

    /// <summary>Run counter set by the composition; lets the 一条龙 completion know whether this run already ended the game.</summary>
    internal long CurrentRun { get; set; }
    internal bool EndedCurrentRun => _endedRun == CurrentRun;
    /// <summary>The game was entered again after an automatic re-entry; a later failure may end it again.</summary>
    internal void ForgetEnded() => _endedRun = -1;

    public const string DoneMessage = "关闭游戏完成：已结束云游戏";

    public async Task EndAsync(string why, CancellationToken token)
    {
        _log($"结束云游戏：开始（{why}）");
        if (!host.IsInitialized) throw new InvalidOperationException("云游戏面板尚未就绪，无法结束云游戏。");
        if (!host.IsStreaming && host.Status.Stage != CloudPageStage.Reconnecting)
        {
            _log($"结束云游戏：云游戏未在运行（{host.Status.Description}），无需结束");
            _endedRun = CurrentRun;
            return;
        }
        if (!host.AutomationMode) await host.SetAutomationModeAsync(true);
        string? failure = null;
        try { failure = await EndThroughPanelAsync(token); }
        catch (InvalidOperationException ex) { failure = ex.Message; }
        if (failure is null)
        {
            _endedRun = CurrentRun;
            host.ClearExpectedStreamEnd();
            await LogBalanceAfterAsync(token);
            return;
        }
        await CloudPageSnapshot.SaveAsync(host, "结束云游戏失败：" + failure);
        // Fallback: reloading the page cuts the stream; the server may keep counting until it notices the missing client.
        host.ExpectStreamEnd("强制断开云游戏", TimeSpan.FromSeconds(60));
        await (forceDisconnect ?? host.NavigateCloudAsync)();
        var watch = Stopwatch.StartNew();
        while (host.IsStreaming && watch.Elapsed < TimeSpan.FromSeconds(20)) await Task.Delay(Poll, token);
        host.ClearExpectedStreamEnd();
        var message = $"未能通过「退出游戏」正常结束云游戏（{failure}），已重新加载网页强制断开串流。" +
            "服务器可能要几分钟后才停止计时，请在右侧面板确认已回到首页。";
        _log(message);
        host.RaiseNotice(message, error: true);
        _endedRun = CurrentRun;
        throw new InvalidOperationException(message);
    }

    /// <summary>Returns null on success, otherwise why the panel route failed.</summary>
    private async Task<string?> EndThroughPanelAsync(CancellationToken token)
    {
        var watch = Stopwatch.StartNew();
        var ballClicks = 0;
        var entryClicks = 0;
        var confirmClicks = 0;
        var panelLogged = false;
        while (watch.Elapsed < TimeSpan.FromSeconds(45))
        {
            token.ThrowIfCancellationRequested();
            var scan = await _page.ScanAsync();
            if (_page.IsShop(scan)) return "网页跳到了商城页面";
            if (_page.HasExitDialog(scan))
            {
                if (_page.FindExitConfirm(scan) is { } confirm)
                {
                    if (confirmClicks >= 3) return "已点击「确认」3 次，退出确认框仍在";
                    host.ExpectStreamEnd("结束云游戏", TimeSpan.FromSeconds(60));
                    if (await _page.ClickAsync(confirm, token))
                    {
                        confirmClicks++;
                        if (await WaitForStartPageAsync(token)) return null;
                    }
                }
            }
            else if (_page.FindExitEntry(scan) is { } entry)
            {
                if (!panelLogged) { panelLogged = true; await LogPanelAsync(); }
                if (entryClicks++ >= 3) return "已点击「退出游戏」3 次，没有出现退出确认框";
                await _page.ClickAsync(entry, token);
                // On a lagging stream the confirmation can take longer than the pause between clicks.
                await Task.Delay(TimeSpan.FromSeconds(2), token);
            }
            else if (_page.FindFloatingBall(scan) is { } ball)
            {
                if (ballClicks++ >= 4) return "已点击悬浮球 4 次，没有出现「退出游戏」";
                await ClickBallAsync(ball, token);
            }
            else if (!host.IsStreaming && _page.FindStart(scan) is not null)
                return null; // the session ended by itself meanwhile
            else if (watch.Elapsed > TimeSpan.FromSeconds(15))
                return $"找不到悬浮球（{scan.Describe()}）";
            await Task.Delay(Poll * 2, token);
        }
        return "45 秒内没有完成退出";
    }

    /// <summary>The floating ball is docked half outside the window and slides into view on hover, so hover and look again.</summary>
    private async Task ClickBallAsync(CloudPageTarget ball, CancellationToken token)
    {
        var (x, y) = ball.Centre;
        await host.MouseAsync("mouseMoved", x, y);
        await Task.Delay(500, token);
        var moved = _page.FindFloatingBall(await _page.ScanAsync()) ?? ball;
        await _page.ClickAsync(moved, token);
    }

    /// <summary>After 确认 the page ends the stream and goes back to its start page.</summary>
    private async Task<bool> WaitForStartPageAsync(CancellationToken token)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(30))
        {
            await Task.Delay(Poll, token);
            if (host.IsStreaming || host.Viewport is not null) continue;
            CloudPageScan scan;
            try { scan = await _page.ScanAsync(); }
            catch (InvalidOperationException) { continue; }
            if (_page.FindStart(scan) is not null || _page.Classify(scan) is CloudStartPage.Ready or CloudStartPage.Loading or CloudStartPage.DailyReward)
            {
                _log($"结束云游戏：已退出，网页回到首页（用时 {watch.Elapsed.TotalSeconds:0} 秒）");
                return true;
            }
        }
        _log($"结束云游戏：点击「确认」后 30 秒内没有回到首页（{host.Status.Description}）");
        return false;
    }

    /// <summary>The floating panel shows the remaining time; write it down before ending (for the billing check).</summary>
    private async Task LogPanelAsync()
    {
        var exit = JsonSerializer.Serialize(host.PageTexts.ExitEntryText);
        var expression = $$"""
            (() => {
              const exit = {{exit}};
              const b = Array.from(document.querySelectorAll('button')).find(x => (x.innerText || '').replace(/\s+/g, '') === exit);
              if (!b) return '';
              let n = b;
              for (let i = 0; i < 8 && n.parentElement; i++) {
                n = n.parentElement;
                const t = (n.innerText || '');
                if (t.includes('剩余') || t.includes('时长')) break;
              }
              return (n.innerText || '').replace(/\s+/g, ' ').trim().slice(0, 400);
            })()
            """;
        try
        {
            var value = await host.EvaluateAsync(expression);
            var text = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            _log($"结束云游戏：悬浮球面板内容（结束前的时长记录）：{(string.IsNullOrWhiteSpace(text) ? "（读不到）" : text)}");
        }
        catch (InvalidOperationException ex) { _log($"结束云游戏：读取面板内容失败：{ex.Message}"); }
        if (host.TimeBalance is { } balance) _log($"结束云游戏：结束前网页记录的剩余时长 {balance.Describe()}");
    }

    /// <summary>The start page asks its server for the balance again; log it once it arrives (up to 15 s).</summary>
    private async Task LogBalanceAfterAsync(CancellationToken token)
    {
        var before = host.TimeBalance;
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(15))
        {
            if (host.TimeBalance is { } now && !ReferenceEquals(now, before))
            {
                _log($"结束云游戏：结束后网页记录的剩余时长 {now.Describe()}");
                return;
            }
            await Task.Delay(Poll, token);
        }
        _log("结束云游戏：结束后网页没有重新取剩余时长（可以刷新网页后查看）");
    }
}
