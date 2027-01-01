using System.IO;
using System.Text.Json;
using AzurAssistant.Runtime;

namespace AzurAssistant.Features.WorldMap;

/// <summary>data/air-walls.json 的根对象：按地图记录的手标空气墙禁区。</summary>
internal sealed class AirWallZoneFile
{
    public int SchemaVersion { get; set; } = 1;
    public List<AirWallZone> Zones { get; set; } = [];
}

/// <summary>一个空气墙禁区：地图 id + 名称 + 闭合多边形顶点（8192 画布坐标，按顺序首尾相连）。</summary>
internal sealed class AirWallZone
{
    public string MapId { get; set; } = "";
    public string Name { get; set; } = "";
    public double[][] Polygon { get; set; } = [];
    /// <summary>绕行时离禁区边界至少留多少米（不填用默认 8 米）；不死贴墙，免得跑图时碰撞卡死。</summary>
    public double? ClearanceMeters { get; set; }
}

/// <summary>
/// 空气墙禁区（data/air-walls.json）：用户在游戏地图上沿空气墙飞出来的轨迹，就是禁区的边界。
/// 「转自动路线」生成折线时用它把线路挡在禁区外：折线穿进禁区（含安全距离）的那一段，
/// 整段换成本图禁区以外的「最短安全路径」（只在必须拐弯的禁区外扩顶点上折一下），
/// 不再沿墙描一串细碎小折角，也不贴着墙根走。
/// 禁区只在生成路线时起作用，跑图运行时不再做卡墙修正。
/// </summary>
internal static class AirWallZones
{
    private static string FilePath => Path.Combine(AssistantPaths.Current.UserDirectory, "data", "air-walls.json");

    /// <summary>禁区安全距离默认值（米）：折返/绕行点离空气墙至少这么远，避免贴墙碰撞卡死，同时保证扫描能覆盖到墙边。</summary>
    private const double DefaultClearanceMeters = 8.0;

    /// <summary>采样判定安全时的容差（画布像素）。</summary>
    private const double SafetyEpsilon = 0.5;

    private sealed class Zone
    {
        public required List<(double X, double Y)> Points { get; init; }
        public required double Clearance { get; init; }
    }

