using System.Diagnostics;
using System.Runtime.InteropServices;
using AzurAssistant.Contracts;
using AzurAssistant.Vision;

namespace AzurAssistant.CloudGame;

/// <summary>Frames of the cloud game element in the 1920×1080 reference space. The window handle is the WebView2 host
/// window and the process id the assistant's own, so the frame/input identity checks keep working.</summary>
/// <remarks>The stream size follows the page size and drops on a poor network, so frames always report the reference
/// size as native size: a stream change must make tasks observe again, never look like a different game window. The
/// real stream size is kept in <see cref="CloudGameHost.LastCaptureSize"/>.</remarks>
internal sealed class CloudFrameSource(CloudGameHost host) : IFrameSource
{
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(10);
    /// <summary>While the page says "网络重连中", a read waits this long before giving up.</summary>
    private static readonly TimeSpan ReconnectTimeout = TimeSpan.FromSeconds(60);
    /// <summary>How long a task waits for the stream to come back to 1920×1080 after the page was locked to 1080p.</summary>
    private static readonly TimeSpan FullStreamWait = TimeSpan.FromSeconds(5);
    private long _sequence;
    private TimeSpan _lastTimestamp = TimeSpan.MinValue;
    private long _lowStreamSince = -1;
    private string? _lowStreamLogged;

    public async Task<FrameSnapshot> ReadAsync(CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        var stage = "等待云游戏画面";
        var attempts = 0;
        string? lastError = null;
        long reconnectSince = -1;
        // A guarded run never gives up by itself: the network pause gate freezes the task meanwhile and decides what a long
        // outage means.
        while (Stopwatch.GetElapsedTime(started) < ReadTimeout
            || reconnectSince >= 0 && Stopwatch.GetElapsedTime(reconnectSince) < ReconnectTimeout
            || host.NetworkGuardActive)
        {
            cancellationToken.ThrowIfCancellationRequested();
            host.ThrowIfFatal();
            if (!host.IsInitialized) { stage = "云游戏面板尚未就绪"; await Task.Delay(200, cancellationToken); continue; }
            if (host.IsHostMinimized) { stage = "云游戏窗口已最小化（云游戏模式下可以被遮挡，但不能最小化）"; await Task.Delay(150, cancellationToken); continue; }
            if (host.Status.Stage == CloudPageStage.Reconnecting)
            {
                if (reconnectSince < 0)
                {
                    reconnectSince = Stopwatch.GetTimestamp();
                    host.Log(host.NetworkGuardActive ? "网页显示「网络重连中」，截图等待恢复（任务已由网络暂停接管）" : "网页显示「网络重连中」，最多等待 60 秒");
                }
                stage = host.Status.Description;
                await Task.Delay(200, cancellationToken);
                continue;
            }
            if (!host.IsStreaming) { stage = host.Status.Description; await Task.Delay(150, cancellationToken); continue; }
            if (host.StallReason is { } stall) { stage = stall; await Task.Delay(100, cancellationToken); continue; }
            CloudCapture capture;
            try
            {
                attempts++;
                capture = await host.CaptureAsync(cancellationToken);
                // Network simulation (test only): what the assistant would see on a bad network.
                capture = host.Simulator.Transform(capture);
            }
            catch (CloudCaptureException ex) { lastError = ex.Message; host.Network.OnCaptureFailure(); await Task.Delay(100, cancellationToken); continue; }
            catch (TimeoutException ex) { lastError = ex.Message; host.Network.OnCaptureFailure(); continue; }
            if (reconnectSince >= 0) { host.Log("网络重连已恢复，继续取画面"); reconnectSince = -1; }
            var stream = host.Viewport;
            if (stream is null || capture.ViewportVersion != host.ViewportVersion || !host.IsStreaming)
            {
                stage = "画面区域正在变化，等待新帧";
                await Task.Delay(100, cancellationToken);
                continue;
            }
            if (WaitForFullStream(capture, stream))
            {
                stage = $"等待码流稳定（截图 {capture.Width}×{capture.Height}，码流 {stream.Width}×{stream.Height}）";
                await Task.Delay(100, cancellationToken);
                continue;
            }
            var frame = ToSnapshot(capture, stream);
            if (frame.ViewportVersion == host.ViewportVersion && host.IsStreaming) return frame;
            stage = "归一化期间画面区域发生变化，等待新帧";
        }
        throw new TimeoutException($"{ReadTimeout.TotalSeconds:0} 秒内未取得新的云游戏画面（阶段：{stage}；尝试 {attempts} 次；{lastError ?? "无读取错误"}）。");
    }

