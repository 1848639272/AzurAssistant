using System.Diagnostics;
using AzurAssistant.Contracts;
using AzurAssistant.Vision;

namespace AzurAssistant.Runtime;

/// <summary>
/// Publishes game frames in reference coordinates while preserving the native client size for input.
/// </summary>
public sealed class ReferenceSpaceFrameSource(IFrameSource inner) : IFrameSource
{
    internal WindowFrameRead? LocalRead { get; } = inner is IWindowFrameSource
        ? new(FrameNormalizer.ReferenceWidth, FrameNormalizer.ReferenceHeight, ScaleClient) : null;

    private static void RequireSupported(int width, int height)
    {
        if ((width, height) is not ((1600, 900) or (2560, 1440) or (3840, 2160)))
            throw new InvalidOperationException($"游戏客户区为 {width}×{height}。请设为 1600×900、1920×1080、2560×1440 或 3840×2160，然后重新连接。");
    }

    internal static byte[] ScaleClient(ReadOnlySpan<byte> client, int width, int height, int stride)
    {
        RequireSupported(width, height);
        return FrameNormalizer.ResizeClient(client, width, height, stride);
    }

    public Task<FrameSnapshot> ReadAsync(CancellationToken cancellationToken)
    {
        if (LocalRead is null) return ReadOtherAsync(cancellationToken);
        LocalRead.Begin(Stopwatch.GetTimestamp());
        return ReadNextAsync(cancellationToken);
    }

    internal TimeoutException DeliveryExpired() => ((IWindowFrameSource)inner).ReadExpired("交付画面", LocalRead!.Limit);

    internal Task<FrameSnapshot> ReadNextAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var source = (IWindowFrameSource)inner;
        var read = LocalRead!;
        if (read.Remaining <= TimeSpan.Zero) throw source.ReadExpired("等待交付新帧", read.Limit);
        read.ResetCandidate();
        return source.ReadClientAsync(read, token);
    }

    private async Task<FrameSnapshot> ReadOtherAsync(CancellationToken cancellationToken)
    {
        var frame = await inner.ReadAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (frame.Width == FrameNormalizer.ReferenceWidth && frame.Height == FrameNormalizer.ReferenceHeight) return frame;
        RequireSupported(frame.Width, frame.Height);
        var pixels = FrameNormalizer.ToReference(frame.Pixels.Span, frame.Width, frame.Height);
        cancellationToken.ThrowIfCancellationRequested();
        return frame with
        {
            Width = FrameNormalizer.ReferenceWidth,
            Height = FrameNormalizer.ReferenceHeight,
            Pixels = pixels,
            NativeWidth = frame.Width,
            NativeHeight = frame.Height,
        };
    }

    public void Dispose() => inner.Dispose();
}
