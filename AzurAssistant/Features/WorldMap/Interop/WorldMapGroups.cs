using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AzurAssistant.Features.WorldMap;

// Optional layers.json contains groups and categories matching the two public records.
public static class WorldMapGroups
{
    private sealed record Layers(WorldMapGroup[]? Groups, WorldMapCategory[]? Categories);
    private static readonly WorldMapGroup Other = new("其他", "#526780", "", "");
    private static readonly Dictionary<string, WorldMapCategory> Categories = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, WorldMapGroup> Labels = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, WorldMapGroup> Icons = new(StringComparer.Ordinal);
    public static readonly IReadOnlyList<WorldMapGroup> All;

    static WorldMapGroups()
    {
        var groups = new List<WorldMapGroup>();
        var names = new HashSet<string>(StringComparer.Ordinal) { Other.Name };
        var layers = ReadLayers();
        foreach (var group in layers?.Groups ?? [])
        {
            if (group is null || string.IsNullOrWhiteSpace(group.Name) || !ValidColor(group.Color)
                || !names.Add(group.Name)) continue;
            var entry = group with { Labels = group.Labels ?? "", Icons = group.Icons ?? "" };
            groups.Add(entry);
            foreach (var label in entry.Labels.Split(' ', StringSplitOptions.RemoveEmptyEntries)) Labels[label] = entry;
            foreach (var icon in entry.Icons.Split(' ', StringSplitOptions.RemoveEmptyEntries)) Icons[icon] = entry;
        }
        groups.Add(Other);
        All = groups.AsReadOnly();
        foreach (var category in layers?.Categories ?? [])
            if (category is not null && !string.IsNullOrWhiteSpace(category.Label) && ValidColor(category.Color))
                Categories[category.Label] = category with { Icon = category.Icon ?? "" };
    }

    private static bool ValidColor(string? color) => color != null && Regex.IsMatch(color, @"\A#[0-9a-fA-F]{6}\z");

    private static Layers? ReadLayers()
    {
        var path = WorldMapPoiLoader.FindAsset("layers.json");
        if (path == null) return null;
        try
        {
            using var file = File.OpenRead(path);
            return JsonSerializer.Deserialize<Layers>(file, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static WorldMapCategory CategoryOf(string label) => Categories.TryGetValue(label, out var category)
        ? category : new(label, "", Other.Color, true, false);

    public static WorldMapGroup Of(WorldMapCategory category) => Labels.TryGetValue(category.Label, out var group)
        ? group : Icons.GetValueOrDefault(category.Icon, Other);
}
