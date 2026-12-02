using System.Globalization;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AzurAssistant.Contracts;

namespace AzurAssistant.CloudGame;

/// <summary>
/// Keeps a game frame under logs/cloud when an upstream task gives up on a page it could not read, so the cloud picture
/// can be replayed offline. Never throws for a disk problem: the task continues exactly as upstream.
/// </summary>
internal static class CloudDiagnosticFrames
{
    public static async Task SaveAsync(string? logDirectory, FrameSnapshot frame, string tag, Action<string> log)
    {
        if (logDirectory is null) return;
        try
        {
            var path = await Task.Run(() =>
            {
                var directory = Path.Combine(logDirectory, "cloud");
                Directory.CreateDirectory(directory);
                var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
                var imagePath = Path.Combine(directory, $"{tag}-{stamp}-f{frame.Id}.png");
                var bitmap = BitmapSource.Create(frame.Width, frame.Height, 96, 96, PixelFormats.Bgra32, null, frame.Pixels.ToArray(), frame.Stride);
                bitmap.Freeze();
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using (var output = File.Create(imagePath)) encoder.Save(output);
                return imagePath;
            });
            log(CloudLog.Prefix + $"未找到目标，已保存当时的画面（可离线重放）：{path}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or InvalidOperationException)
        {
            log(CloudLog.Prefix + $"保存画面（{tag}）失败：{ex.Message}");
        }
    }
}
