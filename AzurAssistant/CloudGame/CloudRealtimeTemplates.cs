using System.IO;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AzurAssistant.Contracts;
using AzurAssistant.Vision;

namespace AzurAssistant.CloudGame;

/// <summary>
/// The real-time assist's templates (assets/realtime/manifest.json) with their raw scores. Upstream's InteractionAssets
/// only reports matches above the threshold; the recognition diagnostics need the score also when it falls short.
/// Read-only, never used to decide an action.
/// </summary>
internal sealed class CloudRealtimeTemplates
{
    internal sealed record Entry(string Id, ImageTemplate Template, PixelRegion Search, double Threshold);
    private readonly Dictionary<string, Entry> _entries;

    private CloudRealtimeTemplates(Dictionary<string, Entry> entries) => _entries = entries;

    public IReadOnlyCollection<Entry> All => _entries.Values;

    public static CloudRealtimeTemplates Load(string? directory = null)
    {
        directory ??= Path.Combine(AppContext.BaseDirectory, "assets", "realtime");
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "manifest.json")));
        var entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
        foreach (var item in document.RootElement.GetProperty("Templates").EnumerateArray())
        {
            var id = item.GetProperty("Id").GetString()!;
            using var stream = File.OpenRead(Path.Combine(directory, item.GetProperty("File").GetString()!));
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            var image = new FormatConvertedBitmap(decoder.Frames[0], PixelFormats.Bgra32, null, 0);
            var pixels = new byte[image.PixelWidth * image.PixelHeight * 4];
            image.CopyPixels(pixels, image.PixelWidth * 4, 0);
            var s = item.GetProperty("Search");
            entries[id] = new(id, OpenCvTemplateMatcher.Create(image.PixelWidth, image.PixelHeight, pixels),
                new PixelRegion(s.GetProperty("X").GetInt32(), s.GetProperty("Y").GetInt32(), s.GetProperty("Width").GetInt32(), s.GetProperty("Height").GetInt32()),
                item.TryGetProperty("Threshold", out var t) ? t.GetDouble() : OpenCvTemplateMatcher.DefaultUiThreshold);
        }
        return new(entries);
    }

    /// <summary>Raw score of one template in its own search region (NaN when the frame is not 1920×1080).</summary>
    public double Score(FrameSnapshot frame, string id)
    {
        if (frame.Width != 1920 || frame.Height != 1080 || !_entries.TryGetValue(id, out var entry)) return double.NaN;
        return OpenCvTemplateMatcher.Match(frame, entry.Template, entry.Search).Score;
    }

    public double Threshold(string id) => _entries.TryGetValue(id, out var entry) ? entry.Threshold : double.NaN;
}
