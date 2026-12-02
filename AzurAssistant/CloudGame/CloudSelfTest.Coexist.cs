using System.Text.Json;
using AzurAssistant.Contracts;

namespace AzurAssistant.CloudGame;

/// <summary>Offline self-test of the real-time assist next to manual play, with the user's state simulated.</summary>
internal sealed partial class CloudSelfTest
{
    private static readonly CloudPhysicalInput NoKeys = new(false, false, false, false);

    /// <summary>Coexist mode itself: 1080p lock on, focus emulation off, no automatic mode, keys keep the user's focus.</summary>
    private async Task<IEnumerable<string>> CoexistAsync(CloudFrameSource source, CloudGameInput input, CancellationToken token)
    {
        var results = new List<string>();
        host.SelfTestHoldsMode = true;
        host.UserAtGameOverride = true;
        host.PhysicalInputOverride = NoKeys;
        host.PointerLockedOverride = false;
        try
        {
            await host.SetControlModeAsync(CloudControlMode.Coexist);
            await WaitUntilAsync(() => !host.IsScaleSettling, TimeSpan.FromSeconds(5), "等待画面缩放稳定", token);
            var modeOk = host.CoexistMode && !host.AutomationMode && host.Is1080pApplied && (layout is null || !layout.IsShieldBlocking());
            results.Add(modeOk ? "共存模式 PASS（1080p 锁定、焦点仿真关、不盖遮罩）"
                : $"共存模式 FAIL（共存={host.CoexistMode}，自动={host.AutomationMode}，1080p={host.Is1080pApplied}，遮罩={layout?.IsShieldBlocking()}）");
            results.Add(await CoexistKeysAsync(source, input, token));
            results.Add(await CoexistRefusalsAsync(source, input, token));
            results.Add(await OverlayAsync(source, token));
        }
        finally
        {
            host.UserAtGameOverride = null;
            host.PhysicalInputOverride = null;
            host.PointerLockedOverride = null;
            try { await host.SetUidMaskAsync(false); } catch (InvalidOperationException) { }
            try { await host.SetControlModeAsync(CloudControlMode.Automation); } catch (InvalidOperationException) { }
            host.SelfTestHoldsMode = false;
            try { await WaitUntilAsync(() => !host.IsScaleSettling, TimeSpan.FromSeconds(5), "等待画面缩放稳定", token); }
            catch (TimeoutException) { }
        }
        return results;
    }

    /// <summary>F while the user plays: the layer is never blurred, and both key events carry the held Shift.</summary>
    private async Task<string> CoexistKeysAsync(CloudFrameSource source, CloudGameInput input, CancellationToken token)
    {
        var failures = new List<string>();
        await host.EvaluateAsync("(() => { const l = document.getElementById('gamePlayLayer'); if (l) l.focus({ preventScroll: true }); return true; })()");
        await Task.Delay(200, token);
        host.PhysicalInputOverride = new CloudPhysicalInput(Shift: true, Control: false, Alt: false, MouseButton: false);
        Drain();
        _layerBlurs = 0;
        for (var i = 0; i < 2; i++)
        {
            var frame = await source.ReadAsync(token);
            await input.PressKeyAsync(frame, GameKey.Interact, token);
            if (await NextEventAsync("keydown", TimeSpan.FromSeconds(2), token) is not { } down) { failures.Add("F 未收到"); continue; }
            if (!Flag(down, "forwarded")) failures.Add("F 被网页忽略");
            if (!Flag(down, "shift")) failures.Add("按下没带 Shift");
            if (await NextEventAsync("keyup", TimeSpan.FromSeconds(2), token) is not { } up) failures.Add("F 未松开");
            else if (!Flag(up, "shift")) failures.Add("松开没带 Shift");
        }
        host.PhysicalInputOverride = NoKeys;
        // Counted by the event handler as they arrive (NextEventAsync skips other events).
        if (_layerBlurs > 0) failures.Add($"输入层失焦 {_layerBlurs} 次");
        return failures.Count == 0 ? "共存按键 PASS（不失焦，按下和松开都带 Shift）" : $"共存按键 FAIL（{string.Join("，", failures)}）";
    }

