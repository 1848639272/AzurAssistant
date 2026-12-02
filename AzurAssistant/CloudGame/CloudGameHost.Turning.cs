using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using AzurAssistant.Contracts;

namespace AzurAssistant.CloudGame;

/// <summary>Turning with the real mouse: raw mouse forwarding, virtual pointer lock, sensitivity and pointer lock assist.</summary>
public sealed partial class CloudGameHost
{
    // The embedded browser's locked mousemove data is far off (60–540× Edge, different every second), so mousefix.js drops
    // it and the assistant sends Windows raw input converted like Edge: counts × pointer speed ÷ devicePixelRatio × the
    // user's speed factor. The SDK's own sensitivity factor stays at 1.

    private bool _sensitivityApplied;
    private double _speedFactor = 1;
    private bool _rawFix = true;
    private double _pendingX, _pendingY;
    private bool _flushQueued;
    private double _pageDpr = 1;
    private long _forwardedEvents;
    private TimeSpan _lastStatsLog;

    /// <summary>Windows pointer speed: physical cursor pixels per device count.</summary>
    internal Func<double>? PointerPixelsPerCount { get; set; }
    /// <summary>True when the window can deliver raw mouse input (otherwise the fix stays off).</summary>
    internal bool RawMouseAvailable { get; set; }
    public double MouseSensitivity => _speedFactor;
    public string MouseSensitivitySource => _rawFix && RawMouseAvailable ? "真实鼠标" : "浏览器原始";

    /// <summary>Settings: whether to replace the browser's locked movement, and the speed factor (1 = like Edge).</summary>
    internal void SetTurningSettings(bool rawFix, double speedFactor)
    {
        _rawFix = rawFix;
        _speedFactor = Math.Clamp(speedFactor <= 0 ? 1 : speedFactor, 0.05, 3);
        _log($"转视角：{(rawFix ? "使用真实鼠标数据（修正内置浏览器的转向错误）" : "使用浏览器自己的移动数据")}，速度 ×{_speedFactor:0.##}（1 = 和 Edge 一样）");
        SendMouseFix();
    }

