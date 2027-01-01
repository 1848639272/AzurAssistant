using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AzurAssistant.Features.WorldMap;

/// <summary>地图页的完成记录（data/map-state.json）：每张图一组已标记完成的点位 Id。</summary>
public sealed class WorldMapStateStore
{
    public const int TrackLimit = 600;
    private readonly string _path;
    private static readonly object SaveGate = new();
    private JsonObject _baseline = new();
    private readonly Dictionary<string, HashSet<string>> _completed = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _shownRoutes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _layers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _tracked = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _individualTracked = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _trackArrived = new(StringComparer.Ordinal);
    private readonly Dictionary<string, KiboResult> _kiboResults = new(StringComparer.Ordinal);
    internal static DateOnly CaptureDay(DateTimeOffset at) => DateOnly.FromDateTime(at.UtcDateTime.AddHours(4));
    internal sealed record KiboResult(int Count, DateTimeOffset LastAt, int DayCount = 1, DateTimeOffset[]? Times = null)
    {
        internal int CountOn(DateOnly day) => Times?.Count(t => CaptureDay(t) == day) ?? (CaptureDay(LastAt) == day ? DayCount : 0);
    }
    internal IEnumerable<(string Key, DateTimeOffset At)> CatchHistory => _kiboResults.SelectMany(pair =>
        (pair.Value.Times ?? [pair.Value.LastAt]).Select(at => (pair.Key, at)));
    internal int KiboCaptureCount => _kiboResults.Values.Sum(r => r.Count);
    internal int KiboCaptureCountOn(DateOnly day) => _kiboResults.Values.Sum(r => r.CountOn(day));
    internal KiboResult? KiboCaptureFor(string regionKey, string id) => _kiboResults.GetValueOrDefault(regionKey + ":" + id);
    internal KiboResult? KiboCaptureFor(string regionKey, string id, DateOnly day)
    {
        var result = KiboCaptureFor(regionKey,id);
        if (result is null || result.CountOn(day)==0) return null;
        var latest = result.Times?.Last(t=>CaptureDay(t)==day) ?? result.LastAt;
        return result with { Count=result.CountOn(day), LastAt=latest };
    }
    private readonly Dictionary<string, Dictionary<string, double>> _trackCooldowns = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<WorldMapMarker>> _markers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<WorldMapEggMark>> _eggMarks = new(StringComparer.Ordinal);
    private readonly HashSet<string> _collapsedSections = new(StringComparer.Ordinal);
    private readonly HashSet<string> _collapsedGroups = new(StringComparer.Ordinal);
    private static readonly IReadOnlyDictionary<string, double> EmptyCooldowns = new Dictionary<string, double>();
    private static readonly HashSet<string> KnownSections = new(["search", "layers", "routes"], StringComparer.Ordinal);
    public const double MinRangeMeters = 5, MaxRangeMeters = 200, DefaultRangeMeters = 100, RangeStepMeters = 5;

    /// <summary>任意实例成功落盘后触发，供同进程内其它持有旧状态的界面（如地图页、悬浮小地图）重新载入。</summary>
    public static event Action<WorldMapStateStore>? Saved;

    public string? Error { get; private set; }

    /// <summary>地图工具侧栏是否隐藏（地图全宽显示），跨启动保留。</summary>
    public bool SidebarCollapsed { get; private set; }

    /// <summary>区域选择："auto"（跟随游戏画面自动切换）或某个区域 Key；默认自动，与 APbetterMap 一致。</summary>
    public string RegionChoice { get; private set; } = "auto";

    /// <summary>图层页「隐藏已完成」开关（跨启动保留，与 APbetterMap 一致）。</summary>
    public bool HideDone { get; private set; }

    /// <summary>「只看追踪」：地图/小地图只显示追踪队列里的点位。</summary>
    public bool TrackOnly { get; private set; }

    /// <summary>「追踪单个」：地图/小地图只显示当前正在指向的那一个追踪目标（默认关）。</summary>
    public bool TrackSingle { get; private set; }

    /// <summary>蛋标记集合变化（载入 / 新增 / 删除）时递增；地图页与悬浮小地图据此重建点位缓存。</summary>
    public int EggMarksRevision { get; private set; }

    /// <summary>「范围轨迹」开关：显示并记录跑图扫过的范围（暖黄覆盖）与当前范围圈（默认开，100 米）。</summary>
    public bool RangeRing { get; private set; } = true;

    /// <summary>范围轨迹/范围圈半径（米，5–200；骑乘/扫图默认 100 米，步行约 35 米）。</summary>
    public double RangeMeters { get; private set; } = 100;

    public WorldMapStateStore(string? path = null)
    {
        _path = path ?? Path.Combine(AzurAssistant.Runtime.AssistantPaths.Current.UserDirectory, "data", "map-state.json");
        Load();
    }

    /// <summary>丢弃内存状态并从磁盘重新读取（图志页「一键追踪」等外部写入后，地图页重新显示时调用）。</summary>
    public void Reload()
    {
        _completed.Clear();
        _shownRoutes.Clear();
        _layers.Clear();
        _tracked.Clear();
        _individualTracked.Clear();
        _trackArrived.Clear();
        _kiboResults.Clear();
        _trackCooldowns.Clear();
        _markers.Clear();
        _eggMarks.Clear();
        _collapsedSections.Clear();
        _collapsedGroups.Clear();
        SidebarCollapsed = false;
        RegionChoice = "auto";
        HideDone = false;
        TrackOnly = false;
        TrackSingle = false;
        RangeRing = true;
        RangeMeters = 100;
        Error = null;
        Load();
    }

