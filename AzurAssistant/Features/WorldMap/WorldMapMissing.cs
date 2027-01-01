using AzurAssistant.Platform;

namespace AzurAssistant.Features.WorldMap;

/// <summary>
/// 一键追踪结果：写入了多少个刷新点、覆盖多少种奇波、各区域点数；
/// SharedPointSpecies = 没有单独刷新点、改用多奇波共用点位追踪的物种；
/// MissingSpecies = 地图点位数据里没有「可捕捉奇波」点位的物种。
/// </summary>
public sealed record WorldMapMissingResult(
    int TotalPoints,
    int SpeciesMatched,
    IReadOnlyDictionary<string, int> RegionPoints,
    IReadOnlyList<string> MissingSpecies,
    IReadOnlyList<string> SharedPointSpecies);

/// <summary>
/// 把图志未完成奇波的刷新点写入地图追踪队列（一键追踪）：每张地图每种奇波只留 1 个点，
/// 优先单独刷新点；没有单独刷新点的才用多奇波共用点位；剧情专用刷新点不选。并打开「只看追踪」与「追踪单个」。
/// </summary>
public static class WorldMapMissing
{
    /// <summary>原始数据里带 capture 字段、确实能抓到的分类；「普通生物」只有站位数据，不参与。</summary>
    public static readonly string[] CatchableCategories = ["可捕捉奇波", "奇波候选出生位置"];

    private static readonly char[] Separators = ['、', '，', ',', '／', '/'];

    private static string Normalize(string name) => NativeMethods.SimplifyChinese(name).Trim();

    private static List<string> SplitNames(WorldMapPoi poi) =>
        poi.Name.Split(Separators, StringSplitOptions.RemoveEmptyEntries)
            .Select(Normalize).Where(n => n.Length > 0).Distinct(StringComparer.Ordinal).ToList();

    public static WorldMapMissingResult TrackAll(WorldMapStateStore store, IEnumerable<string> incompleteNames)
    {
        var wanted = new HashSet<string>(
            incompleteNames.Select(Normalize).Where(n => n.Length > 0), StringComparer.Ordinal);
        var matchedSpecies = new HashSet<string>(StringComparer.Ordinal);
        var sharedMatched = new HashSet<string>(StringComparer.Ordinal);

        // 第一轮：每张地图只用「名字里只有一种奇波」的常驻刷新点，每张地图每种只留第一个。
        // raw.isstory=1 的剧情专用刷新点（如夏露露村里的拉加野猪）不是常驻野生点，不选。
        var pickedByRegion = new Dictionary<string, List<(string Id, List<string> Names, int Order)>>(StringComparer.Ordinal);
        var sharedByRegion = new Dictionary<string, List<(string Id, List<string> Names, int Order)>>(StringComparer.Ordinal);
        var loadedByRegion = new Dictionary<string, List<WorldMapPoi>>(StringComparer.Ordinal);
        foreach (var region in WorldMapRegion.All)
        {
            List<WorldMapPoi> pois;
            try { pois = WorldMapPoiLoader.Load(region).ToList(); }
            catch { pois = []; }
            loadedByRegion[region.Key] = pois;

            var singles = new List<(string Id, string Name, int Order)>();
            var shared = new List<(string Id, List<string> Names, int Order)>();
            var order = 0;
            foreach (var poi in pois)
            {
                if (!CatchableCategories.Contains(poi.CategoryLabel) || poi.Story) continue;
                order++;
                var allNames = SplitNames(poi);
                if (allNames.Count == 0) continue;
                if (allNames.Count == 1)
                {
                    if (wanted.Contains(allNames[0])) singles.Add((poi.Id, allNames[0], order));
                }
                else if (allNames.Any(wanted.Contains))
                {
                    // 多奇波共用点位（「A、B」）：先记下，只有实在没有单独刷新点的奇波才用得上
                    shared.Add((poi.Id, allNames, order));
                }
            }

            var picked = new List<(string Id, List<string> Names, int Order)>();
            var remaining = new HashSet<string>(singles.Select(s => s.Name), StringComparer.Ordinal);
            foreach (var s in singles)
            {
                if (!remaining.Remove(s.Name)) continue; // 该物种在本图已选过代表点位
                picked.Add((s.Id, [s.Name], s.Order));
                matchedSpecies.Add(s.Name);
            }
            pickedByRegion[region.Key] = picked;
            sharedByRegion[region.Key] = shared;
        }

        // 第二轮：第一轮没覆盖到的奇波（没有单独刷新点），按地图从多奇波共用点位里补选。
        // 贪心：每次选能覆盖最多未覆盖奇波、且名字总数最少的共用点（如「风灵偶、岚灵偶」优先于「风灵偶、风灵仔、岚灵偶」）。
        var stillMissing = new HashSet<string>(wanted.Where(n => !matchedSpecies.Contains(n)), StringComparer.Ordinal);
        foreach (var region in WorldMapRegion.All)
        {
            var shared = sharedByRegion[region.Key];
            var picked = pickedByRegion[region.Key];
            var need = new HashSet<string>(stillMissing, StringComparer.Ordinal);
            var used = new bool[shared.Count];
            while (need.Count > 0)
            {
                var best = -1;
                var bestFresh = 0;
                var bestTotal = int.MaxValue;
                for (var i = 0; i < shared.Count; i++)
                {
                    if (used[i]) continue;
                    var fresh = shared[i].Names.Count(need.Contains);
                    if (fresh == 0) continue;
                    var totalNames = shared[i].Names.Count;
                    if (fresh > bestFresh || (fresh == bestFresh && totalNames < bestTotal))
                    {
                        best = i;
                        bestFresh = fresh;
                        bestTotal = totalNames;
                    }
                }
                if (best < 0) break;
                used[best] = true;
                picked.Add(shared[best]);
                foreach (var name in shared[best].Names)
                {
                    if (!need.Remove(name)) continue;
                    matchedSpecies.Add(name);
                    sharedMatched.Add(name);
                    stillMissing.Remove(name);
                }
            }
        }

        // 写入追踪队列并打开可捕捉图层
        var perRegion = new Dictionary<string, int>(StringComparer.Ordinal);
        var total = 0;
        foreach (var region in WorldMapRegion.All)
        {
            var picked = pickedByRegion[region.Key];
            var ids = picked.OrderBy(p => p.Order).Select(p => p.Id).ToList();
            store.SetTracked(region.Key, ids);
            perRegion[region.Key] = ids.Count;
            total += ids.Count;

            // 打开「可捕捉奇波 / 奇波候选出生位置」图层，保证追踪目标在地图与悬浮小地图上可见。
            var pois = loadedByRegion[region.Key];
            var labels = new HashSet<string>(store.Layers(region.Key) ?? DefaultLabels(pois), StringComparer.Ordinal);
            foreach (var label in CatchableCategories)
                if (pois.Any(p => p.CategoryLabel == label)) labels.Add(label);
            store.SetLayers(region.Key, labels);
        }

        store.SetTrackOnly(true);
        store.SetTrackSingle(true);
        var sharedOnly = sharedMatched.OrderBy(n => n, StringComparer.Ordinal).ToList();
        var missing = wanted.Where(n => !matchedSpecies.Contains(n)).OrderBy(n => n, StringComparer.Ordinal).ToList();
        return new WorldMapMissingResult(total, matchedSpecies.Count, perRegion, missing, sharedOnly);
    }

