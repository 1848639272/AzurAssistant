using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AzurAssistant.CloudGame;

/// <summary>
/// The official page's own network line, shown when its floating-ball menu has 「网络状态 = 详细」 (or 简洁),
/// e.g. "延迟：26ms 丢包率：0% 带宽率：0.9MB/s FPS：30". Each value is null when the line does not carry it.
/// </summary>
internal sealed record CloudPageNetwork(double? LatencyMs, double? LossPercent, double? BandwidthMBps, double? Fps, string Raw)
{
    private static readonly Regex Latency = new(@"延迟\s*[:：]\s*(\d+(?:\.\d+)?)\s*ms", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Loss = new(@"丢包(?:率)?\s*[:：]\s*(\d+(?:\.\d+)?)\s*%", RegexOptions.CultureInvariant);
    private static readonly Regex Bandwidth = new(@"(?:带宽|码率)(?:率)?\s*[:：]\s*(\d+(?:\.\d+)?)\s*(KB|MB|Kb|Mb|kbps|Mbps|KB/s|MB/s)?",
        RegexOptions.CultureInvariant);
    private static readonly Regex Frames = new(@"(?:FPS|帧率)\s*[:：]\s*(\d+(?:\.\d+)?)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public bool HasAny => LatencyMs is not null || LossPercent is not null || BandwidthMBps is not null || Fps is not null;

    /// <summary>Parses the line; null when it holds none of the known values.</summary>
    public static CloudPageNetwork? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        static double? Number(Match m) => m.Success && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;
        double? bandwidth = null;
        var b = Bandwidth.Match(text);
        if (Number(b) is { } raw)
        {
            var unit = b.Groups[2].Value;
            // The page writes "MB/s"; other spellings are converted to megabytes per second just in case it changes.
            bandwidth = unit switch
            {
                "KB" or "KB/s" => raw / 1024,
                "Kb" or "kbps" => raw / 8000,
                "Mb" or "Mbps" => raw / 8,
                _ => raw
            };
        }
        var result = new CloudPageNetwork(Number(Latency.Match(text)), Number(Loss.Match(text)), bandwidth, Number(Frames.Match(text)),
            text.Length > 200 ? text[..200] : text);
        return result.HasAny ? result : null;
    }
}

/// <summary>What the page's floating-ball menu shows as selected (only known after the menu was opened once).</summary>
internal sealed record CloudPageMenu(string? Quality, string? NetworkMode, string? FrameRate)
{
    private static readonly string[] QualityOrder = ["标清", "高清", "超清", "原画"];

    /// <summary>超清 or 原画.</summary>
    public bool QualityHighEnough => Quality is { } q && Array.IndexOf(QualityOrder, q) >= 2;

    /// <summary>The frame rate chosen in the menu (30 or 60), or null.</summary>
    public int? FrameRateSetting => FrameRate switch { "30帧" => 30, "60帧" => 60, _ => null };

    public static CloudPageMenu? Parse(JsonElement message)
    {
        if (!message.TryGetProperty("menu", out var m) || m.ValueKind != JsonValueKind.Object) return null;
        static string? S(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        var menu = new CloudPageMenu(S(m, "quality"), S(m, "netMode"), S(m, "fps"));
        return menu.Quality is null && menu.NetworkMode is null && menu.FrameRate is null ? null : menu;
    }

    /// <summary>Keeps what <paramref name="older"/> knew for groups this report does not show.</summary>
    public CloudPageMenu MergeInto(CloudPageMenu? older) =>
        new(Quality ?? older?.Quality, NetworkMode ?? older?.NetworkMode, FrameRate ?? older?.FrameRate);
}
