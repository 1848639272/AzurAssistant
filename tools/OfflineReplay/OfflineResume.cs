#if !UPSTREAM
using System.IO;
using System.Reflection;
using AzurAssistant.CloudGame;
using AzurAssistant.Composition;
using AzurAssistant.Contracts;
using AzurAssistant.Features.Commissions;
using AzurAssistant.Features.Routes;
using AzurAssistant.Runtime;

/// <summary>
/// network-resume: the run supervisor, pause gate and network simulation around upstream's real TaskSequence with
/// stand-in tasks. Simulated disconnects must skip finished items, repeat the interrupted one, resume a route at its
/// point, carry commission claims over and re-enter at most twice. Also checks the page network line parser.
/// </summary>
static class OfflineResume
{
    private sealed class Run
    {
        public readonly List<string> Done = [];
        public readonly HashSet<string> Triggers = [];
        public readonly List<string> Logs = [];
        public CloudGameHost Host = null!;
        public CloudGameComposition Composition = null!;
        public int SeenPriorClaims = -1;

        /// <summary>Records one piece of work; on a trigger (once) simulates a disconnect and waits to be interrupted.</summary>
        public async Task StepAsync(string name, CancellationToken token, bool failIfTriggered = true)
        {
            Done.Add(name);
            if (!Triggers.Remove(name)) return;
            Done[^1] = name + "✗";
            if (Host.Simulator.Start(CloudSimEffect.Disconnect, TimeSpan.Zero) is { } refusal) throw new InvalidOperationException(refusal);
            await Task.Delay(Timeout.Infinite, token);
        }
    }

    private sealed class Step(Run run, string name) : IGameTask
    {
        public string Id => name;
        public string Name => name;
        public async Task<TaskResult> ExecuteAsync(TaskContext context, CancellationToken token)
        {
            await run.StepAsync(name, token);
            return new(true, name + "完成");
        }
    }

    /// <summary>Stand-in 日常委托: claims one portion at a time up to 4 and logs like upstream's CommissionTask.</summary>
    private sealed class Commission(Run run) : IGameTask
    {
        public string Id => "daily-commissions";
        public string Name => "日常委托";
        public async Task<TaskResult> ExecuteAsync(TaskContext context, CancellationToken token)
        {
            var claims = run.Composition.Tolerances.PriorCommissionClaims!(CommissionKind.Daily, null);
            run.SeenPriorClaims = Math.Max(run.SeenPriorClaims, claims);
            while (claims < 4)
            {
                claims++;
                context.Log($"本次消耗 10 体力，剩余体力 50（按领取前 60 计算）；本次已领取 {claims} 份 / 上限 4 份");
                await run.StepAsync($"日常委托#{claims}", token);
            }
            return new(true, $"日常委托完成，已确认领取 {claims} 次");
        }
    }

    /// <summary>Stand-in route: logs every point like upstream's RouteTask.</summary>
    private sealed class Route(Run run, RouteDefinition route) : IGameTask
    {
        public string Id => "route-run";
        public string Name => "运行路线 · " + route.Name;
        public async Task<TaskResult> ExecuteAsync(TaskContext context, CancellationToken token)
        {
            for (var i = 0; i < route.Points.Count; i++)
            {
                context.Log($"路线 {route.Name}：{i + 1}/{route.Points.Count}，{route.Points[i].Name}");
                var key = $"{route.Name}:{route.Points[i].Name}";
                // 「R1:P3~」: the point fails right after a network pause.
                if (run.Triggers.Remove(key + "~"))
                {
                    run.Done.Add(key + "~");
                    run.Host.NetworkPaused = true;
                    _ = Task.Delay(500).ContinueWith(_ => run.Host.NetworkPaused = false);
                    return new(false, "Ctrl后未确认步行/奔跑状态文字；已停止，不盲目再次切换。");
                }
                await run.StepAsync(key, token);
            }
            return new(true, $"路线“{route.Name}”的 {route.Points.Count} 个点位已完成");
        }
    }

