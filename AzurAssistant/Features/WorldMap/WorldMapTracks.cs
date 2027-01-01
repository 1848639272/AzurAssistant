using System.Globalization;

namespace AzurAssistant.Features.WorldMap;

/// <summary>当前正在指向的追踪目标：点位的队列序号（决定箭头颜色）与直线距离（未定位/无比例尺时为 null）。</summary>
public sealed record WorldMapTrackView(WorldMapPoi Poi, int Order, double? DistanceMeters);

/// <summary>追踪目标的轮转规则：当前地图一次只指最近的一个；扫图个体到达只移出自身；「追踪单个」到达移出队列并清掉别图同种点位；其余仅可捕捉奇波到达冷却 11 分钟，非可捕捉点到达移出自身。</summary>
public static class WorldMapTracks
{
    /// <summary>当前 Unix 秒（冷却时间跨启动持久化，必须用墙上时钟）。</summary>
    public static double Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    /// <summary>与图志和扫图匹配共用可捕捉分类；蛋、采集物等点位不参与冷却。</summary>
    public static bool UsesCooldown(WorldMapPoi poi) =>
        WorldMapMissing.CatchableCategories.Contains(poi.CategoryLabel);

    public static bool IsCooling(IReadOnlyDictionary<string, double> cooldowns, WorldMapPoi poi, double now) =>
        UsesCooldown(poi) && cooldowns.TryGetValue(poi.Id, out var until) && until > now;

    // APbetterMap 原值 240；这里放大到 600，便于一次性把整批未完成图志奇波的单独刷新点全部收进队列。
    public const int Limit = WorldMapStateStore.TrackLimit;
    public const double ArriveMeters = 12;
    public const double CooldownSeconds = 11 * 60;
    public const string ExcludedCategory = "地区首领";
    public const string ActiveColor = "#F2C46D";

    public static bool IsTrackable(WorldMapPoi? poi) =>
        poi is not null && poi.CategoryLabel != ExcludedCategory;

    /// <summary>追踪模式按点位 ID 显示，不受普通图层开关限制；隐藏已完成和单个目标优先。</summary>
    public static List<WorldMapPoi> VisiblePois(IReadOnlyList<WorldMapPoi> points, WorldMapStateStore store,
        string regionKey, IReadOnlySet<string> enabledLabels, string? activeId)
    {
        var single = store.TrackSingle;
        var tracked = single || store.TrackOnly ? store.Tracked(regionKey).ToHashSet(StringComparer.Ordinal) : null;
        var hidden = store.HideDone ? store.Completed(regionKey) : null;
        var arrived = store.TrackArrived(regionKey);
        bool FinishedScan(WorldMapPoi p)
        {
            var kibo = WorldMapMarkerPoi.IsKiboMark(p.Id);
            if (!kibo && !WorldMapEggMarkPoi.IsEggMark(p.Id)) return false;
            if (store.IsTracked(regionKey, p.Id)) return false;
            return arrived.Contains(p.Id) || kibo && store.KiboCaptureFor(regionKey, p.Id) is not null;
        }
        return points.Where(p => !FinishedScan(p) && hidden?.Contains(p.Id) != true && (tracked is null
            ? enabledLabels.Contains(p.CategoryLabel)
            : IsTrackable(p) && tracked.Contains(p.Id) && (!single || p.Id == activeId))).ToList();
    }

    public static string FormatCountdown(double seconds)
    {
        var total = (int)Math.Max(0, seconds);
        if (total <= 0) return "";
        var hours = total / 3600;
        var minutes = total % 3600 / 60;
        var secs = total % 60;
        return hours > 0
            ? $"{hours}:{minutes:00}:{secs:00}"
            : $"{minutes}:{secs:00}";
    }

    public static string ShortName(WorldMapPoi poi, int limit = 6) =>
        poi.Name.Length <= limit ? poi.Name : poi.Name[..(limit - 1)] + "…";

