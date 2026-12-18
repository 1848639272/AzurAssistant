using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;
using AzurAssistant.Contracts;

namespace AzurAssistant.CloudGame;

/// <summary>Input checks: click, keys, key hold, movement, scale guard, layout clicks.</summary>
internal sealed partial class CloudSelfTest
{
    private async Task<string> ClickAsync(CloudFrameSource source, CloudGameInput input, CancellationToken token)
    {
        var worst = 0.0;
        var failures = new List<string>();
        // The page is shown scaled down, so one view pixel covers 1/scale page pixels; allow that rounding.
        var scale = host.InputScale;
        var tolerance = Math.Max(1.5, 1 / scale + 0.5);
        foreach (var (x, y) in new[] { (120, 120), (960, 540), (1800, 960), (5, 1075) })
        {
            var frame = await source.ReadAsync(token);
            Drain();
            await input.ClickAsync(frame, new ClientPoint(x, y), token);
            if (await NextEventAsync("down", TimeSpan.FromSeconds(2), token) is not { } down) { failures.Add($"({x},{y}) 未收到点击"); continue; }
            var error = Math.Max(Math.Abs(down.GetProperty("x").GetDouble() - (x + 0.5)), Math.Abs(down.GetProperty("y").GetDouble() - (y + 0.5)));
            worst = Math.Max(worst, error);
            if (error > tolerance) failures.Add($"({x},{y}) 偏差 {error:0.#}px");
            if (!(down.TryGetProperty("trusted", out var t) && t.ValueKind == JsonValueKind.True)) failures.Add("事件不是可信事件");
        }
        var basis = $"允许 {tolerance:0.#}px，缩放 {scale:0.###}";
        return failures.Count == 0 ? $"点击坐标 PASS（最大误差 {worst:0.#}px，{basis}）" : $"点击坐标 FAIL（{string.Join("，", failures.Distinct())}；{basis}）";
    }

    /// <summary>Wheel (route pickup switches interaction rows): one event per notch, +1 notch = away from the user = DOM
    /// deltaY below 0, landing on the game's input layer; anything but one notch is refused like the local backend.</summary>
    private async Task<string> WheelAsync(CloudFrameSource source, CloudGameInput input, CancellationToken token)
    {
        var failures = new List<string>();
        var deltas = new List<string>();
        foreach (var notches in new[] { 1, -1, 1 })
        {
            var frame = await source.ReadAsync(token);
            Drain();
            await input.ScrollAsync(frame, notches, token);
            if (await NextEventAsync("wheel", TimeSpan.FromSeconds(2), token) is not { } wheel) { failures.Add($"{notches:+0;-0} 格未收到"); continue; }
            var dy = wheel.GetProperty("dy").GetDouble();
            deltas.Add(dy.ToString("0.#", CultureInfo.InvariantCulture));
            if (Math.Sign(dy) != -notches) failures.Add($"{notches:+0;-0} 格方向反了（deltaY {dy:0.#}）");
            if (!(wheel.TryGetProperty("trusted", out var t) && t.ValueKind == JsonValueKind.True)) failures.Add("事件不是可信事件");
            if (await NextEventAsync("wheel", TimeSpan.FromMilliseconds(300), token) is not null) failures.Add($"{notches:+0;-0} 格收到不止一个事件");
        }
        try { await input.ScrollAsync(await source.ReadAsync(token), 2, token); failures.Add("一次 2 格没被拒绝"); }
        catch (ArgumentOutOfRangeException) { }
        var sample = await source.ReadAsync(token);
        Drain();
        try
        {
            await input.ScrollAsync(sample with { SystemTimestamp = Stopwatch.GetElapsedTime(0) - TimeSpan.FromMilliseconds(750) }, 1, token);
            if (await NextEventAsync("wheel", TimeSpan.FromSeconds(2), token) is null) failures.Add("750ms 画面未发送滚轮");
            await input.ScrollAsync(sample with { SystemTimestamp = Stopwatch.GetElapsedTime(0) - TimeSpan.FromMilliseconds(1010) }, 1, token);
            failures.Add("超过 1000ms 的画面未被拒绝");
        }
        catch (ObservationInvalidatedException error) when (error.ExpiredBeforeInput)
        {
            if (await NextEventAsync("wheel", TimeSpan.FromMilliseconds(150), token) is not null) failures.Add("超龄帧仍发送滚轮");
            await input.ScrollAsync(await source.ReadAsync(token), 1, token);
            if (await NextEventAsync("wheel", TimeSpan.FromSeconds(2), token) is null) failures.Add("重取新帧后未发送滚轮");
        }
        var basis = $"deltaY [{string.Join(",", deltas)}]";
        return failures.Count == 0 ? $"滚轮 PASS（+1 格向上、-1 格向下，{basis}）" : $"滚轮 FAIL（{string.Join("，", failures.Distinct())}；{basis}）";
    }

