using System.Diagnostics;
using AzurAssistant.Contracts;
using AzurAssistant.Runtime;

namespace AzurAssistant.CloudGame;

/// <summary>Network self-test scenes on the offline page, using the network simulation with shortened times.</summary>
internal sealed partial class CloudSelfTest
{
    /// <summary>How the window showed the last notification (Windows notification, tray balloon or the reason it failed).</summary>
    internal Func<string>? NotificationResult { get; init; }

    internal async Task<List<string>> NetworkAsync(CancellationToken token, bool testDesktopNotification = true)
    {
        var results = new List<string>();
        var thresholds = host.Network.Thresholds;
        host.Network.Thresholds = thresholds with
        {
            FluctuatingLatencyFor = TimeSpan.FromSeconds(1), StalledFpsFor = TimeSpan.FromSeconds(1), SevereBlurFor = TimeSpan.FromSeconds(1),
            RecoverAfter = TimeSpan.FromSeconds(1.5), NotifyPauseAfter = TimeSpan.FromMinutes(5), DisconnectAfter = TimeSpan.FromSeconds(5),
            LockSwitchGrace = TimeSpan.Zero
        };
        host.Simulator.SetActive(true);
        try
        {
            results.Add(await PageNetworkAsync(token));
            results.AddRange(await PauseGateAsync(token));
            results.Add(await SupervisorAsync(token));
            results.Add(await SimulationNoClickAsync(token));
            if (testDesktopNotification) results.Add(await NotificationAsync(token));
        }
        finally
        {
            host.Simulator.SetActive(false);
            host.Network.Thresholds = thresholds;
            try
            {
                await host.PostToPageAsync(new { type = "selftest-net", text = "" });
                await host.PostToPageAsync(new { type = "selftest-menu", show = false });
                await host.PostToPageAsync(new { type = "selftest-texture", on = false });
            }
            catch (InvalidOperationException) { }
        }
        return results;
    }

    private async Task<string> PageNetworkAsync(CancellationToken token)
    {
        await host.PostToPageAsync(new { type = "selftest-net", text = "延迟：35ms 丢包率：1% 带宽率：0.9MB/s FPS：30" });
        await host.PostToPageAsync(new { type = "selftest-menu", show = true });
        try
        {
            await WaitUntilAsync(() => host.Network.Page?.LatencyMs == 35 && host.Network.Menu?.Quality == "超清" && host.Network.Menu?.NetworkMode == "详细",
                TimeSpan.FromSeconds(5), "读网页网络数据和菜单", token);
            var page = host.Network.Page!;
            var menu = host.Network.Menu!;
            return $"网页网络数据 PASS（延迟 {page.LatencyMs} ms、丢包 {page.LossPercent}%、带宽 {page.BandwidthMBps} MB/s、{page.Fps} 帧；" +
                $"菜单：画质 {menu.Quality}、网络状态 {menu.NetworkMode}、{menu.FrameRate}）";
        }
        catch (TimeoutException) { return $"网页网络数据 FAIL（读到：{host.Network.Page?.Raw ?? "无"}；菜单：{host.Network.Menu}）"; }
        finally { await host.PostToPageAsync(new { type = "selftest-menu", show = false }); }
    }

    /// <summary>Counts ReleaseAll so the scene can tell that the gate released every key.</summary>
    private sealed class CountingInput(IGameInput inner) : IGameInput
    {
        public int Releases;
        public Task ActivateAsync(CancellationToken token) => inner.ActivateAsync(token);
        public Task ClickAsync(FrameSnapshot observation, ClientPoint point, CancellationToken token) => inner.ClickAsync(observation, point, token);
        public Task ScrollAsync(FrameSnapshot frame, int notches, CancellationToken token) => inner.ScrollAsync(frame, notches, token);
        public void ReleaseAll() { Interlocked.Increment(ref Releases); inner.ReleaseAll(); }
    }