    private void SendMouseFix()
    {
        // The virtual pointer lock comes with the fix: the browser's own lock is only needed for its broken movement
        // data, and it is what shows the "press Esc to show the cursor" bar.
        var enabled = _rawFix && RawMouseAvailable;
        try { _core?.PostWebMessageAsJson(JsonSerializer.Serialize(new { type = "mousefix", enabled, virtualLock = enabled })); }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException) { }
    }

    private bool VirtualLockMode => _rawFix && RawMouseAvailable;
    private bool _virtualLocked;
    private TimeSpan _lastRefusalLog;

    /// <summary>Raised on the UI thread: true = hold the cursor still (hidden by the page), false = let it go.</summary>
    internal event Action<bool>? VirtualLockChanged;

    /// <summary>The page asked to lock the mouse. Granted only while the user is actually playing.</summary>
    private void OnVirtualLockRequest(JsonElement m)
    {
        var id = (long)Number(m, "id");
        string? refusal = !VirtualLockMode ? "fix-off" : AutomationMode ? "task-running"
            : IsManualPlayActive?.Invoke() != true ? "not-playing" : null;
        if (refusal is null && !_virtualLocked)
        {
            _virtualLocked = true;
            VirtualLockChanged?.Invoke(true);
        }
        try { _core?.PostWebMessageAsJson(JsonSerializer.Serialize(new { type = "vlock-grant", id, ok = refusal is null, reason = refusal })); }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException) { }
        if (refusal is not null && refusal != "task-running" && Now - _lastRefusalLog > TimeSpan.FromSeconds(10) && (_lastRefusalLog = Now) > TimeSpan.Zero)
            _log($"鼠标锁定请求未批准（{refusal switch { "not-playing" => "助手窗口不在前台或游戏画面没有键盘焦点", "fix-off" => "未开启真实鼠标转视角", _ => refusal }}）");
    }

    private void OnVirtualLockReleased()
    {
        if (!_virtualLocked) return;
        _virtualLocked = false;
        VirtualLockChanged?.Invoke(false);
    }

    /// <summary>Ends the assistant's mouse lock (window lost the foreground, a task starts, page changes).</summary>
    internal void ExitVirtualLock()
    {
        if (!_virtualLocked) return;
        try { _core?.PostWebMessageAsJson("{\"type\":\"vlock-exit\"}"); }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException) { }
        OnVirtualLockReleased();
    }

    /// <summary>Real mouse movement from the window (UI thread), forwarded only while the page holds the pointer lock in
    /// manual play. Coalesced so a 1000 Hz mouse does not flood the page; fractions are carried over.</summary>
    internal void OnRawMouseMove(int dx, int dy)
    {
        if (!_rawFix || !RawMouseAvailable || _core is null || AutomationMode || !PointerLocked) return;
        var scale = (PointerPixelsPerCount?.Invoke() ?? 1) / Math.Max(0.5, TurningDpr) * _speedFactor;
        _pendingX += dx * scale;
        _pendingY += dy * scale;
        if (_flushQueued || _dispatcher is null) return;
        _flushQueued = true;
        _dispatcher.BeginInvoke(FlushRawMove, DispatcherPriority.Input);
    }

    private void FlushRawMove()
    {
        _flushQueued = false;
        if (_core is null || !PointerLocked) { _pendingX = _pendingY = 0; return; }
        var dx = (int)Math.Truncate(_pendingX);
        var dy = (int)Math.Truncate(_pendingY);
        if (dx == 0 && dy == 0) return;
        _pendingX -= dx;
        _pendingY -= dy;
        // Keep each event inside the SDK's ±127 cap; a fast flick is split over several events.
        while (dx != 0 || dy != 0)
        {
            var sx = Math.Clamp(dx, -127, 127);
            var sy = Math.Clamp(dy, -127, 127);
            try { _core.PostWebMessageAsJson($"{{\"type\":\"rawmove\",\"dx\":{sx},\"dy\":{sy}}}"); }
            catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException) { return; }
            _forwardedEvents++;
            dx -= sx;
            dy -= sy;
        }
    }

    private void OnMouseFixStats(JsonElement m)
    {
        if (Number(m, "dpr") > 0 && _appliedScale <= 0) _pageDpr = Number(m, "dpr");
        if (Now - _lastStatsLog < TimeSpan.FromSeconds(30)) return;
        _lastStatsLog = Now;
        var browser = Number(m, "browserSum");
        var fixedSum = Number(m, "fixedSum");
        _log($"转视角（5 秒）：发给游戏的移动 {fixedSum:0}（{Number(m, "fixedCount"):0} 次，来自真实鼠标）；" +
            $"浏览器自己报告的移动 {browser:0}（{Number(m, "browserCount"):0} 次，已忽略{(fixedSum > 0 ? $"，是正确值的 {browser / fixedSum:0.#} 倍" : "")}）；" +
            $"速度 ×{_speedFactor:0.##}，像素比 {TurningDpr:0.##}，修正={(Bool(m, "enabled") ? "开" : "关")}");
    }

    /// <summary>The SDK keeps one sensitivity factor per page; make sure it is 1.</summary>
    private async Task ApplyMouseSensitivityAsync(string reason)
    {
        if (_core is null) return;
        const string expression = """
            (() => {
              const W = window.WelinkCloudGame;
              if (!W || !W.prototype || typeof W.prototype.setMouseSensitivity !== 'function') return 'missing';
              return W.prototype.setMouseSensitivity.call(null, 1) ? 'ok' : 'rejected';
            })()
            """;
        try
        {
            await _core.CallDevToolsProtocolMethodAsync("Runtime.evaluate", JsonSerializer.Serialize(new { expression, returnByValue = true }));
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException)
        { _log($"重置网页鼠标倍数失败（{reason}）：{ex.Message}"); }
    }

    /// <summary>Whether the user is playing right now (window in front, keyboard in the game, nothing automated).</summary>
    internal Func<bool>? IsManualPlayActive { get; set; }
    private TimeSpan _lastAssist = TimeSpan.Zero; // Now is time since boot; MinValue would overflow on subtraction
    private int _assistAttempts;

    /// <summary>After an in-game menu closes, the page re-locks the mouse without a click and the embedded browser can refuse
    /// that: the cursor is hidden but not locked. The assistant repeats the request with a user gesture, only during manual
    /// play, never right after a click, at most once a second and three times in a row.</summary>
    private async Task AssistPointerLockAsync(double sinceDownMs, string lastTarget)
    {
        // Fire-and-forget: any failure must reach the log instead of disappearing with the task.
        try { await AssistPointerLockCoreAsync(sinceDownMs, lastTarget); }
        catch (Exception ex) { _log($"代为重新锁定鼠标时出错：{ex.GetType().Name}：{ex.Message}"); }
    }

    private async Task AssistPointerLockCoreAsync(double sinceDownMs, string lastTarget)
    {
        // With the assistant's own (virtual) lock the browser never refuses; nothing to assist.
        if (_core is null || VirtualLockMode || AutomationMode || sinceDownMs < 400 || IsManualPlayActive?.Invoke() != true) return;
        if (Now - _lastAssist < TimeSpan.FromSeconds(1) || _assistAttempts >= 3) return;
        _lastAssist = Now;
        _assistAttempts++;
        var ids = JsonSerializer.Serialize(new[] { lastTarget }.Where(id => id.Length > 0).Concat(_rules.KeyboardTargets).Distinct().ToArray());
        var expression = $$"""
            (() => {
              if (document.pointerLockElement) return 'already';
              const el = {{ids}}.map(id => document.getElementById(id)).find(Boolean);
              if (!el) return 'missing';
              try { const p = el.requestPointerLock(); if (p && p.catch) p.catch(() => {}); return 'requested:' + el.id; }
              catch (e) { return 'error:' + e; }
            })()
            """;
        string result;
        try
        {
            var json = await _core.CallDevToolsProtocolMethodAsync("Runtime.evaluate",
                JsonSerializer.Serialize(new { expression, returnByValue = true, userGesture = true }));
            using var document = JsonDocument.Parse(json);
            result = document.RootElement.TryGetProperty("result", out var r) && r.TryGetProperty("value", out var v) ? v.GetString() ?? "" : "";
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException or JsonException) { result = "失败：" + ex.Message; }
        _log($"指针锁定：网页没有点击就重新锁定被拒绝，助手已代为重新请求（第 {_assistAttempts} 次）：{result}");
    }
}
