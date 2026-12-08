using System.Text.Json;
using AzurAssistant.Contracts;

namespace AzurAssistant.CloudGame;

/// <summary>Navigation self-test (offline page): turns, short steps, key watchdog, latency, recording takeover, notice line.</summary>
internal sealed partial class CloudSelfTest
{
    private async Task<IEnumerable<string>> NavigationAsync(CloudFrameSource source, CloudGameInput input, CancellationToken token)
    {
        var results = new List<string>
        {
            await TurnAsync(source, input, token),
            await StepAsync(source, input, token),
            await WatchdogAsync(token),
            await LatencyAsync(source, input, token),
            await TakeoverAsync(token),
            await NoticeAsync(token)
        };
        return results;
    }

    private async Task<List<JsonElement>> MovesAsync(TimeSpan window, CancellationToken token)
    {
        var list = new List<JsonElement>();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(window);
        try
        {
            while (true)
            {
                var e = await _events.Reader.ReadAsync(deadline.Token);
                if (e.TryGetProperty("ev", out var ev) && ev.GetString() == "move") list.Add(e);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        return list;
    }

    /// <summary>+200 and −200 units arrive exactly, as events of at most 127, with no buttons; also while W is held.</summary>
    private async Task<string> TurnAsync(CloudFrameSource source, CloudGameInput input, CancellationToken token)
    {
        var failures = new List<string>();
        try
        {
            foreach (var dx in new[] { 200, -200 })
            {
                Drain();
                await input.MovePointerRelativeAsync(await source.ReadAsync(token), dx, 0, token);
                var moves = await MovesAsync(TimeSpan.FromMilliseconds(600), token);
                var sum = moves.Sum(m => m.GetProperty("mx").GetDouble());
                if (Math.Abs(sum - dx) > 0.01) failures.Add($"发 {dx} 收到 {sum:0}");
                if (moves.Any(m => Math.Abs(m.GetProperty("mx").GetDouble()) > 127)) failures.Add("有事件超过 127");
                if (moves.Any(m => m.GetProperty("buttons").GetInt32() != 0)) failures.Add("事件带了鼠标按键");
            }
            Drain();
            var hold = await input.BeginKeyHoldAsync(await source.ReadAsync(token), GameKey.Forward, token);
            try
            {
                await input.MovePointerRelativeAsync(await source.ReadAsync(token), 90, 0, token);
                var during = await MovesAsync(TimeSpan.FromMilliseconds(400), token);
                if (Math.Abs(during.Sum(m => m.GetProperty("mx").GetDouble()) - 90) > 0.01) failures.Add("按住 W 时转向没有送达");
            }
            finally { hold.Dispose(); }
            return failures.Count == 0 ? $"相对转向 PASS（+200 / −200 精确送达，每个事件 ≤127，不带按键；按住 W 时也能转；之后等 {host.Latency.Settle.TotalMilliseconds:0} 毫秒）"
                : $"相对转向 FAIL（{string.Join("，", failures)}）";
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { input.ReleaseAll(); return $"相对转向 FAIL（{ex.Message}）"; }
    }

    /// <summary>A 120 ms short step: one W down, released about 120 ms later (page time); invalid steps are refused.</summary>
    private async Task<string> StepAsync(CloudFrameSource source, CloudGameInput input, CancellationToken token)
    {
        var failures = new List<string>();
        try
        {
            // The previous item's W key-up is posted asynchronously; let it arrive so it is not read as this step's release.
            await Task.Delay(400, token);
            Drain();
            await input.HoldKeyAsync(await source.ReadAsync(token), GameKey.Forward, TimeSpan.FromMilliseconds(120), token);
            double? down = null, up = null;
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(1));
                try
                {
                    while (up is null)
                    {
                        var e = await _events.Reader.ReadAsync(deadline.Token);
                        if (!e.TryGetProperty("code", out var code) || code.GetString() != "KeyW") continue;
                        var ev = e.GetProperty("ev").GetString();
                        var t = e.TryGetProperty("t", out var tv) && tv.ValueKind == JsonValueKind.Number ? tv.GetDouble() : double.NaN;
                        if (ev == "keydown") down ??= t; else if (ev == "keyup" && down is not null) up = t;
                    }
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            }
            var held = down is { } d && up is { } u ? u - d : double.NaN;
            if (down is null) failures.Add("W 没有按下");
            if (up is null) failures.Add("W 没有松开");
            else if (!(held is >= 80 and <= 260)) failures.Add($"按住 {held:0} ms（应约 120）");
            try { await input.HoldKeyAsync(await source.ReadAsync(token), GameKey.Interact, TimeSpan.FromMilliseconds(120), token); failures.Add("F 也能短步"); }
            catch (ArgumentOutOfRangeException) { }
            try { await input.HoldKeyAsync(await source.ReadAsync(token), GameKey.Forward, TimeSpan.FromMilliseconds(1001), token); failures.Add("超过 1000 ms 的短步没被拒绝"); }
            catch (ArgumentOutOfRangeException) { }
            return failures.Count == 0 ? $"短步 PASS（W 按住 {held:0} ms，网页时间；非 WASD 和超过 1000 ms 被拒绝）" : $"短步 FAIL（{string.Join("，", failures)}）";
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { input.ReleaseAll(); return $"短步 FAIL（{ex.Message}）"; }
    }

    /// <summary>A key the assistant holds and then neither renews nor releases (as if its UI thread hung) is released by the page.</summary>
    private async Task<string> WatchdogAsync(CancellationToken token)
    {
        var key = CloudKeyMap.For(GameKey.Forward);
        var before = host.WatchdogReleases;
        try
        {
            await host.EnableKeyboardAsync();
            Drain();
            await host.ArmKeyWatchdogAsync(key, TimeSpan.FromMilliseconds(300));
            await host.KeyAsync("keyDown", key);
            var started = System.Diagnostics.Stopwatch.StartNew();
            JsonElement? up = null;
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(1.5));
                try
                {
                    while (up is null)
                    {
                        var e = await _events.Reader.ReadAsync(deadline.Token);
                        if (e.GetProperty("ev").GetString() == "keyup" && e.TryGetProperty("code", out var c) && c.GetString() == "KeyW") up = e;
                    }
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            }
            var elapsed = started.Elapsed.TotalMilliseconds;
            await Task.Delay(200, token);
            var counted = host.WatchdogReleases > before;
            if (up is null) return "网页看门狗 FAIL（W 没有被网页松开）";
            var keyCode = up.Value.GetProperty("keyCode").GetInt32();
            return keyCode == key.VirtualKey && counted && elapsed is >= 200 and <= 1000
                ? $"网页看门狗 PASS（助手不续期时网页 {elapsed:0} ms 后自己松开 W，keyCode {keyCode}）"
                : $"网页看门狗 FAIL（{elapsed:0} ms，keyCode {keyCode}，助手收到报告={counted}）";
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return $"网页看门狗 FAIL（{ex.Message}）"; }
        finally { try { await host.KeyAsync("keyUp", key); } catch (InvalidOperationException) { } }
    }

    /// <summary>The page lights its centre 150 ms after Space; the probe must measure about that.</summary>
    private async Task<string> LatencyAsync(CloudFrameSource source, CloudGameInput input, CancellationToken token)
    {
        try
        {
            await host.PostToPageAsync(new { type = "selftest-latency", on = true });
            var before = host.Latency.Recent.Length;
            var last = host.Latency.Recent.LastOrDefault();
            await Task.Delay(1200, token);
            await input.PressKeyAsync(await source.ReadAsync(token), GameKey.Jump, token);
            await WaitUntilAsync(() => host.Latency.Recent.Length != before || host.Latency.Recent.LastOrDefault() != last,
                TimeSpan.FromSeconds(3), "等待延迟测量", token);
            var measured = host.Latency.Recent.Last();
            return measured is >= 100 and <= 320
                ? $"延迟测量 PASS（模拟 150 ms，测得 {measured:0} ms）" : $"延迟测量 FAIL（模拟 150 ms，测得 {measured:0} ms）";
        }
        catch (TimeoutException) { return "延迟测量 FAIL（3 秒内没有测得画面变化）"; }
        catch (Exception ex) when (ex is not OperationCanceledException) { return $"延迟测量 FAIL（{ex.Message}）"; }
        finally { try { await host.PostToPageAsync(new { type = "selftest-latency", on = false }); } catch (InvalidOperationException) { } }
    }

    /// <summary>The recording takeover: coexist → automatic (shield) → coexist, without marking the game area as changed.</summary>
    private async Task<string> TakeoverAsync(CancellationToken token)
    {
        var failures = new List<string>();
        var next = host.NextRunMode;
        host.SelfTestHoldsMode = true;
        try
        {
            host.NextRunMode = CloudControlMode.Coexist;
            await host.SetControlModeAsync(CloudControlMode.Coexist);
            await WaitUntilAsync(() => !host.IsScaleSettling, TimeSpan.FromSeconds(5), "等待画面缩放稳定", token);
            var version = host.ViewportVersion;
            await host.BeginTakeoverAsync("自检：模拟传送");
            await Task.Delay(400, token);
            if (!host.AutomationMode) failures.Add("接管时不是自动模式");
            if (host.Takeover is null) failures.Add("接管状态没有记下");
            if (layout is not null && !layout.IsShieldBlocking()) failures.Add("接管时没有遮罩");
            if (host.IsScaleSettling || host.ViewportVersion != version) failures.Add("接管时画面区域被标记为变化");
            await host.EndTakeoverAsync("自检：交还控制", true);
            await Task.Delay(400, token);
            if (!host.CoexistMode) failures.Add("交还后不是共存模式");
            if (host.ViewportVersion != version) failures.Add("交还时画面区域被标记为变化");
            return failures.Count == 0 ? "接管切换 PASS（共存 → 自动（遮罩）→ 共存，画面区域不变）" : $"接管切换 FAIL（{string.Join("，", failures)}）";
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return $"接管切换 FAIL（{ex.Message}）"; }
        finally
        {
            host.NextRunMode = next;
            try { await host.SetControlModeAsync(CloudControlMode.Automation); } catch (InvalidOperationException) { }
            host.SelfTestHoldsMode = false;
        }
    }

    /// <summary>The notice line is drawn on top of the game picture in every layout.</summary>
    private async Task<string> NoticeAsync(CancellationToken token)
    {
        var failures = new List<string>();
        foreach (var name in layout is null ? ["normal"] : new[] { "normal", "collapsed", "fullscreen" })
        {
            if (layout is not null) await layout.SetLayoutAsync(name);
            await Task.Delay(500, token);
            host.ShowGameNotice($"自检：覆盖层提示（{name}）", CloudNoticeKind.Info, TimeSpan.FromSeconds(2));
            try
            {
                await WaitUntilAsync(() => host.NoticeState is { Shown: true }, TimeSpan.FromSeconds(3), "等待提示显示", token);
                if (host.NoticeState is not { OnTop: true }) failures.Add($"{name} 被挡住");
            }
            catch (TimeoutException) { failures.Add($"{name} 没有显示"); }
            host.ResetNoticeState();
        }
        if (layout is not null) await layout.SetLayoutAsync("normal");
        // The next item reads a frame: wait until the restored layout has settled.
        await WaitUntilAsync(() => !host.IsScaleSettling, TimeSpan.FromSeconds(5), "等待画面缩放稳定", token);
        return failures.Count == 0 ? "覆盖层提示 PASS（普通、收起、全屏都显示在最上面）" : $"覆盖层提示 FAIL（{string.Join("，", failures)}）";
    }
}
