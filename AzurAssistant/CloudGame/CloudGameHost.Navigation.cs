using System.Runtime.InteropServices;
using System.Text.Json;

namespace AzurAssistant.CloudGame;

/// <summary>Result of one assisted camera turn dispatched inside the page (assets/cloud/mousefix.js).</summary>
internal sealed record CloudAssistMove(bool Ok, int Events, string Target, string? Reason);

/// <summary>Host side of the navigation input: camera turns are mousemove events with an exact movementX on the game's
/// input layer (no pointer lock), and held keys are guarded by a watchdog inside the page.</summary>
public sealed partial class CloudGameHost
{
    /// <summary>The run that started last navigates (navigation test, routes), set by CloudGameComposition.ValidateStart.
    /// Upstream stops navigation when the game area changes, so the window keeps the display fixed while it runs.</summary>
    internal bool NavigationRun { get; set; }

    /// <summary>True while a navigation key (W hold or a short step) is down: the keep-alive must not refocus the page then.</summary>
    internal volatile bool NavigationKeyHeld;

    private CloudLatencyProbe? _latency;
    internal CloudLatencyProbe Latency => _latency ??= new CloudLatencyProbe(this);

    private int _watchdogReleases;
    /// <summary>How often the page released a held key by itself (the assistant did not renew or release it in time).</summary>
    internal int WatchdogReleases => _watchdogReleases;

    internal async Task<CloudAssistMove> AssistMoveAsync(int dx, int dy)
    {
        var ids = JsonSerializer.Serialize(_rules.KeyboardTargets);
        var expression = $$"""
            (() => {
              const f = window.__azurAssistMove;
              if (typeof f !== 'function') return { ok: false, reason: 'script-missing' };
              return f({{dx}}, {{dy}}, {{ids}});
            })()
            """;
        var json = await OnUi(() => _core!.CallDevToolsProtocolMethodAsync("Runtime.evaluate",
            JsonSerializer.Serialize(new { expression, returnByValue = true })));
        try
        {
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("result", out var result) || !result.TryGetProperty("value", out var value)
                || value.ValueKind != JsonValueKind.Object)
                return new(false, 0, "", "no-result");
            return new(Bool(value, "ok"), (int)Number(value, "events"), Str(value, "target"), Str(value, "reason") is { Length: > 0 } r ? r : null);
        }
        catch (JsonException) { return new(false, 0, "", "bad-json"); }
    }

    /// <summary>Tells the page to release <paramref name="key"/> by itself if not renewed or released within <paramref name="ttl"/>.</summary>
    internal Task ArmKeyWatchdogAsync(CloudKey key, TimeSpan ttl) =>
        PostToPageAsync(new { type = "assist-hold", code = key.Code, key = key.Key, keyCode = key.VirtualKey, ttl = (int)ttl.TotalMilliseconds });

    internal Task DisarmKeyWatchdogAsync(CloudKey key) =>
        PostToPageAsync(new { type = "assist-release", code = key.Code });

    /// <summary>Cancels the page watchdog (the assistant releases the keys itself). Never blocks; any thread.</summary>
    internal void DisarmKeyWatchdogs()
    {
        if (_dispatcher is null || _core is null) return;
        _dispatcher.InvokeAsync(() =>
        {
            try { _core?.PostWebMessageAsJson("{\"type\":\"assist-release\"}"); }
            catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException) { }
        });
    }

    /// <summary>The page released a held key itself (watchdog expired, or the page is going away).</summary>
    private void OnAssistWatchdog(JsonElement m)
    {
        Interlocked.Increment(ref _watchdogReleases);
        _log($"网页看门狗：助手没有及时续期或松开 {Str(m, "code")}，网页已自己松开（{(Str(m, "reason") == "expired" ? "超时" : "页面离开")}）");
    }
}