    /// <summary>读取某张地图的全部禁区（顶点换算到与传入折线一致的坐标系，附带按米换算出的安全距离像素值）。</summary>
    private static List<Zone> LoadZones(string mapId)
    {
        var zones = new List<Zone>();
        if (string.IsNullOrEmpty(mapId) || !File.Exists(FilePath)) return zones;
        AirWallZoneFile? file;
        try
        {
            file = JsonSerializer.Deserialize<AirWallZoneFile>(File.ReadAllBytes(FilePath),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return zones; }
        if (file?.Zones is null) return zones;
        var region = WorldMapRegion.ByMapId(mapId);
        var metersPerPixel = region is { MetersPerPixel: > 0 } ? region.MetersPerPixel : 0.25;
        foreach (var zone in file.Zones)
        {
            if (zone is null || zone.MapId != mapId || zone.Polygon is null || zone.Polygon.Length < 3) continue;
            var polygon = new List<(double X, double Y)>(zone.Polygon.Length);
            var valid = true;
            foreach (var point in zone.Polygon)
            {
                if (point is null || point.Length < 2 || !double.IsFinite(point[0]) || !double.IsFinite(point[1])) { valid = false; break; }
                // 折线传入的是区域本地坐标（FromCanvas 之后），顶点按同样换算（xysg Offfset=0 时就是原值）。
                polygon.Add(region is null ? (point[0], point[1]) : region.FromCanvas(point[0], point[1]));
            }
            if (!valid) continue;
            var clearanceMeters = zone.ClearanceMeters is > 0 and var meters ? meters : DefaultClearanceMeters;
            zones.Add(new Zone { Points = polygon, Clearance = clearanceMeters / metersPerPixel });
        }
        return zones;
    }

    /// <summary>
    /// 让一条折线避开本图所有禁区：
    /// 相邻折线点之间整段离禁区始终 ≥ 安全距离，就原样保留；
    /// 线段穿进禁区安全带，就换成绕「外扩禁区」的最短安全路径（Dijkstra + 可见性图，只在必须拐弯的外扩顶点上落点）；
    /// 折线点本身落在安全带内（比如贴墙折返的尖点），就把它推到最近的墙外安全点并保留这个折返；
    /// 最后再把「能直连且偏离不超过 straightenTolerance」的多余点拉直。清理后不足 2 个点原样返回。
    /// </summary>
    internal static bool IsClearPath(IReadOnlyList<(double X, double Y)> points, string mapId)
    {
        var zones = LoadZones(mapId);
        if (points.Any(p => !IsSafePoint(p, zones))) return false;
        for (var i = 1; i < points.Count; i++)
            if (!IsSafeSegment(points[i - 1], points[i], zones)) return false;
        return true;
    }

    internal static List<(double X, double Y)> Avoid(IReadOnlyList<(double X, double Y)> points, string mapId, double straightenTolerance = 0)
    {
        var zones = LoadZones(mapId);
        if (points.Count < 2) return points.ToList();
        if (zones.Count == 0)
        {
            // 这张图没有手标禁区也要拉直：近直线点整张地图统一去掉。
            var plain = new List<bool>(points.Count);
            for (var i = 0; i < points.Count; i++) plain.Add(false);
            return straightenTolerance > 0
                ? Straighten(points.ToList(), plain, zones, straightenTolerance).Points
                : points.ToList();
        }
        var safeNodes = new List<(double X, double Y)>();
        foreach (var zone in zones) safeNodes.AddRange(Inflate(zone));
        safeNodes.RemoveAll(node => !IsSafePoint(node, zones));

        var startSafe = IsSafePoint(points[0], zones);
        var start = startSafe ? points[0] : PushAllOutside(points[0], zones);
        var result = new List<(double X, double Y)> { start };
        var generated = new List<bool> { !startSafe }; // true = 禁区绕行/推出的点（可被拉直），false = 原路线点（不动）
        for (var i = 1; i < points.Count; i++)
        {
            var original = points[i];
            var isGenerated = false;
            var point = original;
            if (!IsSafePoint(point, zones))
            {
                // 安全距离内的点（贴墙折返的尖点、贴墙终点等）：沿最近方向推出到墙外安全点，折返/覆盖保留。
                point = PushAllOutside(point, zones);
                isGenerated = true;
            }
            var from = result[^1];
            if (IsSafeSegment(from, point, zones))
            {
                result.Add(point);
                generated.Add(isGenerated);
                continue;
            }
            var path = ShortestSafePath(from, point, zones, safeNodes);
            if (path.Count < 2)
            {
                result.Add(point);
                generated.Add(isGenerated);
                continue;
            }
            for (var k = 1; k < path.Count; k++)
            {
                result.Add(path[k]);
                generated.Add(k < path.Count - 1 || isGenerated);
            }
        }
        var (cleaned, cleanedGenerated) = CleanWithFlags(result, generated);
        if (straightenTolerance > 0) (cleaned, _) = Straighten(cleaned, cleanedGenerated, zones, straightenTolerance);
        return cleaned.Count >= 2 ? cleaned : points.ToList();
    }

    /// <summary>
    /// 去掉「能直连（整段仍安全）且偏离不超过容差」的多余点：不管是原路线点还是绕行/推出的点，
    /// 只要夹在相邻两点之间几乎共线就删掉（用户明确要求：这种点不要留）。
    /// 首尾点不动；来回折返（弦明显短于两段之和）也不删，免得丢掉覆盖。
    /// </summary>
    private static (List<(double X, double Y)> Points, List<bool> Generated) Straighten(List<(double X, double Y)> points,
        List<bool> generated, List<Zone> zones, double tolerance)
    {
        var list = points.ToList();
        var flags = generated.ToList();
        var removed = true;
        while (removed && list.Count > 2)
        {
            removed = false;
            for (var i = 1; i < list.Count - 1; i++)
            {
                var before = list[i - 1];
                var here = list[i];
                var after = list[i + 1];
                var chord = Distance(before, after);
                var legA = Distance(before, here);
                var legB = Distance(here, after);
                // 折返尖点（近乎原路返回）不能拉直：弦会远短于两段之和。
                if (chord < Math.Min(legA, legB) * 0.75) continue;
                // 「和直线没区别」= 夹在前后两点连成的直线附近（偏离 ≤ 传入容差），迭代到收敛。
                // 不按转角删：19° 但段很长的点偏离可能几十米，删了会漏扫；偏离判据天然安全。
                if (DistanceToSegment(here.X, here.Y, before, after) > tolerance) continue;
                if (!IsSafeSegment(before, after, zones)) continue;
                list.RemoveAt(i);
                flags.RemoveAt(i);
                removed = true;
                i--;
            }
        }
        return (list, flags);
    }

    /// <summary>绕外扩禁区的最短安全路径（节点 = 起终点 + 所有外扩顶点；边 = 整段离所有禁区 ≥ 安全距离）。</summary>
    private static List<(double X, double Y)> ShortestSafePath((double X, double Y) from, (double X, double Y) to,
        List<Zone> zones, List<(double X, double Y)> safeNodes)
    {
        var nodes = new List<(double X, double Y)>(safeNodes.Count + 2) { from, to };
        nodes.AddRange(safeNodes);
        var count = nodes.Count;
        var dist = new double[count];
        Array.Fill(dist, double.PositiveInfinity);
        var prev = new int[count];
        Array.Fill(prev, -1);
        var done = new bool[count];
        dist[0] = 0;
        for (var iter = 0; iter < count; iter++)
        {
            var u = -1;
            for (var k = 0; k < count; k++)
                if (!done[k] && (u < 0 || dist[k] < dist[u])) u = k;
            if (u < 0 || double.IsPositiveInfinity(dist[u])) break;
            if (u == 1) break;
            done[u] = true;
            for (var v = 0; v < count; v++)
            {
                if (v == u || done[v]) continue;
                var candidate = dist[u] + Distance(nodes[u], nodes[v]);
                if (candidate >= dist[v]) continue;
                if (!IsSafeSegment(nodes[u], nodes[v], zones)) continue;
                dist[v] = candidate;
                prev[v] = u;
            }
        }
        if (double.IsPositiveInfinity(dist[1])) return [];
        var path = new List<(double X, double Y)>();
        for (var at = 1; at >= 0; at = prev[at])
        {
            path.Add(nodes[at]);
            if (at == 0) break;
        }
        path.Reverse();
        return path;
    }

    /// <summary>把禁区多边形向外扩 clearance，得到「安全边界」顶点：顶点沿外角平分线外移，再迭代校正到距边界 ≥ clearance。</summary>
    private static List<(double X, double Y)> Inflate(Zone zone)
    {
        var polygon = zone.Points;
        var n = polygon.Count;
        var clearance = zone.Clearance;
        var normals = new List<(double X, double Y)>(n);
        for (var i = 0; i < n; i++)
        {
            var a = polygon[i];
            var b = polygon[(i + 1) % n];
            var dx = b.X - a.X;
            var dy = b.Y - a.Y;
            var length = Math.Sqrt(dx * dx + dy * dy);
            if (length < 1e-9) { normals.Add((0, 0)); continue; }
            var nx = dy / length;
            var ny = -dx / length;
            if (Inside(polygon, (a.X + b.X) / 2 + nx, (a.Y + b.Y) / 2 + ny)) { nx = -nx; ny = -ny; }
            normals.Add((nx, ny));
        }
        var inflated = new List<(double X, double Y)>(n);
        for (var i = 0; i < n; i++)
        {
            var p = polygon[i];
            var n1 = normals[(i - 1 + n) % n];
            var n2 = normals[i];
            var sx = n1.X + n2.X;
            var sy = n1.Y + n2.Y;
            var sumLength = Math.Sqrt(sx * sx + sy * sy);
            var denominator = 1 + n1.X * n2.X + n1.Y * n2.Y;
            (double X, double Y) guess;
            if (denominator > 0.25 && sumLength > 1e-6)
                guess = (p.X + clearance * sx / denominator, p.Y + clearance * sy / denominator);
            else if (sumLength > 1e-6)
                guess = (p.X + clearance * sx / sumLength, p.Y + clearance * sy / sumLength);
            else
                guess = (p.X + clearance * n1.X, p.Y + clearance * n1.Y);
            inflated.Add(PushOutside(polygon, guess, clearance));
        }
        return inflated;
    }

    /// <summary>把一个点推到当前多边形外、且离边界至少 clearance 的地方。</summary>
    private static (double X, double Y) PushOutside(List<(double X, double Y)> polygon, (double X, double Y) p, double clearance)
    {
        var current = p;
        for (var iter = 0; iter < 16; iter++)
        {
            var sd = SignedDistance(polygon, current.X, current.Y);
            if (sd >= clearance - 0.25) break;
            var (nearest, edge) = NearestBoundaryInfo(polygon, current);
            var dx = current.X - nearest.X;
            var dy = current.Y - nearest.Y;
            var length = Math.Sqrt(dx * dx + dy * dy);
            double gx, gy;
            if (length > 1e-6)
            {
                gx = dx / length;
                gy = dy / length;
                if (sd < 0) { gx = -gx; gy = -gy; }
            }
            else
            {
                var a = polygon[edge];
                var b = polygon[(edge + 1) % polygon.Count];
                var ex = b.X - a.X;
                var ey = b.Y - a.Y;
                var el = Math.Sqrt(ex * ex + ey * ey);
                gx = el < 1e-9 ? 0 : ey / el;
                gy = el < 1e-9 ? 0 : -ex / el;
                if (Inside(polygon, current.X + gx, current.Y + gy)) { gx = -gx; gy = -gy; }
            }
            var step = clearance - sd;
            current = (current.X + gx * step, current.Y + gy * step);
        }
        return current;
    }

    /// <summary>把点推到所有禁区之外（逐个区域迭代，避免推出一个禁区又落进另一个）。</summary>
    private static (double X, double Y) PushAllOutside((double X, double Y) p, List<Zone> zones)
    {
        var current = p;
        for (var round = 0; round < 24; round++)
        {
            var moved = false;
            foreach (var zone in zones)
            {
                if (SignedDistance(zone.Points, current.X, current.Y) >= zone.Clearance - 0.25) continue;
                current = PushOutside(zone.Points, current, zone.Clearance);
                moved = true;
            }
            if (!moved) break;
        }
        return current;
    }

    /// <summary>点是否在所有禁区的安全距离之外。</summary>
    private static bool IsSafePoint((double X, double Y) p, List<Zone> zones)
    {
        foreach (var zone in zones)
            if (SignedDistance(zone.Points, p.X, p.Y) < zone.Clearance - SafetyEpsilon) return false;
        return true;
    }

    /// <summary>线段整段（按 4 像素采样）是否离所有禁区都 ≥ 各自安全距离。</summary>
    private static bool IsSafeSegment((double X, double Y) a, (double X, double Y) b, List<Zone> zones)
    {
        foreach (var zone in zones)
        {
            var length = Distance(a, b);
            var steps = Math.Clamp((int)Math.Ceiling(length / 4.0), 4, 400);
            for (var k = 0; k <= steps; k++)
            {
                var t = (double)k / steps;
                var x = a.X + (b.X - a.X) * t;
                var y = a.Y + (b.Y - a.Y) * t;
                if (SignedDistance(zone.Points, x, y) < zone.Clearance - SafetyEpsilon) return false;
            }
        }
        return true;
    }

    /// <summary>去掉相邻重复点（推出点/绕行点可能与相邻点重合），同步对齐 generated 标记。</summary>
    private static (List<(double X, double Y)> Points, List<bool> Generated) CleanWithFlags(List<(double X, double Y)> points, List<bool> generated)
    {
        var cleaned = new List<(double X, double Y)>(points.Count);
        var flags = new List<bool>(generated.Count);
        for (var i = 0; i < points.Count; i++)
        {
            if (cleaned.Count > 0 && Same(cleaned[^1], points[i]))
            {
                if (!generated[i]) flags[^1] = false; // 重合点里只要有一个原路线点就按原路线点算
                continue;
            }
            cleaned.Add(points[i]);
            flags.Add(generated[i]);
        }
        return (cleaned, flags);
    }

    private static double SignedDistance(List<(double X, double Y)> polygon, double x, double y)
    {
        var nearest = double.PositiveInfinity;
        for (var i = 0; i < polygon.Count; i++)
        {
            var d = DistanceToSegment(x, y, polygon[i], polygon[(i + 1) % polygon.Count]);
            if (d < nearest) nearest = d;
        }
        if (nearest < 1e-9) return 0;
        return Inside(polygon, x, y) ? -nearest : nearest;
    }

    /// <summary>找离 p 最近的边界点（返回点与该点所在边下标）。</summary>
    private static ((double X, double Y) Point, int Edge) NearestBoundaryInfo(List<(double X, double Y)> polygon, (double X, double Y) p)
    {
        var best = p;
        var bestEdge = 0;
        var bestDistance = double.PositiveInfinity;
        for (var i = 0; i < polygon.Count; i++)
        {
            var a = polygon[i];
            var b = polygon[(i + 1) % polygon.Count];
            var dx = b.X - a.X;
            var dy = b.Y - a.Y;
            var len2 = dx * dx + dy * dy;
            var t = len2 < 1e-12 ? 0 : Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / len2, 0, 1);
            var candidate = (X: a.X + t * dx, Y: a.Y + t * dy);
            var ex = p.X - candidate.X;
            var ey = p.Y - candidate.Y;
            var distance = ex * ex + ey * ey;
            if (distance < bestDistance) { bestDistance = distance; best = candidate; bestEdge = i; }
        }
        return (best, bestEdge);
    }