    /// <summary>
    /// 战斗进度同步：把地图追踪队列里「奇波已刷满」的可捕捉点位清掉（连同冷却记录），
    /// 刷完后不再把玩家指向已完成的奇波。返回移除的点位数。
    /// </summary>
    public static int PruneCompleted(WorldMapStateStore store, IEnumerable<string> completedNames)
    {
        var done = new HashSet<string>(
            completedNames.Select(Normalize).Where(n => n.Length > 0), StringComparer.Ordinal);
        if (done.Count == 0) return 0;
        var removed = 0;
        foreach (var region in WorldMapRegion.All)
        {
            var tracked = store.Tracked(region.Key);
            if (tracked.Count == 0) continue;
            List<WorldMapPoi> pois;
            try { pois = WorldMapPoiLoader.Load(region).ToList(); }
            catch { continue; }
            var byId = new Dictionary<string, WorldMapPoi>(StringComparer.Ordinal);
            foreach (var poi in pois) byId[poi.Id] = poi;
            var keep = new List<string>(tracked.Count);
            var changed = false;
            foreach (var id in tracked)
            {
                if (byId.TryGetValue(id, out var poi) && CatchableCategories.Contains(poi.CategoryLabel) && IsFullyCompleted(poi, done))
                {
                    changed = true;
                    removed++;
                    continue;
                }
                keep.Add(id);
            }
            if (changed) store.SetTracked(region.Key, keep);
        }
        return removed;
    }

    /// <summary>点位名字列出的奇波全都已完成才算可移除；「A、B」这种共用点位只要还有一个没完成就保留。</summary>
    private static bool IsFullyCompleted(WorldMapPoi poi, HashSet<string> done)
    {
        var names = poi.Name.Split(Separators, StringSplitOptions.RemoveEmptyEntries)
            .Select(Normalize).Where(n => n.Length > 0).ToList();
        return names.Count > 0 && names.All(done.Contains);
    }

    private static HashSet<string> DefaultLabels(List<WorldMapPoi> pois)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var label in pois.Select(p => p.CategoryLabel).Distinct(StringComparer.Ordinal))
            if (WorldMapPoiLoader.CategoryOf(label).DefaultVisible) set.Add(label);
        return set;
    }
}
