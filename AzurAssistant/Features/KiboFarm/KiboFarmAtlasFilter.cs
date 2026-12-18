using AzurAssistant.Features.KiboAtlas;

namespace AzurAssistant.Features.KiboFarm;

/// <summary>
/// 结合「星临图志扫描快照」与「独立速刷历史」判断奇波是否已满、计算本组所需轮次并保存最新速刷历史。
/// 当图志扫描时间晚于历史基线时自动以新图志为准清零旧增量；遇到图志中找不到的奇波时保守不跳过、不缩减轮次。
/// </summary>
public sealed class KiboFarmAtlasFilter
{
    private readonly KiboAtlasSnapshot _atlas;
    private readonly KiboFarmHistoryStore _historyStore;
    private readonly Dictionary<string, int> _addedCasts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _uniqueNames = new(StringComparer.Ordinal);

    private static string Simplified(string name) => Platform.NativeMethods.SimplifyChinese(name);

    // Use the original atlas spelling as the key. Never merge different recorded forms on conversion alone.
    private string ResolveName(string raw)
    {
        var name = raw.Trim();
        return _uniqueNames.GetValueOrDefault(Simplified(name)) ?? name;
    }

    public KiboFarmAtlasFilter(KiboAtlasSnapshot atlas, KiboFarmHistoryStore historyStore)
    {
        _atlas = atlas ?? throw new ArgumentNullException(nameof(atlas));
        _historyStore = historyStore ?? throw new ArgumentNullException(nameof(historyStore));

        foreach (var entry in atlas.Entries)
        {
            if (string.IsNullOrWhiteSpace(entry.Name)) continue;
            var original = entry.Name.Trim();
            var key = Simplified(original);
            if (!_uniqueNames.TryAdd(key, original) && _uniqueNames[key] != original)
                _uniqueNames[key] = null;
        }

        var existing = _historyStore.Load();
        if (existing is { AtlasScannedAt: { } histAt } && histAt >= _atlas.ScannedAt)
        {
            foreach (var (name, entry) in existing.Records)
            {
                var trimmed = ResolveName(name);
                if (trimmed.Length == 0 || entry.AddedCasts <= 0) continue;
                _addedCasts[trimmed] = _addedCasts.GetValueOrDefault(trimmed) + entry.AddedCasts;
            }
        }
    }

    internal string? HistoryError => _historyStore.Error;

    public int SkillMaxCount => _atlas.SkillMaxCount > 0
        ? _atlas.SkillMaxCount
        : KiboAtlasSnapshot.DefaultSkillMaxCount;

    /// <summary>
    /// 计算某奇波距离主动技上限的剩余次数。
    /// 返回 null 表示无法确认（名称为空、图志未收录、或对应图志条目缺少有效技能进度），调用方应保守不跳过。
    /// 同名对应多条已解锁图志时（例如同名的形态变体），取其中最大剩余次数，仅全部达上限才视为完成。
    /// </summary>
    public int? GetRemainingCasts(string? kiboName)
    {
        if (string.IsNullOrWhiteSpace(kiboName)) return null;
        var trimmed = ResolveName(kiboName);

        var matches = _atlas.Entries
            .Where(e => e.Unlocked && string.Equals(e.Name?.Trim(), trimmed, StringComparison.Ordinal))
            .ToArray();
        if (matches.Length == 0) return null;

        var added = _addedCasts.GetValueOrDefault(trimmed);
        var maxRemaining = 0;

        foreach (var entry in matches)
        {
            var skill = entry.SkillTask;
            if (skill is null || skill.Current < 0 || skill.Current > SkillMaxCount ||
                skill.Target <= 0 || skill.Target > SkillMaxCount || skill.Current > skill.Target) return null;
            if (skill.Completed != true && skill.Current is null) return null;

            var baseCurrent = skill.Completed == true ? SkillMaxCount : skill.Current!.Value;
            var remaining = Math.Max(0, SkillMaxCount - (baseCurrent + added));
            if (remaining > maxRemaining)
                maxRemaining = remaining;
        }

        return maxRemaining;
    }

    public bool ShouldSkip(string? kiboName, out int? remaining)
    {
        remaining = GetRemainingCasts(kiboName);
        return remaining is 0;
    }

    /// <summary>
    /// 按本组实际选出的奇波列表缩减刷取轮次：
    /// · 若存在任一无法在图志中确认剩余次数的奇波，保守返回 <paramref name="configuredRounds"/>；
    /// · 同组出现多只同名奇波时，每轮会释放多只技能，按 <c>ceil(remaining / copies)</c> 计算所需轮次；
    /// · 返回 0 表示本组所有奇波均已达上限。
    /// </summary>
    public int ComputeBatchRounds(IReadOnlyList<string?> batchNames, int configuredRounds)
    {
        if (configuredRounds <= 0 || batchNames.Count == 0) return configuredRounds;

        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var raw in batchNames)
        {
            if (string.IsNullOrWhiteSpace(raw)) return configuredRounds;
            var name = ResolveName(raw);
            counts[name] = counts.GetValueOrDefault(name) + 1;
        }

        var maxNeeded = 0;
        foreach (var (name, copies) in counts)
        {
            var remaining = GetRemainingCasts(name);
            if (remaining is null) return configuredRounds;
            var needed = (remaining.Value + copies - 1) / copies;
            if (needed > maxNeeded) maxNeeded = needed;
        }

        if (maxNeeded <= 0) return 0;
        return Math.Clamp(Math.Min(configuredRounds, maxNeeded), 1, configuredRounds);
    }

    /// <summary>先原子保存正常完成的轮次，成功后才更新本次速刷的过滤依据。</summary>
    public bool RecordBatchCompleted(IReadOnlyList<string?> batchNames, int completedRounds)
    {
        if (completedRounds <= 0) return true;

        var now = DateTimeOffset.Now;
        var existingRecords = _historyStore.Load() is { AtlasScannedAt: { } histAt } prev && histAt >= _atlas.ScannedAt
            ? prev.Records
            : null;
        if (_historyStore.Error is not null) return false;

        var updated = new Dictionary<string, KiboFarmHistoryEntry>(StringComparer.Ordinal);
        foreach (var (name, totalAdded) in _addedCasts)
        {
            var ts = existingRecords is not null && existingRecords.TryGetValue(name, out var prevEntry)
                ? prevEntry.UpdatedAt
                : now;
            updated[name] = new KiboFarmHistoryEntry(totalAdded, ts);
        }

        foreach (var raw in batchNames)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var name = ResolveName(raw);
            var next = (updated.GetValueOrDefault(name)?.AddedCasts ?? 0) + completedRounds;
            updated[name] = new KiboFarmHistoryEntry(next, now);
        }

        var snapshot = new KiboFarmHistorySnapshot(
            KiboFarmHistorySnapshot.CurrentSchema,
            _atlas.ScannedAt,
            now,
            updated);
        if (!_historyStore.Save(snapshot)) return false;
        foreach (var (name, entry) in updated)
            _addedCasts[name] = entry.AddedCasts;
        return true;
    }
}
