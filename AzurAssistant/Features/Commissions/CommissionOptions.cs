using System;
using System.IO;
using System.Text.Json;
using AzurAssistant.Runtime;

namespace AzurAssistant.Features.Commissions;

public enum CommissionKind { Daily, Weekly, Crisis, Story }
public sealed record DungeonChoice(string Name, string Category, int MaxDifficulty, int MinDifficulty = 1);
public sealed record StoryChapterChoice(int Number, string Name);

public sealed record DailyCommissionEntry
{
    public string Id { get; init; } = NewId();
    public bool Enabled { get; init; } = true;
    public string Dungeon { get; init; } = "银光闪闪";
    public int Difficulty { get; init; } = 1;
    public string TeamName { get; init; } = "";
    public bool ClaimLimitEnabled { get; init; }
    public int ClaimLimit { get; init; } = 5;

    public static string NewId() => Guid.NewGuid().ToString("N")[..8];
    internal string TaskName(int index) => $"日常委托 {index + 1} · {Dungeon}";

    public static DailyCommissionEntry FromLegacy(CommissionOptions options) => new()
    {
        Enabled = true,
        Dungeon = options.DailyDungeon,
        Difficulty = options.DailyDifficulty,
        TeamName = options.TeamName,
        ClaimLimitEnabled = options.DailyClaimLimitEnabled,
        ClaimLimit = options.DailyClaimLimit
    };
}

public sealed record CommissionOptions
{
    public int SchemaVersion { get; init; } = 4;
    public string DailyDungeon { get; init; } = "银光闪闪";
    public int DailyDifficulty { get; init; } = 1;
    public IReadOnlyList<DailyCommissionEntry> DailyEntries { get; init; } = [];
    public string WeeklyDungeon { get; init; } = "暗焰兽";
    public int WeeklyDifficulty { get; init; } = 1;
    public string TeamName { get; init; } = "";
    public int StoryChapter { get; init; } = 1;
    public string StoryDungeon { get; init; } = "1-1 离故土";
    public string StoryTeamName { get; init; } = "";
    public bool DailyClaimLimitEnabled { get; init; }
    public int DailyClaimLimit { get; init; } = 5;
    public bool WeeklyClaimLimitEnabled { get; init; }
    public int WeeklyClaimLimit { get; init; } = 5;
    public bool CrisisSpecialClaimLimitEnabled { get; init; }
    public int CrisisSpecialClaimLimit { get; init; } = 5;
    public bool CrisisNormalClaimLimitEnabled { get; init; }
    public int CrisisNormalClaimLimit { get; init; } = 5;
    public const string DefaultAncestralChapter = "告灵之章";
    public static IReadOnlyList<string> AncestralChapters { get; } = Array.AsReadOnly<string>([
        "灵奏之章", "誓鼓之章", "行狩之章", "进奏之章", "谐乐之章", "追猎之章",
        "强奏之章", "怒鬃之章", "昂扬之章", "激奏之章", "归胜之章", DefaultAncestralChapter
    ]);
    public string AncestralChapter { get; init; } = DefaultAncestralChapter;
    // Older activity settings always claimed one portion. Absence of a limit field must keep that budget.
    public bool AncestralClaimLimitEnabled { get; init; } = true;
    public int AncestralClaimLimit { get; init; } = 1;
    public bool StoryClaimLimitEnabled { get; init; }
    public int StoryClaimLimit { get; init; } = 5;
    public int CrisisDifficulty { get; init; } = 6;
    public string CrisisNormal { get; init; } = "顺便采点草";
    public bool CrisisNormalEnabled { get; init; } = true;
    public bool CrisisSpecialEnabled { get; init; }
    public string CrisisSpecial { get; init; } = "拿它们热身";