    public IReadOnlySet<string> Completed(string regionKey) =>
        _completed.TryGetValue(regionKey, out var set) ? set : new HashSet<string>();

    public bool IsCompleted(string regionKey, string id) => _completed.TryGetValue(regionKey, out var set) && set.Contains(id);

    /// <summary>角色已到达的目标（任务列表显示“已完成”，可重新追踪）。</summary>
    public IReadOnlySet<string> TrackArrived(string regionKey) =>
        _trackArrived.TryGetValue(regionKey, out var set) ? set : new HashSet<string>();

    public bool IsTrackArrived(string regionKey, string id) =>
        _trackArrived.TryGetValue(regionKey, out var set) && set.Any(existing => SamePoi(existing, id));

    // 在保存锁内重读最新队列，避免旧的地图实例把已取消的追踪写回来。
    internal bool RecordKiboCapture(string regionKey, string? markerId, DateTimeOffset capturedAt)
    {
        if (WorldMapRegion.ByKey(regionKey) is null || capturedAt == default
            || (markerId is not null && !WorldMapMarkerPoi.IsKiboMark(markerId))) return false;
        var recorded = false;
        Save(() =>
        {
            var key = regionKey + ":" + markerId;
            var previous = _kiboResults.GetValueOrDefault(key);
            if (previous is not null && previous.LastAt >= capturedAt) return false;
            var day = CaptureDay(capturedAt);
            DateTimeOffset[] history = previous is null ? [] : previous.Times ?? [previous.LastAt];
            _kiboResults[key] = new((previous?.Count ?? 0) + 1, capturedAt, (previous?.CountOn(day) ?? 0) + 1, [..history, capturedAt]);
            if (markerId is not null)
            {
                if (_tracked.TryGetValue(regionKey, out var queue))
                {
                    foreach (var queued in queue.Where(id => SamePoi(id, markerId)).ToArray())
                    {
                        queue.Remove(queued);
                        ClearTrackingState(regionKey, queued);
                    }
                    if (queue.Count == 0) _tracked.Remove(regionKey);
                }
                ClearTrackingState(regionKey, markerId);
                if (!_trackArrived.TryGetValue(regionKey, out var arrived))
                    _trackArrived[regionKey] = arrived = new(StringComparer.Ordinal);
                arrived.Add(markerId);
            }
            recorded = true;
            return true;
        });
        return recorded && Error is null;
    }

    public bool MarkTrackArrived(string regionKey, string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        if (!_trackArrived.TryGetValue(regionKey, out var set)) _trackArrived[regionKey] = set = new(StringComparer.Ordinal);
        if (!set.Add(id)) return false;
        Save();
        return true;
    }

    public bool ClearTrackArrived(string regionKey, string id)
    {
        if (!_trackArrived.TryGetValue(regionKey, out var set) || set.RemoveWhere(existing => SamePoi(existing, id)) == 0) return false;
        if (set.Count == 0) _trackArrived.Remove(regionKey);
        Save();
        return true;
    }

    private static bool SamePoi(string left, string right)
    {
        if (string.Equals(left, right, StringComparison.Ordinal)) return true;
        var leftKey = left[(left.LastIndexOf(':') + 1)..];
        var rightKey = right[(right.LastIndexOf(':') + 1)..];
        return leftKey.Length > 0 && string.Equals(leftKey, rightKey, StringComparison.Ordinal);
    }

    public bool Toggle(string regionKey, string id)
    {
        if (!_completed.TryGetValue(regionKey, out var set)) _completed[regionKey] = set = [];
        var now = set.Add(id) ? true : set.Remove(id) ? false : false;
        Save();
        return now;
    }

