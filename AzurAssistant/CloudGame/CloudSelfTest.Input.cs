using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;
using AzurAssistant.Contracts;

namespace AzurAssistant.CloudGame;

/// <summary>Input checks: click, keys, movement, scale guard, layout clicks.</summary>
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
