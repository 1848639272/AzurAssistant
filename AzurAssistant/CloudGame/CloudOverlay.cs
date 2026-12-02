using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Media.Imaging;
using AzurAssistant.UI;

namespace AzurAssistant.CloudGame;

/// <summary>The status border and floating log as the page overlay shows them (null parts are hidden).</summary>
internal sealed record CloudStatusOverlay(string? Color, string? Heading, IReadOnlyList<string>? Lines, int ScalePercent);

/// <summary>
/// Host side of assets/cloud/overlay.js: the UID mask and the status border / floating log, drawn inside the page because
/// the local click-through windows (<see cref="UidMaskWindow"/>) follow a native game window. Resent to every new document.
/// </summary>
public sealed partial class CloudGameHost
{
    private static readonly Lazy<string> UidMaskDataUrl = new(() =>
    {
        // The exact image of the local mask: a feathered rounded rectangle, no pixels sampled from the game.
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(UidMaskWindow.MaskImage));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return "data:image/png;base64," + Convert.ToBase64String(stream.ToArray());
    });

    private bool _uidMask;
    private CloudStatusOverlay? _statusOverlay;
    private string? _sentStatus;

    /// <summary>Shows or hides the in-page UID mask (the real-time assist's 「隐藏 UID」).</summary>
    internal Task SetUidMaskAsync(bool on) => OnUi(() =>
    {
        _uidMask = on;
        UidMaskState = null;
        SendOverlay(uid: true, status: false);
        return Task.FromResult(0);
    });

    /// <summary>Updates the status border / floating log; sends nothing when it did not change.</summary>
    internal void SetStatusOverlay(CloudStatusOverlay? status)
    {
        var json = status is null ? "null" : JsonSerializer.Serialize(status);
        if (json == _sentStatus) return;
        _statusOverlay = status;
        _sentStatus = json;
        SendOverlay(uid: false, status: true);
    }

    private void SendOverlay(bool uid, bool status)
    {
        if (_core is null) return;
        var region = UidMaskWindow.Region;
        var message = new Dictionary<string, object?> { ["type"] = "overlay", ["gameIds"] = _rules.GameElementIds };
        if (uid) message["uid"] = _uidMask ? new { src = UidMaskDataUrl.Value, x = region.X, y = region.Y, w = region.Width, h = region.Height } : null;
        if (status) message["status"] = _statusOverlay is { } s
            ? new { color = s.Color, heading = s.Heading, lines = s.Lines, scale = s.ScalePercent } : null;
        try { _core.PostWebMessageAsJson(JsonSerializer.Serialize(message)); }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException) { }
    }

    /// <summary>The last state overlay.js reported for the UID mask (self-test reads it; null until reported).</summary>
    internal (bool Loaded, bool OnTop, string Layer)? UidMaskState { get; private set; }

    /// <summary>overlay.js reports whether the mask image loaded and is really the topmost thing over the UID.</summary>
    private void OnOverlayState(JsonElement message)
    {
        var loaded = Bool(message, "loaded");
        var onTop = Bool(message, "onTop");
        var layer = Str(message, "layer");
        UidMaskState = (loaded, onTop, layer);
        var where = layer == "top-layer" ? "浏览器顶层" : "网页内（最高层级）";
        var rect = message.TryGetProperty("w", out var w) && message.TryGetProperty("h", out var h) && message.TryGetProperty("x", out var x) && message.TryGetProperty("y", out var y)
            ? $"，网页位置 ({x.GetInt32()},{y.GetInt32()}) {w.GetInt32()}×{h.GetInt32()}" : "";
        var game = $"游戏元素 {Str(message, "game")}{(Str(message, "z") is { Length: > 0 } z ? $"（层级 {z}）" : "")}";
        _log(loaded && onTop
            ? $"UID 遮罩：已显示在游戏画面最上面（{where}{rect}；{game}）"
            : $"UID 遮罩：没有正常显示（图片{(loaded ? "已加载" : "未加载")}，{(onTop ? "在最上面" : "被网页其他内容挡住")}；{where}{rect}；{game}）");
    }

    private void ResendOverlay()
    {
        if (_uidMask || _statusOverlay is not null) SendOverlay(uid: true, status: true);
    }
}
