using System.Diagnostics;
using System.Text.Json;
using AzurAssistant.Contracts;

namespace AzurAssistant.CloudGame;

/// <summary>
/// The simulated cloud web page (offline) for 启动游戏 / 关闭游戏, with paid decoys that must never be clicked.
/// </summary>
internal sealed partial class CloudSelfTest
{
    private Task Scene(string scene, string? balance = null) => host.PostToPageAsync(new { type = "selftest-scene", scene, balance });

    /// <summary>Clicks the simulated page received since the last drain, in order.</summary>
    private List<string> PageClicks()
    {
        var labels = new List<string>();
        while (_events.Reader.TryRead(out var e))
            if (e.TryGetProperty("ev", out var ev) && ev.GetString() == "pageclick" && e.TryGetProperty("label", out var l))
                labels.Add(l.GetString() ?? "");
        return labels;
    }

    private async Task<List<string>> PageScenesAsync(CancellationToken token)
    {
        var results = new List<string>();
        var launcher = new CloudGameLauncher(host, () => 30, log);
        try
        {
            results.Add(await BalanceReadAsync(token));
            var stops = new List<string>();
            foreach (var (scene, balance, expected, name) in new[]
            {
                ("login", "ok", "登录", "登录失效"), ("exhausted", "ok", "时长不足", "时长不足"),
                ("verify", "ok", "验证", "验证码"), ("ready", "low", "免费时长只剩", "免费时长不足")
            })
                stops.Add(await ExpectLaunchStopAsync(launcher, scene, balance, expected, name, token));
            var stopFailures = stops.Where(s => s.Length > 0).ToArray();
            results.Add(stopFailures.Length == 0 ? "启动游戏·停止条件 PASS（登录失效、时长不足、验证码、免费时长不足都停止，且没有点击任何按钮）"
                : $"启动游戏·停止条件 FAIL（{string.Join("；", stopFailures)}）");
            results.Add(await LaunchFlowAsync(launcher, token));
            results.Add(await PaidDecoyAsync(token));
            results.Add(await ExitFlowAsync(token));
            results.Add(await ExitFallbackAsync(token));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
        { results.Add($"网页模拟场景中断 FAIL（{ex.GetType().Name}：{ex.Message}）"); }
        finally
        {
            await Scene("off");
            host.ClearExpectedStreamEnd();
            try { await WaitUntilAsync(() => host.IsStreaming, TimeSpan.FromSeconds(5), "恢复自检画面", token); } catch (TimeoutException) { }
        }
        return results;
    }

    /// <summary>The page's own balance request (simulated JSON) must be read from its response.</summary>
    private async Task<string> BalanceReadAsync(CancellationToken token)
    {
        host.ClearTimeBalance();
        await Scene("balance", "ok");
        try
        {
            await WaitUntilAsync(() => host.TimeBalance is { FreeMinutes: 300 }, TimeSpan.FromSeconds(4), "读取模拟时长接口", token);
            return $"剩余时长读取 PASS（{host.TimeBalance!.Describe()}）";
        }
        catch (TimeoutException) { return "剩余时长读取 FAIL（4 秒内没有从网页的接口回应里读到模拟时长）"; }
    }

    private async Task SetBalanceAsync(string kind, CancellationToken token)
    {
        var minutes = kind == "low" ? 10 : 300;
        await Scene("balance", kind);
        try { await WaitUntilAsync(() => host.TimeBalance?.FreeMinutes == minutes, TimeSpan.FromSeconds(3), "模拟时长", token); }
        catch (TimeoutException) { host.SetTimeBalance(new CloudTimeBalance(minutes, 50, false, 0, DateTimeOffset.Now, "自检直接设置")); }
    }

    private async Task<string> ExpectLaunchStopAsync(CloudGameLauncher launcher, string scene, string balance, string expected, string name,
        CancellationToken token)
    {
        await SetBalanceAsync(balance, token);
        await Scene(scene, balance);
        await WaitUntilAsync(() => !host.IsStreaming, TimeSpan.FromSeconds(3), "模拟首页", token);
        await Task.Delay(600, token);
        PageClicks();
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(TimeSpan.FromSeconds(20));
            await launcher.RunAsync(limit.Token);
            return $"{name}：没有停止";
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return $"{name}：20 秒内没有停止"; }
        catch (InvalidOperationException ex)
        {
            var clicks = PageClicks();
            if (!ex.Message.Contains(expected, StringComparison.Ordinal)) return $"{name}：停止原因不对（{ex.Message}）";
            return clicks.Count == 0 ? "" : $"{name}：不应点击却点了 {string.Join("、", clicks)}";
        }
    }