    public static IReadOnlyList<DungeonChoice> DailyChoices { get; } =
        new[] { "银光闪闪", "结晶萃取", "千锤百炼" }.Select(n => new DungeonChoice(n, "基础材料", 6))
        .Concat(new[] { "无惧之战砧", "凋零的挽歌", "温和的雷鸣", "深巢梦魇", "林间幻梦", "吞噬之渊", "焚灼之域" }.Select(n => new DungeonChoice(n, "首领挑战", 6)))
        .Concat(new[] { "苍雷之卫", "烈炎之佑", "常青之庇", "湍流之守", "丘薮之陲", "长风之护", "厚岩之盾", "严寒之屏", "日月之捍", "急炽之御" }
            .Select((n, i) => new DungeonChoice(n, "武备获取", 5, i < 2 ? 1 : i < 5 ? 2 : 4))).ToArray();
    public static IReadOnlyList<string> WeeklyChoices { get; } = ["暗焰兽", "双翼之舞", "灾陨者"];
    public static IReadOnlyList<StoryChapterChoice> StoryChapters { get; } = Array.AsReadOnly<StoryChapterChoice>([
        new(1, "Ⅰ · 萨满手札"), new(2, "Ⅱ · 祖赞卡神话"), new(3, "Ⅲ · 狼神传说"), new(4, "Ⅳ · 狂风将至")]);
    private static readonly IReadOnlyDictionary<int, IReadOnlyList<string>> StoryByChapter =
        new Dictionary<int, IReadOnlyList<string>>
        {
            [1] = Array.AsReadOnly(new[] { "1-1 离故土", "1-2 寻生机", "1-3 涉万里", "1-4 居陌谷", "1-5 衍子民", "1-6 御灾陨", "1-7 惘百约", "1-8 逢星临" }),
            [2] = Array.AsReadOnly(new[] { "2-1 天地混沌", "2-2 七灵初生", "2-3 世界以成", "2-4 万灵懵懂", "2-5 灾厄环伺", "2-6 鏖战求生", "2-7 铭继图腾" }),
            [3] = Array.AsReadOnly(new[] { "3-1 银河星途", "3-2 眸光所向", "3-3 无岸之桥", "3-4 前路茫茫", "3-5 悠长回声", "3-6 诚祈庇护", "3-7 狼神守望" }),
            [4] = Array.AsReadOnly(new[] { "4-1 守新土", "4-2 祭己身", "4-3 镇狂灵", "4-4 轮回世", "4-5 重相逢", "4-6 杀机起", "4-7 生意灭", "4-8 联异族", "4-9 合众心", "4-10 除狂厄" })
        };
    public static IReadOnlyList<string> GetStoryChoices(int chapter)
        => StoryByChapter.GetValueOrDefault(chapter) ?? Array.Empty<string>();
    private static readonly IReadOnlyDictionary<int, IReadOnlyList<string>> CrisisByDifficulty =
        new Dictionary<int, IReadOnlyList<string>>
        {
            [1] = Array.AsReadOnly(new[] { "声音太吵了", "危险的运输路线" }),
            [2] = Array.AsReadOnly(new[] { "管管奇波，救救草药", "被阻截的路线" }),
            [3] = Array.AsReadOnly(new[] { "迷幻之舞", "顺路帮个忙", "猪王争霸", "好机会", "我踩错地方了" }),
            [4] = Array.AsReadOnly(new[] { "新人的第一次", "锤子啊！！！", "吓唬一下就好", "抓住机会", "想去那边" }),
            [5] = Array.AsReadOnly(new[] { "像样的猎物", "前段勘路", "……能不能留几只", "影响训练", "谁准你们乱跑", "机会难得", "太多光点", "按照书上所说", "本来想带点藤蔓回去", "我就是笑了它一下", "安静处理" }),
            [6] = Array.AsReadOnly(new[] { "拿蝶练手", "太烫了，但我想吃", "……本来想捡海草", "别怪我没拦着", "暗焰兽太坏了", "白费了阳光", "锤子啊！！！", "卷土重来", "别惊扰太多", "外围清扫", "顺便采点草" })
        };
    private static readonly IReadOnlyList<string>[] SpecialByDifficulty =
    [
        Array.AsReadOnly(new[] { "码头烂掉了", "紧急悬赏" }),
        Array.AsReadOnly(new[] { "电光闪闪", "先把蝶群拨开" }),
        Array.AsReadOnly(new[] { "雷鸣阵阵", "逐风舞步" }),
        Array.AsReadOnly(new[] { "猪猪别撞我呀", "光线聚集" }),
        Array.AsReadOnly(new[] { "其实是我先惹的", "锤子啊！！！" }),
        Array.AsReadOnly(new[] { "拿它们热身", "已确认目标" })
    ];

