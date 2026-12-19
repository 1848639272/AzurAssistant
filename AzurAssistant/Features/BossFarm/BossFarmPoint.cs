using AzurAssistant.Runtime;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using AzurAssistant.Game.Navigation;

namespace AzurAssistant.Features.BossFarm;

/// <summary>中转点：从传送落点到 Boss 之间的一站，用来把"直线走"拆成一段段能绕开地形的折线。</summary>
public sealed record BossFarmWaypoint(double X, double Y);

/// <summary>
/// 一个 Boss 刷取点位：开地图 → 传送到 <see cref="TeleportId"/> → 依次走过 <see cref="Route"/> 里的中转点 →
/// 走到 (<see cref="X"/>,<see cref="Y"/>) 打 Boss。
/// 坐标与导航、路线用的是同一套像素坐标系（<see cref="NavigationMap.Position"/> 会校验边界）。
/// </summary>
public sealed record BossFarmPoint(string Id, string Name, string MapId, string TeleportId, double X, double Y,
    string? Kind = null, IReadOnlyList<BossFarmWaypoint>? Route = null, double? TakeOffSeconds = null,
    bool RunLast = false)
{
    public string Display => $"{Name}（{Id}）";
    /// <summary>yellow=传传统节点再走最远一段；red/blue=本身的节点可直接传送，之后仍要走一小段。</summary>
    public string Color => string.IsNullOrWhiteSpace(Kind) ? "yellow" : Kind.Trim().ToLowerInvariant();
    /// <summary>刷取优先级：黄色最优先，其次红色，最后蓝色。</summary>
    public int Priority => Color switch { "yellow" => 0, "red" => 1, "blue" => 2, _ => 3 };
    /// <summary>红/蓝 Boss 传送后会先播入场动画，需要点 SKIP。</summary>
    public bool HasEntrance => Color is "red" or "blue";
    public bool HasCoordinates => X > 0 && Y > 0;
    /// <summary>true = 排到所有点位最后再跑（定位不稳的特殊点位，例如菇噜噜）。</summary>
    public bool RunLastFlag => RunLast;
    /// <summary>起飞后按空格爬升的默认秒数（可在界面或 points.local.json 里给单个点位单独调）。</summary>
    public const double DefaultTakeOffSeconds = 6;
    public const double MaxTakeOffSeconds = 32;
    public static bool IsValidTakeOff(double value) => value is >= 0.1 and <= MaxTakeOffSeconds;
    /// <summary>起飞后按空格爬升的秒数：默认 6 秒。</summary>
    public double TakeOff => TakeOffSeconds is > 0 and var v ? v : DefaultTakeOffSeconds;
    /// <summary>录到的中转点（按顺序走）。</summary>
    public IReadOnlyList<BossFarmWaypoint> Waypoints => Route ?? [];
    /// <summary>走位要经过的点位序列：中转点在前，Boss 坐标在最后。</summary>
    public IReadOnlyList<(double X, double Y)> RouteToBoss =>
        [.. Waypoints.Select(w => (w.X, w.Y)), (X, Y)];
}

/// <summary>点位的落点坐标：传送点自身的落地位置由地图目录提供，这里只做展示与日志。</summary>
public sealed record BossFarmPointList(int SchemaVersion, IReadOnlyList<BossFarmPoint> Points);

/// <summary>读取 <c>assets/boss/points.json</c>，并对照地图目录做静态校验。</summary>
public static class BossFarmPoints
{
    public const int CurrentSchema = 1;
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    public static string DirectoryPath => Path.Combine(AppContext.BaseDirectory, "assets", "boss");
    public static string FilePath => Path.Combine(DirectoryPath, "points.json");

    /// <summary>
    /// 区域排序权重：新芽山谷(100000) 排在 弗里斯城邦(101000) 前面。
    /// 同一区域内的先后顺序，就是 <c>points.json</c> 里的书写顺序（与文档一致）。
    /// </summary>
    public static int RegionRank(string mapId) => mapId switch
    {
        "100000" => 0,
        "101000" => 1,
        _ => 2,
    };

