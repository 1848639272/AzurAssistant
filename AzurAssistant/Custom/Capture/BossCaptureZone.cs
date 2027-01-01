using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using AzurAssistant.Features.WorldMap;
using AzurAssistant.Game.Navigation;

namespace AzurAssistant.Features.Routes;

internal static class BossCaptureZone
{
    internal const double RadiusMeters = 50;
    private const string BossCategory = "地区首领";
    private static readonly string[] Categories = [BossCategory];
    private static readonly ConcurrentDictionary<WorldMapRegion, WorldMapPoi[]> Cache = new();

    internal static bool Exclude(MapPosition target, bool allowCaptureNearBoss, Action<string> log)
    {
        if (allowCaptureNearBoss) return false;
        var region = WorldMapRegion.ByMapId(target.MapId);
        if (region is null || target.Floor != 0 || target.CoordinateVersion != (region.Tiles ? "map-pixel-v1" : "village-pixel-v1"))
            return Skip($"缺少匹配的地图数据（{target.MapId}，楼层 {target.Floor}，坐标版本 {target.CoordinateVersion}）");
        if (!InBounds(region, target.X, target.Y)) return Skip($"{region.Name}目标坐标无效");

        WorldMapPoi[] bosses;
        try
        {
            bosses = Cache.GetOrAdd(region, static r => LoadIndex(r));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or FormatException or JsonException or InvalidOperationException)
        {
            return Skip($"{region.Name}地区首领数据读取失败：{ex.Message}");
        }

        var (x, y) = region.ToCanvas(target.X, target.Y);
        // 像素与米往返换算时，恰好 50 米的点可能有浮点尾差。
        var nearest = WorldMapPoiMatch.Nearest(bosses, region, x, y, Categories, RadiusMeters + 1e-9, out var meters);
        return nearest is not null && Skip(FormattableString.Invariant($"距地区首领「{nearest.Name}」{meters:0.0}m（≤{RadiusMeters}m）"));

        bool Skip(string reason)
        {
            log(FormattableString.Invariant($"发现目标坐标 ({target.X:0.####},{target.Y:0.####})，{reason}，跳过自动捕捉。"));
            return true;
        }
    }

    // 未导入互动地图时，仍使用随程序提供的首领坐标。只读发行数据，不使用用户覆盖点。
    private static WorldMapPoi[] LoadIndex(WorldMapRegion region)
    {
        var items = WorldMapPoiLoader.Load(region).ToList();
        var path = Path.Combine(AppContext.BaseDirectory, "assets", "boss", "points.json");
        using var file = JsonDocument.Parse(File.ReadAllBytes(path),
            new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        if (!file.RootElement.TryGetProperty("Points", out var points) || points.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("首领坐标不可用。");
        foreach (var entry in points.EnumerateArray())
        {
            if (!entry.TryGetProperty("MapId", out var map) || map.GetString() != region.MapId) continue;
            if (!entry.TryGetProperty("X", out var x) || !entry.TryGetProperty("Y", out var y)
                || !x.TryGetDouble(out var px) || !y.TryGetDouble(out var py) || px <= 0 || py <= 0) continue;
            var (cx, cy) = region.ToCanvas(px, py);
            var name = entry.TryGetProperty("Name", out var label) ? label.GetString() : null;
            items.Add(new("boss-" + items.Count, name ?? "地区首领", Categories[0], cx, cy, "", false, false));
        }
        return Index(region, items);
    }

    internal static WorldMapPoi[] Index(WorldMapRegion region, IReadOnlyList<WorldMapPoi> points)
    {
        if (points.Count == 0) throw new InvalidDataException("地图点位为空。");
        var bosses = points.Where(p => !p.Story && p.CategoryLabel == BossCategory)
            .DistinctBy(p => (p.X, p.Y)).ToArray();
        // 当前夏露露村有地图点位，但没有地区首领。
        if (bosses.Length == 0 && region.MapId != "200000") throw new InvalidDataException("缺少地区首领点位。");
        foreach (var boss in bosses)
        {
            var (x, y) = region.FromCanvas(boss.X, boss.Y);
            if (!InBounds(region, x, y)) throw new InvalidDataException($"地区首领「{boss.Name}」坐标无效。");
        }
        return bosses;
    }

    private static bool InBounds(WorldMapRegion region, double x, double y) =>
        x >= 0 && y >= 0 && x < region.ImageSize && y < region.ImageSize;
}