    /// <summary>
    /// Stand-in for ExitGameTask, logging 「开始：关闭游戏」 like it. The trigger 「关闭游戏→首页」 returns the page to its
    /// start page meanwhile, as a real 退出游戏 does; that is not a disconnect.
    /// </summary>
    private sealed class Exit(Run run) : IGameTask
    {
        public string Id => "exit-game";
        public string Name => "关闭游戏";
        public async Task<TaskResult> ExecuteAsync(TaskContext context, CancellationToken token)
        {
            context.Log("开始：关闭游戏");
            run.Done.Add("关闭游戏");
            if (run.Triggers.Remove("关闭游戏→首页") && run.Host.Simulator.Start(CloudSimEffect.Disconnect, TimeSpan.Zero) is { } refusal)
                throw new InvalidOperationException(refusal);
            await Task.Delay(1500, token);
            return new(true, "关闭游戏完成：已结束云游戏");
        }
    }

    private sealed class NoInput : IGameInput
    {
        public Task ActivateAsync(CancellationToken token) => Task.CompletedTask;
        public Task ClickAsync(FrameSnapshot observation, ClientPoint point, CancellationToken token) => Task.CompletedTask;
        public void ReleaseAll() { }
    }

    private sealed class NoFrames : IFrameFeed
    {
        public Task<FrameSnapshot> ReadAfterAsync(TimeSpan timestamp, CancellationToken token) => throw new NotSupportedException();
    }

    private sealed class IdleSource : IFrameSource
    {
        public async Task<FrameSnapshot> ReadAsync(CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new OperationCanceledException();
        }
        public void Dispose() { }
    }

    private static readonly RouteMap Map = new("200000", 0, "v1");
    private static RoutePoint Walk(string name) => new(name, 100, 100, Map, 0);
    private static readonly RouteDefinition R1 = new(RouteDefinition.CurrentSchema, "R1", Map, true,
        [new RoutePoint("P1", null, null, Map, TeleportId: "village-star-node"), Walk("P2"), Walk("P3"), Walk("P4")]);
    private static readonly RouteDefinition R2 = new(RouteDefinition.CurrentSchema, "R2", Map, null, [Walk("Q1"), Walk("Q2")]);

