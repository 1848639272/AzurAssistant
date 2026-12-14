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

/// <summary>Input through CDP: mouse, keyboard focus, keys and release calls.</summary>
public sealed partial class CloudGameHost
{
    internal (double X, double Y)? LastPointer { get; private set; }

    /// <summary>CDP mouse coordinates are in the scaled view, not in the emulated 1920×1080 page: with the 1080p lock a
    /// page point (x, y) is sent as (x·scale, y·scale).</summary>
    internal double InputScale => _appliedScale > 0 ? _appliedScale : 1;

    /// <summary>True while the page is actually shown as a scaled 1920×1080 page (tasks and self-test only).</summary>
    public bool Is1080pApplied => _appliedScale > 0;

    /// <summary>Sends a mouse event at page CSS coordinates.</summary>
    /// <param name="modifiers">CDP modifier bits; coexist mode passes the keys the user holds (the SDK releases a
    /// modifier that an event says is not held).</param>
    internal Task MouseAsync(string type, double x, double y, string button = "none", int buttons = 0, int clickCount = 0, int modifiers = 0)
    {
        LastPointer = (x, y);
        var scale = InputScale;
        return OnUi(() => _core!.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", JsonSerializer.Serialize(new
        { type, x = x * scale, y = y * scale, button, buttons, clickCount, modifiers, pointerType = "mouse" })));
    }

    /// <summary>Sends one wheel event at page CSS coordinates without moving the pointer; deltaY follows DOM WheelEvent
    /// (positive scrolls down).</summary>
    internal Task WheelAsync(double x, double y, double deltaY, int modifiers = 0)
    {
        var scale = InputScale;
        return OnUi(() => _core!.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", JsonSerializer.Serialize(new
        { type = "mouseWheel", x = x * scale, y = y * scale, deltaX = 0, deltaY, button = "none", buttons = 0, modifiers, pointerType = "mouse" })));
    }

    private string? _lastKeyboardTargetResult;

    /// <summary>Turns the player's keyboard forwarding on. The Welink SDK only forwards keys after its input layer receives
    /// "focus" (or "mouseenter") and stops on "blur"/"mouseleave"; blurring then focusing fires a fresh focus event.
    /// <para>With <paramref name="keepUserFocus"/> the layer is never blurred, because that releases keys the user holds.
    /// If a text field (the SDK's chat input) has the focus, nothing is sent and the method returns false.</para></summary>
    internal async Task<bool> EnableKeyboardAsync(bool keepUserFocus = false)
    {
        var ids = JsonSerializer.Serialize(_rules.KeyboardTargets);
        var keep = keepUserFocus ? "true" : "false";
        var expression = $$"""
            (() => {
              const el = {{ids}}.map(id => document.getElementById(id)).find(Boolean);
              if (!el) return 'missing';
              if ({{keep}}) {
                const a = document.activeElement;
                const plain = ['button','checkbox','radio','range','submit','reset','image','file','color'];
                if (a && a !== el && (a.isContentEditable || a instanceof HTMLTextAreaElement
                    || (a instanceof HTMLInputElement && !plain.includes(a.type)))) return 'typing:' + (a.id || a.tagName.toLowerCase());
                if (a === el && document.hasFocus()) return 'kept:' + el.id;
              }
              let fired = false;
              const seen = () => { fired = true; };
              el.addEventListener('focus', seen);
              try {
                if (document.activeElement === el && !{{keep}}) el.blur();
                el.focus({ preventScroll: true });
              } finally { el.removeEventListener('focus', seen); }
              // Without page focus Chromium moves focus silently; the SDK only needs its focus handler to run.
              if (!fired) el.dispatchEvent(new FocusEvent('focus'));
              return (fired ? 'ok:' : 'dispatched:') + el.id;
            })()
            """;
        var json = await OnUi(() => _core!.CallDevToolsProtocolMethodAsync("Runtime.evaluate",
            JsonSerializer.Serialize(new { expression, returnByValue = true })));
        string result;
        try
        {
            using var document = JsonDocument.Parse(json);
            result = document.RootElement.TryGetProperty("result", out var r) && r.TryGetProperty("value", out var v)
                ? v.GetString() ?? "unknown" : "unknown";
        }
        catch (JsonException) { result = "unknown"; }
        var typing = result.StartsWith("typing:", StringComparison.Ordinal);
        if (result == _lastKeyboardTargetResult) return !typing;
        _lastKeyboardTargetResult = result;
        _log(result.StartsWith("ok:", StringComparison.Ordinal) ? $"键盘输入目标：{result[3..]}（焦点事件）"
            : result.StartsWith("dispatched:", StringComparison.Ordinal) ? $"键盘输入目标：{result[11..]}（页面无焦点，已补发焦点事件）"
            : result.StartsWith("kept:", StringComparison.Ordinal) ? $"键盘输入目标：{result[5..]}（你正在游玩，焦点已在游戏上，不重新获焦）"
            : typing ? $"网页焦点在文字输入框（{result[7..]}）：你可能在打字，实时辅助不按键"
            : $"警告：无法激活网页的键盘输入（{result}），按键可能不会被游戏收到");
        return !typing;
    }

    /// <param name="modifiers">CDP modifier bits for this event; null uses the key's own bit on key-down and none on
    /// key-up. Coexist mode passes the keys the user holds on both events.</param>
    internal Task KeyAsync(string type, CloudKey key, bool autoRepeat = false, int? modifiers = null) =>
        OnUi(() => _core!.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent", KeyJson(type, key, autoRepeat, modifiers)));

    private static string KeyJson(string type, CloudKey key, bool autoRepeat, int? modifiers = null) => JsonSerializer.Serialize(new
    {
        type, key = key.Key, code = key.Code, windowsVirtualKeyCode = key.VirtualKey, nativeVirtualKeyCode = key.VirtualKey,
        autoRepeat, location = key.Location, modifiers = modifiers ?? (type == "keyUp" ? 0 : key.Modifiers)
    });

    /// <summary>Best-effort release that never blocks the caller (used by synchronous ReleaseAll).</summary>
    internal void PostRelease(Action<List<(string Method, string Json)>> build)
    {
        var calls = new List<(string Method, string Json)>();
        build(calls);
        if (calls.Count == 0 || _dispatcher is null || _core is null) return;
        _dispatcher.InvokeAsync(async () =>
        {
            foreach (var (method, json) in calls)
            {
                try { await _core.CallDevToolsProtocolMethodAsync(method, json); }
                catch (Exception ex) when (ex is COMException or InvalidOperationException) { _log($"释放输入失败：{ex.Message}"); }
            }
        });
    }

    internal (string, string) MouseReleaseCall(double x, double y, string button = "left") => ("Input.dispatchMouseEvent", JsonSerializer.Serialize(new
    { type = "mouseReleased", x = x * InputScale, y = y * InputScale, button, buttons = 0, clickCount = 1, pointerType = "mouse" }));
    internal static (string, string) KeyUpCall(CloudKey key) => ("Input.dispatchKeyEvent", KeyJson("keyUp", key, false));

    internal Task PostToPageAsync(object message) => OnUi(() =>
    {
        _core?.PostWebMessageAsJson(JsonSerializer.Serialize(message));
        return Task.FromResult(0);
    });
}
