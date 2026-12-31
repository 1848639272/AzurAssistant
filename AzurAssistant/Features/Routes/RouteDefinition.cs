using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using AzurAssistant.Game.Navigation;

namespace AzurAssistant.Features.Routes;

public sealed record RouteMap([property: JsonRequired] string Id, [property: JsonRequired] int Floor,
    [property: JsonRequired] string CoordinateVersion);
public sealed record RouteLanding([property: JsonRequired] RouteMap Map, [property: JsonRequired] double X,
    [property: JsonRequired] double Y);
public sealed record RouteAction([property: JsonRequired] string Kind,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? MountType = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Slot = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Seconds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Key = null)
{
    /// <summary>技能步骤允许的按键，与 <see cref="AzurAssistant.Contracts.GameKey"/> 中的应用内技能键一致。</summary>
    private static readonly string[] SkillKeyNames = ["Q", "E", "R"];

    /// <summary>技能步骤的规范按键名；为空或无法识别时返回 null。</summary>
    [JsonIgnore]
    public string? SkillKey
    {
        get
        {
            if (Key is not { } raw) return null;
            var name = raw.Trim().ToUpperInvariant();
            return Array.IndexOf(SkillKeyNames, name) >= 0 ? name : null;
        }
    }
}
public sealed record RoutePoint([property: JsonRequired] string Name,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? X,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Y,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RouteMap? Map = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? FacingDegrees = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? TeleportId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RouteLanding? Landing = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RouteAction? Action = null,
    // 卡墙脱离的自动修正：该点位上次脱离成功用的是受阻动作第几步（0 基）。
    // 写进点位本身、随路线保存与分享；非空时该点不并入巡航，逐点移动直接从这一步开始（null = 无记录，正常巡航）。
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? EscapeStep = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TerrainFlightLeg? Terrain = null)
{
    /// <summary>仅在紧接下骑的飞行坐标点收紧落脚范围，普通途径点沿用巡航容差（上游 v1.0.9）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool PreciseLanding { get; init; }
    /// <summary>窄平台允许在巡航停止后再按地图像素复核落点。未指定时沿用原有下骑流程。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? LandingRadius { get; init; }
}
public sealed record RouteDefinition([property: JsonRequired] int SchemaVersion, [property: JsonRequired] string Name,
    [property: JsonRequired] RouteMap Map, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? AutoPickup,
    [property: JsonRequired] IReadOnlyList<RoutePoint> Points,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? MarkEggs = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? MarkKibo = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? AutoCombat = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CombatTemplateName = null)
{
    public const int MaxDescriptionLength = 100;
    /// <summary>单个等待步骤的上限秒数；更长的停留请拆成多个步骤。</summary>
    public const double WaitLimitSeconds = 600;
    internal const string HeavyAttackAction = "heavy-attack";
    internal const string SweepAction = "seek-and-clear";
    internal const string SweepNeedsCombat = "索敌清怪需要开启路线全局功能中的自动战斗";
    internal bool HasEnemySweep => Points.Any(point => point.Action?.Kind == SweepAction);

    // JSON 将 IReadOnlyList 读为 List；从中途启动的路线也可能使用数组。
    internal IList<RoutePoint>? MutablePoints => Points switch
    {
        RoutePoint[] array => array,
        List<RoutePoint> list => list,
        _ => null
    };

    /// <summary>卡墙脱离成功后把脱离步骤写进对应点位（按地图 + 坐标 ±1px 匹配，与旧 autofix 匹配方式一致）。
    /// 只改内存中的点位对象；持久化由 PersistEscape 回调（RouteStore.TryWriteEscapeSteps）负责。</summary>
    internal bool TryMarkEscapeStep(MapPosition target, int step)
    {
        if (step < 0 || MutablePoints is not { } points) return false;
        var found = false;
        for (var i = 0; i < points.Count; i++)
        {
            var p = points[i];
            if (p.X is not { } x || p.Y is not { } y) continue;
            var map = p.Map;
            if (map is null || map.Id != target.MapId || map.Floor != target.Floor || map.CoordinateVersion != target.CoordinateVersion) continue;
            if (Math.Abs(x - target.X) > 1 || Math.Abs(y - target.Y) > 1) continue;
            points[i] = p with { EscapeStep = step };
            found = true;
        }
        return found;
    }
    /// <summary>扫图标记默认开启：路线未显式写 markEggs:false 时都标记神秘的蛋。</summary>
    [JsonIgnore] public bool ScansEggs => MarkEggs != false;
    /// <summary>扫图标记默认开启：路线未显式写 markKibo:false 时都标记特殊奇波。</summary>
    [JsonIgnore] public bool ScansKibo => MarkKibo != false;
    private string? _description;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description
    {
        get => _description;
        init => _description = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    public IReadOnlyDictionary<int, string> ActionErrors()
    {
        var errors = new Dictionary<int, string>();
        string? mount = null;
        var map = Map.Id;
        for (var i = 0; i < Points.Count; i++)
        {
            var point = Points[i];
            if (point.LandingRadius is { } radius && (!double.IsFinite(radius) || radius is < 2 or > 7 ||
                !point.PreciseLanding || mount != "flying" || point.X is null || point.Y is null ||
                point.TeleportId is not null || point.Action is not null || i + 1 >= Points.Count ||
                Points[i + 1].Action?.Kind != "dismount" ||
                (Points[i + 1].Map ?? Map).Id != (point.Map ?? Map).Id))
            {
                errors[i] = "落点半径须为 2～7 像素，仅适用于飞行下骑前的精确落点";
                continue;
            }
            if (point.TeleportId is not null)
            {
                map = (point.Landing?.Map ?? point.Map ?? Map).Id;
                // 传送会换落点重新加载场景：后续是否骑乘由传送后的动作决定（允许紧接着再写上坐骑，自动路线每条短线都这样写）。
                mount = null;
                continue;
            }
            if (point.Action is not { } action) continue;
            var warning = action.Kind switch
            {
                "attack" when action.MountType is not null || action.Slot is not null || action.Seconds is not null => "普攻步骤不接受骑乘或时长参数",
                "attack" when mount is not null => "请在普攻前添加下坐骑步骤",
                "attack" => null,
                HeavyAttackAction when action.MountType is not null || action.Slot is not null || action.Seconds is not null ||
                    action.Key is not null => "重击步骤不接受附加参数",
                HeavyAttackAction when mount is not null => "请在重击前添加下坐骑步骤",
                HeavyAttackAction => null,
                "switch" when action.Slot is >= 1 and <= 3 && action.MountType is null && action.Seconds is null => null,
                "switch" => "切换角色需要有效的队伍位置（1 至 3）",
                "skill" when action.SkillKey is not null && action.MountType is null && action.Slot is null && action.Seconds is null => null,
                "skill" => "技能步骤需要按键 Q、E 或 R，且不接受骑乘、栏位或时长参数",
                "wait" when action.MountType is null && action.Slot is null && action.Key is null && action.Seconds is (> 0 and <= WaitLimitSeconds) => null,
                "wait" => $"等待步骤需要 {WaitLimitSeconds} 秒以内的时长，且不接受其他参数",
                SweepAction when AutoCombat != true => SweepNeedsCombat,
                SweepAction when mount is not null => "请在索敌清怪前添加结束骑乘步骤",
                SweepAction when action.MountType is not null || action.Slot is not null || action.Seconds is not null ||
                    action.Key is not null => "索敌清怪步骤不接受附加参数",
                SweepAction => null,
                "mount" when map == "200000" => "夏露露村无法骑乘",
                "mount" when mount is not null => "请先结束当前骑乘",
                "mount" when action.MountType is not ("ground" or "flying") || (action.Slot is { } slot && slot is (< 1 or > 8)) => "骑乘类型或栏位无效",
                "dismount" when mount is null => "当前没有骑乘",
                "ascend" or "descend" when mount != "flying" => "此步骤需要飞行坐骑",
                "ascend" or "descend" when action.Seconds is not (> 0 and <= 180) => "升降时长须在 0 至 180 秒之间",
                "mount" or "dismount" or "ascend" or "descend" => null,
                _ => "无法识别的路线动作"
            };
            if (warning is not null) errors.Add(i, warning);
            else if (action.Kind == "mount") mount = action.MountType;
            else if (action.Kind == "dismount") mount = null;
        }
        return errors;
    }

    public void RequireRunnable()
    {
        if (ActionErrors().FirstOrDefault() is { Value: { } error } problem)
            throw new InvalidDataException($"点位 {problem.Key + 1}：{error}");
    }

    public const int LandingSchema = 3;
    public const int CurrentSchema = 4;
    public const int CharacterSwitchSchema = 5;
    public const int TerrainFlightSchema = 6;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TerrainFlightSettings? TerrainFlight { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WorldMapSourceId { get; init; }
    public const int MaxCharacterSwitchSeconds = 3600;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? CharacterSwitchSeconds { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? CharacterSwitchEnabled { get; init; }
    public NavigationMap Validate(IReadOnlyList<NavigationMap> maps)
    {
        if (SchemaVersion is < 1 or > TerrainFlightSchema) throw new InvalidDataException("不支持的路线文件版本，请使用蔚蓝助手路线 JSON。");
        if (SchemaVersion < TerrainFlightSchema && (TerrainFlight is not null || Points?.Any(p => p?.Terrain is not null) == true))
            throw new InvalidDataException("地形飞行需要使用 schema 6 路线。");
        TerrainFlight?.Validate();
        if (SchemaVersion < CharacterSwitchSchema && (CharacterSwitchEnabled.HasValue || CharacterSwitchSeconds.HasValue)
            || CharacterSwitchSeconds is < 1 or > MaxCharacterSwitchSeconds
            || CharacterSwitchEnabled == true && CharacterSwitchSeconds is null)
            throw new InvalidDataException("定时切换角色需要使用新版路线，间隔必须为 1 至 3600 秒。");
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > 80 || Map is null || Points is not { Count: > 0 and <= 2000 })
            throw new InvalidDataException("路线名称、地图或点位数量无效（1–2000点）。");
        if (Description is { } description && new System.Globalization.StringInfo(description).LengthInTextElements > MaxDescriptionLength)
            throw new InvalidDataException($"路线说明最多 {MaxDescriptionLength} 字。");
        if ((SchemaVersion == 1 && !AutoPickup.HasValue) || ((SchemaVersion is 2 or LandingSchema) && AutoPickup.HasValue))
            throw new InvalidDataException("路线文件的拾取设置与格式版本不符。");
        NavigationMap Resolve(RouteMap map) => maps.SingleOrDefault(m => (m.Id, m.Floor, m.CoordinateVersion) ==
            (map.Id, map.Floor, map.CoordinateVersion)) ?? throw new InvalidDataException("路线所属地图、层级或坐标版本不受支持。");
        var first = Resolve(Map);
        var expected = first;
        if (SchemaVersion >= 2 && Points[0]?.Map != Map) throw new InvalidDataException("路线首点地图与起始地图不一致。");
        foreach (var point in Points)
        {
            if (point is null || string.IsNullOrWhiteSpace(point.Name) || point.Name.Length > 80)
                throw new InvalidDataException("每个点位需要1–80字的名称。");
            if (SchemaVersion == 1 && (point.Map is not null || point.FacingDegrees is not null || point.TeleportId is not null))
                throw new InvalidDataException("旧版路线不支持逐点地图、方向或传送。");
            var map = SchemaVersion == 1 ? first : Resolve(point.Map ?? throw new InvalidDataException("点位缺少所属地图。"));
            if (point.Action is not null)
            {
                if (point.TeleportId is not null || point.Landing is not null || point.X is not null || point.Y is not null ||
                    point.FacingDegrees is not null) throw new InvalidDataException("动作步骤不可同时包含移动或传送坐标。");
                continue;
            }
            if (point.TeleportId is { } id)
            {
                var node = map.Teleports.SingleOrDefault(t => t.Id == id)
                    ?? throw new InvalidDataException($"地图目录中已找不到传送点“{point.Name}”。请在当前版本重新录制这一步。");
                expected = maps.Single(m => m.Id == node.ArrivalMapId);
                if (SchemaVersion >= LandingSchema && node.LandingX.HasValue && node.LandingY.HasValue && point.Landing is null)
                    throw new InvalidDataException("传送步骤缺少目的地落点坐标：" + point.Name);
                if (point.Landing is { } landing)
                {
                    if (landing.Map is null || Resolve(landing.Map) != expected)
                        throw new InvalidDataException("传送步骤的落点地图与目的地不一致：" + point.Name);
                    try { expected.Position(landing.X, landing.Y); }
                    catch (ArgumentOutOfRangeException ex) { throw new InvalidDataException("传送落点坐标超出地图范围：" + point.Name, ex); }
                }
            }
            else if (point.Landing is not null) throw new InvalidDataException("只有传送步骤可以附带落点坐标。");
            else if (map.Id != expected.Id)
                throw new InvalidDataException($"路线存在错误：点位“{point.Name}”位于{map.Name}，前一步所在地图为{expected.Name}，请补入传送或删除该点。");
            if ((SchemaVersion >= 2 && point.TeleportId is null && point.FacingDegrees is null)
                || point.FacingDegrees is { } angle && (!double.IsFinite(angle) || angle < 0 || angle >= 360))
                throw new InvalidDataException("点位朝向无效：" + point.Name);
            if (SchemaVersion >= LandingSchema && point.TeleportId is not null)
            {
                if (point.X is not null || point.Y is not null)
                    throw new InvalidDataException("传送步骤只能包含落点坐标：" + point.Name);
                continue;
            }
            if (point.X is not { } x || point.Y is not { } y)
                throw new InvalidDataException("点位缺少坐标：" + point.Name);
            try { map.Position(x, y); }
            catch (ArgumentOutOfRangeException ex) { throw new InvalidDataException("点位“" + point.Name + "”的" + ex.Message, ex); }
        }
        RouteTerrainFlight.ValidateRoute(this, maps);
        return first;
    }
}

/// <summary>Versioned data files only; importing a route never executes it or overwrites its source.</summary>
public sealed class RouteStore(string directory, IReadOnlyList<NavigationMap> maps)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping, MaxDepth = 12
    };
    public string DirectoryPath => Path.GetFullPath(directory);
    public RouteDefinition Read(string path)
    {
        if (new FileInfo(path).Length > 2 * 1024 * 1024) throw new InvalidDataException("路线文件超过2MB。");
        var route = JsonSerializer.Deserialize<RouteDefinition>(File.ReadAllText(path), Json)
            ?? throw new InvalidDataException("路线文件为空。");
        route.Validate(maps);
        return route;
    }
    internal RouteDefinition ReadBytes(byte[] bytes, out string mapName)
    {
        if (bytes.Length > 2 * 1024 * 1024) throw new InvalidDataException("路线文件超过2MB。");
        ReadOnlySpan<byte> data = bytes;
        if (data.StartsWith(System.Text.Encoding.UTF8.Preamble)) data = data[System.Text.Encoding.UTF8.Preamble.Length..];
        var route = JsonSerializer.Deserialize<RouteDefinition>(data, Json)
            ?? throw new InvalidDataException("路线文件为空。");
        mapName = route.Validate(maps).Name;
        return route;
    }
    public RouteDefinition ForSaving(RouteDefinition route)
    {
        route.Validate(maps);
        if (route.SchemaVersion != 2) return route;
        var points = route.Points.Select(point =>
        {
            if (point.TeleportId is null) return point;
            var node = maps.Single(m => m.Id == point.Map!.Id).Teleports.Single(t => t.Id == point.TeleportId);
            var destination = maps.Single(m => m.Id == node.ArrivalMapId);
            var landing = point.Landing;
            if (landing is null && node.LandingX is { } x && node.LandingY is { } y)
                landing = new(new(destination.Id, destination.Floor, destination.CoordinateVersion), x, y);
            return point with { X = null, Y = null, Landing = landing };
        }).ToArray();
        return route with { SchemaVersion = RouteDefinition.LandingSchema, Points = points };
    }
    private IDisposable LockLibrary()
    {
        Directory.CreateDirectory(directory);
        // FileShare.None also serializes writers from another assistant using this library.
        try { return new FileStream(Path.Combine(directory, ".routes.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose); }
        catch (IOException ex) { throw new IOException("路线目录正在写入，请稍后再试。", ex); }
    }

    private void RequireUniqueName(string name, string? exceptPath = null)
    {
        foreach (var path in Directory.EnumerateFiles(DirectoryPath, "*.json"))
        {
            if (string.Equals(path, exceptPath, StringComparison.OrdinalIgnoreCase)) continue;
            if (new FileInfo(path).Length > 2 * 1024 * 1024) continue;
            try
            {
                using var stream = File.OpenRead(path);
                using var json = JsonDocument.Parse(stream);
                var root = json.RootElement;
                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("name", out var entry)
                    && entry.ValueKind == JsonValueKind.String && string.Equals(entry.GetString()?.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase))
                    throw new IOException("该路线名称已使用，请重新命名。");
            }
            catch (JsonException) { } // An unrelated malformed route must not block saving a valid one.
        }
    }
    public string Save(RouteDefinition route)
    {
        route.Validate(maps);
        if (route.HasEnemySweep && route.AutoCombat != true) throw new InvalidDataException(RouteDefinition.SweepNeedsCombat);
        using var library = LockLibrary();
        RequireUniqueName(route.Name);
        var name = string.Concat(route.Name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).Trim().TrimEnd('.');
        if (name.Length == 0) name = "路线";
        var path = Path.Combine(directory, name + "-" + Guid.NewGuid().ToString("N")[..8] + ".json");
        WriteAtomic(route, path, WriteMode.Create);
        return path;
    }
    private string OwnedPath(string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (!string.Equals(Path.GetDirectoryName(fullPath), Path.TrimEndingDirectorySeparator(DirectoryPath), StringComparison.OrdinalIgnoreCase)
            || !string.Equals(Path.GetExtension(fullPath), ".json", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("只能修改路线目录中的 JSON 文件。", nameof(path));
        return fullPath;
    }
    public void Delete(string path) => File.Delete(OwnedPath(path));

    /// <summary>卡墙脱离自动修正的持久化：在路线库里按名称找到该路线的源文件（内置路线不在此目录、自然跳过），
    /// 只把运行中标记的 escapeStep 写进对应点位（按地图 + 坐标 ±1px 匹配），其余内容一律不动，原子写回。
    /// 找不到源文件或读取失败时返回 false（修正仍保留在内存中，本次运行有效）。</summary>
    public bool TryWriteEscapeSteps(RouteDefinition marked)
    {
        try
        {
            Directory.CreateDirectory(DirectoryPath);
            using var escapeWriteLock = LockLibrary();
            foreach (var path in Directory.EnumerateFiles(DirectoryPath, "*.json"))
            {
                if (new FileInfo(path).Length > 2 * 1024 * 1024) continue;
                try
                {
                    var current = JsonSerializer.Deserialize<RouteDefinition>(File.ReadAllText(path), Json);
                    if (current is null || !string.Equals(current.Name?.Trim(), marked.Name.Trim(), StringComparison.OrdinalIgnoreCase)) continue;
                    if (current.MutablePoints is not { } points) continue;
                    var changed = false;
                    var matched = false;
                    foreach (var markedPoint in marked.Points)
                    {
                        if (markedPoint.EscapeStep is not { } step || markedPoint.Map is not { } markMap
                            || markedPoint.X is not { } mx || markedPoint.Y is not { } my) continue;
                        for (var i = 0; i < points.Count; i++)
                        {
                            var p = points[i];
                            if (p.Map is not { } m || m.Id != markMap.Id || m.Floor != markMap.Floor || m.CoordinateVersion != markMap.CoordinateVersion
                                || p.X is not { } x || p.Y is not { } y
                                || Math.Abs(x - mx) > 1 || Math.Abs(y - my) > 1) continue;
                            matched = true;
                            if (p.EscapeStep == step) break;
                            points[i] = p with { EscapeStep = step };
                            changed = true;
                            break;
                        }
                    }
                    if (!changed) return matched;
                    WriteAtomic(current, path, WriteMode.Update);
                    return true;
                }
                catch (JsonException) { } // 无关的坏文件不阻塞。
            }
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException) { return false; }
    }
    public void Update(string path, RouteDefinition original, RouteDefinition edited)
    {
        path = OwnedPath(path);
        if (BuiltInRoutes.IsBuiltIn(path)) throw new IOException("内置路线只能另存为新路线。");
        using var library = LockLibrary();
        if (JsonSerializer.Serialize(Read(path), Json) != JsonSerializer.Serialize(original, Json))
            throw new IOException("路线文件已在其他位置修改，请取消编辑并重新载入。");
        edited.Validate(maps);
        if (edited.HasEnemySweep && edited.AutoCombat != true) throw new InvalidDataException(RouteDefinition.SweepNeedsCombat);
        RequireUniqueName(edited.Name, path);
        WriteAtomic(edited, path, WriteMode.Update);
    }
    public void Export(RouteDefinition route, string path)
    {
        route.Validate(maps);
        if (string.Equals(Path.GetDirectoryName(Path.GetFullPath(path)), Path.TrimEndingDirectorySeparator(DirectoryPath), StringComparison.OrdinalIgnoreCase))
        {
            using var library = LockLibrary();
            RequireUniqueName(route.Name);
            WriteAtomic(route, OwnedPath(path), WriteMode.Create);
            return;
        }
        WriteAtomic(route, path, WriteMode.Export);
    }

    private enum WriteMode { Create, Update, Export }
    private static void WriteAtomic(RouteDefinition route, string path, WriteMode mode)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(stream, route, Json);
            if (mode == WriteMode.Update) File.Replace(temporary, path, null);
            else File.Move(temporary, path, overwrite: mode == WriteMode.Export);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
