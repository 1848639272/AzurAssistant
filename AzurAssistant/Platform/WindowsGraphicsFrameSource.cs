using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using AzurAssistant.Contracts;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;
using Windows.Foundation.Metadata;
using Windows.Security.Authorization.AppCapabilityAccess;

namespace AzurAssistant.Platform;

/// <summary>Windows window capture, never a desktop screen crop. No game input.</summary>
public sealed class WindowsGraphicsFrameSource : IWindowFrameSource
{
    private readonly WindowPixelBuffer _clientPixels = new();
    private readonly GameWindow _window;
    private readonly Action<string>? _log;
    private IDirect3DDevice? _device;
    private Direct3D11CaptureFramePool? _pool;
    private GraphicsCaptureSession? _session;
    private SizeInt32 _size;
    private WindowGeometry? _geometry;
    private long _viewportVersion;
    private long _sequence;
    private TimeSpan? _lastReturnedTimestamp;
    private bool _loggedDuplicateRecovery;
    private bool _recreate;
    private static int _borderPermissionVersion;
    private int _borderVersion;
    internal static bool SupportsBorderlessCapture { get; } =
        ApiInformation.IsPropertyPresent("Windows.Graphics.Capture.GraphicsCaptureSession", "IsBorderRequired");

    internal static async Task<bool> RequestBorderlessAccessAsync()
    {
        if (!SupportsBorderlessCapture) return false;
        var granted = await NativeMethods.RequestBorderlessAccess() == AppCapabilityAccessStatus.Allowed;
        if (granted) Interlocked.Increment(ref _borderPermissionVersion);
        return granted;
    }

    private void ApplyBorderPreference(int version)
    {
        if (SupportsBorderlessCapture && _session is not null) NativeMethods.TryHideCaptureBorder(_session);
        _borderVersion = version;
    }

    public WindowsGraphicsFrameSource(GameWindow window, Action<string>? log = null)
    {
        _window = window;
        _log = log;
        try
        {
            if (!GraphicsCaptureSession.IsSupported()) throw new NotSupportedException("当前系统不支持 Windows 窗口捕获。");
            window.Observe();
            var item = NativeMethods.CreateCaptureItem(window.Handle);
            _size = item.Size;
            _device = NativeMethods.CreateDevice();
            _pool = Direct3D11CaptureFramePool.CreateFreeThreaded(_device, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, _size);
            _session = _pool.CreateCaptureSession(item);
            _session.IsCursorCaptureEnabled = false;
            ApplyBorderPreference(Volatile.Read(ref _borderPermissionVersion));
            _session.StartCapture();
        }
        catch { Dispose(); throw; }
    }

    public Task<FrameSnapshot> ReadAsync(CancellationToken cancellationToken) =>
        ReadCoreAsync(null, cancellationToken);

    Task<FrameSnapshot> IWindowFrameSource.ReadClientAsync(WindowFrameRead read, CancellationToken token) =>
        ReadCoreAsync(read, token);

    TimeoutException IWindowFrameSource.ReadExpired(string stage, TimeSpan limit) => ReadExpired(stage, limit);

    private TimeoutException ReadExpired(string stage, TimeSpan limit)
    {
        // A missing window must remain a hard failure even if the read deadline also expired.
        _window.Observe();
        _clientPixels.Clear();
        _recreate = true;
        var foreground = NativeMethods.GetForegroundWindow() == _window.Handle ? "是" : "否";
        return new TimeoutException($"{limit.TotalSeconds:0} 秒内未取得新的游戏画面（阶段：{stage}，游戏前台：{foreground}）。");
    }

