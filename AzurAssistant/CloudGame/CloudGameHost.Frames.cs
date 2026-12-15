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

/// <summary>Frame capture: shared buffer from the page, CDP screenshot as fallback.</summary>
public sealed partial class CloudGameHost
{
    /// <summary>The page's capture method setting: "auto" (worker, with fallback) or "main" (the page's main thread).</summary>
    internal string CaptureMode { get; private set; } = "auto";

    /// <summary>Applies the capture setting to the page (sent again to every new document).</summary>
    internal void SetCaptureMode(string mode)
    {
        CaptureMode = mode == "main" ? "main" : "auto";
        SendCaptureMode();
    }

    private void SendCaptureMode()
    {
        try { _core?.PostWebMessageAsJson(JsonSerializer.Serialize(new { type = "capture-mode", mode = CaptureMode })); }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException or ArgumentException) { }
    }

    internal async Task<CloudCapture> CaptureAsync(CancellationToken token)
    {
        await _captureGate.WaitAsync(token);
        try
        {
            RequireCore();
            // NavigationCompleted applies a new scale after the first page report. Wait for the current viewport.
            var started = Now;
            while (IsScaleSettling)
            {
                if (Now - started >= TimeSpan.FromSeconds(2)) throw new CloudCaptureException("网页缩放尚未稳定");
                await Task.Delay(40, token);
            }
            if (_useScreenshot) return await CaptureScreenshotAsync(token);
            var completion = new TaskCompletionSource<CloudCapture>(TaskCreationOptions.RunContinuationsAsynchronously);
            var id = Interlocked.Increment(ref _captureId);
            await OnUi(() =>
            {
                _pendingId = id;
                _pendingViewportVersion = ViewportVersion;
                _pendingStarted = Now;
                _pending = completion;
                _core!.PostWebMessageAsJson($"{{\"type\":\"capture\",\"id\":{id}}}");
                return Task.FromResult(0);
            });
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            using (timeout.Token.Register(() => completion.TrySetCanceled(timeout.Token)))
            {
                try { return await completion.Task; }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                { throw new TimeoutException("网页 3 秒内没有返回画面"); }
            }
        }
        finally { _captureGate.Release(); }
    }

    private void OnFrame(JsonElement m)
    {
        var id = m.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.Number ? i.GetInt64() : -1;
        var pending = _pending;
        if (pending is null || id != _pendingId) return;
        _pending = null;
        var game = ParseGame(m);
        if (!(m.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True))
        {
            var error = m.TryGetProperty("error", out var e) ? e.GetString() ?? "unknown" : "unknown";
            if (error is "blank" or "SecurityError" or "InvalidStateError")
            {
                _bridgeFailures++;
                if (_bridgeFailures >= 3 && !_useScreenshot)
                {
                    _useScreenshot = true;
                    _log($"页面内读取画面失败（{error}），改用 CDP 截图（备用方式，可能截入网页悬浮元素）");
                }
            }
            pending.TrySetException(new CloudCaptureException($"网页未能读取画面（{error}）"));
            return;
        }
        var w = m.TryGetProperty("w", out var wv) ? wv.GetInt32() : 0;
        var h = m.TryGetProperty("h", out var hv) ? hv.GetInt32() : 0;
        // A worker may return pixels from the previous stream after a resize or a page change.
        if (game is null || _pendingViewportVersion != ViewportVersion || ViewportKey(game) != _viewportKey)
        {
            pending.TrySetException(new CloudCaptureException("截图期间画面区域已变化，等待新帧"));
            return;
        }
        var bytes = (long)w * h * 4;
        if (w <= 0 || h <= 0 || bytes > MaxFrameBytes || _buffer is null)
        {
            pending.TrySetException(new CloudCaptureException($"画面尺寸 {w}×{h} 超出截图缓冲区范围"));
            return;
        }
        _bridgeFailures = 0;
        var pixels = new byte[bytes];
        Marshal.Copy(_buffer.Buffer, pixels, 0, pixels.Length);
        NoteCapture(m, (Now - _pendingStarted).TotalMilliseconds);
        pending.TrySetResult(new CloudCapture(pixels, false, w, h, _pendingViewportVersion, Now));
    }

    private async Task<CloudCapture> CaptureScreenshotAsync(CancellationToken token)
    {
        var viewport = Viewport ?? throw new CloudCaptureException("尚未检测到游戏画面区域");
        var version = ViewportVersion;
        var json = await OnUi(() => _core!.CallDevToolsProtocolMethodAsync("Page.captureScreenshot", JsonSerializer.Serialize(new
        {
            format = "png", fromSurface = true, captureBeyondViewport = false, optimizeForSpeed = true,
            clip = new { x = viewport.X, y = viewport.Y, width = viewport.CssWidth, height = viewport.CssHeight, scale = 1 }
        })));
        var timestamp = Now;
        token.ThrowIfCancellationRequested();
        using var document = JsonDocument.Parse(json);
        var png = Convert.FromBase64String(document.RootElement.GetProperty("data").GetString() ?? "");
        using var stream = new MemoryStream(png);
        var decoder = new PngBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var bitmap = new FormatConvertedBitmap(decoder.Frames[0], PixelFormats.Bgra32, null, 0);
        if (bitmap.PixelWidth * bitmap.PixelHeight * 4L > MaxFrameBytes)
            throw new CloudCaptureException($"截图尺寸 {bitmap.PixelWidth}×{bitmap.PixelHeight} 超出支持范围");
        var pixels = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4];
        bitmap.CopyPixels(pixels, bitmap.PixelWidth * 4, 0);
        if (version != ViewportVersion) throw new CloudCaptureException("截图期间画面区域已变化，等待新帧");
        return new CloudCapture(pixels, true, bitmap.PixelWidth, bitmap.PixelHeight, version, timestamp);
    }
}