    private async Task<List<string>> PauseGateAsync(CancellationToken token)
    {
        var results = new List<string>();
        await host.PostToPageAsync(new { type = "selftest-texture", on = true });
        var preview = new CapturePreviewService(() => new CloudFrameSource(host));
        preview.Start(TimeSpan.FromMilliseconds(150));
        using var execution = new TaskPauseController();
        var input = new CountingInput(new CloudGameInput(host));
        var guard = new CloudNetworkGuard(host, preview, execution, input, "自检");
        string? handedOver = null;
        guard.DisconnectSuggested += reason => handedOver = reason;
        try
        {
            await WaitUntilAsync(() => preview.Current.State == PreviewState.Live, TimeSpan.FromSeconds(5), "开始取画面", token);
            await Task.Delay(1500, token);
            if (guard.Holding) results.Add($"网络暂停 FAIL（正常画面也暂停了：{host.Network.Evaluate().Reasons}）");
            foreach (var (effect, name) in new[] { (CloudSimEffect.LowRes, "降到 720p"), (CloudSimEffect.Blur, "画面变糊"),
                         (CloudSimEffect.Reconnecting, "网络重连中"), (CloudSimEffect.Freeze, "没有新画面") })
            {
                var generation = execution.Generation;
                var releases = input.Releases;
                host.Simulator.Start(effect, TimeSpan.FromSeconds(3));
                try
                {
                    await WaitUntilAsync(() => guard.Holding, TimeSpan.FromSeconds(4), name + "时暂停", token);
                    var reasons = host.Network.Evaluate().Reasons;
                    var before = execution.Elapsed;
                    await Task.Delay(600, token);
                    var frozen = execution.Elapsed - before < TimeSpan.FromMilliseconds(50);
                    var released = input.Releases > releases;
                    var keepAliveOff = host.NetworkPaused;
                    var watch = Stopwatch.StartNew();
                    await WaitUntilAsync(() => !guard.Holding, TimeSpan.FromSeconds(10), name + "后恢复", token);
                    // The gate lifts the interruption (and the task observes again) a moment after it stops holding.
                    var observedAgain = true;
                    try { await WaitUntilAsync(() => execution.Generation > generation, TimeSpan.FromSeconds(2), name + "后重新观察", token); }
                    catch (TimeoutException) { observedAgain = false; }
                    var ok = frozen && released && keepAliveOff && observedAgain;
                    results.Add($"{name} {(ok ? "PASS" : "FAIL")}（暂停原因：{reasons}；计时停={Yes(frozen)}，松开按键={Yes(released)}，" +
                        $"不按防挂机={Yes(keepAliveOff)}；效果结束 {watch.Elapsed.TotalSeconds:0.0} 秒后恢复，重新观察={Yes(observedAgain)}）");
                }
                catch (TimeoutException ex) { results.Add($"{name} FAIL（{ex.Message}；当前判断：{host.Network.Evaluate()}）"); }
                host.Simulator.ClearEffects();
                await Task.Delay(500, token);
            }

            host.Simulator.Start(CloudSimEffect.Latency, TimeSpan.FromSeconds(5));
            try
            {
                await WaitUntilAsync(() => host.Network.Evaluate().Tier == CloudNetworkTier.Fluctuating, TimeSpan.FromSeconds(4), "延迟变高时判为一般波动", token);
                var extra = host.Network.ExtraSettle();
                var ok = !guard.Holding && extra > TimeSpan.Zero;
                results.Add($"延迟 +{CloudNetworkSimulator.LatencyMs} ms {(ok ? "PASS" : "FAIL")}（一般波动，不暂停={Yes(!guard.Holding)}，每次操作后多等 {extra.TotalMilliseconds:0} ms）");
            }
            catch (TimeoutException ex) { results.Add($"延迟 +{CloudNetworkSimulator.LatencyMs} ms FAIL（{ex.Message}；{host.Network.Evaluate()}）"); }
            host.Simulator.ClearEffects();

            host.Simulator.Start(CloudSimEffect.Reconnecting, TimeSpan.FromSeconds(12));
            try
            {
                await WaitUntilAsync(() => handedOver is not null, TimeSpan.FromSeconds(10), "网络很差超时后交给运行守护", token);
                results.Add($"超时按断开处理 PASS（自检把 90 秒缩短为 5 秒：{handedOver}）");
            }
            catch (TimeoutException ex) { results.Add($"超时按断开处理 FAIL（{ex.Message}）"); }
            host.Simulator.ClearEffects();
            await WaitUntilAsync(() => !guard.Holding, TimeSpan.FromSeconds(8), "结束后恢复", token);
        }
        catch (TimeoutException ex) { results.Add($"网络暂停 FAIL（{ex.Message}）"); }
        finally
        {
            host.Simulator.ClearEffects();
            await guard.DisposeAsync();
            await preview.StopAsync();
        }
        return results;
    }

