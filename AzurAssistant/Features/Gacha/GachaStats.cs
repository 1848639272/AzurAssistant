namespace AzurAssistant.Features.Gacha;

public sealed class GachaFive
{
    public string Name { get; init; } = "";
    public string Time { get; init; } = "";
    public string Pool { get; init; } = "";
    public string Type { get; init; } = "";
    public string Classification { get; init; } = "standard";
    public int? Pity { get; init; }
    public bool PityVerified { get; init; }
    public int Index { get; init; }
    public int Pos { get; init; }
    public bool Limited { get; init; }
    public bool Off { get; init; }
    public Dictionary<string, int> FourCharacters { get; init; } = [];
}

public sealed class GachaPoolStats
{
    public string Name { get; init; } = "";
    public int Pulls { get; set; }
    public int Five { get; set; }
    public int Four { get; set; }
    public int Unknown { get; set; }
    public double AvgPity { get; set; }
    public bool SequenceVerified { get; set; }
    public int? CurrentPity { get; set; }
    public Dictionary<string, int> CurrentFourCharacters { get; set; } = [];
    public double Rate { get; set; }
}

public sealed class GachaDay
{
    public DateOnly Date { get; init; }
    public int Pulls { get; set; }
    public int Five { get; set; }
    public string IsoDate => Date.ToString("yyyy-MM-dd");
}

public sealed class GachaBannerStats
{
    public bool Judged { get; init; }
    public int Up { get; init; }
    public int Off { get; init; }
    public int Limited { get; init; }
    public int Standard { get; init; }
    public int Unknown { get; init; }
    public double UpRate { get; init; }
}

public sealed class GachaTotals
{
    public int Pulls { get; init; }
    public int Five { get; init; }
    public int Four { get; init; }
    public int Three { get; init; }
    public int Unknown { get; init; }
    public double AvgPity { get; init; }
    public int AvgPitySamples { get; init; }
    public double FiveRate { get; init; }
    public int MaxPity { get; init; }
    public string Grade { get; init; } = "";
    public string GradeColor { get; init; } = "#8fd6ff";
}

public sealed class GachaInsights
{
    public int? Fastest { get; init; }
    public int? Longest { get; init; }
    public double? FourInterval { get; init; }
    public int CloseGolds { get; init; }
    public IReadOnlyList<(string Name, int Count)> CommonFour { get; init; } = [];
    public IReadOnlyList<GachaDay> Activity { get; init; } = [];
}

/// <summary>与 AP-Url report.build_stats 同口径的统计结果（原生分析页与数据统计共用）。</summary>
public sealed class GachaStats
{
    public bool Empty { get; init; }
    public string Uid { get; init; } = "";
    public string ExportedAt { get; init; } = "";
    public GachaBannerStats Banner { get; init; } = new();
    public GachaTotals Totals { get; init; } = new();
    public IReadOnlyList<GachaPoolStats> Pools { get; init; } = [];
    public IReadOnlyList<string> UnverifiedPools { get; init; } = [];
    public IReadOnlyList<GachaFive> Fives { get; init; } = [];
    public string First { get; init; } = "";
    public string Last { get; init; } = "";
    public IReadOnlyList<GachaFive> Bars { get; init; } = [];
    public GachaInsights Insights { get; init; } = new();

    /// <summary>每金抽数 → 评级；与 AP-Url 的分级阈值、配色一致（仅反映已导入记录的出金间隔）。</summary>
    public static (string Name, string Color) Grade(double avgPity) => avgPity switch
    {
        <= 45 => ("欧皇临世", "#ffd479"),
        <= 52 => ("欧气十足", "#ffc255"),
        <= 58 => ("运势平稳", "#8fd6ff"),
        <= 66 => ("略有非气", "#b9a7ff"),
        _ => ("非酋本色", "#ff8f8f"),
    };
}

