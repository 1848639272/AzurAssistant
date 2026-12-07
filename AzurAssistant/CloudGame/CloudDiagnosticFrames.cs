using System.Globalization;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AzurAssistant.Contracts;
using AzurAssistant.UI;

namespace AzurAssistant.CloudGame;

/// <summary>Frames the recognition records save to logs\cloud for offline replay.</summary>
internal static class CloudDiagnosticFrames
{
    /// <summary>Writes the BGRA <paramref name="pixels"/> (a copy, changed here) to logs\cloud\&lt;prefix&gt;-&lt;time&gt;-&lt;reason&gt;.png
    /// and returns the path. The UID is blacked out first; recognition never reads it.</summary>
    public static string Save(byte[] pixels, int width, int height, int stride, string logs, string prefix, string reason)
    {
        var uid = UidMaskWindow.Region;
        for (var y = uid.Y; y < Math.Min(height, uid.Y + uid.Height); y++)
            Array.Clear(pixels, y * stride + uid.X * 4, Math.Min(uid.Width, width - uid.X) * 4);
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        var directory = Path.Combine(logs, "cloud");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"{prefix}-{DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture)}-{reason}.png");
        using (var output = File.Create(path)) encoder.Save(output);
        return path;
    }

    /// <summary>
    /// Keeps the frame an upstream task gave up on (for example the crisis list a target was not found on) and logs where.
    /// A disk problem is only logged: the task continues exactly as upstream.
    /// </summary>
    public static async Task SaveAsync(string? logs, FrameSnapshot frame, string prefix, Action<string> log)
    {
        if (logs is null) return;
        try
        {
            var path = await Task.Run(() => Save(frame.Pixels.ToArray(), frame.Width, frame.Height, frame.Stride, logs, prefix, "not-found"));
            log(CloudLog.Prefix + $"未找到目标，已保存当时的画面（可离线重放）：{path}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or InvalidOperationException)
        {
            log(CloudLog.Prefix + $"保存画面（{prefix}）失败：{ex.Message}");
        }
    }

}