    public static async Task<int> RunAsync()
    {
        var failures = 0;
        void Check(bool ok, string what) { if (!ok) failures++; Console.WriteLine($"  {(ok ? "PASS" : "FAIL")} {what}"); }

        Console.WriteLine("== 网页网络数据解析");
        var page = CloudPageNetwork.Parse("延迟：26ms 丢包率：0% 带宽率：0.9MB/s FPS：30");
        Check(page is { LatencyMs: 26, LossPercent: 0, BandwidthMBps: 0.9, Fps: 30 }, $"详细格式：{page}");
        Check(CloudPageNetwork.Parse("延迟: 120 ms") is { LatencyMs: 120, Fps: null }, "只有延迟");
        Check(CloudPageNetwork.Parse("退出游戏 续费") is null, "没有网络数据的文字");

        Console.WriteLine("== 模拟「画面变糊」「降到 720p」在自检页那样的画面上能被识别");
        var sharp = SelfTestLikeFrame();
        var m0 = CloudFrameQuality.Measure(sharp.Pixels, 1920, 1080);
        foreach (var factor in new[] { 3, 4, 6, 8 })
            Console.WriteLine($"    参考：缩小 {factor} 倍再放大 → {CloudFrameQuality.Measure(CloudNetworkSimulator.Soften(sharp, factor).Pixels, 1920, 1080)}");
        var soft = CloudNetworkSimulator.Soften(sharp, CloudNetworkSimulator.BlurFactor);
        var m1 = CloudFrameQuality.Measure(soft.Pixels, 1920, 1080);
        var small = CloudNetworkSimulator.Resize(sharp, 1280, 720);
        var m2 = CloudFrameQuality.Measure(AzurAssistant.Vision.FrameNormalizer.ToReference(small.Pixels, 1280, 720), 1920, 1080);
        Check(m0.Judgeable && m0.Blur < CloudNetworkThresholds.Default.NoticeBlur, "原画面：" + m0);
        Check(m1.Judgeable && m1.Blur >= CloudNetworkThresholds.Default.SevereBlur, "模拟变糊：" + m1);
        Check(m2.Judgeable, "模拟 720p 放大后：" + m2 + "（低分辨率由尺寸判断，模糊度只作参考）");

        failures += await ColdStartAsync(m0, Check);

        Console.WriteLine("== 路线续走的起点");
        Check(CloudRunProgress.RemainingRoute(R1, 3, false, out var s3)?.Points[0].Name == "P3" && s3 == 3, "从第 3 点继续");
        Check(CloudRunProgress.RemainingRoute(R1, 3, true, out var st)?.Points[0].Name == "P1" && st == 1, "退回最近的传送点（第 1 点）");
        Check(CloudRunProgress.RemainingRoute(R2, 2, true, out _) is null, "前面没有传送点时为空");
        Check(CloudRunProgress.RemainingRoute(R1, 3, false)?.AutoPickup == true && CloudRunProgress.RemainingRoute(R2, 2, false)?.AutoPickup is null,
            "剩下的一段保留路线文件的「自动采集」（作者 rc5 按它决定采集和领取奖励）");

        var settings = new AssistantSettings
        {
            GameMode = GameModes.Cloud, EnterGame = true, ClaimMail = true, Shop = true, HomeCenter = true, ClaimBattlePass = true,
            DailyCommissions = true, CustomRoutes = true, ExitGame = true,
            DailyRoutes = new DailyRouteList([new DailyRouteChoice("r1.json", "R1"), new DailyRouteChoice("r2.json", "R2")])
        };

        Console.WriteLine("== 一条龙：家园中枢中断（第 1 次重进），路线 R1 在去第 3 点的路上中断（第 2 次重进），先回到第 2 点；模拟重进后不再走「进入游戏」");
        var a = await DailyAsync(settings, ["家园中枢", "R1:P3"]);
        Check(string.Join(" ", a.Done) == "进入游戏 领取邮件 商城 家园中枢✗ 家园中枢 通行证领取 日常委托#1 日常委托#2 日常委托#3 日常委托#4 R1:P1 R1:P2 R1:P3✗ " +
            "R1:P2 R1:P3 R1:P4 R2:Q1 R2:Q2 关闭游戏", "顺序：" + string.Join(" ", a.Done));
        Check(a.Result.Success && a.Result.Message == "日常一条龙完成", "结果：" + a.Result.Message);

        Console.WriteLine("== 一条龙：日常委托领取 2 份后中断，带上已领取份数；R2 两次中断后超过次数");
        var b = await DailyAsync(settings, ["日常委托#2", "R2:Q1", "R2:Q2"]);
        Check(b.SeenPriorClaims == 2, $"重做的委托从已领取 {b.SeenPriorClaims} 份开始");
        Check(string.Join(" ", b.Done).StartsWith("进入游戏 领取邮件 商城 家园中枢 通行证领取 日常委托#1 日常委托#2✗ 日常委托#3 日常委托#4 R1:P1", StringComparison.Ordinal),
            "顺序：" + string.Join(" ", b.Done));
        Check(!b.Result.Success && b.Result.Message.Contains("已自动重进 2 次后又断开", StringComparison.Ordinal), "结果：" + b.Result.Message);

        Console.WriteLine("== 一条龙：路线 R1 去第 3 点时在网络暂停后不久失败，先回第 2 点再续走；最后「关闭游戏」回到首页不算断开");
        var d = await DailyAsync(settings, ["R1:P3~", "关闭游戏→首页"]);
        Check(string.Join(" ", d.Done) == "进入游戏 领取邮件 商城 家园中枢 通行证领取 日常委托#1 日常委托#2 日常委托#3 日常委托#4 R1:P1 R1:P2 R1:P3~ " +
            "R1:P2 R1:P3 R1:P4 R2:Q1 R2:Q2 关闭游戏", "顺序：" + string.Join(" ", d.Done));
        Check(d.Result.Success && d.Result.Message == "日常一条龙完成", "结果：" + d.Result.Message);

        Console.WriteLine("== 进度：作者「关闭游戏」的开始行；按带宽推测画质");
        var progress = new CloudRunProgress();
        progress.Observe("[关闭游戏] 开始：关闭游戏");
        Check(progress.ExitStarted, "「[关闭游戏] 开始：关闭游戏」算作关闭游戏已开始");
        Check(CloudNetworkMonitor.QualityFromBandwidth(Enumerable.Repeat(0.9, 30)) == "超清", "0.9 MB/s → 超清");
        Check(CloudNetworkMonitor.QualityFromBandwidth(Enumerable.Repeat(1.5, 30)) == "原画", "1.5 MB/s → 原画");
        Check(CloudNetworkMonitor.QualityFromBandwidth(Enumerable.Repeat(0.4, 30)) is null, "0.4 MB/s 不推测（加载画面也会这样）");
        Check(CloudNetworkMonitor.QualityFromBandwidth(Enumerable.Repeat(1.5, 5)) is null, "数据不到 20 个不推测");

        Console.WriteLine("== 单独运行路线：去第 3 点时中断，先回到第 2 点");
        var c = await RouteAsync(settings, R1, ["R1:P3"]);
        Check(string.Join(" ", c.Done) == "R1:P1 R1:P2 R1:P3✗ R1:P2 R1:P3 R1:P4", "顺序：" + string.Join(" ", c.Done));
        Check(c.Result.Success, "结果：" + c.Result.Message);

        Console.WriteLine("== 单独运行路线：续走的一段里再次中断（第二次不能写成「从头开始」）");
        var e = await RouteAsync(settings, R1, ["R1:P3", "R1:P4"]);
        Check(string.Join(" ", e.Done) == "R1:P1 R1:P2 R1:P3✗ R1:P2 R1:P3 R1:P4✗ R1:P3 R1:P4", "顺序：" + string.Join(" ", e.Done));
        Check(e.Result.Success, "结果：" + e.Result.Message);
        lock (e.Run.Logs)
        {
            Check(!e.Run.Logs.Any(l => l.Contains("从头开始", StringComparison.Ordinal)), "日志里没有「从头开始」");
            Check(e.Run.Logs.Any(l => l.Contains("在去第 4 个点的路上中断，先回到第 3 个点", StringComparison.Ordinal)), "第二次写的是「在去第 4 个点的路上中断，先回到第 3 个点」");
        }

        Console.WriteLine("== 单独运行路线：第 3 次断开后停止，模拟的「回到首页」随之结束（之后仍能认出云游戏）");
        var f = await RouteAsync(settings, R1, ["R1:P2", "R1:P3", "R1:P4"]);
        Check(!f.Result.Success && f.Result.Message.Contains("已自动重进 2 次后又断开", StringComparison.Ordinal), "结果：" + f.Result.Message);
        Check(f.Run.Host.Simulator.DisconnectReason is null, "停止后不再显示模拟的断开：" + (f.Run.Host.Simulator.DisconnectReason ?? "无"));

        await OfflineMovementRetry.RunAsync(Check);

        Console.WriteLine(failures == 0 ? "全部通过" : $"{failures} 项失败");
        return failures == 0 ? 0 : 1;
    }