    /// <summary>
    /// 录到的坐标单独存这里，和随包发的 points.json 分开：
    /// points.json 是程序默认值（整包升级会被覆盖），本文件是用户数据（升级不会碰它）。
    /// </summary>
    public static string UserDirectory => Path.Combine(AssistantPaths.Current.UserDirectory, "data", "boss");
    public static string LocalPath => Path.Combine(UserDirectory, "points.local.json");

    public static IReadOnlyList<BossFarmPoint> Load(string? path = null)
    {
        var useLocal = path is null;
        path ??= FilePath;
        if (!File.Exists(path)) throw new InvalidDataException($"缺少 Boss 点位配置：{path}");
        BossFarmPointList? list;
        try { list = JsonSerializer.Deserialize<BossFarmPointList>(File.ReadAllText(path), Json); }
        catch (JsonException ex) { throw new InvalidDataException($"Boss 点位配置格式无效：{ex.Message}", ex); }
        if (list is null) throw new InvalidDataException("Boss 点位配置为空。");
        if (list.SchemaVersion != CurrentSchema)
            throw new InvalidDataException($"不支持的 Boss 点位版本 {list.SchemaVersion}，当前为 {CurrentSchema}。");
        if (list.Points is not { Count: > 0 }) throw new InvalidDataException("Boss 点位配置里没有任何点位。");
        if (list.Points.Select(p => p.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != list.Points.Count)
            throw new InvalidDataException("Boss 点位 Id 有重复。");
        return useLocal ? ApplyLocal(list.Points) : list.Points;
    }

    /// <summary>把用户录到的坐标盖到默认点位上；本地文件损坏就当没录过，不影响启动。</summary>
    private static IReadOnlyList<BossFarmPoint> ApplyLocal(IReadOnlyList<BossFarmPoint> points)
    {
        var local = ReadLocal();
        if (local.Count == 0) return points;
        var byId = new Dictionary<string, LocalEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in local) byId[entry.Id] = entry;
        return points.Select(p => byId.TryGetValue(p.Id, out var recorded)
            ? p with
            {
                X = recorded.X > 0 || recorded.Y > 0 ? recorded.X : p.X,
                Y = recorded.X > 0 || recorded.Y > 0 ? recorded.Y : p.Y,
                MapId = string.IsNullOrWhiteSpace(recorded.MapId) ? p.MapId : recorded.MapId,
                // 空数组表示用户已清路，缺省才继承随包路线。
                Route = recorded.Route ?? p.Route,
                TakeOffSeconds = recorded.TakeOffSeconds ?? p.TakeOffSeconds,
            }
            : p).ToList();
    }

    private static List<LocalEntry> ReadLocal()
    {
        var path = File.Exists(LocalPath) ? LocalPath : Path.Combine(DirectoryPath, "points.local.json");
        if (!File.Exists(path)) return [];
        try
        {
            var file = JsonSerializer.Deserialize<LocalFile>(File.ReadAllText(path), Json);
            return file?.Points is { Count: > 0 } points ? points.ToList() : [];
        }
        catch (JsonException) { return []; }
    }

    /// <summary>本地覆盖文件里的条目：只有配置里真有的字段，不写算出来的属性。</summary>
    private sealed record LocalEntry(string Id, string Name, string MapId, string TeleportId, double X, double Y,
        string? Kind = null, IReadOnlyList<BossFarmWaypoint>? Route = null, double? TakeOffSeconds = null,
    bool RunLast = false);

    private sealed record LocalFile(int SchemaVersion, IReadOnlyList<LocalEntry> Points);