    public static IReadOnlyList<string> GetCrisisChoices(int difficulty)
        => CrisisByDifficulty.GetValueOrDefault(difficulty) ?? Array.Empty<string>();
    public static IReadOnlyList<string> GetSpecialChoices(int difficulty)
        => difficulty >= 1 && difficulty <= SpecialByDifficulty.Length ? SpecialByDifficulty[difficulty - 1] : Array.Empty<string>();

    public static CommissionOptions ForGroup(JsonElement? stored, CommissionOptions fallback, bool dailyEnabled = true)
    {
        var value = ForEditing(stored, fallback, dailyEnabled);
        value.ValidateCrisisChoices();
        return value;
    }

    internal static CommissionOptions ForEditing(JsonElement? stored, CommissionOptions fallback, bool dailyEnabled = true)
    {
        var value = stored is { } document ? System.Text.Json.JsonSerializer.Deserialize<CommissionOptions>(document) ??
            throw new InvalidDataException("任务组的委托配置为空。") : fallback;
        if (value.SchemaVersion is >= 1 and <= 3)
            value = value.Upgrade(dailyEnabled);
        value.ValidateFields();
        return value;
    }

    private CommissionOptions Upgrade(bool dailyEnabled) => this with
    {
        SchemaVersion = 4,
        DailyEntries = [DailyCommissionEntry.FromLegacy(this) with { Id = "legacy", Enabled = dailyEnabled }]
    };

    internal static AssistantSettings MigrateDailyTaskGroups(AssistantSettings settings, CommissionOptions fallback)
    {
        JsonElement? UpgradeGroup(DailyTaskSettings group)
        {
            if (group.GroupCommission is { ValueKind: JsonValueKind.Object } saved
                && saved.TryGetProperty(nameof(SchemaVersion), out var schema) && schema.TryGetInt32(out var version) && version == 4)
                return group.GroupCommission;
            var options = ForGroup(group.GroupCommission, fallback, group.DailyCommissions);
            if (group.GroupCommission is null && options.DailyEntries.Count == 0)
                return group.DailyCommissions ? JsonSerializer.SerializeToElement(options.Upgrade(dailyEnabled: true)) : null;
            return JsonSerializer.SerializeToElement(options);
        }

        var active = UpgradeGroup(settings);
        var groups = settings.InactiveTaskGroups.Select(group =>
        {
            var commission = UpgradeGroup(group.Tasks);
            return commission.Equals(group.Tasks.GroupCommission) ? group :
                group with { Tasks = group.Tasks with { GroupCommission = commission } };
        }).ToArray();
        return active.Equals(settings.GroupCommission) && groups.SequenceEqual(settings.InactiveTaskGroups) ? settings
            : settings with { GroupCommission = active, InactiveTaskGroups = groups };
    }

    public void Validate()
    {
        ValidateFields();
        ValidateCrisisChoices();
    }

    private void ValidateFields()
    {
        if (SchemaVersion != 4) throw new InvalidDataException("委托设置版本不受支持。");
        if (DailyEntries is null || DailyEntries.Any(entry => entry is null || string.IsNullOrWhiteSpace(entry.Id))
            || DailyEntries.Select(entry => entry.Id).Distinct(StringComparer.Ordinal).Count() != DailyEntries.Count)
            throw new InvalidDataException("日常委托列表包含无效或重复编号。");
        foreach (var entry in DailyEntries.Where(entry => entry.Enabled))
            ValidateDailyEntry(entry);
        if (!WeeklyChoices.Contains(WeeklyDungeon) || WeeklyDifficulty is < 1 or > 6 || CrisisDifficulty is < 1 or > 6)
            throw new InvalidDataException("往厄残影或危机讨伐难度无效。");
        foreach (var value in new[] { TeamName, StoryTeamName })
            if (value is null || value.Length > 80 || value.Any(char.IsControl)) throw new InvalidDataException("队伍或副本名称无效。");
        if (!GetStoryChoices(StoryChapter).Contains(StoryDungeon))
            throw new InvalidDataException("请选择当前主线章节下的关卡，原关卡不会自动替换。");
        ValidateClaimLimit(WeeklyClaimLimitEnabled, WeeklyClaimLimit, "往厄残影");
        ValidateClaimLimit(CrisisSpecialEnabled && CrisisSpecialClaimLimitEnabled, CrisisSpecialClaimLimit, "危机惊喜副本");
        ValidateClaimLimit(CrisisNormalEnabled && CrisisNormalClaimLimitEnabled, CrisisNormalClaimLimit, "危机普通副本");
        if (!AncestralChapters.Contains(AncestralChapter))
            throw new InvalidDataException("祖灵战歌章节无效，请重新选择章节。");
        ValidateClaimLimit(AncestralClaimLimitEnabled, AncestralClaimLimit, "祖灵战歌");
        ValidateClaimLimit(StoryClaimLimitEnabled, StoryClaimLimit, "主线委托");
    }