    /// <summary>Every case in which the assist must wait sends nothing at all.</summary>
    private async Task<string> CoexistRefusalsAsync(CloudFrameSource source, CloudGameInput input, CancellationToken token)
    {
        var failures = new List<string>();
        async Task Expect(string name, Func<FrameSnapshot, Task> act, string forbiddenEvent)
        {
            var frame = await source.ReadAsync(token);
            Drain();
            try { await act(frame); failures.Add($"{name}：没有被拒绝"); }
            catch (InputUnavailableException) { }
            if (await NextEventAsync(forbiddenEvent, TimeSpan.FromMilliseconds(500), token) is not null) failures.Add($"{name}：网页仍收到了输入");
        }
        host.PhysicalInputOverride = new CloudPhysicalInput(false, false, Alt: true, false);
        await Expect("按住 Alt 时按 F", f => input.PressKeyAsync(f, GameKey.Interact, token), "keydown");
        await Expect("按住 Alt 时点击", f => input.ClickAsync(f, new ClientPoint(960, 540), token), "down");
        host.PhysicalInputOverride = NoKeys;
        host.PointerLockedOverride = true;
        await Expect("鼠标锁定时点击", f => input.ClickAsync(f, new ClientPoint(960, 540), token), "down");
        host.PointerLockedOverride = false;
        host.UserAtGameOverride = false;
        await Expect("不在游戏画面时按 F", f => input.PressKeyAsync(f, GameKey.Interact, token), "keydown");
        host.UserAtGameOverride = true;
        // A text field with the focus (like the SDK's chat input): F must not be typed into it.
        await host.EvaluateAsync("(() => { const i = document.createElement('input'); i.id = 'azurTypingProbe'; i.style.cssText = 'position:fixed;left:4px;top:4px;width:80px'; document.body.appendChild(i); i.focus(); return document.activeElement === i; })()");
        await Task.Delay(300, token);
        await Expect("聊天框有焦点时按 F", f => input.PressKeyAsync(f, GameKey.Interact, token), "keydown");
        var typed = await host.EvaluateAsync("(() => { const i = document.getElementById('azurTypingProbe'); const v = i ? i.value : ''; if (i) i.remove(); const l = document.getElementById('gamePlayLayer'); if (l) l.focus({ preventScroll: true }); return v; })()");
        if (typed.ValueKind == JsonValueKind.String && typed.GetString()!.Length > 0) failures.Add($"输入框里出现了「{typed.GetString()}」");
        return failures.Count == 0 ? "共存保护 PASS（Alt、鼠标锁定、不在游戏、聊天框：都没有发出输入）" : $"共存保护 FAIL（{string.Join("，", failures)}）";
    }