    /// <summary>
    /// Feeds the host real-looking state reports and runs every monitor entry point and a pause gate from a cold start,
    /// which the other checks never reach.
    /// </summary>
    private static async Task<int> ColdStartAsync(CloudFrameMetrics sharp, Action<bool, string> check)
    {
        Console.WriteLine("== 冷启动：游戏画面刚出现时，网络状态栏、判断、截图记录、暂停闸门都不出错");
        var logs = new List<string>();
        var host = new CloudGameHost(Path.GetTempPath(), message => { lock (logs) logs.Add(message); Console.WriteLine("    " + message); });
        const string Line = "延迟：26ms 丢包率：0% 带宽率：0.9MB/s FPS：30";
        bool Try(string what, Action action)
        {
            try { action(); return true; }
            catch (Exception ex)
            {
                var inner = ex is TargetInvocationException { InnerException: { } i } ? i : ex;
                check(false, $"{what}：{inner.GetType().Name}：{inner.Message}");
                return false;
            }
        }
        var network = host.Network;
        if (Try("第一次网页状态报告（游戏中，有网络数据）", () => ReportState(host, Line)))
            check(host.Status.Stage == CloudPageStage.Streaming, "第一次网页状态报告：" + host.Status.Description);
        if (Try("面板网络状态栏", () => _ = network.StatusLine()))
            check(network.StatusLine().Text.Contains("延迟 26ms", StringComparison.Ordinal), "面板网络状态栏：" + network.StatusLine().Text);
        Try("网络判断", () => check(network.Evaluate().Tier == CloudNetworkTier.Good, "网络判断：" + network.Evaluate()));
        Try("一般波动时的额外等待", () => check(network.ExtraSettle() == TimeSpan.Zero, "网络良好时不额外等待"));
        Try("手动游玩时是否测清晰度", () => check(network.WantsFrameMetrics(false), "手动游玩时第一帧测清晰度"));
        Try("记录没测清晰度的画面", () => network.OnFrame(1, 1920, 1080, null));
        Try("记录测过清晰度的画面", () => network.OnFrame(2, 1920, 1080, sharp));
        Try("画面能否交给任务", () => check(network.IsFrameUsable(2) && network.GoodFramesSince(TimeSpan.Zero) >= 1, "1920×1080 清晰画面可以交给任务"));
        if (Try("网页没有网络数据的状态报告", () => ReportState(host, null)))
        {
            // The page line stays valid for PageDataStale (4 s); the prompt shows once it is gone.
            await Task.Delay(network.Thresholds.PageDataStale + TimeSpan.FromMilliseconds(300));
            ReportState(host, null);
            check(network.StatusLine().Text.Contains("详细", StringComparison.Ordinal), "读不到网页网络数据时提示设为「详细」：" + network.StatusLine().Text);
        }

        // A pause gate on the streaming host: 「网络重连中」 pauses, the pause notification fires once, good frames resume.
        network.Thresholds = network.Thresholds with { NotifyPauseAfter = TimeSpan.FromMilliseconds(500), RecoverAfter = TimeSpan.FromSeconds(1) };
        var notified = 0;
        host.NotificationRequested += _ => Interlocked.Increment(ref notified);
        var preview = new CapturePreviewService(() => new IdleSource());
        using var execution = new TaskPauseController();
        host.Simulator.SetActive(true);
        var guard = new CloudNetworkGuard(host, preview, execution, new NoInput(), "离线冷启动");
        try
        {
            host.Simulator.Start(CloudSimEffect.Reconnecting, TimeSpan.FromSeconds(2));
            var held = false;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            long frame = 10;
            while (watch.Elapsed < TimeSpan.FromSeconds(8))
            {
                ReportState(host, Line);
                network.OnFrame(++frame, 1920, 1080, sharp);
                held |= guard.Holding;
                if (held && !guard.Holding && watch.Elapsed > TimeSpan.FromSeconds(2)) break;
                await Task.Delay(200);
            }
            check(held, "「网络重连中」时暂停");
            check(!guard.Holding, $"效果结束后恢复（{watch.Elapsed.TotalSeconds:0.0} 秒）");
            check(notified == 1, $"暂停通知 {notified} 次（应为 1 次）");
        }
        finally
        {
            await guard.DisposeAsync();
            host.Simulator.SetActive(false);
        }
        lock (logs) check(!logs.Any(l => l.Contains("出错", StringComparison.Ordinal)), "日志里没有「出错」");
        return 0;
    }