    private async Task<string> KeysAsync(CloudFrameSource source, CloudGameInput input, CancellationToken token)
    {
        var failures = new List<string>();
        foreach (var key in new[] { GameKey.Escape, GameKey.Forward, GameKey.AutoBattle, GameKey.Interact })
        {
            var expected = CloudKeyMap.For(key);
            // Start every key with the page's keyboard switched off, as after the real mouse leaves the panel.
            await host.PostToPageAsync(new { type = "selftest-keyboard-off" });
            var frame = await source.ReadAsync(token);
            Drain();
            await input.PressKeyAsync(frame, key, token);
            if (await NextEventAsync("keydown", TimeSpan.FromSeconds(2), token) is not { } down) { failures.Add($"{expected.Code} 未收到"); continue; }
            var keyCode = down.GetProperty("keyCode").GetInt32();
            var code = down.GetProperty("code").GetString();
            if (keyCode != expected.VirtualKey || code != expected.Code) failures.Add($"{expected.Code} 收到 {code}/{keyCode}");
            if (!(down.TryGetProperty("forwarded", out var f) && f.ValueKind == JsonValueKind.True)) failures.Add($"{expected.Code} 被网页忽略（键盘未激活）");
            if (await NextEventAsync("keyup", TimeSpan.FromSeconds(2), token) is null) failures.Add($"{expected.Code} 未松开");
        }
        return failures.Count == 0 ? "按键 PASS（Esc / W / F1 / F）" : $"按键 FAIL（{string.Join("，", failures)}）";
    }