public static class GachaReport
{
    public static GachaStats Build(GachaArchive doc, GachaPolicy? policy = null, bool scanPreview = false)
    {
        ArgumentNullException.ThrowIfNull(doc);
        var records = doc.Records ?? [];
        if (records.Count == 0)
            return new GachaStats { Empty = true, Uid = doc.Uid, ExportedAt = doc.ExportedAt };

        // 旧 → 新。十连可跨页且时间完全相同：先比较页，再比较行，最后保留存储次序（与 AP-Url 相同）。
        var ordered = records.Select((record, index) => (record, index))
            .OrderBy(item => item.record.Time, StringComparer.Ordinal)
            .ThenByDescending(item => item.record.Page)
            .ThenByDescending(item => item.record.Row)
            .ThenByDescending(item => item.index)
            .Select(item => item.record).ToList();

        var grouped = new Dictionary<string, List<GachaRecord>>(StringComparer.Ordinal);
        var groupOrder = new List<string>();
        foreach (var record in ordered)
        {
            var category = string.IsNullOrEmpty(record.PoolCategory) ? "未知" : record.PoolCategory;
            if (!grouped.TryGetValue(category, out var group))
            {
                grouped[category] = group = [];
                groupOrder.Add(category);
            }
            group.Add(record);
        }

        var scanStatus = doc.ScanResults;
        var preview = scanPreview || doc.ScanPreview;
        var verified = new Dictionary<string, bool>(StringComparer.Ordinal);
        var numbered = new Dictionary<string, bool>(StringComparer.Ordinal);
        var lastGoldIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var category in groupOrder)
        {
            var group = grouped[category];
            var indices = group.Select(r => r.DrawIndex).OrderBy(i => i).ToList();
            var sequenced = indices.Count > 0 && indices[0] > 0
                && indices.SequenceEqual(Enumerable.Range(indices[0], indices.Count));
            verified[category] = sequenced || !group.Any(r => r.Source == "ocr");
            numbered[category] = sequenced;
            if (!sequenced) continue;
            group.Sort((a, b) => a.DrawIndex.CompareTo(b.DrawIndex));
            lastGoldIndex[category] = group[0].DrawIndex - 1;
        }
        // 各池内部以抽卡序号排序；跨池仍按时间合并（稳定排序保留同时间的池内次序）。
        var merged = groupOrder.SelectMany(category => grouped[category])
            .OrderBy(r => r.Time, StringComparer.Ordinal).ToList();

        var counters = new Dictionary<string, int>(StringComparer.Ordinal);
        var pools = new Dictionary<string, GachaPoolStats>(StringComparer.Ordinal);
        var poolOrder = new List<string>();
        var fourCounts = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
        var unknownSinceGold = new HashSet<string>(StringComparer.Ordinal);
        var firstGoldSeen = new HashSet<string>(StringComparer.Ordinal);
        var fives = new List<GachaFive>();