    /// <summary>One bridge state report (like bridge.js every 500 ms): a 1920×1080 canvas, optionally the page's network line.</summary>
    private static void ReportState(CloudGameHost host, string? net)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            type = "state", hasBuffer = true, visibility = "visible", focus = true, href = "https://azurpromilia.manjuu.com/cloudgame",
            raf = Environment.TickCount64, innerWidth = 1920, innerHeight = 1080, dpr = 1,
            game = new { kind = "canvas", w = 1920, h = 1080, x = 0, y = 0, cw = 1920, ch = 1080, uid = 1 }, net
        });
        using var document = System.Text.Json.JsonDocument.Parse(json);
        typeof(CloudGameHost).GetMethod("OnState", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(host, [document.RootElement]);
    }

    /// <summary>Like assets/cloud/selftest.html with its detail area on: dark grid, random small rectangles, markers (RGBA).</summary>
    private static CloudCapture SelfTestLikeFrame()
    {
        var pixels = new byte[1920 * 1080 * 4];
        void Fill(int x0, int y0, int w, int h, byte r, byte g, byte b)
        {
            for (var y = Math.Max(0, y0); y < Math.Min(1080, y0 + h); y++)
                for (var x = Math.Max(0, x0); x < Math.Min(1920, x0 + w); x++)
                {
                    var i = (y * 1920 + x) * 4;
                    pixels[i] = r; pixels[i + 1] = g; pixels[i + 2] = b; pixels[i + 3] = 255;
                }
        }
        Fill(0, 0, 1920, 1080, 0x20, 0x20, 0x20);
        for (var x = 0; x <= 1920; x += 120) Fill(x, 0, 1, 1030, 0x33, 0x33, 0x33);
        for (var y = 0; y <= 1030; y += 120) Fill(0, y, 1920, 1, 0x33, 0x33, 0x33);
        long seed = 12345;
        double Rnd() { seed = (seed * 1103515245 + 12345) & 0x7fffffff; return seed / (double)0x7fffffff; }
        for (var i = 0; i < 9000; i++)
        {
            var v = (byte)(Rnd() * 255);
            var b = (byte)(Rnd() * 255);
            Fill((int)(Rnd() * 1920), 400 + (int)(Rnd() * 560), 2 + (int)(Rnd() * 14), 2 + (int)(Rnd() * 14), v, (byte)(255 - v), b);
        }
        return new CloudCapture(pixels, false, 1920, 1080, 1, TimeSpan.FromSeconds(1));
    }

    private static (Run Run, CloudGameHost Host, CloudGameComposition Composition, CapturePreviewService Preview) Setup(AssistantSettings settings, string[] triggers)
    {
        var run = new Run();
        foreach (var t in triggers) run.Triggers.Add(t);
        void Log(string message) { lock (run.Logs) run.Logs.Add(message); Console.WriteLine("    " + message); }
        var host = new CloudGameHost(Path.GetTempPath(), Log);
        var preview = new CapturePreviewService(() => new IdleSource());
        var composition = new CloudGameComposition(host, preview, () => settings, Log)
        {
            RouteReaderOverride = choice => choice.File == "r1.json" ? R1 : R2
        };
        run.Host = host;
        run.Composition = composition;
        host.Simulator.SetActive(true);
        return (run, host, composition, preview);
    }

    /// <summary>Upstream's composition shape: 进入游戏, the selected menu items in order, the routes, 关闭游戏 as the tail.</summary>
    private static Func<AssistantSettings, IGameTask> Daily(Run run) => s =>
    {
        var tasks = new List<IGameTask>();
        if (s.EnterGame) tasks.Add(new Step(run, "进入游戏"));
        foreach (var choice in DailyFeatureOrder.Resolve(s.DailyTaskOrder).Where(c => c.Selected(s)))
            tasks.Add(choice.Id == "daily-commissions" ? new Commission(run) : new Step(run, choice.Name));
        if (s.CustomRoutes) foreach (var r in s.DailyRoutes) tasks.Add(new Route(run, r.File == "r1.json" ? R1 : R2));
        var exit = s.ExitGame ? new Exit(run) : null;
        return new TaskSequence(tasks, afterTasks: exit is null ? null : (context, token) => exit.ExecuteAsync(context, token), afterTaskName: exit?.Name);
    };

    private static async Task<(List<string> Done, TaskResult Result, int SeenPriorClaims)> DailyAsync(AssistantSettings settings, string[] triggers)
    {
        var (run, _, composition, preview) = Setup(settings, triggers);
        var create = Daily(run);
        var task = composition.SuperviseDaily(settings, create, route => new Route(run, route));
        var result = await ExecuteAsync(task);
        await preview.StopAsync();
        return (run.Done, result, run.SeenPriorClaims);
    }

    private static async Task<(List<string> Done, TaskResult Result, Run Run)> RouteAsync(AssistantSettings settings, RouteDefinition route, string[] triggers)
    {
        var (run, _, composition, preview) = Setup(settings, triggers);
        var task = composition.SuperviseRoute(route, r => new Route(run, r), Daily(run));
        var result = await ExecuteAsync(task);
        await preview.StopAsync();
        return (run.Done, result, run);
    }

    private static async Task<TaskResult> ExecuteAsync(IGameTask task)
    {
        using var execution = new TaskPauseController();
        var context = new TaskContext(new NoFrames(), new NoInput(), message => Console.WriteLine("    " + message), null, execution).ForTask(task.Name);
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        return await task.ExecuteAsync(context, limit.Token);
    }
}
#endif