    private static string Yes(bool value) => value ? "是" : "否";

    // Run supervisor with stand-in tasks

    private sealed class StandIn(string name, List<string> done, HashSet<string> triggers, CloudGameHost host) : IGameTask
    {
        public string Id => name;
        public string Name => name;
        public async Task<TaskResult> ExecuteAsync(TaskContext context, CancellationToken token)
        {
            done.Add(name);
            if (triggers.Remove(name))
            {
                done[^1] = name + "✗";
                host.Simulator.Start(CloudSimEffect.Disconnect, TimeSpan.Zero);
                await Task.Delay(Timeout.Infinite, token);
            }
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(300), token);
            return new(true, name + "完成");
        }
    }

    private async Task<string> SupervisorAsync(CancellationToken token)
    {
        var settings = new AssistantSettings { GameMode = GameModes.Cloud, EnterGame = true, ClaimMail = true, HomeCenter = true };
        var preview = new CapturePreviewService(() => new CloudFrameSource(host));
        var composition = new CloudGameComposition(host, preview, () => settings, log);
        var done = new List<string>();
        var triggers = new HashSet<string> { "家园中枢" };
        IGameTask Daily(AssistantSettings s)
        {
            var tasks = new List<IGameTask>();
            if (s.EnterGame) tasks.Add(new StandIn("进入游戏", done, triggers, host));
            foreach (var choice in Composition.DailyFeatureOrder.Resolve(s.DailyTaskOrder).Where(c => c.Selected(s)))
                tasks.Add(new StandIn(choice.Name, done, triggers, host));
            return new TaskSequence(tasks);
        }
        var task = composition.SuperviseDaily(settings, Daily, _ => throw new InvalidOperationException("自检没有路线"));
        using var execution = new TaskPauseController();
        var context = new TaskContext(preview, new CloudGameInput(host), log, null, execution).ForTask(task.Name);
        preview.Start();
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(TimeSpan.FromSeconds(60));
            var result = await task.ExecuteAsync(context, limit.Token);
            var order = string.Join(" ", done);
            var ok = result.Success && order == "进入游戏 领取邮件 家园中枢✗ 家园中枢";
            return $"断开后自动重进 {(ok ? "PASS" : "FAIL")}（模拟断开、模拟重进，不点网页按钮；顺序：{order}；结果：{result.Message}）";
        }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or TimeoutException)
        { return $"断开后自动重进 FAIL（{ex.Message}；已执行：{string.Join(" ", done)}）"; }
        finally
        {
            host.Simulator.ClearEffects();
            await preview.StopAsync();
        }
    }

    private async Task<string> SimulationNoClickAsync(CancellationToken token)
    {
        host.EnterNetworkGuard();
        try
        {
            host.Simulator.Start(CloudSimEffect.Disconnect, TimeSpan.Zero);
            await WaitUntilAsync(() => !host.IsStreaming, TimeSpan.FromSeconds(2), "模拟断开", token);
            await new CloudGameLauncher(host, () => 0, log).RunAsync(token);
            return "模拟中不点网页 FAIL（启动器没有拒绝）";
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("【模拟】", StringComparison.Ordinal))
        { return "模拟中不点网页 PASS（启动器在点击前拒绝：网络模拟开启时不点「开始游戏」）"; }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException) { return $"模拟中不点网页 FAIL（{ex.Message}）"; }
        finally
        {
            host.Simulator.ClearEffects();
            host.ExitNetworkGuard();
        }
    }

    private async Task<string> NotificationAsync(CancellationToken token)
    {
        host.Notify("【自检】通知测试", "看到这条通知并听到提示音，说明 Windows 通知正常。", CloudNotifyKind.Info);
        await Task.Delay(1500, token);
        var how = NotificationResult?.Invoke() ?? "未接入";
        var ok = how is "Windows 通知" or "托盘气泡";
        return $"通知 {(ok ? "PASS" : "FAIL")}（{how}；请确认右下角出现「【自检】通知测试」并听到提示音）";
    }
}
