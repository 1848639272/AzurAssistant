using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace AzurAssistant.Features.WorldMap;

public static class WorldMapPoiLoader
{
    private static readonly string Root = Path.Combine(AppContext.BaseDirectory, "assets", "map");
    private static readonly Dictionary<WorldMapRegion, IReadOnlyList<WorldMapPoi>> Cache = [];

    public static WorldMapCategory CategoryOf(string label) => WorldMapGroups.CategoryOf(label);
    public static string? IconPath(string icon) => string.IsNullOrEmpty(icon) ? null : FindAsset("icons", icon + ".png");

    public static string? FindAsset(params string[] parts)
    {
        if (parts.Any(part => string.IsNullOrWhiteSpace(part) || part is "." or ".."
            || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || part.Contains('\\'))) return null;
        var path = Path.Combine([Root, .. parts]);
        return File.Exists(path) ? path : null;
    }

    public static IReadOnlyList<WorldMapPoi> Load(WorldMapRegion region)
    {
        lock (Cache)
        {
            if (Cache.TryGetValue(region, out var points)) return points;
            var stem = "tc-" + region.MapId;
            var path = FindAsset("poi", stem + ".json") ?? FindAsset("poi", stem + ".js");
            if (path == null) return [];
            return Cache[region] = WorldMapPointReader.Read(region, path);
        }
    }
}