    private async Task<FrameSnapshot> ReadCoreAsync(WindowFrameRead? read, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_pool is null, this);
        var borderVersion = Volatile.Read(ref _borderPermissionVersion);
        if (_borderVersion != borderVersion) ApplyBorderPreference(borderVersion);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var remaining = read?.Remaining ?? WindowFrameRead.Budget;
        if (remaining <= TimeSpan.Zero) throw ReadExpired("开始取帧", read?.Limit ?? WindowFrameRead.Budget);
        timeout.CancelAfter(remaining);
        var waitingFrom = Stopwatch.GetTimestamp();
        var received = 0;
        var stale = 0;
        var duplicateTimestamps = 0;
        var geometryChanges = 0;
        var surfaceChanges = 0;
        var stage = "等待帧池新帧";
        try
        {
            while (true)
            {
                timeout.Token.ThrowIfCancellationRequested();
                stage = "检查游戏窗口";
                if (!_window.TryObserveRestored(out var before)) { await Task.Delay(50, timeout.Token); continue; }
                if (_recreate)
                {
                    _clientPixels.Clear();
                    _pool.Recreate(_device!, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, _size);
                    _recreate = false;
                }
                stage = "等待帧池新帧";
                using var frame = TakeLatestFrame();
                if (frame is null) { await Task.Delay(15, timeout.Token); continue; }
                received++;
                var content = frame.ContentSize;
                if (content.Width <= 0 || content.Height <= 0) continue;
                if (content.Width != _size.Width || content.Height != _size.Height)
                {
                    _size = content;
                    // Recreate next iteration, after the using scope releases this frame.
                    _recreate = true;
                    _geometry = null;
                    geometryChanges++;
                    continue;
                }
                // During a shrink, the smaller client can fit inside a queued frame of the previous window.
                // Reject that frame before cropping, without assuming every stable window has zero padding.
                if (_geometry is { } previous &&
                    (before.WindowWidth != previous.WindowWidth || before.WindowHeight != previous.WindowHeight) &&
                    content.Width == previous.WindowWidth && content.Height == previous.WindowHeight)
                {
                    geometryChanges++;
                    continue;
                }
                var timestamp = frame.SystemRelativeTime;
                // A fresh capture request can return another frame with the last published timestamp.
                if (timestamp == _lastReturnedTimestamp) { duplicateTimestamps++; continue; }
                if (SystemNow - timestamp > TimeSpan.FromSeconds(1)) { stale++; continue; }
                stage = "复制捕获表面";
                if (read is not null) read.Waiting += Stopwatch.GetElapsedTime(waitingFrom);
                waitingFrom = Stopwatch.GetTimestamp();
                using var software = await SoftwareBitmap.CreateCopyFromSurfaceAsync(frame.Surface, BitmapAlphaMode.Ignore)
                    .AsTask(timeout.Token).ConfigureAwait(false);
                if (read is not null) read.Readback += Stopwatch.GetElapsedTime(waitingFrom);
                waitingFrom = Stopwatch.GetTimestamp();
                if (software.BitmapPixelFormat != BitmapPixelFormat.Bgra8)
                    throw new InvalidOperationException("捕获表面像素格式异常。");
                // A queued surface can still have the old dimensions after ContentSize and the pool have changed.
                // Discard it before either client crop, then rebuild only after the frame has been disposed.
                if (software.PixelWidth != content.Width || software.PixelHeight != content.Height)
                {
                    if (++surfaceChanges == 1)
                        _log?.Invoke($"捕获表面 {software.PixelWidth}×{software.PixelHeight} 与画面 {content.Width}×{content.Height} 不一致，丢弃并重建帧池。");
                    _recreate = true;
                    _geometry = null;
                    continue;
                }
                stage = "核对窗口位置";
                if (!_window.TryObserveRestored(out var after)) continue;
                if (before.CropX != after.CropX || before.CropY != after.CropY || before.Width != after.Width || before.Height != after.Height ||
                    before.WindowWidth != after.WindowWidth || before.WindowHeight != after.WindowHeight) { geometryChanges++; continue; }
                // A translation changes the desktop origin but not pixels in a window capture.
                before = after;
                var x = before.CropX;
                var y = before.CropY;
                if (x < 0 || y < 0 || x + before.Width > content.Width || y + before.Height > content.Height)
                {
                    geometryChanges++;
                    continue; // Window geometry and captured surface have not converged yet.
                }
                byte[] pixels;
                bool resized = read is not null && (before.Width != read.Width || before.Height != read.Height);
                if (read is null)
                {
                    // Launcher capture keeps its original client dimensions.
                    pixels = GC.AllocateUninitializedArray<byte>(checked(before.Width * before.Height * 4));
                    if (x == 0 && y == 0 && software.PixelWidth == before.Width && software.PixelHeight == before.Height)
                    {
                        software.CopyToBuffer(pixels.AsBuffer());
                    }
                    else
                    {
                        var size = checked(software.PixelWidth * software.PixelHeight * 4);
                        var scratch = System.Buffers.ArrayPool<byte>.Shared.Rent(size);
                        try
                        {
                            software.CopyToBuffer(scratch.AsBuffer(0, size));
                            for (var row = 0; row < before.Height; row++)
                                Buffer.BlockCopy(scratch, ((row + y) * software.PixelWidth + x) * 4, pixels, row * before.Width * 4, before.Width * 4);
                        }
                        finally { System.Buffers.ArrayPool<byte>.Shared.Return(scratch); }
                    }
                    if (SystemNow - timestamp > TimeSpan.FromSeconds(1)) { stale++; continue; }
                }
                else
                {
                    read.Waiting += Stopwatch.GetElapsedTime(waitingFrom);
                    stage = resized ? "客户区缩放" : "客户区复制";
                    var result = _clientPixels.Copy(software, before, read, timestamp, timeout.Token);
                    timeout.Token.ThrowIfCancellationRequested();
                    if (read.Remaining <= TimeSpan.Zero) throw new OperationCanceledException(timeout.Token);
                    if (result is null || (!resized && SystemNow - timestamp > TimeSpan.FromSeconds(1)))
                    {
                        stale++;
                        waitingFrom = Stopwatch.GetTimestamp();
                        stage = "等待帧池新帧";
                        continue;
                    }
                    pixels = result;
                    read.SourceDrops += stale;
                }
                if (_geometry != before) { _viewportVersion++; _geometry = before; }
                var snapshot = new FrameSnapshot(++_sequence, timestamp, DateTimeOffset.Now - (SystemNow - timestamp),
                    read?.Width ?? before.Width, read?.Height ?? before.Height, _viewportVersion,
                    _window.Handle, pixels, before.X, before.Y, _window.ProcessId,
                    resized ? before.Width : 0, resized ? before.Height : 0)
                    { IsJapaneseClient = _window.IsJapaneseClient };
                if (read is not null) read.Ready = Stopwatch.GetTimestamp();
                _lastReturnedTimestamp = timestamp;
                if (duplicateTimestamps > 0 && !_loggedDuplicateRecovery)
                {
                    _loggedDuplicateRecovery = true;
                    _log?.Invoke($"已丢弃 {duplicateTimestamps} 张时间戳重复的画面，并取得新画面。");
                }
                return snapshot;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            if (read is not null)
            {
                read.SourceDrops += stale;
                if (stage == "复制捕获表面") read.Readback += Stopwatch.GetElapsedTime(waitingFrom);
                else if (stage is not ("客户区缩放" or "客户区复制")) read.Waiting += Stopwatch.GetElapsedTime(waitingFrom);
            }
            throw ReadExpired($"{stage}，收到帧 {received}，过期帧 {stale}，重复时间戳 {duplicateTimestamps}，几何不一致 {geometryChanges}，表面尺寸不一致 {surfaceChanges}", read?.Limit ?? WindowFrameRead.Budget);
        }
    }

    internal static TimeSpan SystemNow => TimeSpan.FromSeconds((double)Stopwatch.GetTimestamp() / Stopwatch.Frequency);

    private Direct3D11CaptureFrame? TakeLatestFrame()
    {
        Direct3D11CaptureFrame? latest = null;
        try
        {
            // Bounded by the two-frame pool: discard queued older frames without an unbounded drain loop.
            for (var i = 0; i < 2; i++)
            {
                var next = _pool!.TryGetNextFrame();
                if (next is null) break;
                latest?.Dispose();
                latest = next;
            }
            return latest;
        }
        catch { latest?.Dispose(); throw; }
    }

    public void Dispose()
    {
        _clientPixels.Clear();
        try { _session?.Dispose(); }
        finally
        {
            _session = null;
            try { _pool?.Dispose(); }
            finally { _pool = null; _device?.Dispose(); _device = null; }
        }
    }
}