    /// <summary>Continuous hold: W stays down through a double jump and is released when no fresh frame renews it.</summary>
    private async Task<string> KeyHoldAsync(CloudFrameSource source, CloudGameInput input, CancellationToken token)
    {
        var failures = new List<string>();
        async Task<List<(string Ev, string Code, bool Repeat, double At)>> CollectAsync(TimeSpan span)
        {
            var list = new List<(string, string, bool, double)>();
            using var window = CancellationTokenSource.CreateLinkedTokenSource(token);
            window.CancelAfter(span);
            try
            {
                while (true)
                {
                    var e = await _events.Reader.ReadAsync(window.Token);
                    if (e.TryGetProperty("ev", out var ev) && ev.GetString() is "keydown" or "keyup")
                        list.Add((ev.GetString()!, e.GetProperty("code").GetString() ?? "",
                            e.TryGetProperty("repeat", out var r) && r.ValueKind == JsonValueKind.True, e.TryGetProperty("t", out var t) && t.ValueKind == JsonValueKind.Number ? t.GetDouble() : double.NaN));
                }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            return list;
        }
        var held = false;
        try
        {
            // 1. Hold W, renew it with fresh frames, jump once, then stop renewing: the watchdog must release W.
            var frame = await source.ReadAsync(token);
            Drain();
            var hold = await input.BeginKeyHoldAsync(frame, GameKey.Forward, token);
            held = true;
            for (var i = 0; i < 5; i++)
            {
                await Task.Delay(100, token);
                await hold.RefreshAsync(await source.ReadAsync(token), token);
            }
            await hold.JumpAsync(await source.ReadAsync(token), token, doubleJump: true);
            try { await input.ClickAsync(await source.ReadAsync(token), new ClientPoint(960, 540), token); failures.Add("长按期间仍能点击"); }
            catch (InvalidOperationException) { }
            var events = await CollectAsync(TimeSpan.FromMilliseconds(1600));
            var wDown = events.Where(e => e.Ev == "keydown" && e.Code == "KeyW").ToList();
            var wUp = events.FindIndex(e => e.Ev == "keyup" && e.Code == "KeyW");
            if (wDown.Count != 1 || wDown[0].Repeat) failures.Add($"W 按下 {wDown.Count} 次（应为 1 次、无重复）");
            var jump = DoubleJump(events, wUp, failures);
            if (wUp < 0) failures.Add("停止续期后 W 没有自动松开");
            hold.Dispose();
            held = false;

            // 2. Dispose releases at once.
            Drain();
            var second = await input.BeginKeyHoldAsync(await source.ReadAsync(token), GameKey.Forward, token);
            held = true;
            await Task.Delay(150, token);
            second.Dispose();
            held = false;
            var after = await CollectAsync(TimeSpan.FromMilliseconds(500));
            if (!after.Any(e => e.Ev == "keyup" && e.Code == "KeyW")) failures.Add("结束长按后 W 没有松开");

            // 3. Map-assisted travel on one frame (no renewal): neither the frame-age check nor the watchdog may cut it short.
            Drain();
            var mapFrame = await source.ReadAsync(token);
            var third = await input.BeginKeyHoldAsync(mapFrame, GameKey.Forward, token);
            held = true;
            await Task.Delay(80, token);
            await third.JumpAsync(mapFrame, token, doubleJump: true);
            await Task.Delay(180, token);
            third.Dispose();
            held = false;
            var mapEvents = await CollectAsync(TimeSpan.FromMilliseconds(500));
            var mapUp = mapEvents.FindIndex(e => e.Ev == "keyup" && e.Code == "KeyW");
            var mapFailures = new List<string>();
            DoubleJump(mapEvents, mapUp, mapFailures);
            failures.AddRange(mapFailures.Select(f => "地图辅助行走顺序：" + f));
            return failures.Count == 0
                ? $"长按与跳跃 PASS（W 按住，二段跳空格各按住 {jump.First:0} / {jump.Second:0} ms、两次按下相隔 {jump.Gap:0} ms（网页时间），停止续期后自动松开；作者的地图辅助行走顺序正常）"
                : $"长按与跳跃 FAIL（{string.Join("，", failures)}）";
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return $"长按与跳跃 FAIL（{ex.Message}）"; }
        finally { if (held) input.ReleaseAll(); }
    }

    private async Task<IReadOnlyList<string>> RouteActionsAsync(CloudFrameSource source, CloudGameInput input, CancellationToken token)
    {
        var results = new List<string>();
        await CheckAsync("短步时长", async () =>
        {
            foreach (var ms in new[] { 400, 401, 500, 1000 })
            {
                var frame = await source.ReadAsync(token);
                Drain();
                await input.HoldKeyAsync(frame, GameKey.Forward, TimeSpan.FromMilliseconds(ms), token);
                var downAt = await KeyEventAsync("keydown", GameKey.Forward);
                var upAt = await KeyEventAsync("keyup", GameKey.Forward);
                if (upAt - downAt < ms - 50)
                    throw new InvalidOperationException($"请求按住 {ms} ms，实际 {upAt - downAt:0} ms");
            }
            try
            {
                await input.HoldKeyAsync(await source.ReadAsync(token), GameKey.Forward, TimeSpan.FromMilliseconds(1001), token);
                throw new InvalidOperationException("超过 1000ms 的短步未被拒绝");
            }
            catch (ArgumentOutOfRangeException) { }
            using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(token);
            Drain();
            var step = input.HoldKeyAsync(await source.ReadAsync(token), GameKey.Forward, TimeSpan.FromSeconds(1), cancelled.Token);
            await KeyEventAsync("keydown", GameKey.Forward);
            cancelled.Cancel();
            await ConfirmCancelledAsync(step);
            await KeyEventAsync("keyup", GameKey.Forward);
        });
        await CheckAsync("单跳", async () =>
        {
            Drain();
            var frame = await source.ReadAsync(token);
            using (var hold = await input.BeginKeyHoldAsync(frame, GameKey.Forward, token))
            {
                await KeyEventAsync("keydown", GameKey.Forward);
                await hold.JumpAsync(await source.ReadAsync(token), token);
                await KeyEventAsync("keydown", GameKey.Jump);
                await KeyEventAsync("keyup", GameKey.Jump);
                if (await NextEventAsync("keydown", TimeSpan.FromMilliseconds(90), token) is not null)
                    throw new InvalidOperationException("单跳又发了一次空格");
            }
            await KeyEventAsync("keyup", GameKey.Forward);
        });
        foreach (var (name, key) in new[] { ("骑乘选位", GameKey.Mount), ("飞行上升", GameKey.Jump), ("飞行下降", GameKey.MovementMode) })
        {
            await CheckAsync(name, async () =>
            {
                Drain();
                using (var hold = await input.BeginKeyHoldAsync(await source.ReadAsync(token), key, token))
                {
                    await KeyEventAsync("keydown", key);
                    var until = Stopwatch.GetTimestamp();
                    var frame = await source.ReadAsync(token);
                    do
                    {
                        await Task.Delay(90, token);
                        frame = await source.ReadAsync(token);
                        await hold.RefreshAsync(frame, token);
                    } while (Stopwatch.GetElapsedTime(until) < TimeSpan.FromMilliseconds(key == GameKey.Mount ? 2000 : 900));
                    if (key == GameKey.Mount)
                    {
                        await input.ClickAsync(frame, new ClientPoint(960, 290), token);
                        await MouseEventAsync("down");
                        await MouseEventAsync("up");
                    }
                }
                await KeyEventAsync("keyup", key);

                using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(token);
                Drain();
                using var interrupted = await input.BeginKeyHoldAsync(await source.ReadAsync(token), key, cancelled.Token);
                await KeyEventAsync("keydown", key);
                if (key == GameKey.Mount)
                {
                    var click = input.ClickAsync(await source.ReadAsync(token), new ClientPoint(960, 290), cancelled.Token);
                    await MouseEventAsync("down");
                    cancelled.Cancel();
                    await ConfirmCancelledAsync(click);
                    await MouseEventAsync("up");
                }
                else cancelled.Cancel();
                await KeyEventAsync("keyup", key);
            });
        }
        await CheckAsync("重击左键", async () =>
        {
            await input.ClickAsync(await source.ReadAsync(token), new ClientPoint(1700, 920), token);
            await MouseEventAsync("down");
            await MouseEventAsync("up");
            Drain();
            await input.HoldCurrentMouseAsync(await source.ReadAsync(token), TimeSpan.FromSeconds(1), token);
            var down = await MouseEventAsync("down");
            var up = await MouseEventAsync("up");
            var elapsed = up.GetProperty("t").GetDouble() - down.GetProperty("t").GetDouble();
            if (elapsed < 950 || elapsed > 1500)
                throw new InvalidOperationException($"重击左键按住 {elapsed:0} ms，预期约 1 秒");
            var tolerance = Math.Max(2, 1 / host.InputScale + 0.5);
            foreach (var e in new[] { down, up })
                if (Math.Abs(e.GetProperty("x").GetDouble() - 960) > tolerance ||
                    Math.Abs(e.GetProperty("y").GetDouble() - 540) > tolerance)
                    throw new InvalidOperationException("重击没有落在游戏画面中心");
            Log($"重击左键按下和松开均在画面中心，持续 {elapsed:0} ms");
        });
        await CheckAsync("普攻左键", async () =>
        {
            Drain();
            await input.HoldCurrentMouseAsync(await source.ReadAsync(token), TimeSpan.FromMilliseconds(60), token);
            await MouseEventAsync("down");
            await MouseEventAsync("up");

            using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(token);
            Drain();
            var attack = input.HoldCurrentMouseAsync(await source.ReadAsync(token), TimeSpan.FromMilliseconds(600), cancelled.Token);
            await MouseEventAsync("down");
            cancelled.Cancel();
            await ConfirmCancelledAsync(attack);
            await MouseEventAsync("up");
        });
        return results;

        async Task CheckAsync(string name, Func<Task> check)
        {
            try { await check(); results.Add(name + " PASS"); }
            catch (Exception error) when (error is not OperationCanceledException)
            { results.Add(name + $" FAIL（{error.Message}）"); }
            finally { input.ReleaseAll(); }
        }

        async Task<double> KeyEventAsync(string kind, GameKey key)
        {
            var code = CloudKeyMap.For(key).Code;
            if (await NextEventAsync(kind, TimeSpan.FromSeconds(2), token) is not { } actual
                || actual.GetProperty("code").GetString() != code)
                throw new InvalidOperationException($"未收到 {code} {kind}");
            return actual.GetProperty("t").GetDouble();
        }

        async Task<JsonElement> MouseEventAsync(string kind)
        {
            if (await NextEventAsync(kind, TimeSpan.FromSeconds(2), token) is not { } actual
                || actual.GetProperty("button").GetInt32() != 0)
                throw new InvalidOperationException($"未收到左键 {kind}");
            return actual;
        }

        static async Task ConfirmCancelledAsync(Task action)
        {
            try { await action; }
            catch (OperationCanceledException) { return; }
            throw new InvalidOperationException("取消后动作仍报告完成");
        }
    }

    /// <summary>Upstream's double jump in the page's key log; CDP adds a few milliseconds of jitter, hence the wide limits.</summary>
    private static (double First, double Second, double Gap) DoubleJump(List<(string Ev, string Code, bool Repeat, double At)> events,
        int wUp, List<string> failures)
    {
        var downs = events.Select((e, i) => (e, i)).Where(x => x.e.Ev == "keydown" && x.e.Code == "Space").Select(x => x.i).ToList();
        var ups = events.Select((e, i) => (e, i)).Where(x => x.e.Ev == "keyup" && x.e.Code == "Space").Select(x => x.i).ToList();
        if (downs.Count != 2 || ups.Count != 2 || ups[0] < downs[0] || downs[1] < ups[0] || ups[1] < downs[1])
        {
            failures.Add($"二段跳应按下、松开空格各 2 次（实际按下 {downs.Count} 次、松开 {ups.Count} 次）");
            return (double.NaN, double.NaN, double.NaN);
        }
        if (wUp >= 0 && wUp < ups[1]) failures.Add("跳跃时 W 已经松开");
        var first = events[ups[0]].At - events[downs[0]].At;
        var second = events[ups[1]].At - events[downs[1]].At;
        var gap = events[downs[1]].At - events[downs[0]].At;
        if (!(first is >= 10 and <= 200) || !(second is >= 10 and <= 200))
            failures.Add($"空格按住 {first:0} / {second:0} ms（网页时间，应约 25 ms）");
        if (!(gap is >= 35 and <= 250)) failures.Add($"两次按下相隔 {gap:0} ms（网页时间，应约 50 ms）");
        return (first, second, gap);
    }

    private async Task<string> MovementAsync(CancellationToken token)
    {
        await host.MouseAsync("mouseMoved", 900, 500);
        await Task.Delay(100, token);
        Drain();
        for (var i = 1; i <= 5; i++) await host.MouseAsync("mouseMoved", 900 + i * 20, 500);
        var values = new List<string>();
        for (var i = 0; i < 5; i++)
        {
            if (await NextEventAsync("move", TimeSpan.FromSeconds(1), token) is not { } move) break;
            values.Add(move.GetProperty("mx").GetDouble().ToString("0.#", CultureInfo.InvariantCulture));
        }
        return $"movementX 实测 [{string.Join(",", values)}]（每步移动 20，仅供参考）";
    }

    /// <summary>An observation from before a size change must not be clicked: input has to wait and observe again.</summary>
    private async Task<string> ScaleGuardAsync(CloudFrameSource source, CloudGameInput input, CancellationToken token)
    {
        var original = layout!.CurrentLayout();
        var frame = await source.ReadAsync(token);
        await layout.SetLayoutAsync(original == "collapsed" ? "normal" : "collapsed");
        string result;
        try
        {
            await input.ClickAsync(frame, new ClientPoint(960, 540), token);
            result = "缩放变化保护 FAIL（窗口布局变化后仍用旧画面点击了）";
        }
        catch (InputUnavailableException) { result = "缩放变化保护 PASS（布局变化后旧画面被拒绝，等待重新观察）"; }
        await layout.SetLayoutAsync(original);
        await WaitUntilAsync(() => !host.IsScaleSettling, TimeSpan.FromSeconds(5), "等待画面缩放稳定", token);
        return result;
    }

    /// <summary>Click accuracy in each display state (normal, collapsed, full screen).</summary>
    private async Task<string> LayoutClicksAsync(CloudFrameSource source, CloudGameInput input, CancellationToken token)
    {
        var parts = new List<string>();
        var ok = true;
        var original = layout!.CurrentLayout();
        try
        {
            foreach (var (name, label) in new[] { ("collapsed", "收起"), ("fullscreen", "全屏"), ("normal", "普通") })
            {
                await layout!.SetLayoutAsync(name);
                await WaitUntilAsync(() => !host.IsScaleSettling, TimeSpan.FromSeconds(5), "等待画面缩放稳定", token);
                var tolerance = Math.Max(1.5, 1 / host.InputScale + 0.5);
                var worst = 0.0;
                foreach (var (x, y) in new[] { (120, 120), (960, 540), (1800, 960) })
                {
                    var frame = await source.ReadAsync(token);
                    Drain();
                    await input.ClickAsync(frame, new ClientPoint(x, y), token);
                    if (await NextEventAsync("down", TimeSpan.FromSeconds(2), token) is not { } down) { worst = double.PositiveInfinity; continue; }
                    worst = Math.Max(worst, Math.Max(Math.Abs(down.GetProperty("x").GetDouble() - (x + 0.5)), Math.Abs(down.GetProperty("y").GetDouble() - (y + 0.5))));
                }
                if (worst > tolerance) ok = false;
                parts.Add(double.IsInfinity(worst) ? $"{label}未收到点击" : $"{label}误差 {worst:0.#}px（缩放 {host.InputScale:0.###}）");
            }
        }
        finally
        {
            try { await layout!.SetLayoutAsync(original); } catch (InvalidOperationException) { }
        }
        return $"显示切换后点击 {(ok ? "PASS" : "FAIL")}（{string.Join("，", parts)}）";
    }

    private static int Counter(FrameSnapshot frame)
    {
        var value = 0;
        for (var bit = 0; bit < 24; bit++)
            if (Pixel(frame, bit * 40 + 20, 1060).R > 128) value |= 1 << bit;
        return value;
    }
}