    /// <summary>The in-page UID mask lines up with the game picture in every layout, and frames never contain it.</summary>
    private async Task<string> OverlayAsync(CloudFrameSource source, CancellationToken token)
    {
        // As on the official page, an element with the highest z-index lies over the UID corner; the mask must still win.
        await host.EvaluateAsync("""
            (() => { const d = document.createElement('div'); d.id = 'azurZProbe';
              d.style.cssText = 'position:fixed;left:0;bottom:0;width:50%;height:20%;z-index:2147483647;background:rgba(0,0,0,0.01)';
              document.body.appendChild(d); return true; })()
            """);
        await host.SetUidMaskAsync(true);
        await Task.Delay(300, token);
        var parts = new List<string>();
        var ok = true;
        // The first report may come before the image decoded; a corrected one follows about a second later.
        try { await WaitUntilAsync(() => host.UidMaskState is { Loaded: true, OnTop: true }, TimeSpan.FromSeconds(4), "等待遮罩状态", token); }
        catch (TimeoutException) { }
        if (host.UidMaskState is not { Loaded: true, OnTop: true } state)
        {
            ok = false;
            parts.Add(host.UidMaskState is { } s ? $"遮罩{(s.Loaded ? "" : "图片未加载、")}{(s.OnTop ? "" : "被高层级元素挡住")}" : "网页没有回报遮罩状态");
        }
        else parts.Add(state.Layer == "top-layer" ? "在浏览器顶层" : "在网页最高层级");
        await host.EvaluateAsync("(() => { const d = document.getElementById('azurZProbe'); if (d) d.remove(); return true; })()");
        var layouts = layout is null ? new[] { ("", "当前") } : new[] { ("normal", "普通"), ("collapsed", "收起"), ("fullscreen", "全屏") };
        var original = layout?.CurrentLayout();
        try
        {
            foreach (var (name, label) in layouts)
            {
                if (layout is not null) await layout.SetLayoutAsync(name);
                await WaitUntilAsync(() => !host.IsScaleSettling, TimeSpan.FromSeconds(5), "等待画面缩放稳定", token);
                await Task.Delay(200, token);
                var r = await host.EvaluateAsync("""
                    (() => {
                      const m = document.querySelector('[data-azur-overlay] img');
                      const g = document.getElementById('WelinkGameVideo');
                      if (!m || !g || m.style.display === 'none') return null;
                      const a = m.getBoundingClientRect(), b = g.getBoundingClientRect();
                      return { mx: a.left, my: a.top, mw: a.width, mh: a.height, gx: b.left, gy: b.top, gw: b.width, gh: b.height };
                    })()
                    """);
                if (r.ValueKind != JsonValueKind.Object) { ok = false; parts.Add($"{label}没有遮罩"); continue; }
                double D(string p) => r.GetProperty(p).GetDouble();
                var region = UI.UidMaskWindow.Region;
                var sx = D("gw") / 1920; var sy = D("gh") / 1080;
                var error = new[]
                {
                    Math.Abs(D("mx") - (D("gx") + Math.Floor(region.X * sx))), Math.Abs(D("my") - (D("gy") + Math.Floor(region.Y * sy))),
                    Math.Abs(D("mx") + D("mw") - (D("gx") + Math.Ceiling((region.X + region.Width) * sx))),
                    Math.Abs(D("my") + D("mh") - (D("gy") + Math.Ceiling((region.Y + region.Height) * sy)))
                }.Max();
                // In page pixels; at the panel's scale one page pixel is about a third of a screen pixel.
                if (error > 2) ok = false;
                parts.Add($"{label}误差 {error:0.#}px");
            }
        }
        finally
        {
            if (layout is not null && original is not null) try { await layout.SetLayoutAsync(original); } catch (InvalidOperationException) { }
        }
        var after = await source.ReadAsync(token);
        var region2 = UI.UidMaskWindow.Region;
        var same = !LooksLikeMask(after, region2.X + 40, region2.Y + 8, region2.Width - 80, region2.Height - 16);
        if (!same) ok = false;
        await host.SetUidMaskAsync(false);
        return $"UID 遮罩 {(ok ? "PASS" : "FAIL")}（{string.Join("，", parts)}；截图{(same ? "读不到遮罩" : "里出现了遮罩")}）";
    }

    /// <summary>True when the frame's UID corner is (almost) all the mask's colour, i.e. the capture picked up the mask.</summary>
    private static bool LooksLikeMask(FrameSnapshot frame, int x, int y, int w, int h)
    {
        int total = 0, near = 0;
        for (var yy = y; yy < Math.Min(frame.Height, y + h); yy += 2)
            for (var xx = x; xx < Math.Min(frame.Width, x + w); xx += 2)
            {
                total++;
                if (Near(Pixel(frame, xx, yy), 239, 244, 247) && Math.Abs(Pixel(frame, xx, yy).R - 239) <= 8) near++;
            }
        return total > 0 && near > total * 0.9;
    }

    private static bool Flag(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
}