        foreach (var record in merged)
        {
            var pool = string.IsNullOrEmpty(record.PoolCategory) ? "未知" : record.PoolCategory;
            if (!pools.TryGetValue(pool, out var stats))
            {
                pools[pool] = stats = new GachaPoolStats { Name = pool };
                poolOrder.Add(pool);
            }
            stats.Pulls++;
            counters[pool] = counters.GetValueOrDefault(pool) + 1;
            if (!record.KnownRarity)
            {
                stats.Unknown++;
                unknownSinceGold.Add(pool);
                continue;
            }
            if (record.Stars == 5)
            {
                stats.Five++;
                int? pity = verified[pool] ? counters[pool] : null;
                if (numbered[pool])
                {
                    pity = record.DrawIndex - lastGoldIndex[pool];
                    lastGoldIndex[pool] = record.DrawIndex;
                }
                if (unknownSinceGold.Contains(pool)) pity = null;
                // 扫描视图里历史起点不明或不完整的池，第一个五星之前还有多少抽不确定。
                if (!firstGoldSeen.Contains(pool) && scanStatus is not null && scanStatus.TryGetValue(pool, out var status)
                    && status.View == "scan" && (!status.Complete || !status.HistoryStartKnown))
                    pity = null;
                firstGoldSeen.Add(pool);
                unknownSinceGold.Remove(pool);
                var (classification, hit, isOff) = GachaPolicy.Classify(record.Name, pool, record.PoolName, record.Time, policy);
                fives.Add(new GachaFive
                {
                    Name = record.Name,
                    Time = record.Time,
                    Pool = pool,
                    Type = record.Type,
                    Pity = pity,
                    PityVerified = verified[pool] && pity is not null,
                    Index = fives.Count + 1,
                    Pos = stats.Pulls,
                    Limited = hit,
                    Off = isOff,
                    Classification = classification,
                    FourCharacters = fourCounts.TryGetValue(pool, out var seen) ? new Dictionary<string, int>(seen) : [],
                });
                counters[pool] = 0;
                fourCounts[pool] = [];
            }
            else if (record.Stars == 4)
            {
                stats.Four++;
                if (record.Type == "角色")
                {
                    if (!fourCounts.TryGetValue(pool, out var counts))
                        fourCounts[pool] = counts = new Dictionary<string, int>(StringComparer.Ordinal);
                    counts[record.Name] = counts.GetValueOrDefault(record.Name) + 1;
                }
            }
        }

        var pulls = merged.Count;
        var fiveCount = fives.Count;
        var starsCount = new Dictionary<int, int> { [3] = 0, [4] = 0, [5] = 0 };
        foreach (var record in merged)
            if (record.KnownRarity && starsCount.ContainsKey(record.Stars)) starsCount[record.Stars]++;

        var averageFives = fives.Where(f => f.Pool != "新手观测" && f.Pity is not null).ToList();
        var avg = averageFives.Count > 0 ? averageFives.Average(f => f.Pity!.Value) : 0.0;
        var averagePending = fives.Any(f => f.Pool != "新手观测" && f.Pity is null);
        if (averagePending && !preview) avg = 0.0;

        string gradeName;
        string gradeColor;
        if (averageFives.Count > 0)
            (gradeName, gradeColor) = GachaStats.Grade(avg);
        else
        {
            gradeName = verified.Values.Any(v => !v) ? "待完整校准" : "数据太少";
            gradeColor = "#8fd6ff";
        }
        if (averagePending)
        {
            gradeName = "待完整校准";
            gradeColor = "#8fd6ff";
        }
        var unknownCount = poolOrder.Sum(p => pools[p].Unknown);
        if (preview && (unknownCount > 0 || averagePending))
        {
            gradeName = "部分字段待识别";
            gradeColor = "#8fd6ff";
        }

        var up = fives.Count(f => f.Limited);
        var off = fives.Count(f => f.Off);
        var judged = up + off;

        foreach (var name in poolOrder)
        {
            var pool = pools[name];
            var completed = fives.Where(f => f.Pool == name && f.Pity is not null).Select(f => f.Pity!.Value).ToList();
            pool.AvgPity = completed.Count > 0 ? GachaRound.Round(completed.Average(), 1) : 0.0;
            pool.SequenceVerified = verified[name];
            pool.CurrentPity = verified[name] ? counters[name] : null;
            if (numbered[name]) pool.CurrentPity = grouped[name][^1].DrawIndex - lastGoldIndex[name];
            if (unknownSinceGold.Contains(name)) pool.CurrentPity = null;
            pool.CurrentFourCharacters = fourCounts.TryGetValue(name, out var four) ? new Dictionary<string, int>(four) : [];
            pool.Rate = pool.Pulls > 0 ? GachaRound.Round(pool.Five / (double)pool.Pulls * 100, 1) : 0.0;
        }

