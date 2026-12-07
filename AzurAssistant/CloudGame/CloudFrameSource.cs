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
            if (WaitForFullStream(capture)) { stage = $"等待码流回到 1920×1080（当前 {capture.Width}×{capture.Height}）"; await Task.Delay(100, cancellationToken); continue; }
            return ToSnapshot(capture);
        }
        throw new TimeoutException($"{ReadTimeout.TotalSeconds:0} 秒内未取得新的云游戏画面（阶段：{stage}；尝试 {attempts} 次；{lastError ?? "无读取错误"}）。");
    }

    /// <summary>True while a 1080p-locked page still delivers a smaller stream (it catches up about a second after the lock).
    /// Recognition is calibrated at 1920×1080, so such frames are skipped for up to <see cref="FullStreamWait"/>, then used upscaled.</summary>
    private bool WaitForFullStream(CloudCapture capture)
    {
        // A guarded run never uses an upscaled smaller stream; the pause gate keeps such frames from the task.
        if (host.NetworkGuardActive) { _lowStreamSince = -1; return false; }
        // The in-page capture draws the video at 1920×1080 even while the stream is still smaller, so the stream size the page
        // reports counts too; otherwise the following stream switch changes the game area and upstream stops navigation.
        var stream = host.Viewport;
        var full = capture.Width >= CloudGameOptions.ReferenceWidth && capture.Height >= CloudGameOptions.ReferenceHeight
            && (stream is null || stream.Width >= CloudGameOptions.ReferenceWidth && stream.Height >= CloudGameOptions.ReferenceHeight);
        if (full || !host.Is1080pApplied)
        {
            if (full && _lowStreamLogged is not null) host.Log($"码流已回到 {capture.Width}×{capture.Height}");
            if (full) _lowStreamLogged = null;
            _lowStreamSince = -1;
            return false;
        }
        if (_lowStreamSince < 0) _lowStreamSince = Stopwatch.GetTimestamp();
        if (Stopwatch.GetElapsedTime(_lowStreamSince) < FullStreamWait) return true;
        var size = $"{capture.Width}×{capture.Height}";
        if (_lowStreamLogged != size)
        {
            _lowStreamLogged = size;
            host.Log($"警告：画面已锁定 1080p，但码流 {FullStreamWait.TotalSeconds:0} 秒后仍为 {size}（可能是网络较差，网页降低了画质）。继续使用放大后的画面，识别可能变慢或不准");
        }
        return false;
    }

    private FrameSnapshot ToSnapshot(CloudCapture capture)
    {
        int width = capture.Width, height = capture.Height;
        if (Math.Abs((double)width / height - 16d / 9) > 0.02)
            throw new InvalidOperationException($"云游戏画面为 {width}×{height}，不是 16:9，无法对齐识别基准。请确认设置中已开启「锁定 1080p 画面」并刷新云游戏页面。");
        var bgra = capture.Pixels;
        if (!capture.IsBgra) RgbaToBgra(bgra);
        else ForceOpaque(bgra);
        var normalized = width != CloudGameOptions.ReferenceWidth || height != CloudGameOptions.ReferenceHeight;
        var pixels = normalized ? FrameNormalizer.ToReference(bgra, width, height) : bgra;
        host.LastCaptureSize = (width, height);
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
        host.Network.OnFrame(frame.Id, width, height, metrics);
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
