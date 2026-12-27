using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text.Json;

namespace AzurAssistant.Features.WorldMap;

internal static class WorldMapPointReader
{
    internal static IReadOnlyList<WorldMapPoi> Read(WorldMapRegion region, string path)
    {
        try
        {
            using var file = File.OpenRead(path);
            using var doc = path.EndsWith(".js", StringComparison.OrdinalIgnoreCase)
                ? ReadEnvelope(file, region.MapId) : JsonDocument.Parse(file);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("points", out var points)
                || points.ValueKind != JsonValueKind.Array) throw new InvalidDataException("点位数据缺少 points 数组。");
            var result = new List<WorldMapPoi>();
            foreach (var point in points.EnumerateArray())
                if (Parse(region, point) is { } poi) result.Add(poi);
            return result.AsReadOnly();
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            throw new InvalidDataException("点位数据格式无效。", ex);
        }
    }

    // Only decode the two JSON arguments of receive(). Never execute the script.
    private static JsonDocument ReadEnvelope(Stream file, string mapId)
    {
        using var reader = new StreamReader(file);
        var text = reader.ReadToEnd();
        const string call = "receive(";
        var start = text.IndexOf(call, StringComparison.Ordinal);
        var end = start < 0 ? -1 : text.IndexOf(')', start);
        if (end < 0) throw new InvalidDataException("点位数据格式无效。");
        var args = JsonSerializer.Deserialize<string[]>("[" + text[(start + call.Length)..end] + "]");
        if (args is not [var id, { } payload] || id != "tc-" + mapId) throw new InvalidDataException("点位区域不匹配。");
        using var compressed = new MemoryStream(Convert.FromBase64String(payload));
        using var gzip = new GZipStream(compressed, CompressionMode.Decompress);
        using var output = new MemoryStream();
        var buffer = new byte[81920];
        int count;
        while ((count = gzip.Read(buffer)) > 0)
        {
            if (output.Length + count > 128 * 1024 * 1024) throw new InvalidDataException("点位解压数据过大。");
            output.Write(buffer, 0, count);
        }
        return JsonDocument.Parse(output.GetBuffer().AsMemory(0, (int)output.Length));
    }

    private static JsonElement Field(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var value) ? value : default;

    private static double Number(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Number when value.TryGetDouble(out var d) && double.IsFinite(d) => d,
        JsonValueKind.String when double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
            && double.IsFinite(d) => d,
        _ => double.NaN,
    };

    private static WorldMapPoi? Parse(WorldMapRegion region, JsonElement point)
    {
        var id = Field(point, "id");
        if (id.ValueKind is not (JsonValueKind.Number or JsonValueKind.String) || string.IsNullOrWhiteSpace(id.ToString())
            || Field(point, "markerType").ToString() == "spawner") return null;
        var loc = Field(point, "map");
        var lng = Number(Field(loc, "lng"));
        var lat = Number(Field(loc, "lat"));
        if (!double.IsFinite(lng) || !double.IsFinite(lat)) return null;
        var (x, y) = region.ToCanvas(lng, region.ImageSize - lat);
        var raw = Field(point, "raw");
        var expand = Field(raw, "expandId");
        var expanded = expand.ValueKind == JsonValueKind.Number ? expand.GetDouble() != 0
            : expand.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(expand.GetString());
        var label = Field(point, "categoryLabel").ToString();
        if (string.IsNullOrWhiteSpace(label)) label = "其他";
        if (label == "传送设施" && !expanded) label = "出生与传送落点";
        var category = WorldMapPoiLoader.CategoryOf(label);
        var name = Field(point, "displayName").ToString();
        var story = Field(raw, "isstory");
        var xyz = Field(point, "xyz");
        var height = xyz.ValueKind == JsonValueKind.Array && xyz.GetArrayLength() >= 2 ? Number(xyz[1]) : double.NaN;
        return new(id.ToString(), string.IsNullOrWhiteSpace(name) ? label : name, label, x, y, category.Color,
            category.DefaultVisible, category.Landmark, story.ValueKind == JsonValueKind.Number && story.GetDouble() != 0, height);
    }
}