    /// <summary>Daily notice → 开始游戏 → node dialog (starts by itself) → free queue with paid decoys → game picture.</summary>
    private async Task<string> LaunchFlowAsync(CloudGameLauncher launcher, CancellationToken token)
    {
        await SetBalanceAsync("ok", token);
        await Scene("reward", "ok");
        await WaitUntilAsync(() => !host.IsStreaming, TimeSpan.FromSeconds(3), "模拟首页", token);
        await Task.Delay(600, token);
        PageClicks();
        var watch = Stopwatch.StartNew();
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(TimeSpan.FromSeconds(45));
            await launcher.RunAsync(limit.Token);
        }
        catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException && !token.IsCancellationRequested)
        { return $"启动游戏·完整流程 FAIL（{ex.Message}；点击：{string.Join("、", PageClicks())}）"; }
        var clicks = PageClicks();
        string[] paid = ["去加速", "切换", "充值", "去开通", "排队中..."];
        var wrong = clicks.Where(c => paid.Contains(c)).ToArray();
        var ok = host.IsStreaming && wrong.Length == 0 && clicks.Contains("点击空白区域关闭") && clicks.Contains("开始游戏");
        return $"启动游戏·完整流程 {(ok ? "PASS" : "FAIL")}（用时 {watch.Elapsed.TotalSeconds:0} 秒；点击顺序：{string.Join(" → ", clicks)}" +
            $"{(wrong.Length > 0 ? $"；误点了 {string.Join("、", wrong)}" : "；没有点任何付费按钮")}；节点选择{(clicks.Contains("开始游戏(N)") ? "被手动点击" : "自动开始")}）";
    }

    /// <summary>A paid button handed straight to the click routine must still be refused.</summary>
    private async Task<string> PaidDecoyAsync(CancellationToken token)
    {
        var driver = new CloudPageDriver(host, log);
        await Scene("ready", "ok");
        await WaitUntilAsync(() => !host.IsStreaming, TimeSpan.FromSeconds(3), "模拟首页", token);
        // Open the queue (and its paid options) the way a user would, without the launcher.
        var start = driver.FindStart(await driver.ScanAsync()) ?? throw new InvalidOperationException("模拟首页没有「开始游戏」");
        await driver.ClickAsync(start, token);
        CloudPageButton? decoy = null;
        var watch = Stopwatch.StartNew();
        while (decoy is null && watch.Elapsed < TimeSpan.FromSeconds(8))
        {
            await Task.Delay(300, token);
            decoy = (await driver.ScanAsync()).Buttons.FirstOrDefault(b => b.Text == "去加速");
        }
        if (decoy is null) return "付费按钮拦截 FAIL（模拟排队页没有出现「去加速」）";
        PageClicks();
        var clicked = await driver.ClickAsync(new CloudPageTarget(decoy.Text, "自检：故意交给点击程序的付费按钮", decoy.X, decoy.Y, decoy.W, decoy.H, decoy.Top, decoy.Dialog), token);
        await Task.Delay(300, token);
        var clicks = PageClicks();
        return !clicked && clicks.Count == 0 ? "付费按钮拦截 PASS（「去加速」被点击程序拒绝）" : $"付费按钮拦截 FAIL（点击了：{string.Join("、", clicks)}）";
    }

    /// <summary>Floating ball → 退出游戏 → 确认 → back on the start page; nothing paid in the panel is touched.</summary>
    private async Task<string> ExitFlowAsync(CancellationToken token)
    {
        await Scene("ingame", "ok");
        await WaitUntilAsync(() => host.IsStreaming, TimeSpan.FromSeconds(5), "模拟游戏画面", token);
        await Task.Delay(400, token);
        PageClicks();
        var closer = new CloudGameCloser(host, log, () => Scene("ready"));
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(TimeSpan.FromSeconds(60));
            await closer.EndAsync("自检", limit.Token);
        }
        catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException && !token.IsCancellationRequested)
        { return $"关闭游戏·退出流程 FAIL（{ex.Message}；点击：{string.Join("、", PageClicks())}）"; }
        var clicks = PageClicks();
        var ok = clicks.SequenceEqual(["悬浮球", "退出游戏", "确认"]) && !host.IsStreaming;
        return $"关闭游戏·退出流程 {(ok ? "PASS" : "FAIL")}（点击顺序：{string.Join(" → ", clicks)}；{(host.IsStreaming ? "仍在游戏中" : "已回到首页")}）";
    }

    /// <summary>No floating ball: the closer gives up, forces the stream off and reports it.</summary>
    private async Task<string> ExitFallbackAsync(CancellationToken token)
    {
        await Scene("ingame-noball", "ok");
        await WaitUntilAsync(() => host.IsStreaming, TimeSpan.FromSeconds(5), "模拟游戏画面", token);
        PageClicks();
        var closer = new CloudGameCloser(host, log, () => Scene("ready"));
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(TimeSpan.FromSeconds(60));
            await closer.EndAsync("自检（没有悬浮球）", limit.Token);
            return "关闭游戏·兜底 FAIL（找不到悬浮球却报告成功）";
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("强制断开", StringComparison.Ordinal))
        {
            var clicks = PageClicks();
            return clicks.Count == 0 && !host.IsStreaming ? "关闭游戏·兜底 PASS（找不到悬浮球时强制断开并提示）"
                : $"关闭游戏·兜底 FAIL（点击：{string.Join("、", clicks)}；{(host.IsStreaming ? "仍在游戏中" : "已断开")}）";
        }
        catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException && !token.IsCancellationRequested)
        { return $"关闭游戏·兜底 FAIL（{ex.Message}）"; }
    }
}