    private bool WaitForFullStream(CloudCapture capture, CloudGameElement stream)
    {
        host.LastCaptureSize = (capture.Width, capture.Height);
        var full = CloudGameOptions.IsUsableFrame(capture.Width, capture.Height, stream, locked: true);
        var aligned = full || CloudGameOptions.IsUsableFrame(capture.Width, capture.Height, stream, locked: false);
        if (!aligned)
        {
            // Never stretch an incompatible picture into the recognition space. The guard can recover on a new frame.
            host.Network.OnFrame(null, capture.Width, capture.Height, null, stream);
            return true;
        }
        if (full || !host.Is1080pApplied || host.NetworkGuardActive)
        {
            if (full && _lowStreamLogged is not null) host.Log($"码流已恢复至 {stream.Width}×{stream.Height}");
            _lowStreamLogged = null;
            _lowStreamSince = -1;
            return false;
        }
        if (_lowStreamSince < 0) _lowStreamSince = Stopwatch.GetTimestamp();
        if (Stopwatch.GetElapsedTime(_lowStreamSince) < FullStreamWait) return true;
        var size = $"截图 {capture.Width}×{capture.Height}，码流 {stream.Width}×{stream.Height}";
        if (_lowStreamLogged != size)
        {
            _lowStreamLogged = size;
            host.Log($"分辨率不足，等待 {FullStreamWait.TotalSeconds:0} 秒后仍为{size}。仅显示放大预览，等待合格画面再输入");
        }
        return false;
    }

    private FrameSnapshot ToSnapshot(CloudCapture capture, CloudGameElement stream)
    {
        int width = capture.Width, height = capture.Height;
        var bgra = capture.Pixels;
        if (!capture.IsBgra) RgbaToBgra(bgra);
        else ForceOpaque(bgra);
        var normalized = width != CloudGameOptions.ReferenceWidth || height != CloudGameOptions.ReferenceHeight;
        var pixels = normalized ? FrameNormalizer.ToReference(bgra, width, height) : bgra;
        var timestamp = capture.Timestamp > _lastTimestamp ? capture.Timestamp : _lastTimestamp + TimeSpan.FromTicks(1);
        _lastTimestamp = timestamp;
        var now = TimeSpan.FromSeconds((double)Stopwatch.GetTimestamp() / Stopwatch.Frequency);
        // Stream size and (when wanted) sharpness go to the network monitor, measured on the 1920×1080 picture tasks see.
        var metrics = host.Network.WantsFrameMetrics(host.AutomationMode)
            ? CloudFrameQuality.Measure(pixels, CloudGameOptions.ReferenceWidth, CloudGameOptions.ReferenceHeight) : (CloudFrameMetrics?)null;
        // Native size deliberately left at 0 (= reference size); see the class remarks.
        var frame = new FrameSnapshot(++_sequence, timestamp, DateTimeOffset.Now - (now - timestamp),
            CloudGameOptions.ReferenceWidth, CloudGameOptions.ReferenceHeight, capture.ViewportVersion, host.SurfaceHandle, pixels,
            0, 0, Environment.ProcessId);
        host.Network.OnFrame(frame, width, height, metrics, stream);
        return frame;
    }

    /// <summary>Canvas RGBA → BGRA32 with an opaque alpha channel, in place.</summary>
    internal static void RgbaToBgra(byte[] pixels)
    {
        var words = MemoryMarshal.Cast<byte, uint>(pixels.AsSpan());
        for (var i = 0; i < words.Length; i++)
        {
            var v = words[i];
            words[i] = 0xFF000000u | (v & 0x0000FF00u) | ((v & 0x000000FFu) << 16) | ((v >> 16) & 0x000000FFu);
        }
    }

    private static void ForceOpaque(byte[] pixels)
    {
        var words = MemoryMarshal.Cast<byte, uint>(pixels.AsSpan());
        for (var i = 0; i < words.Length; i++) words[i] |= 0xFF000000u;
    }

    public void Dispose() { }
}
