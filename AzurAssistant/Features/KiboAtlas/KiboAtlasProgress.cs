using AzurAssistant.Features.KiboFarm;

namespace AzurAssistant.Features.KiboAtlas;

/// <summary>图志进度摘要：结合速刷历史后的未完成奇波统计（与速刷的「图鉴过滤模式」同一口径）。</summary>
public sealed record KiboAtlasProgressSummary(
    int TotalCount,
    int UnlockedCount,
    int IncompleteSpecies,
    int CompleteSpecies,
    int RemainingCasts,
    IReadOnlyList<string> IncompleteNames,
    IReadOnlyList<string> CompleteNames,
    DateTimeOffset? HistoryUpdatedAt = null,
    int UnknownSpecies = 0);

public static class KiboAtlasProgress
{
    /// <summary>按图志 + 速刷历史统计未完成奇波：同名多形态取最大剩余，剩余为 0 才算完成，进度不明按未完成算。</summary>
    public static KiboAtlasProgressSummary Summarize(KiboAtlasSnapshot snapshot, KiboFarmHistoryStore historyStore)
    {
        var filter = new KiboFarmAtlasFilter(snapshot, historyStore);
        // 速刷历史每次写完一轮都会刷新修改时间；带上它的更新时间，界面能直接看出进度是随战斗实时同步的。
        var historyUpdatedAt = historyStore.Load() is { AtlasScannedAt: { } histAt } hist && histAt >= snapshot.ScannedAt
            ? hist.UpdatedAt
            : (DateTimeOffset?)null;
        var remainingByName = new Dictionary<string, int?>(StringComparer.Ordinal);
        foreach (var entry in snapshot.Entries)
        {
            if (!entry.Unlocked || string.IsNullOrWhiteSpace(entry.Name)) continue;
            var name = filter.ResolveName(entry.Name);
            var remaining = filter.GetRemainingCasts(entry.Name);
            if (!remainingByName.TryGetValue(name, out var current))
                remainingByName[name] = remaining;
            else if (current == 0)
                remainingByName[name] = remaining;
            else if (remaining is null)
                remainingByName[name] = null;
            else if (current is not null && remaining > current)
                remainingByName[name] = remaining;
        }

        var incomplete = new List<string>();
        var completeNames = new List<string>();
        var remainingCasts = 0;
        var complete = 0;
        foreach (var (name, remaining) in remainingByName.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (remaining is null or > 0)
            {
                incomplete.Add(name);
                remainingCasts += remaining ?? 0;
            }
            else
            {
                complete++;
                completeNames.Add(name);
            }
        }
        return new(snapshot.TotalCount, snapshot.UnlockedCount, incomplete.Count, complete, remainingCasts, incomplete, completeNames,
            historyUpdatedAt, remainingByName.Count(p => p.Value is null));
    }
}
