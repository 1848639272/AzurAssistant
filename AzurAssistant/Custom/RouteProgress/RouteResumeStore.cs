using System.Text.Json;
using System.Text.Json.Serialization;
using AzurAssistant.Game.Navigation;

namespace AzurAssistant.Features.Routes;

/// <summary>跑图中断断点（data/route-resume.json）：记下断在哪条路线、第几个点位、最后已知坐标。
/// 路线页「继续上次跑图」读取它：跳过已完成点位，先自动飞去失败坐标，再从该点位接着跑。</summary>
[method: JsonConstructor]
public sealed record CaptureRouteResumeState(string Route, [property: JsonRequired] int PointIndex, string MapId,
    [property: JsonRequired] int Floor, [property: JsonRequired] double X,
    [property: JsonRequired] double Y, DateTimeOffset SavedAt,
    double? EstimatedHeightMeters = null, string? CoordinateVersion = null, string? RouteFingerprint = null)
{
    // 1.0.11 stores the full route hash. Locally learned escape steps are excluded from RouteFingerprint.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Fingerprint { get; init; }

    public CaptureRouteResumeState(string route, string fingerprint, int pointIndex, string mapId, int floor,
        string coordinateVersion, double x, double y, DateTimeOffset savedAt)
        : this(route, pointIndex, mapId, floor, x, y, savedAt, null, coordinateVersion) => Fingerprint = fingerprint;

    internal bool ValidCoordinates => !string.IsNullOrWhiteSpace(Route) && PointIndex >= 0 && !string.IsNullOrWhiteSpace(MapId)
        && double.IsFinite(X) && double.IsFinite(Y) && X >= 0 && Y >= 0
        && (SavedAt != default || Fingerprint is null && RouteFingerprint is null && CoordinateVersion is null && EstimatedHeightMeters is null)
        && (Fingerprint is null or { Length: 64 }) && (RouteFingerprint is null or { Length: 64 })
        && (Fingerprint is null && RouteFingerprint is null || !string.IsNullOrWhiteSpace(CoordinateVersion));

    internal bool Matches(RouteDefinition route, IReadOnlyList<NavigationMap> maps) => ValidationError(route, maps) is null;

    internal bool SameRoute(RouteDefinition route) => string.Equals(Route, route.Name, StringComparison.OrdinalIgnoreCase)
        && (Fingerprint is null || Fingerprint == CaptureRouteRecoveryIdentity.Fingerprint(route))
        && (RouteFingerprint is null || RouteFingerprint == StableFingerprint(route));

    internal static string StableFingerprint(RouteDefinition route)
    {
        // 脱困学习会修改运行中的路线，也可能已回写到路线库。
        var stable = route with { Points = route.Points.Select(p => p with { EscapeStep = null }).ToArray() };
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(stable)));
    }

    internal static bool AtBreak(MapPosition current, MapPosition target) => current.SameMap(target)
        && current.DistanceTo(target) <= NavigationSession.FlightArrivalRadius;

    internal static (bool TemporaryFlight, bool LandFirst) FlightReturnPlan(MapPosition current, MapPosition target,
        bool flying, CruiseAltitude.AirborneFix? verifiedHeight)
    {
        var returnLeg = !AtBreak(current, target);
        return (returnLeg, returnLeg && flying && verifiedHeight is null);
    }

    internal static MapPosition ReliablePosition(NavigationObservation world, IReadOnlyList<NavigationMap> maps)
    {
        if (world is not { Page: NavigationPage.World, Position: { } fix, HasPendingPosition: false, IsAnchorRelative: false }
            || !maps.Any(m => m.Contains(fix) && fix.X >= 0 && fix.X < m.Width && fix.Y >= 0 && fix.Y < m.Height))
            throw new NavigationException("断点继续：未确认当前地图及坐标，保留原断点。");
        return fix;
    }

    internal (string Source, NavigationTeleport Node)? ReturnTeleport(RouteDefinition route, IReadOnlyList<NavigationMap> maps,
        NavigationObservation world, MapPosition target)
    {
        var current = ReliablePosition(world, maps);
        if (current.SameMap(target)) return null;
        if (current.MapId == target.MapId) throw new NavigationException("断点继续：当前楼层或坐标版本不匹配。");
        for (var i = PointIndex; i >= 0; i--)
        {
            var point = route.Points[i];
            if (point.TeleportId is not { } id) continue;
            var owner = point.Map ?? route.Map;
            var source = maps.FirstOrDefault(m => m.Id == owner.Id && m.Floor == owner.Floor && m.CoordinateVersion == owner.CoordinateVersion);
            if (source?.Teleports.FirstOrDefault(t => t.Id == id && t.ArrivalMapId == target.MapId) is { } node)
                return (source.Id, node);
        }
        throw new NavigationException("断点继续：此前没有到达断点地图的传送点。");
    }

    internal CruiseAltitude.AirborneFix? SavedFlight(MapPosition current, DateTimeOffset now, int generation, TimeSpan elapsed, FlightVelocity speed)
    {
        var age = now - SavedAt;
        if (CoordinateVersion is null || RouteFingerprint is null || EstimatedHeightMeters is not { } height || !double.IsFinite(height)
            || age < TimeSpan.Zero || age > TimeSpan.FromSeconds(10)) return null;
        var saved = new MapPosition(MapId, Floor, CoordinateVersion, X, Y);
        if (!saved.SameMap(current) || !(saved.DistanceTo(current) * CaptureCoordinateMover.MetersPerPixel(current) <= 25)) return null;
        return new(saved, height, generation, elapsed - age, speed);
    }

    internal string? ValidationError(RouteDefinition route, IReadOnlyList<NavigationMap> maps)
    {
        if (!ValidCoordinates) return "断点数据无效。";
        if (!string.Equals(Route, route.Name, StringComparison.OrdinalIgnoreCase) || (uint)PointIndex >= (uint)route.Points.Count)
            return "断点路线名或点位序号与当前路线不符，请恢复原路线。";
        var point = route.Points[PointIndex];
        var owner = point.Map ?? route.Map;
        var map = maps.FirstOrDefault(m => m.Id == MapId && m.Floor == Floor);
        if (map is null || (CoordinateVersion is not null && CoordinateVersion != map.CoordinateVersion)
            || (RouteFingerprint is not null && CoordinateVersion is null))
            return "断点地图、楼层或坐标版本不受支持。";
        var expected = new RouteMap(map.Id, map.Floor, map.CoordinateVersion);
        if (owner != expected && !(point.TeleportId is { } id && maps.Any(m => m.Id == owner.Id && m.Floor == owner.Floor
            && m.CoordinateVersion == owner.CoordinateVersion && m.Teleports.Any(t => t.Id == id && t.ArrivalMapId == MapId))))
            return "断点地图与路线点位不符，请核对原路线。";
        if (!(X >= 0 && X < map.Width && Y >= 0 && Y < map.Height)) return "断点坐标超出地图范围。";
        if (!SameRoute(route))
            return "同名路线内容已改变，请恢复原路线后继续。";
        return null;
    }
}
