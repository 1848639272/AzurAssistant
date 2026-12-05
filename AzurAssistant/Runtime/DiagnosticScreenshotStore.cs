using System.Globalization;
using System.IO;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AzurAssistant.Contracts;

namespace AzurAssistant.Runtime;

/// <summary>Writes diagnostic stills into the daily log directory, including production-page misses and hatchery open/enter/close frames. Not used for successful recipe confirms.</summary>
internal static class DiagnosticScreenshotStore
{
    internal const string FilePrefix = "AzurAssistant-diag-";
    private const int MaximumPixels = 16_777_216;

    public static string? TrySave(string directory, FrameSnapshot frame, string building, string recipe, string reason, out string? error)
    {
        error = null;
        try
        {
            var pixels = checked((long)frame.Width * frame.Height);
            if (frame.Width <= 0 || frame.Height <= 0 || pixels > MaximumPixels || frame.Pixels.Length != pixels * 4)
            {
                error = "诊断截图像素尺寸无效或超过上限";
                return null;
            }

            Directory.CreateDirectory(directory);
            var stamp = DateTimeOffset.Now.ToString("yyyy-MM-dd-HHmmss-fff", CultureInfo.InvariantCulture);
            var name = $"{FilePrefix}{stamp}-{Sanitize(building)}-{Sanitize(recipe)}-{Sanitize(reason)}";
            var imagePath = Path.Combine(directory, name + ".png");
            var temporary = imagePath + ".tmp";
            try
            {
                var bitmap = BitmapSource.Create(frame.Width, frame.Height, 96, 96, PixelFormats.Bgra32,
                    null, frame.Pixels.ToArray(), frame.Stride);
                bitmap.Freeze();
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    encoder.Save(output);
                File.Move(temporary, imagePath);
                return imagePath;
            }
            finally
            {
                try { if (File.Exists(temporary)) File.Delete(temporary); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or OverflowException)
        {
            error = ex.Message;
            return null;
        }
    }

    private static string Sanitize(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "unknown";
        var builder = new StringBuilder(value.Length);
        foreach (var ch in value.Trim())
        {
            if (char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.') builder.Append(ch);
            else builder.Append('-');
        }
        var text = builder.ToString().Trim('-');
        return text.Length == 0 ? "unknown" : text.Length <= 40 ? text : text[..40];
    }
}
