using System.IO;
using AzurAssistant.Game.Navigation.Terrain;
using AzurAssistant.Features.Routes;
using AzurAssistant.Game.Navigation;

namespace AzurAssistant.Features.WorldMap;

public static partial class WorldMapRouteLoader
{
    /// <summary>
    /// 把路线转为蔚蓝助手路线库的 RouteDefinition：原路线每条短线各自成段，每段先传送到离该段起点最近的同图传送点，
    /// 默认骑飞行坐骑（夏露露村无法骑乘，只写坐标），再依次是各拐点（朝向指向下一个拐点）。
    /// 可选3D地形跟随会沿原折线细分短腿，在移动前按地表净空升降，并校验球形扫描覆盖。
    /// 不加技能/战斗动作，可在「路线运行」里直接跑或再编辑。
    /// <paramref name="optimize"/> 默认 false：不砍折线，原路线拐点原样保留（只对空气墙禁区做绕行/推出）；
    /// 为 true 时才做道格拉斯-普克简化，被删点偏离新折线最大不超过 <see cref="OptimizeMaxDeviationMeters"/> 米。
    /// </summary>
    public static RouteDefinition BuildAutoRoute(WorldMapRoute route, WorldMapRegion region, IReadOnlyList<NavigationMap> maps, string name, bool optimize = false,
        TerrainFlightSettings? terrainFlight = null)
    {
        var map = maps.FirstOrDefault(m => m.Id == region.MapId)
            ?? throw new InvalidOperationException("地图目录里找不到 " + region.Name + "。");
        var routeMap = new RouteMap(map.Id, map.Floor, map.CoordinateVersion);
        // 每条短线各自成段：APbetterMap 路线的每条短线起点都在传送点旁，转自动后每段先传到最近的同图传送点、
        // 再骑飞行坐骑走完这条短线；不再把多条短线首尾硬连成一条横穿全图的折线。
        var segments = new List<List<(double X, double Y)>>();
        var simplifyTolerance = optimize ? OptimizeMaxDeviationMeters / region.MetersPerPixel : 0.0;
        foreach (var stroke in route.Strokes)
        {
            var pts = new List<(double X, double Y)>();
            foreach (var point in stroke.Points)
            {
                var (x, y) = region.FromCanvas(point.X, point.Y);
                if (pts.Count > 0)
                {
                    var last = pts[^1];
                    if (Math.Abs(last.X - x) < 0.5 && Math.Abs(last.Y - y) < 0.5) continue;
                }
                pts.Add((x, y));
            }
            // 手标空气墙禁区（data/air-walls.json）：绕开禁区并留安全距离（不贴墙防卡死），
            // 穿区段改走最短安全路径、贴墙折返的尖点推出到安全距离保留覆盖；不再额外拉直删点（拉直会叠在简化上把偏离放大）。
            var kept = optimize ? SimplifyPolyline(pts, simplifyTolerance) : pts;
            if (kept.Count > 0) segments.Add(AirWallZones.Avoid(kept, region.MapId, 0));
        }
        if (segments.Count == 0) throw new InvalidDataException("路线没有可用的坐标点。");
        var teleports = map.Teleports.Where(t => t.ArrivalMapId == map.Id).ToList();
        if (teleports.Count == 0) throw new InvalidDataException($"{map.Name} 没有同图传送点，无法生成自动路线。");

        var points = new List<RoutePoint>(route.PointCount + segments.Count * 2);
        var canFly = map.Id != "200000";
        var flightRegion = FlightRegion.ByMapId(region.MapId);
        var heightField = terrainFlight is not null && canFly && flightRegion is not null ? FlightHeightField.Load(flightRegion) : null;
        if (terrainFlight is not null && (!canFly || heightField is null))
            throw new InvalidDataException("当前区域没有可用的室外3D地形高度场。");
        foreach (var segment in segments)
        {
            var nearest = teleports
                .OrderBy(t => Math.Pow(t.X - segment[0].X, 2) + Math.Pow(t.Y - segment[0].Y, 2))
                .First();
            points.Add(new RoutePoint(nearest.Name, X: null, Y: null, Map: routeMap, TeleportId: nearest.Id,
                Landing: new RouteLanding(routeMap, nearest.LandingX ?? nearest.X, nearest.LandingY ?? nearest.Y)));
            if (canFly)
            {
                points.Add(new RoutePoint("上坐骑·飞行", X: null, Y: null, Map: routeMap,
                    Action: new RouteAction("mount", MountType: "flying")));
            }
            var departure = (X: nearest.LandingX ?? nearest.X, Y: nearest.LandingY ?? nearest.Y);
            IReadOnlyList<(double X, double Y)> terrainPoints = segment;
            if (heightField is not null)
            {
                var approach = new List<(double X, double Y)> { departure };
                approach.AddRange(segment.Select(p => (Math.Clamp(p.X, 0, map.Width - 1), Math.Clamp(p.Y, 0, map.Height - 1))));
                var avoided = AirWallZones.Avoid(approach, region.MapId, 0);
                if (Math.Abs(avoided[0].X - departure.X) > .01 || Math.Abs(avoided[0].Y - departure.Y) > .01
                    || avoided.Any(p => p.X < 0 || p.X >= map.Width || p.Y < 0 || p.Y >= map.Height)
                    || !AirWallZones.IsClearPath(avoided, region.MapId))
                    throw new InvalidDataException("传送落点到路线的接近路径未找到完整空气墙绕行，请调整起点或禁区。");
                terrainPoints = avoided.Skip(1).ToArray();
            }
            var terrainPlan = heightField is not null && terrainFlight is not null
                ? FlightTerrainRoutePlanner.Plan(flightRegion!, terrainPoints,
                    departure, terrainFlight,
                    heightField.HeightAt, optimize ? OptimizeMaxDeviationMeters : 0,
                    terrainFlight.AutomaticCoverage ? heightField.ClippedBounds : heightField.HeightBounds,
                    path => path.All(p => p.X >= 0 && p.X <= map.Width - 1 && p.Y >= 0 && p.Y <= map.Height - 1)
                        && AirWallZones.IsClearPath(path, region.MapId))
                : null;
            IReadOnlyList<(double X, double Y)> flightPoints = terrainPlan is not null
                ? terrainPlan.Samples.Select(p => (p.X, p.Y)).ToArray() : segment;
            for (var i = 0; i < flightPoints.Count; i++)
            {
                var back = flightPoints[Math.Max(0, i - 1)];
                var next = flightPoints[Math.Min(flightPoints.Count - 1, i + 1)];
                var dx = next.X - back.X;
                var dy = next.Y - back.Y;
                var facing = Math.Abs(dx) < 1e-9 && Math.Abs(dy) < 1e-9
                    ? 0
                    : (Math.Atan2(dx, -dy) * 180.0 / Math.PI + 360.0) % 360.0;
                points.Add(new RoutePoint(
                    i == 0 ? "起点" : i == flightPoints.Count - 1 ? "终点" : $"途径点 {i}",
                    X: Math.Clamp(flightPoints[i].X, 0, map.Width - 1),
                    Y: Math.Clamp(flightPoints[i].Y, 0, map.Height - 1),
                    Map: routeMap,
                    FacingDegrees: facing,
                    Terrain: terrainPlan?.Samples[i].Leg));
            }
        }
        var description = string.IsNullOrWhiteSpace(route.Description) ? null : Truncate(route.Description.Trim(), RouteDefinition.MaxDescriptionLength);
        var definition = new RouteDefinition(terrainFlight is null ? RouteDefinition.CharacterSwitchSchema : RouteDefinition.TerrainFlightSchema,
            Truncate(name, 80), routeMap, null, points)
        {
            TerrainFlight = terrainFlight,
            Description = description,
            CharacterSwitchEnabled = true,
            CharacterSwitchSeconds = AutoRouteCharacterSwitchSeconds,
        };
        definition.Validate(maps);
        return definition;
    }

