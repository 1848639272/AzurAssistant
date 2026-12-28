using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using AzurAssistant.Contracts;
using Windows.Graphics.Imaging;

namespace AzurAssistant.Platform;

// Owned by one serialized capture session. Only the cropped/scaled output may leave the session.
internal sealed class WindowPixelBuffer
{
    private byte[]? _surface;
    private int _width, _height;
    internal void Clear() => _surface = null;

    internal byte[]? Copy(SoftwareBitmap bitmap, WindowGeometry client, WindowFrameRead read,
        TimeSpan timestamp, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int width = bitmap.PixelWidth, height = bitmap.PixelHeight;
        int x = client.CropX, y = client.CropY;
        if (bitmap.BitmapPixelFormat != BitmapPixelFormat.Bgra8 || client.Width <= 0 || client.Height <= 0 ||
            x < 0 || y < 0 || x > width - client.Width || y > height - client.Height)
            throw new InvalidOperationException("捕获表面格式或客户区裁剪范围异常。");

        // CopyToBuffer packs BGRA rows for the whole bitmap, including any non-client columns.
        // The client may be narrower than this stride, even for a borderless 1080p game.
        int stride = checked(width * 4), bytes = checked(stride * height);
        bool native = client.Width == read.Width && client.Height == read.Height;
        bool direct = native && width == client.Width && height == client.Height;
        if (width != _width || height != _height || direct)
        {
            Clear();
            _width = width;
            _height = height;
        }
        var buffer = direct ? new byte[bytes] : (_surface ??= new byte[bytes]);
        var start = Stopwatch.GetTimestamp();
        try
        {
            var packed = buffer.AsBuffer();
            bitmap.CopyToBuffer(packed);
            if (packed.Length != bytes) throw new InvalidOperationException("捕获表面数据长度异常。");
        }
        finally { read.Readback += Stopwatch.GetElapsedTime(start); }
        token.ThrowIfCancellationRequested();
        read.AgeBeforeResize = WindowsGraphicsFrameSource.SystemNow - timestamp;
        if (read.AgeBeforeResize > TimeSpan.FromSeconds(1)) return null;
        if (direct) return buffer;
        start = Stopwatch.GetTimestamp();
        try
        {
            int rowBytes = checked(client.Width * 4);
            int offset = checked(y * stride + x * 4);
            if (!native)
            {
                // A strided view of the client rectangle is sufficient for the synchronous resizer.
                return read.Scale(buffer.AsSpan(offset, checked((client.Height - 1) * stride + rowBytes)),
                    client.Width, client.Height, stride);
            }
            var pixels = new byte[checked(rowBytes * client.Height)];
            for (int row = 0; row < client.Height; row++)
            {
                if ((row & 63) == 0) token.ThrowIfCancellationRequested();
                Buffer.BlockCopy(buffer, offset + row * stride, pixels, row * rowBytes, rowBytes);
            }
            return pixels;
        }
        finally
        {
            if (native) read.Crop += Stopwatch.GetElapsedTime(start);
            else read.Resize += Stopwatch.GetElapsedTime(start);
        }
    }
}
