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
    private readonly Dictionary<string, string?> _bestMatchCache = new(StringComparer.Ordinal);

    private static string Simplified(string name) => Platform.NativeMethods.SimplifyChinese(name);

    // 栏位名称带稀有度前缀（星彩 / 异色 / 闪光，以及「闪光异色」「闪光星彩」这类连写），
    // 图鉴按本体名称登记，匹配时要逐层去掉前缀。
    private static readonly string[] VariantPrefixes = ["星彩", "异色", "闪光"];

    private static string StripVariantPrefixes(string key)
    {
        var bare = key;
        while (true)
        {
            var stripped = false;
            foreach (var prefix in VariantPrefixes)
            {
                if (!bare.StartsWith(prefix, StringComparison.Ordinal)) continue;
                bare = bare[prefix.Length..];
                stripped = true;
                break;
            }
            if (!stripped) return bare;
        }
    }

    // Use the original atlas spelling as the key. Never merge different recorded forms on conversion alone.
    /// <summary>
    /// 精确（或去掉稀有度前缀后）在图鉴里查到该奇波就返回 true。不做错一字猜测——
    /// 速刷读到名字先走这里校验，对不上就重新识别，而不是直接拿去用。
    /// </summary>
    public bool TryResolveExact(string raw, out string canonical)
    {
        var key = Simplified(raw.Trim());
        if (_uniqueNames.TryGetValue(key, out var original) && original is not null)
        {
            canonical = original;
            return true;
        }
        // 去掉稀有度前缀后再找本体名称；只有图鉴里确实存在该本体时才采用，避免误并不同奇波。
        var bare = key;
        while (true)
        {
            var stripped = false;
            foreach (var prefix in VariantPrefixes)
            {
                if (!bare.StartsWith(prefix, StringComparison.Ordinal)) continue;
                bare = bare[prefix.Length..];
                stripped = true;
                break;
            }
            if (!stripped) break;
            if (_uniqueNames.TryGetValue(bare, out var bareOriginal) && bareOriginal is not null)
            {
                canonical = bareOriginal;
                return true;
            }
        }
        canonical = raw.Trim();
        return false;
    }

    /// <summary>精确名称或满足阈值且无歧义的 OCR 名称才可归属图鉴。</summary>
    public bool IsRecognized(string? raw) => !string.IsNullOrWhiteSpace(raw)
        && (TryResolveExact(raw, out _) || FindBestMatch(raw) is not null);

    public string ResolveName(string raw)
    {
        var name = raw.Trim();
        return TryResolveExact(name, out var canonical) ? canonical : FindBestMatch(name) ?? name;
    }

    public const double MinimumNameSimilarity = 0.75;
    public const double MinimumNameMargin = 0.15;

    /// <summary>短名只精确匹配；模糊匹配最多一处编辑，且必须明显领先其他规范名称。</summary>
    public string? FindBestMatch(string raw)
    {
        var bare = StripVariantPrefixes(Simplified(raw.Trim()));
        if (bare.Length is < 3 or > 12 || _uniqueNames.ContainsKey(bare)) return null;
        if (_bestMatchCache.TryGetValue(bare, out var cached)) return cached;
        var scores = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var (known, original) in _uniqueNames)
        {
            if (original is null || known.Length is < 3 or > 12) continue;
            var score = Similarity(bare, known);
            scores[original] = Math.Max(scores.GetValueOrDefault(original), score);
        }
        var ranked = scores.OrderByDescending(p => p.Value).ToArray();
        string? best = null;
        if (ranked.Length > 0 && ranked[0].Value >= MinimumNameSimilarity
            && (ranked.Length == 1 || ranked[0].Value - ranked[1].Value >= MinimumNameMargin)
            && _uniqueNames.Any(p => p.Value == ranked[0].Key
                && (1 - Similarity(bare, p.Key)) * Math.Max(bare.Length, p.Key.Length) <= 1.000001))
            best = ranked[0].Key;
        _bestMatchCache[bare] = best;
        return best;
    }

    /// <summary>1 - 编辑距离/较长长度；完全一致为 1，毫无关系为 0。</summary>
    private static double Similarity(string a, string b)
    {
        var max = Math.Max(a.Length, b.Length);
        if (max == 0) return 1;
        var prev = new int[b.Length + 1];
        var cur = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) prev[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
            }
            (prev, cur) = (cur, prev);
        }
        return 1.0 - (double)prev[b.Length] / max;
    }

    private void RegisterAlias(string alias, string canonical)
    {
        if (string.IsNullOrWhiteSpace(alias)) return;
        var key = Simplified(alias.Trim());
        if (!_uniqueNames.TryAdd(key, canonical) && _uniqueNames[key] != canonical)
            _uniqueNames[key] = null;
    }

    public KiboFarmAtlasFilter(KiboAtlasSnapshot atlas, KiboFarmHistoryStore historyStore)
    {
        _atlas = atlas ?? throw new ArgumentNullException(nameof(atlas));
        _historyStore = historyStore ?? throw new ArgumentNullException(nameof(historyStore));

        foreach (var entry in atlas.Entries)
        {
            if (string.IsNullOrWhiteSpace(entry.Name)) continue;
            var original = entry.Name.Trim();
            RegisterAlias(original, original);
            // 技能任务文本「累计释放XXX主动战斗技能N次」里带真实全名：既补全被截断的标题名，也收作别名。
            if (KiboAtlasParser.ExtractSkillPetName(entry.SkillTask?.RawText) is { } skillName)
            {
                RegisterAlias(skillName, original);
                if (entry.TruncatedName?.Trim() is { Length: > 0 } truncated && skillName == original
                    && truncated.Length < original.Length && original.StartsWith(truncated, StringComparison.Ordinal))
                    RegisterAlias(truncated, original);
            }
        }

        var existing = _historyStore.Load();
        if (existing is { AtlasScannedAt: { } histAt } && histAt >= _atlas.ScannedAt)
        {
            foreach (var (name, entry) in existing.Records)
            {
                if (!TryResolveExact(name, out var trimmed) || entry.AddedCasts <= 0) continue;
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
            if (!IsRecognized(raw)) continue;
            var name = ResolveName(raw!);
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