        var commonFour = new List<(string Name, int Count)>();
        var commonIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var record in merged)
        {
            if (!record.KnownRarity || record.Stars != 4 || record.Type != "角色") continue;
            var name = record.Name;
            if (commonIndex.TryGetValue(name, out var position))
                commonFour[position] = (name, commonFour[position].Count + 1);
            else
            {
                commonIndex[name] = commonFour.Count;
                commonFour.Add((name, 1));
            }
        }
        commonFour = commonFour.OrderByDescending(pair => pair.Count).ToList();

        var byDay = new SortedDictionary<DateOnly, GachaDay>();
        foreach (var record in merged)
        {
            if (record.ParsedTime is not { } time) continue;
            var day = DateOnly.FromDateTime(time);
            if (!byDay.TryGetValue(day, out var cell))
                byDay[day] = cell = new GachaDay { Date = day };
            cell.Pulls++;
            if (record.KnownRarity && record.Stars == 5) cell.Five++;
        }
        var activity = new List<GachaDay>();
        if (byDay.Count > 0)
        {
            var end = byDay.Keys.Max();
            var start = byDay.Keys.Min();
            var floor = end.AddDays(-179);
            if (floor > start) start = floor;
            for (var day = start; day <= end; day = day.AddDays(1))
                activity.Add(byDay.TryGetValue(day, out var cell) ? cell : new GachaDay { Date = day });
        }

        var seenPool = new HashSet<string>(StringComparer.Ordinal);
        var closeGolds = 0;
        foreach (var five in fives)
        {
            if (seenPool.Contains(five.Pool) && five.Pity is not null && five.Pity <= 10) closeGolds++;
            seenPool.Add(five.Pool);
        }
        var intervalsPending = unknownCount > 0 || fives.Any(f => f.Pity is null);

        var totals = new GachaTotals
        {
            Pulls = pulls,
            Five = fiveCount,
            Four = starsCount[4],
            Three = starsCount[3],
            Unknown = unknownCount,
            AvgPity = GachaRound.Round(avg, 1),
            AvgPitySamples = averageFives.Count,
            FiveRate = pulls > 0 ? GachaRound.Round(fiveCount / (double)pulls * 100, 2) : 0.0,
            MaxPity = intervalsPending ? 0 : fives.Where(f => f.Pity is not null).Select(f => f.Pity!.Value).DefaultIfEmpty(0).Max(),
            Grade = gradeName,
            GradeColor = gradeColor,
        };

        int? fastest = null, longest = null;
        if (!intervalsPending && fives.Count > 0)
        {
            fastest = fives.Min(f => f.Pity!.Value);
            longest = fives.Max(f => f.Pity!.Value);
        }

        return new GachaStats
        {
            Empty = false,
            Uid = doc.Uid,
            ExportedAt = doc.ExportedAt,
            Banner = new GachaBannerStats
            {
                Judged = judged > 0,
                Up = up,
                Off = off,
                Limited = fives.Count(f => f.Classification == "limited"),
                Standard = fives.Count(f => f.Classification == "standard"),
                Unknown = fives.Count(f => f.Classification == "unknown"),
                UpRate = judged > 0 ? GachaRound.Round(up / (double)judged * 100, 1) : 0.0,
            },
            Totals = totals,
            Pools = poolOrder.Select(name => pools[name]).ToList(),
            UnverifiedPools = pooledVerifiedOrder(groupOrder, verified),
            Fives = fives,
            First = ordered[0].Time,
            Last = ordered[^1].Time,
            Bars = fives.Where(f => f.Pity is not null).ToList(),
            Insights = new GachaInsights
            {
                Fastest = fastest,
                Longest = longest,
                FourInterval = starsCount[4] > 0 ? GachaRound.Round(pulls / (double)starsCount[4], 1) : null,
                CloseGolds = closeGolds,
                CommonFour = commonFour,
                Activity = activity,
            },
        };
    }

    private static List<string> pooledVerifiedOrder(IReadOnlyList<string> order, Dictionary<string, bool> verified) =>
        order.Where(name => !verified[name]).ToList();
}