    /// <summary>箭头/徽标旁的文字：名字太长截断；距离未知时只写名字。</summary>
    public static string TrackLabel(WorldMapPoi poi, double? meters) =>
        meters is { } d ? $"{ShortName(poi)} {d:0}米" : ShortName(poi);

    /// <summary>已到达（冷却中）留在原地的标记文字：「✓ 铁球蜥 8:02」。</summary>
    public static string ArriveLabel(WorldMapPoi poi, double remain)
    {
        var countdown = FormatCountdown(remain);
        return "✓ " + ShortName(poi) + (countdown.Length > 0 ? " " + countdown : "");
    }

    /// <summary>按队列顺序查表：id → (点位, 队列序号)，跳过已不存在和不该追踪的分类。</summary>
    public static List<(WorldMapPoi Poi, int Order)> Resolve(
        IReadOnlyList<string> trackedIds, IReadOnlyList<WorldMapPoi> points)
    {
        var result = new List<(WorldMapPoi, int)>();
        if (trackedIds.Count == 0 || points.Count == 0) return result;
        var table = new Dictionary<string, WorldMapPoi>(StringComparer.Ordinal);
        foreach (var point in points) table[point.Id] = point;
        for (var order = 0; order < trackedIds.Count; order++)
            if (table.TryGetValue(trackedIds[order], out var point) && IsTrackable(point))
                result.Add((point, order));
        return result;
    }

    /// <summary>
    /// 当前该指向的目标：队列里冷却已过、离玩家最近的那一个；距离量不出（未定位）时排在有距离的后面，同距按加入顺序。
    /// </summary>
    public static WorldMapTrackView? PickActive(
        IReadOnlyList<string> trackedIds, IReadOnlyList<WorldMapPoi> points,
        (double X, double Y)? player, WorldMapRegion region,
        IReadOnlyDictionary<string, double> cooldowns, double now)
    {
        WorldMapTrackView? best = null;
        var bestKey = (NoDistance: true, Distance: double.MaxValue, Order: int.MaxValue);
        var meters = region.MetersPerPixel;
        foreach (var (poi, order) in Resolve(trackedIds, points))
        {
            if (IsCooling(cooldowns, poi, now)) continue;
            double? distance = player is { } p
                ? Math.Sqrt((poi.X - p.X) * (poi.X - p.X) + (poi.Y - p.Y) * (poi.Y - p.Y)) * meters
                : null;
            var key = (distance is null, distance ?? 0.0, order);
            if (best is null || key.CompareTo(bestKey) < 0)
            {
                best = new WorldMapTrackView(poi, order, distance);
                bestKey = key;
            }
        }
        return best;
    }

    /// <summary>
    /// 走进到达半径（12 米）判定到达：
    /// 扫图个体优先只移出自身，不冷却、不清理别图同种点位；
    /// 「追踪单个」开启时把当前目标直接从追踪队列移除（逐个清列表，换下一个），并把别的地图上追踪的同一只奇波点位一并移出；
    /// 关闭时仅可捕捉奇波的当前点进入 11 分钟冷却，各点互不影响；其它类别只移出当前点。
    /// </summary>
    public static bool CheckArrival(
        WorldMapStateStore store, WorldMapRegion region, (double X, double Y)? player,
        IReadOnlyList<WorldMapPoi> points, double now, out WorldMapPoi? arrived)
    {
        arrived = null;
        if (player is null) return false;
        var active = PickActive(store.Tracked(region.Key), points, player, region,
            store.TrackCooldowns(region.Key), now);
        if (active is null || active.DistanceMeters is not { } distance || distance > ArriveMeters) return false;
        if (store.IsIndividualTracked(region.Key, active.Poi.Id))
        {
            store.RemoveTracked(region.Key, active.Poi.Id);
        }
        else if (store.TrackSingle)
        {
            store.RemoveTracked(region.Key, active.Poi.Id);
            var species = new HashSet<string>(SplitSpecies(active.Poi.Name), StringComparer.Ordinal);
            if (species.Count > 0) RemoveTrackedSameSpecies(store, region, species);
        }
        else if (UsesCooldown(active.Poi))
        {
            store.SetTrackCooldown(region.Key, active.Poi.Id, now + CooldownSeconds);
        }
        else
        {
            store.RemoveTracked(region.Key, active.Poi.Id);
        }
        store.MarkTrackArrived(region.Key, active.Poi.Id);
        arrived = active.Poi;
        return true;
    }