    /// <summary>「自动优化」勾选后折线简化允许的最大偏离（米）：被删掉的原路线点到新折线的距离不超过 10 米，
    /// 远小于扫描半径（~83 米），不影响覆盖；不勾选时完全不砍折线。</summary>
    public const double OptimizeMaxDeviationMeters = 10.0;

    public const int AutoRouteCharacterSwitchSeconds = 3;

    /// <summary>
    /// 道格拉斯-普克折线简化：保留首尾点，递归去掉偏离不超过 <paramref name="tolerance"/> 的中间点。
    /// 用于转自动路线时消掉折线上的细碎抖动折角，拐点更少、跑图转向更少。
    /// </summary>

    public static List<(double X, double Y)> SimplifyPolyline(IReadOnlyList<(double X, double Y)> points, double tolerance)
    {
        if (points.Count <= 2 || tolerance <= 0) return points.ToList();
        var keep = new bool[points.Count];
        keep[0] = keep[^1] = true;
        var stack = new Stack<(int A, int B)>();
        stack.Push((0, points.Count - 1));
        while (stack.Count > 0)
        {
            var (a, b) = stack.Pop();
            if (b <= a + 1) continue;
            var (ax, ay) = points[a];
            var (bx, by) = points[b];
            var dx = bx - ax;
            var dy = by - ay;
            var length = Math.Sqrt(dx * dx + dy * dy);
            var maxDistance = -1.0;
            var maxIndex = -1;
            for (var i = a + 1; i < b; i++)
            {
                var (px, py) = points[i];
                var t = length < 1e-9 ? 0 : Math.Clamp(((px - ax) * dx + (py - ay) * dy) / (length * length), 0, 1);
                var distance = Math.Sqrt(Math.Pow(px - ax - t * dx, 2) + Math.Pow(py - ay - t * dy, 2));
                if (distance > maxDistance) { maxDistance = distance; maxIndex = i; }
            }
            if (maxDistance > tolerance && maxIndex >= 0)
            {
                keep[maxIndex] = true;
                stack.Push((a, maxIndex));
                stack.Push((maxIndex, b));
            }
        }
        var result = new List<(double X, double Y)>();
        for (var i = 0; i < points.Count; i++)
            if (keep[i]) result.Add(points[i]);
        return result;
    }

    /// <summary>路线库没有来源标识，保存时遇到重名自动编号，保留已有路线。</summary>
    public static (RouteDefinition Route, string Path) SaveAutoRoute(RouteStore store, WorldMapRoute route, WorldMapRegion region,
        IReadOnlyList<NavigationMap> maps, bool optimize = false, TerrainFlightSettings? terrainFlight = null, bool saveCopy = false)
    {
        var baseName = Truncate(route.Name, 70);
        var defaultName = baseName + "（自动路线）";
        for (var attempt = 0; attempt < 30; attempt++)
        {
            var name = attempt == 0 ? defaultName : baseName + "（自动路线 " + (attempt + 1) + "）";
            var definition = BuildAutoRoute(route, region, maps, name, optimize, terrainFlight);
            try
            {
                var path = store.Save(definition);
                return (definition, path);
            }
            catch (IOException ex) when (ex.Message.Contains("路线名称已使用", StringComparison.Ordinal))
            {
                // 重名：试下一个序号
            }
        }
        throw new IOException("路线库里同名路线过多，请先整理同名的自动路线。");
    }

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..Math.Max(0, max - 1)] + "…";
}