    private void Load()
    {
        EggMarksRevision++;
        try
        {
            if (!File.Exists(_path)) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(_path));
            ReadSets(doc.RootElement, "Completed", _completed);
            ReadSets(doc.RootElement, "ShownRoutes", _shownRoutes);
            ReadSets(doc.RootElement, "Layers", _layers);
            ReadTracked(doc.RootElement, _tracked);
            ReadSets(doc.RootElement, "IndividualTracked", _individualTracked);
            ReadSets(doc.RootElement, "TrackArrived", _trackArrived);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("KiboResults", out var results)
                && results.ValueKind == JsonValueKind.Object)
                foreach (var item in results.EnumerateObject())
                    if (item.Value.ValueKind == JsonValueKind.Object
                        && item.Value.TryGetProperty("Count", out var count) && count.ValueKind == JsonValueKind.Number
                        && count.TryGetInt32(out var n) && n > 0
                        && item.Value.TryGetProperty("LastAt", out var at) && at.ValueKind == JsonValueKind.String
                        && at.TryGetDateTimeOffset(out var stamp))
                    {
                        var history = new SortedSet<DateTimeOffset> { stamp };
                        if (item.Value.TryGetProperty("Times", out var times) && times.ValueKind == JsonValueKind.Array)
                            foreach (var t in times.EnumerateArray())
                                if (t.ValueKind == JsonValueKind.String && t.TryGetDateTimeOffset(out var moment)
                                    && moment != default && moment <= stamp) history.Add(moment);
                        var known = history.TakeLast(n).ToArray();
                        _kiboResults[item.Name] = new(n, stamp, known.Count(t => CaptureDay(t) == CaptureDay(stamp)), known);
                    }
            ReadCooldowns(doc.RootElement, _trackCooldowns);
            ReadMarkers(doc.RootElement, _markers);
            ReadEggMarks(doc.RootElement, _eggMarks);
            ReadStrings(doc.RootElement, "CollapsedSections", _collapsedSections, KnownSections.Contains);
            ReadStrings(doc.RootElement, "CollapsedGroups", _collapsedGroups, null);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("SidebarCollapsed", out var sidebarCollapsed)
                && sidebarCollapsed.ValueKind is JsonValueKind.True or JsonValueKind.False)
                SidebarCollapsed = sidebarCollapsed.GetBoolean();
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("HideDone", out var hideDone)
                && hideDone.ValueKind is JsonValueKind.True or JsonValueKind.False)
                HideDone = hideDone.GetBoolean();
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("TrackOnly", out var trackOnly)
                && trackOnly.ValueKind is JsonValueKind.True or JsonValueKind.False)
                TrackOnly = trackOnly.GetBoolean();
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("TrackSingle", out var trackSingle)
                && trackSingle.ValueKind is JsonValueKind.True or JsonValueKind.False)
                TrackSingle = trackSingle.GetBoolean();
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("RangeRing", out var rangeRing)
                && rangeRing.ValueKind is JsonValueKind.True or JsonValueKind.False)
                RangeRing = rangeRing.GetBoolean();
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("RangeMeters", out var rangeMeters)
                && rangeMeters.ValueKind == JsonValueKind.Number && rangeMeters.TryGetDouble(out var meters)
                && double.IsFinite(meters))
                RangeMeters = Math.Clamp(meters, MinRangeMeters, MaxRangeMeters);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("RegionChoice", out var choice) && choice.ValueKind == JsonValueKind.String)
            {
                var value = choice.GetString();
                if (value == "auto" || (value is not null && WorldMapRegion.ByKey(value) is not null))
                    RegionChoice = value!;
            }
        }
        catch (Exception ex) { Error = ex.Message; }
        finally { _baseline = Snapshot(); }
    }

    private static void ReadSets(JsonElement root, string property, Dictionary<string, HashSet<string>> target)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(property, out var map) || map.ValueKind != JsonValueKind.Object) return;
        foreach (var region in map.EnumerateObject())
        {
            if (region.Value.ValueKind != JsonValueKind.Array) continue;
            var set = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in region.Value.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { } id) set.Add(id);
            target[region.Name] = set;
        }
    }

    private static void ReadTracked(JsonElement root, Dictionary<string, List<string>> target)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("Tracked", out var map) || map.ValueKind != JsonValueKind.Object) return;
        foreach (var region in map.EnumerateObject())
        {
            if (region.Value.ValueKind != JsonValueKind.Array) continue;
            var list = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in region.Value.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || item.GetString() is not { Length: > 0 } id) continue;
                if (seen.Add(id)) list.Add(id);
                if (list.Count >= TrackLimit) break;
            }
            if (list.Count > 0) target[region.Name] = list;
        }
    }

    private static void ReadCooldowns(JsonElement root, Dictionary<string, Dictionary<string, double>> target)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("TrackCooldowns", out var map) || map.ValueKind != JsonValueKind.Object) return;
        foreach (var region in map.EnumerateObject())
        {
            if (region.Value.ValueKind != JsonValueKind.Object) continue;
            var table = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (var entry in region.Value.EnumerateObject())
                if (entry.Value.ValueKind == JsonValueKind.Number && entry.Value.TryGetDouble(out var until) && until > 0)
                    table[entry.Name] = until;
            if (table.Count > 0) target[region.Name] = table;
        }
    }

    private static void ReadStrings(JsonElement root, string property, HashSet<string> target, Func<string, bool>? accept)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(property, out var array) || array.ValueKind != JsonValueKind.Array) return;
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || item.GetString() is not { Length: > 0 } value) continue;
            if (accept is null || accept(value)) target.Add(value);
        }
    }

    private static void ReadEggMarks(JsonElement root, Dictionary<string, List<WorldMapEggMark>> target)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("EggMarks", out var map) || map.ValueKind != JsonValueKind.Object) return;
        foreach (var region in map.EnumerateObject())
        {
            if (region.Value.ValueKind != JsonValueKind.Array) continue;
            var list = new List<WorldMapEggMark>();
            foreach (var item in region.Value.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                if (!item.TryGetProperty("id", out var idEl) || idEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(idEl.GetString())) continue;
                if (!item.TryGetProperty("name", out var nameEl) || nameEl.ValueKind != JsonValueKind.String) continue;
                if (!item.TryGetProperty("x", out var xEl) || xEl.ValueKind != JsonValueKind.Number || !xEl.TryGetDouble(out var x)) continue;
                if (!item.TryGetProperty("y", out var yEl) || yEl.ValueKind != JsonValueKind.Number || !yEl.TryGetDouble(out var y)) continue;
                var at = item.TryGetProperty("at", out var atEl) && atEl.ValueKind == JsonValueKind.String ? atEl.GetString() : null;
                var remark = item.TryGetProperty("remark", out var remarkEl) && remarkEl.ValueKind == JsonValueKind.String ? remarkEl.GetString() : null;
                list.Add(new WorldMapEggMark(idEl.GetString()!, nameEl.GetString()!, x, y, at, remark));
            }
            if (list.Count > 0) target[region.Name] = list;
        }
    }

    private static void ReadMarkers(JsonElement root, Dictionary<string, List<WorldMapMarker>> target)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("Markers", out var map) || map.ValueKind != JsonValueKind.Object) return;
        foreach (var region in map.EnumerateObject())
        {
            if (region.Value.ValueKind != JsonValueKind.Array) continue;
            var list = new List<WorldMapMarker>();
            foreach (var item in region.Value.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                if (!item.TryGetProperty("id", out var idEl) || idEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(idEl.GetString())) continue;
                if (!item.TryGetProperty("name", out var nameEl) || nameEl.ValueKind != JsonValueKind.String) continue;
                if (!item.TryGetProperty("x", out var xEl) || xEl.ValueKind != JsonValueKind.Number || !xEl.TryGetDouble(out var x)) continue;
                if (!item.TryGetProperty("y", out var yEl) || yEl.ValueKind != JsonValueKind.Number || !yEl.TryGetDouble(out var y)) continue;
                list.Add(new WorldMapMarker(idEl.GetString()!, nameEl.GetString()!, x, y));
            }
            if (list.Count > 0) target[region.Name] = list;
        }
    }

    private JsonObject Snapshot()
    {
        var payload = new Dictionary<string, object>
        {
            ["SchemaVersion"] = 8,
            ["RegionChoice"] = RegionChoice,
            ["HideDone"] = HideDone,
            ["TrackOnly"] = TrackOnly,
            ["TrackSingle"] = TrackSingle,
            ["RangeRing"] = RangeRing,
            ["RangeMeters"] = RangeMeters,
            ["SidebarCollapsed"] = SidebarCollapsed,
            ["CollapsedSections"] = _collapsedSections.OrderBy(x => x, StringComparer.Ordinal).ToArray(),
            ["CollapsedGroups"] = _collapsedGroups.OrderBy(x => x, StringComparer.Ordinal).ToArray(),
            ["Completed"] = _completed.ToDictionary(p => p.Key, p => p.Value.OrderBy(x => x, StringComparer.Ordinal).ToArray()),
            ["ShownRoutes"] = _shownRoutes.ToDictionary(p => p.Key, p => p.Value.OrderBy(x => x, StringComparer.Ordinal).ToArray()),
            ["Layers"] = _layers.ToDictionary(p => p.Key, p => p.Value.OrderBy(x => x, StringComparer.Ordinal).ToArray()),
            ["Tracked"] = _tracked.ToDictionary(p => p.Key, p => p.Value.ToArray()),
            ["IndividualTracked"] = _individualTracked.ToDictionary(p => p.Key, p => p.Value.OrderBy(id => id, StringComparer.Ordinal).ToArray()),
            ["KiboResults"] = _kiboResults,
            ["TrackArrived"] = _trackArrived.ToDictionary(p => p.Key, p => p.Value.OrderBy(id => id, StringComparer.Ordinal).ToArray()),
            ["TrackCooldowns"] = _trackCooldowns.ToDictionary(p => p.Key, p => p.Value.ToDictionary(c => c.Key, c => c.Value)),
            ["Markers"] = _markers.ToDictionary(p => p.Key, p => p.Value.Select(m => new Dictionary<string, object>
            {
                ["id"] = m.Id, ["name"] = m.Name, ["x"] = m.X, ["y"] = m.Y,
            }).ToArray()),
            ["EggMarks"] = _eggMarks.ToDictionary(p => p.Key, p => p.Value.Select(m => new Dictionary<string, object?>
            {
                ["id"] = m.Id, ["name"] = m.Name, ["x"] = m.X, ["y"] = m.Y, ["at"] = m.At, ["remark"] = m.Remark,
            }).ToArray()),
        };
        return (JsonObject)JsonSerializer.SerializeToNode(payload)!;
    }

    private void Save(Func<bool>? prepare = null)
    {
        try
        {
            lock (SaveGate)
            {
                // 扫图可能由不同实例同时保存。读取最新标记、判重、分配编号和落盘共用同一把锁。
                if (prepare is not null)
                {
                    Reload();
                    if (Error is not null || !prepare()) return;
                }
                var local = Snapshot();
                var remote = File.Exists(_path) ? JsonNode.Parse(File.ReadAllText(_path)) as JsonObject
                    ?? throw new InvalidDataException("地图状态不是有效的对象。") : new JsonObject();
                var merged = WorldMapStateMerge.Merge(_baseline, local, remote);
                merged["SchemaVersion"] = 8;
                NormalizeTrackingState(merged);
                var directory = Path.GetDirectoryName(Path.GetFullPath(_path))!;
                Directory.CreateDirectory(directory);
                var temp = _path + ".tmp";
                File.WriteAllText(temp, merged.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                File.Move(temp, _path, overwrite: true);
                Error = null;
                if (!JsonNode.DeepEquals(local, merged)) Reload();
                else _baseline = local;
            }
            Saved?.Invoke(this);
        }
        catch (Exception ex) { Error = ex.Message; }
    }

    private static void NormalizeTrackingState(JsonObject state)
    {
        var tracked = state["Tracked"] as JsonObject;
        if (tracked is not null)
            foreach (var region in tracked.ToArray())
                if (region.Value is JsonArray queueIds)
                    tracked[region.Key] = new JsonArray(queueIds.Select(id => id!.GetValue<string>())
                        .Distinct(StringComparer.Ordinal).Take(TrackLimit)
                        .Select(id => (JsonNode?)JsonValue.Create(id)).ToArray());
        var individual = state["IndividualTracked"] as JsonObject;
        if (individual is not null)
            foreach (var region in individual.ToArray())
            {
                var queue = (tracked?[region.Key] as JsonArray)?.Select(id => id!.GetValue<string>()).ToHashSet(StringComparer.Ordinal) ?? [];
                var ids = (region.Value as JsonArray)?.Select(id => id!.GetValue<string>()).Where(queue.Contains).Distinct(StringComparer.Ordinal).ToArray() ?? [];
                if (ids.Length == 0) individual.Remove(region.Key);
                else individual[region.Key] = new JsonArray(ids.Select(id => (JsonNode?)JsonValue.Create(id)).ToArray());
            }
        if (state["TrackCooldowns"] is JsonObject cooldowns)
            foreach (var region in cooldowns.ToArray())
            {
                if (region.Value is not JsonObject values) continue;
                var queue = (tracked?[region.Key] as JsonArray)?.Select(id => id!.GetValue<string>()).ToHashSet(StringComparer.Ordinal) ?? [];
                var singles = (individual?[region.Key] as JsonArray)?.Select(id => id!.GetValue<string>()).ToHashSet(StringComparer.Ordinal) ?? [];
                foreach (var id in values.Select(entry => entry.Key).Where(id => !queue.Contains(id) || singles.Contains(id)).ToArray()) values.Remove(id);
                if (values.Count == 0) cooldowns.Remove(region.Key);
            }
    }

    // ---------------- 区域选择（自动 / 手动锁定某张图） ----------------

    public void SetRegionChoice(string value)
    {
        var normalized = value == "auto" ? "auto" : WorldMapRegion.ByKey(value)?.Key;
        if (normalized is null || normalized == RegionChoice) return;
        RegionChoice = normalized;
        Save();
    }

    // ---------------- 图层开关（按区域保存开启的分类；未保存过的区域沿用分类表默认值） ----------------

    /// <summary>该区域保存过的图层开启集合；null 表示从未手动改过，按分类默认值显示。</summary>
    public IReadOnlySet<string>? Layers(string regionKey) =>
        _layers.TryGetValue(regionKey, out var set) ? set : null;

    public void SetLayers(string regionKey, IEnumerable<string> labels)
    {
        var next = new HashSet<string>(labels, StringComparer.Ordinal);
        if (_layers.TryGetValue(regionKey, out var current) && current.SetEquals(next)) return;
        _layers[regionKey] = next;
        Save();
    }

    /// <summary>打开某张图的某个分类图层：未保存过图层状态时按点位默认可见分类初始化，再补上该分类。</summary>
    public void EnableLayer(string regionKey, string label, IEnumerable<WorldMapPoi> points)
    {
        if (_layers.TryGetValue(regionKey, out var current) && current.Contains(label)) return;
        var next = new HashSet<string>(current ?? points
            .Where(p => WorldMapPoiLoader.CategoryOf(p.CategoryLabel).DefaultVisible)
            .Select(p => p.CategoryLabel), StringComparer.Ordinal);
        if (!next.Add(label)) return;
        _layers[regionKey] = next;
        Save();
    }

    public void SetHideDone(bool value)
    {
        if (HideDone == value) return;
        HideDone = value;
        Save();
    }

    // ---------------- 显示中的路线（按区域保存文件标识） ----------------

    public IReadOnlySet<string> ShownRoutes(string regionKey) =>
        _shownRoutes.TryGetValue(regionKey, out var set) ? set : new HashSet<string>();

    public bool ToggleRouteShown(string regionKey, string routeId)
    {
        if (!_shownRoutes.TryGetValue(regionKey, out var set)) _shownRoutes[regionKey] = set = new HashSet<string>(StringComparer.Ordinal);
        var shown = set.Add(routeId) ? true : set.Remove(routeId) ? false : false;
        Save();
        return shown;
    }

    public void SetRouteShown(string regionKey, string routeId, bool shown)
    {
        if (!_shownRoutes.TryGetValue(regionKey, out var set)) _shownRoutes[regionKey] = set = new HashSet<string>(StringComparer.Ordinal);
        if (set.Contains(routeId) == shown) return;
        if (shown) set.Add(routeId); else set.Remove(routeId);
        Save();
    }

    // ---------------- 完成记录 ----------------

    public bool ClearCompleted(string regionKey)
    {
        if (!_completed.Remove(regionKey)) return false;
        Save();
        return true;
    }

    // ---------------- 追踪队列与冷却（按区域、按加入顺序保存） ----------------

    public IReadOnlyList<string> Tracked(string regionKey) =>
        _tracked.TryGetValue(regionKey, out var list) ? list : [];

    public bool IsTracked(string regionKey, string id) =>
        _tracked.TryGetValue(regionKey, out var list) && list.Contains(id);

    public bool IsIndividualTracked(string regionKey, string id) =>
        IsTracked(regionKey, id) && _individualTracked.TryGetValue(regionKey, out var ids) && ids.Contains(id);

    /// <summary>扫图发现的目标逐点追踪，到达只移除该点，不清理同名或其它地图上的点。</summary>
    public string AddIndividualTracked(string regionKey, string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (!_tracked.TryGetValue(regionKey, out var list)) _tracked[regionKey] = list = [];
        var existing = list.Contains(id);
        if (!existing && list.Count >= TrackLimit) return "full";
        if (!existing) list.Add(id);
        if (!_individualTracked.TryGetValue(regionKey, out var individual))
            _individualTracked[regionKey] = individual = new(StringComparer.Ordinal);
        var changed = individual.Add(id) || !existing;
        if (_trackArrived.TryGetValue(regionKey, out var arrivedSet))
        {
            changed |= arrivedSet.RemoveWhere(existingId => SamePoi(existingId, id)) > 0;
            if (arrivedSet.Count == 0) _trackArrived.Remove(regionKey);
        }
        var cooling = TrackCooldownUntil(regionKey, id) > 0;
        RemoveCooldown(regionKey, id);
        if (changed || cooling) Save();
        return IsTracked(regionKey, id) ? existing ? "existing" : "added" : "full";
    }

    /// <summary>切换单个点位的追踪状态；返回 "added" / "removed" / "full"。</summary>
    public string ToggleTracked(string regionKey, string id)
    {
        if (!_tracked.TryGetValue(regionKey, out var list)) _tracked[regionKey] = list = [];
        if (list.Remove(id))
        {
            if (list.Count == 0) _tracked.Remove(regionKey);
            ClearTrackingState(regionKey, id);
            Save();
            return "removed";
        }
        if (list.Count >= TrackLimit) return "full";
        list.Add(id);
        if (_trackArrived.TryGetValue(regionKey, out var arrivedSet))
        {
            arrivedSet.RemoveWhere(existing => SamePoi(existing, id));
            if (arrivedSet.Count == 0) _trackArrived.Remove(regionKey);
        }
        Save();
        return IsTracked(regionKey, id) ? "added" : "full";
    }

    /// <summary>把点位移出追踪队列（到达目标时自动调用）；返回是否确实在队列里。</summary>
    public bool RemoveTracked(string regionKey, string id)
    {
        if (!_tracked.TryGetValue(regionKey, out var list) || !list.Remove(id)) return false;
        if (list.Count == 0) _tracked.Remove(regionKey);
        ClearTrackingState(regionKey, id);
        Save();
        return true;
    }

    public void SetTracked(string regionKey, IEnumerable<string> ids)
    {
        var next = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in ids)
        {
            if (string.IsNullOrEmpty(id) || !seen.Add(id)) continue;
            next.Add(id);
            if (next.Count >= TrackLimit) break;
        }
        var current = Tracked(regionKey);
        var changed = !current.SequenceEqual(next, StringComparer.Ordinal);
        if (next.Count > 0) _tracked[regionKey] = next; else _tracked.Remove(regionKey);
        if (_individualTracked.TryGetValue(regionKey, out var individual))
        {
            var removed = individual.RemoveWhere(id => !seen.Contains(id));
            if (individual.Count == 0) _individualTracked.Remove(regionKey);
            changed |= removed > 0;
        }
        if (_trackCooldowns.TryGetValue(regionKey, out var table))
        {
            var keep = new HashSet<string>(next, StringComparer.Ordinal);
            foreach (var pid in table.Keys.Where(k => !keep.Contains(k)).ToList())
            {
                table.Remove(pid);
                changed = true;
            }
            if (table.Count == 0) _trackCooldowns.Remove(regionKey);
        }
        if (changed) Save();
    }

    public IReadOnlyDictionary<string, double> TrackCooldowns(string regionKey) =>
        _trackCooldowns.TryGetValue(regionKey, out var table) ? table : EmptyCooldowns;

    public double TrackCooldownUntil(string regionKey, string id) =>
        _trackCooldowns.TryGetValue(regionKey, out var table) && table.TryGetValue(id, out var until) ? until : 0;

    public void SetTrackCooldown(string regionKey, string id, double until)
    {
        if (!_trackCooldowns.TryGetValue(regionKey, out var table)) _trackCooldowns[regionKey] = table = new(StringComparer.Ordinal);
        table[id] = until;
        Save();
    }

    /// <summary>丢掉已过期或已不在追踪队列里的冷却记录；有变化时落盘并返回 true。</summary>
    public bool PruneTrackCooldowns(string regionKey, double now)
    {
        if (!_trackCooldowns.TryGetValue(regionKey, out var table)) return false;
        var queue = new HashSet<string>(Tracked(regionKey), StringComparer.Ordinal);
        var stale = table.Where(kv => kv.Value <= now || !queue.Contains(kv.Key)).Select(kv => kv.Key).ToList();
        if (stale.Count == 0) return false;
        foreach (var pid in stale) table.Remove(pid);
        if (table.Count == 0) _trackCooldowns.Remove(regionKey);
        Save();
        return true;
    }

    private void ClearTrackingState(string regionKey, string id)
    {
        RemoveCooldown(regionKey, id);
        if (_individualTracked.TryGetValue(regionKey, out var ids) && ids.Remove(id) && ids.Count == 0)
            _individualTracked.Remove(regionKey);
    }

    private void RemoveCooldown(string regionKey, string id)
    {
        if (!_trackCooldowns.TryGetValue(regionKey, out var table)) return;
        if (table.Remove(id) && table.Count == 0) _trackCooldowns.Remove(regionKey);
    }

    // ---------------- 侧栏 / 分区折叠（跨启动保留，避免搜索/路线/图层把侧栏撑太长） ----------------

    public bool IsSectionCollapsed(string section) => _collapsedSections.Contains(section);

    /// <summary>切换「搜索 / 图层 / 路线」分区的折叠；返回切换后的状态（true = 已折叠）。</summary>
    public bool ToggleSectionCollapsed(string section)
    {
        if (!KnownSections.Contains(section)) return false;
        var collapsed = !_collapsedSections.Remove(section) && _collapsedSections.Add(section);
        Save();
        return collapsed;
    }

    public bool IsGroupCollapsed(string group) => _collapsedGroups.Contains(group);

    /// <summary>切换图层分组的折叠；返回切换后的状态（true = 已折叠）。</summary>
    public bool ToggleGroupCollapsed(string group)
    {
        if (string.IsNullOrWhiteSpace(group)) return false;
        var collapsed = !_collapsedGroups.Remove(group) && _collapsedGroups.Add(group);
        Save();
        return collapsed;
    }

    public void SetSidebarCollapsed(bool value)
    {
        if (SidebarCollapsed == value) return;
        SidebarCollapsed = value;
        Save();
    }

    public void SetTrackOnly(bool value)
    {
        if (TrackOnly == value) return;
        TrackOnly = value;
        Save();
    }

    public void SetTrackSingle(bool value)
    {
        if (TrackSingle == value) return;
        TrackSingle = value;
        Save();
    }

    public void SetRangeRing(bool value)
    {
        if (RangeRing == value) return;
        RangeRing = value;
        Save();
    }

    /// <summary>设置范围圈半径（米，按 5 米步进夹在 5–200）。</summary>
    public void SetRangeMeters(double value)
    {
        if (!double.IsFinite(value)) return;
        var rounded = Math.Clamp(Math.Round(value / RangeStepMeters) * RangeStepMeters, MinRangeMeters, MaxRangeMeters);
        if (Math.Abs(RangeMeters - rounded) < 0.001) return;
        RangeMeters = rounded;
        Save();
    }

    // ---------------- 自定义标记 ----------------

    public IReadOnlyList<WorldMapMarker> Markers(string regionKey) =>
        _markers.TryGetValue(regionKey, out var list) ? list : [];

    public WorldMapMarker AddMarker(string regionKey, string name, double x, double y)
    {
        if (!_markers.TryGetValue(regionKey, out var list)) _markers[regionKey] = list = [];
        var marker = new WorldMapMarker("marker-" + Guid.NewGuid().ToString("N")[..8], name, x, y);
        list.Add(marker);
        EggMarksRevision++;
        Save();
        return marker;
    }

    public bool RenameMarker(string regionKey, string id, string name)
    {
        if (!_markers.TryGetValue(regionKey, out var list)) return false;
        var index = list.FindIndex(m => m.Id == id);
        if (index < 0) return false;
        if (list[index].Name == name) return true;
        list[index] = list[index] with { Name = name };
        EggMarksRevision++;
        Save();
        return true;
    }

    public bool DeleteMarker(string regionKey, string id)
    {
        if (!_markers.TryGetValue(regionKey, out var list) || list.RemoveAll(m => m.Id == id) == 0) return false;
        if (list.Count == 0) _markers.Remove(regionKey);
        EggMarksRevision++;
        if (_tracked.TryGetValue(regionKey, out var tracked) && tracked.Remove(id))
        {
            if (tracked.Count == 0) _tracked.Remove(regionKey);
            ClearTrackingState(regionKey, id);
        }
        if (_completed.TryGetValue(regionKey, out var done) && done.Remove(id))
        {
            if (done.Count == 0) _completed.Remove(regionKey);
        }
        Save();
        return true;
    }

    // ---------------- 已标记奇波蛋（路线扫图时按前进方向 + 画面距离反推，自动加入追踪队列） ----------------

    /// <summary>同一张地图内两只蛋标记相距小于该米数视为同一只，不重复标记。</summary>
    public const double EggMarkDedupeMeters = 30;

    public IReadOnlyList<WorldMapEggMark> EggMarks(string regionKey) =>
        _eggMarks.TryGetValue(regionKey, out var list) ? list : [];

    /// <summary>
    /// 标记一只奇波蛋：同一张地图 30 米内已有标记则跳过并返回 null；名称「奇波蛋 N」全局递增唯一
    /// （避免追踪单个到达时按同名误清别的蛋）；跑图调用指定 track 时加入该地图追踪队列（队列满时只保留标记不入队）。
    /// </summary>
    public WorldMapEggMark? AddEggMark(string regionKey, double x, double y, string? at = null, string? remark = null, bool track = false)
    {
        var region = WorldMapRegion.ByKey(regionKey);
        if (region is null || !double.IsFinite(x) || !double.IsFinite(y)) return null;
        WorldMapEggMark? marker = null;
        Save(() =>
        {
            if (EggMarks(regionKey).Any(m => Nearby(region, x, y, m.X, m.Y))) return false;
            var next = 1;
            foreach (var marks in _eggMarks.Values)
                foreach (var mark in marks)
                    if (TryEggNumber(mark.Name, out var number) && number >= next) next = number + 1;
            marker = new WorldMapEggMark(WorldMapEggMarkPoi.IdPrefix + Guid.NewGuid().ToString("N")[..8],
                $"奇波蛋 {next}", x, y, at, remark);
            if (!_eggMarks.TryGetValue(regionKey, out var list)) _eggMarks[regionKey] = list = [];
            list.Add(marker);
            EggMarksRevision++;
            if (track) QueueDiscovery(regionKey, marker.Id);
            return true;
        });
        return Error is null ? marker : null;
    }

    /// <summary>未匹配特殊奇波只与同类发现点去重，保留旧版名称识别，新标记改名后仍能按 ID 识别。</summary>
    internal const double KiboAreaMeters = 50;
    public WorldMapMarker? AddKiboMark(string regionKey, double x, double y, bool reuse = false, (double X, double Y)? projection = null,
        double confirmedRadius = KiboAreaMeters, IReadOnlySet<string>? excluded = null, bool track = false)
    {
        const string name = "特殊奇波（候选范围50米）";
        const string prefix = WorldMapMarkerPoi.KiboPrefix;
        var region = WorldMapRegion.ByKey(regionKey);
        if (region is null || !double.IsFinite(x) || !double.IsFinite(y)) return null;
        WorldMapMarker? marker = null;
        Save(() =>
        {
            var existing = Markers(regionKey).Where(m => m.Id.StartsWith(prefix, StringComparison.Ordinal) || m.Name == name || m.Name == "特殊奇波（未匹配·遇到点）")
                .Select(m => (Marker:m, Distance:Math.Min(Math.Pow(x-m.X,2) + Math.Pow(y-m.Y,2),
                    projection is { } p ? Math.Pow(p.X-m.X,2) + Math.Pow(p.Y-m.Y,2) : double.PositiveInfinity)))
                .Where(v => excluded?.Contains(v.Marker.Id) != true && Math.Sqrt(v.Distance) * region.MetersPerPixel <= confirmedRadius + 1e-6)
                .OrderBy(v => v.Distance).Select(v => v.Marker).FirstOrDefault();
            if (existing is not null)
            {
                if (reuse) marker = existing;
                return false;
            }
            marker = new WorldMapMarker(prefix + Guid.NewGuid().ToString("N")[..8], name, x, y);
            if (!_markers.TryGetValue(regionKey, out var list)) _markers[regionKey] = list = [];
            list.Add(marker);
            EggMarksRevision++;
            if (track) QueueDiscovery(regionKey, marker.Id);
            return true;
        });
        return Error is null ? marker : null;
    }

    private static bool Nearby(WorldMapRegion region, double x, double y, double otherX, double otherY)
    {
        var dx = otherX - x;
        var dy = otherY - y;
        return Math.Sqrt(dx * dx + dy * dy) * region.MetersPerPixel < EggMarkDedupeMeters;
    }

    private void QueueDiscovery(string regionKey, string id)
    {
        if (!_tracked.TryGetValue(regionKey, out var tracked)) _tracked[regionKey] = tracked = [];
        if (tracked.Count >= TrackLimit || tracked.Contains(id)) return;
        tracked.Add(id);
        if (!_individualTracked.TryGetValue(regionKey, out var individual))
            _individualTracked[regionKey] = individual = new(StringComparer.Ordinal);
        individual.Add(id);
    }

    /// <summary>删除蛋标记，并同步清掉它的追踪队列、冷却与完成记录。</summary>
    public bool DeleteEggMark(string regionKey, string id)
    {
        if (!_eggMarks.TryGetValue(regionKey, out var list) || list.RemoveAll(m => m.Id == id) == 0) return false;
        if (list.Count == 0) _eggMarks.Remove(regionKey);
        if (_tracked.TryGetValue(regionKey, out var tracked) && tracked.Remove(id) && tracked.Count == 0)
            _tracked.Remove(regionKey);
        ClearTrackingState(regionKey, id);
        if (_completed.TryGetValue(regionKey, out var done) && done.Remove(id) && done.Count == 0)
            _completed.Remove(regionKey);
        EggMarksRevision++;
        Save();
        return true;
    }

    private static bool TryEggNumber(string name, out int number)
    {
        number = 0;
        const string prefix = "奇波蛋 ";
        return name.StartsWith(prefix, StringComparison.Ordinal)
            && int.TryParse(name[prefix.Length..], out number);
    }
}
