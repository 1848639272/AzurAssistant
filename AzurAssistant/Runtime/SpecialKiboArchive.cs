using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace AzurAssistant.Runtime;

internal static class SpecialKiboArchive
{
    private static readonly Regex FileName = new(
        @"^(特殊奇波[零一二三四五六七八九十百千万亿]*)([0-9]{2}-[0-9]{2}-[0-9]{2})(-地图)?\.png$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    internal sealed record Picture(string Path, string? Label);
    internal sealed record Card(string Name, string Timestamp, IReadOnlyList<Picture> Pictures);
    private sealed record Shot(string Path, string Name, TimeOnly Time, bool IsMap, bool Numbered);

    public static IReadOnlyList<Card> Read(string logDirectory)
    {
        var root = Path.Combine(logDirectory, "特殊标记");
        if (!Directory.Exists(root)) return [];
        return Directory.EnumerateDirectories(root)
            .Select(folder => (Folder: folder, Date: ReadDate(Path.GetFileName(folder))))
            .Where(day => day.Date.HasValue)
            .OrderByDescending(day => day.Date)
            .SelectMany(day => ReadDay(day.Folder, day.Date!.Value))
            .ToArray();
    }

    private static DateOnly? ReadDate(string text) =>
        DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date : null;

    private static IEnumerable<Card> ReadDay(string folder, DateOnly date)
    {
        // Only numbered screenshots identify the two views of a single marker.
        var groups = Directory.EnumerateFiles(folder, "特殊奇波*.png")
            .Select(Parse).OfType<Shot>()
            .GroupBy(shot => shot.Numbered ? shot.Name : shot.Path, StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups.Select(items => items.OrderBy(shot => shot.IsMap).ThenBy(shot => shot.Time).ToArray())
                     .OrderByDescending(items => items[0].Time))
        {
            if (group.Length == 2 && !group[1].IsMap && group[1].Time - group[0].Time > TimeSpan.FromHours(12))
                Array.Reverse(group); // The map can be captured just after midnight.
            var pictures = group.Select((shot, index) => new Picture(shot.Path,
                shot.IsMap || index == 1 ? "地图" : group.Length > 1 ? "现场" : null)).ToArray();
            yield return new Card(group[0].Name, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                + "  " + group[0].Time.ToString("HH:mm:ss", CultureInfo.InvariantCulture), pictures);
        }
    }

    private static Shot? Parse(string path)
    {
        var match = FileName.Match(Path.GetFileName(path));
        if (!match.Success || !TimeOnly.TryParseExact(match.Groups[2].Value, "HH-mm-ss", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var time)) return null;
        var name = match.Groups[1].Value;
        return new Shot(path, name, time, match.Groups[3].Success, name.Length > "特殊奇波".Length);
    }
}
