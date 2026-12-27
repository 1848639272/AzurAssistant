using System;
using System.Collections.Generic;
using System.Linq;
using AzurAssistant.Game.Navigation;

namespace AzurAssistant.Features.WorldMap;

public static class WorldMapPoiMatch
{
    public static readonly string[] EggCategories = ["奇波蛋刷新候选", "奇波蛋"];
    public static readonly string[] KiboCategories = ["可捕捉奇波", "奇波候选出生位置"];
    public const double EggToleranceMeters = 45;
    public const double KiboToleranceMeters = 30;

    public static WorldMapPoi? Nearest(IReadOnlyList<WorldMapPoi> points, WorldMapRegion region,
        double canvasX, double canvasY, string[] categories, double toleranceMeters, out double meters)
    {
        WorldMapPoi? best = null;
        meters = double.NaN;
        var bestMeters = toleranceMeters;
        foreach (var poi in points)
        {
            if (poi.Story || !categories.Contains(poi.CategoryLabel, StringComparer.Ordinal)) continue;
            var dx = poi.X - canvasX;
            var dy = poi.Y - canvasY;
            var distance = Math.Sqrt(dx * dx + dy * dy) * region.MetersPerPixel;
            if (distance > bestMeters) continue;
            best = poi;
            bestMeters = distance;
        }
        if (best is not null) meters = bestMeters;
        return best;
    }

    public const double BearingToleranceDegrees = 8;

    public sealed record SpawnMatch(WorldMapPoi? Poi, double? Bearing, double? SceneMeters, double DifferenceMeters,
        int Candidates, string Basis, string Note);

    public static IReadOnlyList<SpawnMatch> MatchSpawns(IReadOnlyList<WorldMapPoi> points, WorldMapRegion region,
        MapPosition player, string[] categories, double toleranceMeters, IReadOnlyList<double> bearings,
        IReadOnlyList<double> sceneMeters, double maxSceneMeters = double.PositiveInfinity)
    {
        var bounded = double.IsFinite(maxSceneMeters);
        var (px, py) = region.ToCanvas(player.X, player.Y);
        var candidates = new List<(WorldMapPoi Poi, double Bearing, double Meters)>();
        foreach (var poi in points)
        {
            if (poi.Story || !categories.Contains(poi.CategoryLabel, StringComparer.Ordinal)) continue;
            var dx = poi.X - px;
            var dy = poi.Y - py;
            var meters = Math.Sqrt(dx * dx + dy * dy) * region.MetersPerPixel;
            if (!double.IsFinite(meters) || meters > maxSceneMeters + 1e-8) continue;
            var bearing = meters == 0 ? double.NaN : Math.Atan2(dy, dx) * 180 / Math.PI;
            candidates.Add((poi, bearing, meters));
        }
        var pool = sceneMeters.Where(m => double.IsFinite(m) && m > 0).Order().ToList();
        var angles = bearings.Where(double.IsFinite).ToArray();
        var observedCount = Math.Max(angles.Length, pool.Count);
        if (observedCount == 0) return [new(null, null, null, double.NaN, 0, "", "无小地图方位、未读到场景距离")];
        var results = new SpawnMatch[observedCount];
        var options = new List<(int Index, WorldMapPoi Poi, double Meters, double Diff, double Error)>();
        var counts = new int[angles.Length];
        var distances = pool.Distinct().ToArray();
        for (var i = 0; i < angles.Length; i++)
        {
            foreach (var c in candidates)
            {
                var angle = Math.Abs(Math.IEEERemainder(c.Bearing - angles[i], 360));
                if (!double.IsFinite(angle) || angle > BearingToleranceDegrees) continue;
                counts[i]++;
                foreach (var meters in distances)
                {
                    var diff = Math.Abs(c.Meters - meters);
                    if (meters > maxSceneMeters || diff > toleranceMeters) continue;
                    var error = Math.Sqrt(diff * diff + 2 * meters * c.Meters * (1 - Math.Cos(angle * Math.PI / 180)));
                    options.Add((i, c.Poi, meters, diff, error));
                }
            }
        }

        // 所有方位先竞争最相符的证据，避免按检测顺序抢走另一个目标唯一的距离。相同米数逐条消耗。
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var option in options.OrderBy(o => o.Error).ThenBy(o => counts[o.Index])
            .ThenBy(o => o.Poi.Id, StringComparer.Ordinal))
        {
            var index = option.Index;
            if (results[index] is not null || used.Contains(option.Poi.Id) || !pool.Remove(option.Meters)) continue;
            used.Add(option.Poi.Id);
            results[index] = new(option.Poi, angles[index], option.Meters, option.Diff, counts[index],
                counts[index] == 1 ? "方位角唯一匹配（场景距离一致）" : "方位角+场景距离", "");
        }
        candidates.RemoveAll(c => used.Contains(c.Poi.Id));
        for (var i = 0; i < angles.Length; i++)
        {
            if (results[i] is not null) continue;
            var bearing = angles[i];
            var along = candidates.Where(c => Math.Abs(Math.IEEERemainder(c.Bearing - bearing, 360)) <= BearingToleranceDegrees).ToList();
            if (pool.Count == 0 && along.Count == 1)
            {
                var poi = along[0].Poi;
                results[i] = new(poi, bearing, null, 0, 1, "方位角唯一匹配", "");
                candidates.RemoveAll(c => c.Poi.Id == poi.Id);
                continue;
            }
            if (!bounded && pool.Count > 0 && along.Count <= 1)
            {
                results[i] = ResolveDistance(bearing);
                continue;
            }
            var distance = pool.Count == 0 ? (double?)null : pool[0];
            if (distance.HasValue) pool.RemoveAt(0);
            var reason = distance is { } d ? $"场景距离 {d:0}m 对不上" : "未读到场景距离";
            results[i] = new(null, bearing, distance, double.NaN, along.Count, "",
                $"方位 {bearing:0}° 附近 {along.Count} 个候选、{reason}");
        }
        for (var i = angles.Length; i < observedCount; i++) results[i] = ResolveDistance(null);
        return results;

        SpawnMatch ResolveDistance(double? bearing)
        {
            var meters = pool[0];
            pool.RemoveAt(0);
            var within = candidates.Select(c => (c.Poi, Diff: Math.Abs(c.Meters - meters)))
                .Where(x => meters <= maxSceneMeters && x.Diff <= toleranceMeters)
                .OrderBy(x => x.Diff).ThenBy(x => x.Poi.Id, StringComparer.Ordinal).ToList();
            if (within.Count == 0)
                return new(null, bearing, meters, double.NaN, 0, "", $"场景距离 {meters:0}m 附近没有刷新点");
            var best = within[0];
            // OCR 只给出整数米。误差在 1 米内的多个同心候选，仅当有足够同距观测时才逐一分配。
            var tied = within.Count(x => x.Diff - best.Diff <= 1);
            if (bounded && tied > 1 + pool.Count(m => m == meters))
                return new(null, bearing, meters, double.NaN, tied, "", $"无小地图方位，场景距离 {meters:0}m 有 {tied} 个近似等距候选");
            candidates.RemoveAll(c => c.Poi.Id == best.Poi.Id);
            return new(best.Poi, bearing, meters, best.Diff, within.Count,
                within.Count == 1 ? "场景距离唯一匹配" : "场景距离最近匹配", "");
        }
    }
}