    private static readonly char[] NameSeparators = ['、', '，', ',', '／', '/'];

    private static List<string> SplitSpecies(string name) =>
        name.Split(NameSeparators, StringSplitOptions.RemoveEmptyEntries)
            .Select(n => AzurAssistant.Platform.NativeMethods.SimplifyChinese(n).Trim())
            .Where(n => n.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// 手动移出追踪时同步别的地图：开着「追踪单个」时，把别的地图上追踪的同一只奇波一并移出队列
    /// （与到达后的清理一致，避免换图后再被指回同种点位）。新加入追踪不调用这里。返回别图移除的点位数。
    /// </summary>
    public static int RemoveSameSpeciesOtherRegions(
        WorldMapStateStore store, WorldMapRegion region, IEnumerable<WorldMapPoi> pois)
    {
        if (!store.TrackSingle) return 0;
        var species = new HashSet<string>(StringComparer.Ordinal);
        foreach (var poi in pois)
            foreach (var name in SplitSpecies(poi.Name)) species.Add(name);
        if (species.Count == 0) return 0;
        return RemoveTrackedSameSpecies(store, region, species);
    }

    private static bool MatchesSpecies(WorldMapPoi poi, HashSet<string> species)
    {
        var names = SplitSpecies(poi.Name);
        return names.Count > 0 && names.All(species.Contains);
    }

    /// <summary>从别的地图的追踪队列里移出同种奇波点位；返回移除个数。</summary>
    private static int RemoveTrackedSameSpecies(WorldMapStateStore store, WorldMapRegion region, HashSet<string> species)
    {
        var removed = 0;
        foreach (var other in WorldMapRegion.All)
        {
            if (other.Key == region.Key) continue;
            var tracked = store.Tracked(other.Key);
            if (tracked.Count == 0) continue;
            List<WorldMapPoi> pois;
            try { pois = WorldMapPoiLoader.Load(other).ToList(); }
            catch { continue; }
            var byId = new Dictionary<string, WorldMapPoi>(StringComparer.Ordinal);
            foreach (var poi in pois) byId[poi.Id] = poi;
            var keep = new List<string>(tracked.Count);
            var matched = 0;
            foreach (var id in tracked)
            {
                if (byId.TryGetValue(id, out var poi) && MatchesSpecies(poi, species)) { matched++; continue; }
                keep.Add(id);
            }
            if (matched == 0) continue;
            store.SetTracked(other.Key, keep);
            removed += matched;
        }
        return removed;
    }

    /// <summary>队列里已到达、正在冷却的目标（冷却时间长的排前面），地图上原地留勾和倒计时。</summary>
    public static List<(WorldMapPoi Poi, double Remain)> Arrived(
        IReadOnlyList<string> trackedIds, IReadOnlyList<WorldMapPoi> points,
        IReadOnlyDictionary<string, double> cooldowns, double now)
    {
        var result = new List<(WorldMapPoi Poi, double Remain)>();
        if (cooldowns.Count == 0) return result;
        foreach (var (poi, _) in Resolve(trackedIds, points))
            if (IsCooling(cooldowns, poi, now))
                result.Add((poi, cooldowns[poi.Id] - now));
        result.Sort((a, b) => b.Remain.CompareTo(a.Remain));
        return result;
    }
}
