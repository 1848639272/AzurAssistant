using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;
using AzurAssistant.Contracts;

namespace AzurAssistant.CloudGame;

/// <summary>Window hooks for the display-state checks: switch the layout, and whether the task shield is up.</summary>
internal sealed record CloudSelfTestLayout(Func<string, Task> SetLayoutAsync, Func<bool> IsShieldBlocking, Func<string> CurrentLayout);

/// <summary>Offline check of the whole cloud pipeline on assets/cloud/selftest.html; never touches the cloud game.</summary>
internal sealed partial class CloudSelfTest(CloudGameHost host, Action<string> log, Func<bool> isWindowCovered, Action<string?> prompt,
    CloudSelfTestLayout? layout = null)
{
    private static readonly (string Name, int X, int Y, byte R, byte G, byte B)[] Markers =
    [
        ("左上红", 120, 120, 255, 0, 0), ("右上绿", 1800, 120, 0, 255, 0), ("左下蓝", 120, 960, 0, 0, 255),
        ("右下黄", 1800, 960, 255, 255, 0), ("中心品红", 960, 540, 255, 0, 255)
    ];
    private readonly Channel<JsonElement> _events = Channel.CreateUnbounded<JsonElement>();
    private int _blurCount;
    private int _layerBlurs;

    public async Task<string> RunAsync(CancellationToken token, bool routeInputOnly = false)
    {
        var results = new List<string>();
        void Event(JsonElement e)
        {
            if (e.TryGetProperty("ev", out var ev) && ev.GetString() == "blur") Interlocked.Increment(ref _blurCount);
            if (e.TryGetProperty("ev", out var lb) && lb.GetString() == "layerblur") Interlocked.Increment(ref _layerBlurs);
            _events.Writer.TryWrite(e);
        }
        host.SelfTestEvent += Event;
        host.IsSelfTestActive = true;
        try
        {
            await host.SetAutomationModeAsync(true);
            Log("开始：打开离线自检页（不连接云游戏，不消耗游戏时长）");
            await host.NavigateSelfTestAsync();
            // Wait for the self-test document itself; a running game page still reports a canvas until it is replaced.
            await WaitUntilAsync(() => host.LoadedUrl?.StartsWith(CloudGameOptions.SelfTestUrl, StringComparison.OrdinalIgnoreCase) == true
                && host.IsStreaming && host.Viewport?.Kind == "canvas", TimeSpan.FromSeconds(20), "自检页加载", token);
            await WaitUntilAsync(() => !host.IsScaleSettling, TimeSpan.FromSeconds(5), "等待画面缩放稳定", token);
            var status = host.Status;
            Log($"自检页已加载：视口 {status.InnerWidth:0}×{status.InnerHeight:0}，像素比 {status.DevicePixelRatio:0.##}，" +
                $"游戏元素 {host.Viewport!.Width}×{host.Viewport.Height}，网页区域 {host.Viewport.CssWidth:0.#}×{host.Viewport.CssHeight:0.#}");
            var source = new CloudFrameSource(host);
            if (routeInputOnly)
            {
                var routeInput = new CloudGameInput(host);
                results.Add(await KeyHoldAsync(source, routeInput, token));
                results.AddRange(await RouteActionsAsync(source, routeInput, token));
                results.Add(await WheelAsync(source, routeInput, token));
                results.Add(await StepAsync(source, routeInput, token));
            }
            else
            {
                results.Add(await AlignmentAsync(source, token));
                results.Add(await CaptureRateAsync(source, token));
                var input = new CloudGameInput(host);
                results.Add(await ClickAsync(source, input, token));
                results.Add(await KeysAsync(source, input, token));
                results.Add(await KeyHoldAsync(source, input, token));
                results.AddRange(await RouteActionsAsync(source, input, token));
                results.Add(await MovementAsync(token));
                results.Add(await WheelAsync(source, input, token));
                results.Add(_blurCount == 0 && host.Status.PageFocused ? "焦点仿真 PASS" : $"焦点仿真 FAIL（失焦 {_blurCount} 次，页面焦点={host.Status.PageFocused}）");
                if (layout is not null)
                {
                    results.Add(layout.IsShieldBlocking() ? "任务遮罩 PASS（自检期间已盖住画面）" : "任务遮罩 FAIL（自检期间没有出现）");
                    results.Add(await ScaleGuardAsync(source, input, token));
                    results.Add(await LayoutClicksAsync(source, input, token));
                }
                results.AddRange(await CoexistAsync(source, input, token));
                results.AddRange(await NavigationAsync(source, input, token));
                results.Add(await DragAsync(source, input, token));
                results.Add(await StreamSwitchAsync(token));
                results.Add(await CoveredAsync(source, token));
                // Network pause, re-entry, simulation and notification (CloudSelfTest.Network.cs).
                results.AddRange(await NetworkAsync(token));
                results.AddRange(await PageScenesAsync(token));
                results.Add(await DisconnectDetectionAsync(token));
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { results.Add("自检已取消"); }
        catch (Exception ex) { results.Add($"自检中断：{ex.Message}"); }
        finally
        {
            host.SelfTestEvent -= Event;
            prompt(null);
            try { await host.PostToPageAsync(new { type = "selftest-hide" }); } catch (InvalidOperationException) { }
            try { await host.PostToPageAsync(new { type = "selftest-scene", scene = "off" }); } catch (InvalidOperationException) { }
            try { await host.PostToPageAsync(new { type = "selftest-stream", w = 1920, h = 1080, ms = 0 }); } catch (InvalidOperationException) { }
            host.ClearTimeBalance();
            host.ClearExpectedStreamEnd();
            host.ClearFatal();
            host.IsSelfTestActive = false;
            try { await host.SetAutomationModeAsync(false); } catch (InvalidOperationException) { }
            try { await host.NavigateCloudAsync(); } catch (InvalidOperationException) { }
        }
        var summary = CloudLog.SelfTestPrefix + "汇总：" + string.Join(" / ", results);
        log(summary);
        return summary;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout, string what, CancellationToken token)
    {
        var started = Stopwatch.GetTimestamp();
        while (!condition())
        {
            if (Stopwatch.GetElapsedTime(started) > timeout) throw new TimeoutException($"{what}超时（{timeout.TotalSeconds:0} 秒）");
            await Task.Delay(100, token);
        }
    }

    private static (byte B, byte G, byte R) Pixel(FrameSnapshot frame, int x, int y)
    {
        var i = (y * frame.Width + x) * 4;
        var p = frame.Pixels.Span;
        return (p[i], p[i + 1], p[i + 2]);
    }

    private static bool Near((byte B, byte G, byte R) p, byte r, byte g, byte b) =>
        Math.Abs(p.R - r) <= 48 && Math.Abs(p.G - g) <= 48 && Math.Abs(p.B - b) <= 48;

    private async Task<string> AlignmentAsync(CloudFrameSource source, CancellationToken token)
    {
        var frame = await source.ReadAsync(token);
        var worst = 0.0;
        var failures = new List<string>();
        foreach (var (name, cx, cy, r, g, b) in Markers)
        {
            if (!Near(Pixel(frame, cx, cy), r, g, b)) { failures.Add($"{name}中心颜色不符"); worst = double.PositiveInfinity; continue; }
            // Walk to the square's edges; the square spans [c-12, c+11] in reference pixels.
            int left = cx, right = cx, top = cy, bottom = cy;
            while (left > 0 && Near(Pixel(frame, left - 1, cy), r, g, b)) left--;
            while (right < frame.Width - 1 && Near(Pixel(frame, right + 1, cy), r, g, b)) right++;
            while (top > 0 && Near(Pixel(frame, cx, top - 1), r, g, b)) top--;
            while (bottom < frame.Height - 1 && Near(Pixel(frame, cx, bottom + 1), r, g, b)) bottom++;
            var error = Math.Max(Math.Abs((left + right) / 2.0 - (cx - 0.5)), Math.Abs((top + bottom) / 2.0 - (cy - 0.5)));
            worst = Math.Max(worst, error);
            if (error > 1.5) failures.Add($"{name}偏移 {error:0.#}px");
        }
        var native = host.LastCaptureSize is { } s && (s.Width != frame.Width || s.Height != frame.Height) ? $"，码流 {s.Width}×{s.Height} 已缩放" : "";
        return failures.Count == 0 ? $"截图对齐 PASS（最大误差 {worst:0.#}px{native}）" : $"截图对齐 FAIL（{string.Join("，", failures)}{native}）";
    }

    private static async Task<string> CaptureRateAsync(CloudFrameSource source, CancellationToken token)
    {
        var watch = Stopwatch.StartNew();
        const int count = 10;
        for (var i = 0; i < count; i++) await source.ReadAsync(token);
        var perFrame = watch.Elapsed.TotalMilliseconds / count;
        return $"截图速度 {perFrame:0} ms/帧（约 {1000 / perFrame:0.#} fps 上限）";
    }

    private async Task<JsonElement?> NextEventAsync(string kind, TimeSpan timeout, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        try
        {
            while (true)
            {
                var e = await _events.Reader.ReadAsync(deadline.Token);
                if (e.TryGetProperty("ev", out var ev) && ev.GetString() == kind) return e;
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
    }

    private void Drain() { while (_events.Reader.TryRead(out _)) { } }

    private async Task<string> CoveredAsync(CloudFrameSource source, CancellationToken token)
    {
        prompt("自检：请现在用其他窗口（例如浏览器）完全盖住蔚蓝助手窗口，保持约 20 秒。不要最小化。");
        Log("请在 40 秒内用其他窗口完全盖住助手窗口，保持约 20 秒（不要最小化）");
        var waited = Stopwatch.StartNew();
        while (!isWindowCovered())
        {
            if (waited.Elapsed > TimeSpan.FromSeconds(40)) { prompt(null); return "遮挡测试 跳过（40 秒内未检测到窗口被盖住）"; }
            await Task.Delay(250, token);
        }
        await Task.Delay(1500, token);
        var first = await source.ReadAsync(token);
        var frames = 1;
        var hidden = false;
        var watch = Stopwatch.StartNew();
        var last = first;
        var uncovered = false;
        while (watch.Elapsed < TimeSpan.FromSeconds(15))
        {
            await Task.Delay(200, token);
            if (!isWindowCovered()) uncovered = true;
            if (host.Status.Visibility == "hidden") hidden = true;
            try { last = await source.ReadAsync(token); frames++; }
            catch (TimeoutException) { }
        }
        var seconds = (last.SystemTimestamp - first.SystemTimestamp).TotalSeconds;
        var captureFps = seconds > 0 ? (frames - 1) / seconds : 0;
        var renderFps = seconds > 0 ? (Counter(last) - Counter(first)) / seconds : 0;
        prompt("自检：遮挡测试已结束，可以把助手窗口切回前台。");
        var ok = captureFps >= 4 && renderFps >= 10 && !hidden;
        var note = uncovered ? "；期间窗口曾露出，结果仅供参考" : "";
        return $"遮挡 {(ok ? "PASS" : "FAIL")}（截图 {captureFps:0.#} fps，网页渲染 {renderFps:0.#} fps，网页{(hidden ? "曾变为不可见" : "保持可见")}{note}）";
    }

    private async Task<string> DisconnectDetectionAsync(CancellationToken token)
    {
        await host.PostToPageAsync(new { type = "selftest-show", text = "用户剩余时长不足" });
        try
        {
            await WaitUntilAsync(() => host.FatalReason is not null, TimeSpan.FromSeconds(4), "掉线提示检测", token);
            return "掉线提示检测 PASS（识别到「用户剩余时长不足」）" + await StopsOnFatalAsync(token);
        }
        catch (TimeoutException) { return "掉线提示检测 FAIL（4 秒内未识别到模拟提示）"; }
        finally
        {
            await host.PostToPageAsync(new { type = "selftest-hide" });
            host.ClearFatal();
        }
    }

    private void Log(string message) => log(CloudLog.SelfTestPrefix + message);
}