    internal void ValidateCrisisChoices()
    {
        if (CrisisNormalEnabled && !GetCrisisChoices(CrisisDifficulty).Contains(CrisisNormal))
            throw new InvalidDataException($"危机讨伐难度 {CrisisDifficulty} 下没有普通副本「{CrisisNormal}」，请重新选择并保存。");
        if (CrisisSpecialEnabled && !GetSpecialChoices(CrisisDifficulty).Contains(CrisisSpecial))
            throw new InvalidDataException($"危机讨伐难度 {CrisisDifficulty} 下没有惊喜副本「{CrisisSpecial}」，请重新选择并保存。");
    }

    private static void ValidateDailyEntry(DailyCommissionEntry entry)
    {
        var dungeon = DailyChoices.SingleOrDefault(d => d.Name == entry.Dungeon);
        if (dungeon is null || entry.Difficulty < dungeon.MinDifficulty || entry.Difficulty > dungeon.MaxDifficulty)
            throw new InvalidDataException($"日常委托「{entry.Dungeon}」的副本或难度无效。");
        if (entry.TeamName is null || entry.TeamName.Length > 80 || entry.TeamName.Any(char.IsControl))
            throw new InvalidDataException($"日常委托「{entry.Dungeon}」的队伍名称无效。");
        ValidateClaimLimit(entry.ClaimLimitEnabled, entry.ClaimLimit, $"日常委托「{entry.Dungeon}」");
    }

    private static void ValidateClaimLimit(bool enabled, int count, string name)
    {
        if (enabled && count is < 1 or > 999)
            throw new InvalidDataException($"{name}领取次数应为 1 至 999 的整数，按领取份数计算。");
    }
}

public sealed class CommissionSettingsStore
{
    private readonly string _path;
    public CommissionOptions Current { get; private set; } = new();
    public string? Error { get; private set; }
    public CommissionSettingsStore(string path)
    {
        _path = Path.GetFullPath(path);
        try
        {
            if (!File.Exists(_path)) return;
            using var document = JsonDocument.Parse(File.ReadAllText(_path));
            var loaded = document.RootElement.Deserialize<CommissionOptions>() ?? throw new InvalidDataException("委托设置为空。");
            // Schema 1 originally always tried its saved special name before normal raids.
            // Its original default also allowed files without an explicit version field.
            var sourceSchema = document.RootElement.TryGetProperty(nameof(CommissionOptions.SchemaVersion), out _) ? loaded.SchemaVersion : 1;
            if (sourceSchema == 1)
                loaded = loaded with
                {
                    CrisisSpecialEnabled = document.RootElement.TryGetProperty(nameof(CommissionOptions.CrisisSpecialEnabled), out _)
                        ? loaded.CrisisSpecialEnabled : !string.IsNullOrWhiteSpace(loaded.CrisisSpecial)
                };
            loaded = loaded with { SchemaVersion = sourceSchema };
            var editable = CommissionOptions.ForEditing(null, loaded);
            // Keep the saved selection visible for correction. Execution and saving still require valid choices.
            Current = loaded;
            editable.ValidateCrisisChoices();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or InvalidDataException)
        { Error = "委托设置读取失败：" + ex.Message; }
    }
    public bool Save(CommissionOptions options)
    {
        try
        {
            var normalized = CommissionOptions.ForGroup(null, options);
            SaveJson(_path, normalized); Current = normalized; Error = null; return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        { Error = "委托设置保存失败：" + ex.Message; return false; }
    }
    internal static void SaveJson<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".tmp";
        try { File.WriteAllText(temporary, JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true })); File.Move(temporary, path, true); }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
