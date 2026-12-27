using System.Text.Json.Serialization;

namespace AzurAssistant.Features.KiboAtlas;

/// <summary>
/// 星临图志单次扫描的完整归档快照。
/// 为第二步「按奇波名字/图志进度过滤速刷」及后续扩展任务提供查询接口。
/// </summary>
public sealed record KiboAtlasSnapshot(
    int SchemaVersion,
    DateTimeOffset ScannedAt,
    int SkillMaxCount,
    IReadOnlyList<KiboAtlasEntry> Entries)
{
    public const int CurrentSchema = 1;
    public const int DefaultSkillMaxCount = 50;

    [JsonIgnore]
    public int TotalCount => Entries.Count;

    [JsonIgnore]
    public int UnlockedCount => Entries.Count(e => e.Unlocked);

    [JsonIgnore]
    public int LockedCount => Entries.Count(e => !e.Unlocked);

    /// <summary>已解锁且主动技尚未达到最终上限的奇波数量。</summary>
    [JsonIgnore]
    public int PendingSkillKiboCount => Entries.Count(e => e.Unlocked && e.SkillTask is { Completed: false });

    /// <summary>所有已解锁奇波距离最终主动技上限的合计剩余释放次数。</summary>
    [JsonIgnore]
    public int TotalRemainingSkillCasts => Entries
        .Where(e => e.Unlocked && e.SkillTask is { RemainingToMax: not null })
        .Sum(e => e.SkillTask!.RemainingToMax!.Value);

    public KiboAtlasEntry? FindByNo(string? no)
    {
        var normalized = KiboAtlasParser.NormalizeNo(no);
        return normalized is null
            ? null
            : Entries.FirstOrDefault(e => string.Equals(e.No, normalized, StringComparison.OrdinalIgnoreCase));
    }

    public KiboAtlasEntry? FindByName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var trimmed = name.Trim();
        return Entries.FirstOrDefault(e => e.Unlocked && string.Equals(e.Name?.Trim(), trimmed, StringComparison.Ordinal));
    }
}

/// <summary>图志中单只奇波的记录。</summary>
public sealed record KiboAtlasEntry(
    string No,
    bool Unlocked,
    string? Name = null,
    KiboSurveyProgress? Survey = null,
    IReadOnlyList<KiboEcoTask>? EcoTasks = null)
{
    /// <summary>技能全文补全前观察到的截断标题，仅用作可验证的旧历史名称。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TruncatedName { get; init; }

    /// <summary>从统一生态记录列表中提取主动战斗技能任务，供上层速刷过滤等业务直接访问。</summary>
    [JsonIgnore]
    public KiboEcoTask? SkillTask => EcoTasks?.FirstOrDefault(t => t.Kind == "skill");

    /// <summary>从统一生态记录列表中提取星结任务。</summary>
    [JsonIgnore]
    public KiboEcoTask? StarBondTask => EcoTasks?.FirstOrDefault(t => t.Kind == "starBond");
}

/// <summary>详情页右上角的伴星/调查等级进度。</summary>
public sealed record KiboSurveyProgress(
    string? Rank = null,
    int? NextLevelCurrent = null,
    int? NextLevelTarget = null);

/// <summary>
/// 生态记录与星结任务统一条目，不依赖展示顺序，支持未来新增任务类型或调换位置。
/// </summary>
public sealed record KiboEcoTask(
    string Kind,
    string RawText,
    int? Current = null,
    int? Target = null,
    int? RemainingInStage = null,
    int? RemainingToMax = null,
    int? TargetLevel = null,
    string? TargetGrade = null,
    int? RewardExp = null,
    int? RemainingCount = null,
    bool? Completed = null);
