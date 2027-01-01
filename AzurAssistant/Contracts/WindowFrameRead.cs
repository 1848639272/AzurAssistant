using System.Diagnostics;

namespace AzurAssistant.Contracts;

// Only a local client capture can borrow its surface for synchronous scaling.
// The scaler must finish before the next capture and returns an independently owned array.
internal delegate byte[] ScaleClientFrame(ReadOnlySpan<byte> client, int width, int height, int stride);

internal interface IWindowFrameSource : IFrameSource
{
    Task<FrameSnapshot> ReadClientAsync(WindowFrameRead read, CancellationToken token);
    TimeoutException ReadExpired(string stage, TimeSpan limit);
}

internal sealed class WindowFrameRead(int width, int height, ScaleClientFrame scale)
{
    internal static readonly TimeSpan Budget = TimeSpan.FromSeconds(10);
    internal int Width { get; } = width;
    internal int Height { get; } = height;
    internal ScaleClientFrame Scale { get; } = scale;
    internal long Started { get; private set; }
    internal TimeSpan Limit { get; set; } = Budget;
    internal TimeSpan Remaining => Limit - Stopwatch.GetElapsedTime(Started);
    internal TimeSpan Waiting, Readback, Crop, Resize, Delivery;
    internal int LateDrops, SourceDrops;
    internal long Ready;
    internal TimeSpan? AgeBeforeResize;

    internal void Begin(long start)
    {
        Started = start;
        Waiting = Readback = Crop = Resize = Delivery = TimeSpan.Zero;
        LateDrops = SourceDrops = 0;
        ResetCandidate();
    }

    internal void ResetCandidate()
    {
        Ready = 0;
        AgeBeforeResize = null;
    }

    internal string Describe() =>
        $"等待 {Waiting.TotalMilliseconds:F2}ms，表面读回 {Readback.TotalMilliseconds:F2}ms，裁剪 {Crop.TotalMilliseconds:F2}ms，缩放 {Resize.TotalMilliseconds:F2}ms，交付 {Delivery.TotalMilliseconds:F2}ms，源过期 {SourceDrops}，交付过期 {LateDrops}";
}