    private static double DistanceToSegment(double x, double y, (double X, double Y) a, (double X, double Y) b)
    {
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        var len2 = dx * dx + dy * dy;
        var t = len2 < 1e-12 ? 0 : Math.Clamp(((x - a.X) * dx + (y - a.Y) * dy) / len2, 0, 1);
        var ex = x - (a.X + t * dx);
        var ey = y - (a.Y + t * dy);
        return Math.Sqrt(ex * ex + ey * ey);
    }

    private static double Distance((double X, double Y) a, (double X, double Y) b)
    {
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private static bool Same((double X, double Y) a, (double X, double Y) b) =>
        Math.Abs(a.X - b.X) < 0.5 && Math.Abs(a.Y - b.Y) < 0.5;

    /// <summary>点是否在禁区多边形内部（射线法）。</summary>
    private static bool Inside(List<(double X, double Y)> polygon, double x, double y)
    {
        var inside = false;
        for (int i = 0, j = polygon.Count - 1; i < polygon.Count; j = i++)
        {
            var pi = polygon[i];
            var pj = polygon[j];
            if ((pi.Y > y) != (pj.Y > y)
                && x < (pj.X - pi.X) * (y - pi.Y) / (pj.Y - pi.Y) + pi.X)
                inside = !inside;
        }
        return inside;
    }
}
