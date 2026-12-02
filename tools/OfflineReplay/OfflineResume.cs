#if !UPSTREAM
using System.IO;
using System.Reflection;
using AzurAssistant.CloudGame;
using AzurAssistant.Contracts;
using AzurAssistant.Runtime;

/// <summary>
/// network-resume: the page network line parser, the network simulation's picture effects on a self-test-like frame
/// and the monitor and pause gate from a cold start.
/// </summary>
static class OfflineResume
{
    private sealed class NoInput : IGameInput
    {
        public Task ActivateAsync(CancellationToken token) => Task.CompletedTask;
        public Task ClickAsync(FrameSnapshot observation, ClientPoint point, CancellationToken token) => Task.CompletedTask;
        public void ReleaseAll() { }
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

        Console.WriteLine("== 按带宽推测画质");
        Check(CloudNetworkMonitor.QualityFromBandwidth(Enumerable.Repeat(0.9, 30)) == "超清", "0.9 MB/s → 超清");
        Check(CloudNetworkMonitor.QualityFromBandwidth(Enumerable.Repeat(1.5, 30)) == "原画", "1.5 MB/s → 原画");
        Check(CloudNetworkMonitor.QualityFromBandwidth(Enumerable.Repeat(0.4, 30)) is null, "0.4 MB/s 不推测（加载画面也会这样）");
        Check(CloudNetworkMonitor.QualityFromBandwidth(Enumerable.Repeat(1.5, 5)) is null, "数据不到 20 个不推测");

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

}
#endif