    /// <summary>
    /// 把一只 Boss 的地图坐标写进 <see cref="LocalPath"/>：只动这一只，其它点位原样保留，
    /// 随包发的 <see cref="FilePath"/> 一个字节都不改，所以整包升级不会丢已录的坐标。
    /// </summary>
    public static void SaveCoordinate(string id, string? mapId, double x, double y)
    {
        var defaults = Load();
        var point = defaults.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidDataException($"点位 {id} 不在配置里。");
        var local = ReadLocal();
        var previous = local.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
        local.RemoveAll(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
        local.Add(new LocalEntry(point.Id, point.Name,
            string.IsNullOrWhiteSpace(mapId) ? point.MapId : mapId, point.TeleportId, x, y, point.Kind,
            previous?.Route ?? point.Route, previous?.TakeOffSeconds ?? point.TakeOffSeconds));
        Directory.CreateDirectory(Path.GetDirectoryName(LocalPath)!);
        WriteLocal(local);
    }

    /// <summary>给一只 Boss 设置「起飞后长按空格爬升几秒」；<paramref name="seconds"/> 为空表示回到默认 6 秒。</summary>
    public static double SaveTakeOffSeconds(string id, double? seconds)
    {
        var defaults = Load();
        var point = defaults.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidDataException($"点位 {id} 不在配置里。");
        var value = seconds ?? BossFarmPoint.DefaultTakeOffSeconds;
        if (!BossFarmPoint.IsValidTakeOff(value))
            throw new InvalidDataException($"起飞爬升时间应为 0.1 至 {BossFarmPoint.MaxTakeOffSeconds} 秒。");
        var local = ReadLocal();
        var previous = local.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
        local.RemoveAll(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
        local.Add(new LocalEntry(point.Id, point.Name,
            previous?.MapId is { Length: > 0 } map ? map : point.MapId, point.TeleportId,
            previous?.X ?? point.X, previous?.Y ?? point.Y, point.Kind,
            previous?.Route ?? point.Route, value));
        Directory.CreateDirectory(Path.GetDirectoryName(LocalPath)!);
        WriteLocal(local);
        return value;
    }

    /// <summary>给一只 Boss 追加一个中转点（按拖动/悬停顺序记录，走位时依次经过）。</summary>
    public static int AppendWaypoint(string id, double x, double y)
    {
        var defaults = Load();
        var point = defaults.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidDataException($"点位 {id} 不在配置里。");
        var local = ReadLocal();
        var previous = local.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
        local.RemoveAll(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
        var waypoints = (previous?.Route ?? point.Waypoints).ToList();
        waypoints.Add(new BossFarmWaypoint(x, y));
        local.Add(new LocalEntry(point.Id, point.Name, previous?.MapId is { Length: > 0 } map ? map : point.MapId,
            point.TeleportId, previous?.X ?? point.X, previous?.Y ?? point.Y, point.Kind, waypoints, previous?.TakeOffSeconds ?? point.TakeOffSeconds));
        Directory.CreateDirectory(Path.GetDirectoryName(LocalPath)!);
        WriteLocal(local);
        return waypoints.Count;
    }

    /// <summary>清空一只 Boss 的中转点。</summary>
    public static void ClearWaypoints(string id)
    {
        var defaults = Load();
        var point = defaults.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidDataException($"点位 {id} 不在配置里。");
        var local = ReadLocal();
        var previous = local.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
        local.RemoveAll(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
        local.Add(new LocalEntry(point.Id, point.Name, previous?.MapId is { Length: > 0 } map ? map : point.MapId,
            point.TeleportId, previous?.X ?? point.X, previous?.Y ?? point.Y, point.Kind, [], previous?.TakeOffSeconds ?? point.TakeOffSeconds));
        Directory.CreateDirectory(Path.GetDirectoryName(LocalPath)!);
        WriteLocal(local);
    }

    private static void WriteLocal(List<LocalEntry> local)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(LocalPath)!);
        var tmp = LocalPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(tmp, JsonSerializer.Serialize(new LocalFile(CurrentSchema, local), WriteJson));
            File.Move(tmp, LocalPath, overwrite: true);
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }

    private static readonly JsonSerializerOptions WriteJson =
        new(Json) { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>按设置里勾选的 Id 过滤（留空表示全选），并对照地图目录校验地图与传送点。</summary>
    public static IReadOnlyList<BossFarmPoint> Select(IReadOnlyList<BossFarmPoint> all,
        IReadOnlyList<NavigationMap> maps, string? wanted)
    {
        var picked = Filter(all, wanted);
        if (picked.Count == 0) throw new InvalidDataException("请至少勾选一个 Boss。");
        foreach (var point in picked) Validate(point, maps);
        return picked;
    }

    // 旧配置的空串表示全选，明确清空时使用保留值，避免下次启动执行全量。
    internal const string NoneSelected = "-";

    internal static IReadOnlyList<BossFarmPoint> Filter(IReadOnlyList<BossFarmPoint> all, string? wanted)
    {
        if (wanted == NoneSelected) return [];
        var ids = (wanted ?? "").Split([',', '，', ' ', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var picked = ids.Length == 0
            ? all.ToList()
            : all.Where(p => ids.Contains(p.Id, StringComparer.OrdinalIgnoreCase)).ToList();
        if (ids.Length > 0 && picked.Count == 0)
            throw new InvalidDataException($"勾选的 Boss 点位都不存在：{wanted}。");
        var unknown = ids.Except(picked.Select(p => p.Id), StringComparer.OrdinalIgnoreCase).ToList();
        if (unknown.Count > 0)
            throw new InvalidDataException($"点位 Id 不存在：{string.Join("、", unknown)}。");
        return picked.OrderBy(p => p.RunLast ? 1 : 0).ThenBy(p => p.Priority).ThenBy(p => RegionRank(p.MapId)).ToList();
    }

    /// <summary>单个点位的启动前校验：地图存在、传送点存在、坐标在地图范围内。</summary>
    public static void Validate(BossFarmPoint point, IReadOnlyList<NavigationMap> maps)
    {
        if (string.IsNullOrWhiteSpace(point.Id)) throw new InvalidDataException("Boss 点位缺少 Id。");
        if (string.IsNullOrWhiteSpace(point.Name)) throw new InvalidDataException($"点位 {point.Id} 缺少名称。");
        var map = maps.FirstOrDefault(m => m.Id == point.MapId)
            ?? throw new InvalidDataException($"点位 {point.Id} 的地图 {point.MapId} 不在导航目录里。");
        // 红色/蓝色 Boss 自己就是传送节点（还没录入），黄色必须指定一个传统传送点。
        if (point.Color == "yellow")
        {
            if (string.IsNullOrWhiteSpace(point.TeleportId))
                throw new InvalidDataException($"黄色点位 {point.Id} 必须指定一个传统传送点。");
            if (map.Teleports.All(t => t.Id != point.TeleportId))
                throw new InvalidDataException($"点位 {point.Id} 的传送点 {point.TeleportId} 不在「{map.Name}」里。" +
                                               $"可用：{string.Join("、", map.Teleports.Select(t => t.Id))}。");
        }
        if (point.Color is not ("yellow" or "red" or "blue"))
            throw new InvalidDataException($"请检查「{point.Name}」的类型。");
        if (!BossFarmPoint.IsValidTakeOff(point.TakeOffSeconds ?? BossFarmPoint.DefaultTakeOffSeconds))
            throw new InvalidDataException($"「{point.Name}」起飞时间应为 0.1 至 {BossFarmPoint.MaxTakeOffSeconds} 秒。");
        foreach (var via in point.Waypoints)
        {
            if (via is null || !double.IsFinite(via.X) || !double.IsFinite(via.Y))
                throw new InvalidDataException("中转点坐标无效。");
            map.Position(via.X, via.Y);
        }
        if (point.X == 0 && point.Y == 0) return;
        if (!point.HasCoordinates || !double.IsFinite(point.X) || !double.IsFinite(point.Y))
            throw new InvalidDataException("Boss 坐标无效。");
        map.Position(point.X, point.Y);
    }
}
