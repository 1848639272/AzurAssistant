using System.Collections;
using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using AzurAssistant.Features.CharacterGift;
using AzurAssistant.Features.HomeCenter;
using AzurAssistant.Features.KiboFarm;

namespace AzurAssistant.Runtime;

public sealed record DailyRouteChoice(string File, string Name);

[JsonConverter(typeof(DailyRouteListConverter))]
public sealed class DailyRouteList(IEnumerable<DailyRouteChoice> entries) : IReadOnlyList<DailyRouteChoice>, IEquatable<DailyRouteList>
{
    private readonly DailyRouteChoice[] _entries = entries.ToArray();
    public int Count => _entries.Length;
    public DailyRouteChoice this[int index] => _entries[index];
    public IEnumerator<DailyRouteChoice> GetEnumerator() => ((IEnumerable<DailyRouteChoice>)_entries).GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    public bool Equals(DailyRouteList? other) => other is not null && _entries.SequenceEqual(other._entries);
    public override bool Equals(object? obj) => obj is DailyRouteList list && Equals(list);
    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var entry in _entries) hash.Add(entry);
        return hash.ToHashCode();
    }
}

public sealed class DailyRouteListConverter : JsonConverter<DailyRouteList>
{
    public override DailyRouteList Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
        new(JsonSerializer.Deserialize<DailyRouteChoice[]>(ref reader, options) ?? throw new JsonException("路线列表为空值。"));
    public override void Write(Utf8JsonWriter writer, DailyRouteList value, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(writer, value.ToArray(), options);
}

public static class GameModes
{
    public const string Local = "Local";
    public const string Cloud = "Cloud";
    public static bool IsCloud(string? mode) => string.Equals(mode, Cloud, StringComparison.OrdinalIgnoreCase);
}

public record DailyTaskSettings
{
    public bool LaunchGame { get; init; }
    public string JourneyAccount { get; init; } = "";
    public bool EnterGame { get; init; } = true;
    public bool RetryDailyRoute { get; init; }
    public int DailyRouteRetries { get; init; } = 1;
    public bool CustomRoutes { get; init; }
    public DailyRouteList DailyRoutes { get; init; } = new([]);
    public bool ExitGame { get; init; }
    public int ExitGameDelaySeconds { get; init; }
    public bool CloseAssistantAfterExitGame { get; init; }
    /// <summary>一条龙「角色送礼」任务总开关，默认关闭。</summary>
    public bool CharacterGift { get; init; }
    public IReadOnlyList<string> CharacterGiftTargets { get; init; } = [];
    public int CharacterGiftPerCharacterLimit { get; init; } = CharacterGiftPreferences.DefaultPerCharacterLimit;
    public string CharacterGiftPreference { get; init; } = CharacterGiftPreferences.PreferenceFavoriteOnly;
    public int CharacterGiftReserveCount { get; init; } = CharacterGiftPreferences.DefaultReserveCount;
    public bool ClaimMail { get; init; }
    public bool Shop { get; init; }
    public bool HomeDining { get; init; } = true;
    public bool HomeCakesOnly { get; init; }
    public bool HomeHatchery { get; init; } = true;
    public bool HomeCollectHatched { get; init; }
    public bool HomeStartHatching { get; init; }
    // 孵化词条筛选：0=不限，1=概率增高（默认），2=必定；特殊蛋默认不勾，只孵普通蛋。
    public int HomeHatchTraitQuality { get; init; } = 1;
    public int HomeHatchTraitSunburst { get; init; } = 1;
    public int HomeHatchTraitShine { get; init; } = 1;
    public bool HomeHatchExcludeNoTrait { get; init; }
    public bool HomeHatchSpecialSmooth { get; init; }
    public bool HomeHatchSpecialEverglow { get; init; }
    public bool HomeHatchSpecialDawn { get; init; }
    public bool HomeAddSeeds { get; init; } = false;
    public bool HomeBuySeeds { get; init; }
    public string[] HomeSeedsToBuy { get; init; } = [];
    public bool HomeCraftMaterials { get; init; } = false;
    public bool HomeCraftFood { get; init; } = false;
    public bool HomeCraftGoods { get; init; } = false;
    public IReadOnlyList<string> HomeDisabledBuildings { get; init; } = HomePreferences.Names(null);
    public IReadOnlyList<string> HomeDisabledRecipes { get; init; } = HomePreferences.Names(null);
    public IReadOnlyDictionary<string, int> HomeRecipeLimits { get; init; } = HomePreferences.Limits(null);
    public const int DefaultHomeRecipeLimit = 1000;
    public const int MinHomeRecipeLimit = 0;
    public const int MaxHomeRecipeLimit = 99_999;
    public bool HomeCenter { get; init; }
    public bool AncestralWarSong { get; init; }
    public bool HomeOrderBoard { get; init; }
    /// <summary>订单看板「刷新材料不足的订单」子开关，默认关闭。</summary>
    public bool HomeOrderRefreshInsufficient { get; init; }
    public int HomeOrderMinAmount { get; init; } = HomeOrderPreferences.DefaultMinAmount;
    public IReadOnlyDictionary<string, IReadOnlyList<string>> HomeOrderForbiddenGoods { get; init; }
        = HomeOrderPreferences.Goods(null);
    /// <summary>家园中枢「闪亮奇珍」商店自动购买：与孵化桩同级的一级开关，下面三项为折扣/刷新周期/余额阈值。</summary>
    public bool HomeShinyTreasure { get; init; }
    public int HomeShinyDiscount { get; init; } = ShinyTreasurePreferences.AnyDiscount;
    public IReadOnlyList<string> HomeShinyCycles { get; init; } = ShinyTreasurePreferences.Cycles(null);
    public int HomeShinyBalanceThreshold { get; init; } = ShinyTreasurePreferences.DefaultBalanceThreshold;
    public bool ClaimActivity { get; init; }
    public bool ClaimBattlePass { get; init; }
    public bool DailyCommissions { get; init; }
    public bool WeeklyEchoes { get; init; }
    public bool CrisisRaids { get; init; }
    public bool StoryCommissions { get; init; }
    public string DailyTaskOrder { get; init; } = "";
    public JsonElement? GroupCommission { get; init; }

    public AssistantSettings ApplyTo(AssistantSettings settings) => settings with
    {
        LaunchGame = LaunchGame,
        EnterGame = EnterGame,
        JourneyAccount = JourneyAccount,
        RetryDailyRoute = RetryDailyRoute,
        DailyRouteRetries = DailyRouteRetries,
        CustomRoutes = CustomRoutes,
        DailyRoutes = DailyRoutes,
        ExitGame = ExitGame,
        ExitGameDelaySeconds = ExitGameDelaySeconds,
        CloseAssistantAfterExitGame = CloseAssistantAfterExitGame,
        ClaimMail = ClaimMail,
        Shop = Shop,
        HomeDining = HomeDining,
        HomeCakesOnly = HomeCakesOnly,
        HomeHatchery = HomeHatchery,
        HomeCollectHatched = HomeCollectHatched,
        HomeStartHatching = HomeStartHatching,
        HomeHatchTraitQuality = HomeHatchTraitQuality,
        HomeHatchTraitSunburst = HomeHatchTraitSunburst,
        HomeHatchTraitShine = HomeHatchTraitShine,
        HomeHatchExcludeNoTrait = HomeHatchExcludeNoTrait,
        HomeHatchSpecialSmooth = HomeHatchSpecialSmooth,
        HomeHatchSpecialEverglow = HomeHatchSpecialEverglow,
        HomeHatchSpecialDawn = HomeHatchSpecialDawn,
        HomeAddSeeds = HomeAddSeeds,
        HomeBuySeeds = HomeBuySeeds,
        HomeSeedsToBuy = [.. HomeSeedsToBuy ?? []],
        HomeCraftMaterials = HomeCraftMaterials,
        HomeCraftFood = HomeCraftFood,
        HomeCraftGoods = HomeCraftGoods,
        HomeDisabledBuildings = HomeDisabledBuildings,
        HomeDisabledRecipes = HomeDisabledRecipes,
        HomeRecipeLimits = HomeRecipeLimits,
        HomeCenter = HomeCenter,
        CharacterGift = CharacterGift,
        CharacterGiftTargets = [.. CharacterGiftTargets ?? []],
        CharacterGiftPerCharacterLimit = CharacterGiftPerCharacterLimit,
        CharacterGiftPreference = CharacterGiftPreference,
        CharacterGiftReserveCount = CharacterGiftReserveCount,
        AncestralWarSong = AncestralWarSong,
        HomeOrderBoard = HomeOrderBoard,
        HomeOrderRefreshInsufficient = HomeOrderRefreshInsufficient,
        HomeOrderMinAmount = HomeOrderMinAmount,
        HomeOrderForbiddenGoods = HomeOrderForbiddenGoods,
        HomeShinyTreasure = HomeShinyTreasure,
        HomeShinyDiscount = HomeShinyDiscount,
        HomeShinyCycles = [.. HomeShinyCycles ?? []],
        HomeShinyBalanceThreshold = HomeShinyBalanceThreshold,
        ClaimActivity = ClaimActivity,
        ClaimBattlePass = ClaimBattlePass,
        DailyCommissions = DailyCommissions,
        WeeklyEchoes = WeeklyEchoes,
        CrisisRaids = CrisisRaids,
        StoryCommissions = StoryCommissions,
        DailyTaskOrder = DailyTaskOrder,
        GroupCommission = GroupCommission,
    };
}

public sealed record DailyTaskGroup(string Name, DailyTaskSettings Tasks)
{
    public string? Id { get; init; }
}
public sealed record AssistantSettings : DailyTaskSettings
{
    public const string DefaultTaskGroup = "默认任务组";
    public string? ActiveTaskGroupId { get; init; }
    public string ActiveTaskGroup { get; init; } = DefaultTaskGroup;
    public DailyTaskGroup[] InactiveTaskGroups { get; init; } = [];
    // 轮换是手动入口的独立配置。按需解析，旧设置和单组启动不依赖轮换方案。
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? DailyRotation { get; init; }
    // 仅后续组的运行快照使用。首组仍可从启动器、标题或账号面板开始。
    [JsonIgnore] internal bool RecoverBeforeAccountSwitch { get; init; }

    public int SchemaVersion { get; init; } = 1;
    public string GameExecutablePath { get; init; } = "";
    public bool AutoConnect { get; init; }
    public bool AutoUpdate { get; init; }
    public bool UseMirrorChyan { get; init; }
    public string ProtectedMirrorKey { get; init; } = "";
    public bool AutoRunDaily { get; init; }
    public bool AutoContinueHardwareWarning { get; init; }
    public bool RandomInteractionDelay { get; init; }
    public bool SaveLogsInProgramDirectory { get; init; }
    public bool LowPerformanceMode { get; init; }
    public bool ShowPreview { get; init; } = true;
    public bool ShowGameStatusBorder { get; init; } = true;
    public bool ShowGameStatusLog { get; init; }
    public int GameStatusLogScalePercent { get; init; } = 100;
    public bool CloseToTray { get; init; }
    public bool MinimizeToTray { get; init; }
    public bool DarkMode { get; init; }
    public string PauseHotkey { get; init; } = "F9";
    public string StopHotkey { get; init; } = "F10";
    public bool AutoSkipDialogue { get; init; }
    public bool AutoPickup { get; init; }
    public PickupPreferences PickupAllowlist { get; init; } = PickupPreferences.AllEnabled;
    public bool MinigamesEnabled { get; init; } = true;
    public bool AutoLadder { get; init; }
    public bool AutoLinkGame { get; init; }
    public bool AutoLockpick { get; init; }
    public bool AutoRhythm { get; init; }
    public bool AutoCombat { get; init; }
    public string CombatTemplateName { get; init; } = CombatTemplates.BuiltInName;
    public bool AutoMining { get; init; }
    public bool AutoLogging { get; init; }
    public bool RealtimeFastMode { get; init; }
    public bool AutoTeleport { get; init; }
    public bool PreferTeleportInList { get; init; }
    public bool HideUid { get; init; }
    public bool ScreenshotOnSpecialKibo { get; init; } = true;
    public bool StopOnSpecialKibo { get; init; }
    public bool PauseOnSpecialKibo { get; init; }
    public bool RecordRouteEggs { get; init; } = true;
    public bool AutoCatchSpecialKibo { get; init; }
    public bool AllowCaptureNearBoss { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ImmutableHashSet<string>? RouteTraceFiles { get; init; }
    public DailyRouteList RouteQueue { get; init; } = new([]);
    public bool RetryStandaloneRoute { get; init; }
    public int StandaloneRouteRetries { get; init; } = 1;
    public bool LoopQueue { get; init; }
    public int QueueRounds { get; init; } = 2;
    public bool SaveWholeQueueTrace { get; init; }

    /// <summary>星临图志奇波主动技速刷；区间精确到每个小屋的栏位，便于用户自行指定断点。</summary>
    public bool KiboFarmEnabled { get; init; }
    public int KiboStartPage { get; init; } = 1;
    public int KiboStartSlot { get; init; } = 1;
    public int KiboEndPage { get; init; } = 1;
    public int KiboEndSlot { get; init; } = KiboFarmPlan.SlotsPerPage;
    public int KiboRounds { get; init; } = 3;
    public bool KiboAtlasFilterEnabled { get; init; }
    /// <summary>断点面号；0 表示没有断点。栏位同样以断点组的起始栏位记录。</summary>
    public int KiboResumePage { get; init; }
    public int KiboResumeSlot { get; init; }

    // 工具页的选择独立于一条龙任务组及其库存上限。
    public IReadOnlyList<string> BackgroundMillRecipes { get; init; } = HomePreferences.Names(null);
    public int BackgroundMillPollSeconds { get; init; } = 30;
    /// <summary>每日 Boss 速刷：勾选的点位 Id（逗号分隔，空串为全部，短横线为全不选）。</summary>
    public string BossPointIds { get; init; } = "";
    /// <summary>每日 Boss 速刷：整轮重复次数。</summary>
    public int BossCycles { get; init; } = 1;
    /// <summary>自动奇波对决：运行模式（until-victory / single / repeat）。</summary>
    public string KiboDuelGoalMode { get; init; } = "until-victory";
    /// <summary>自动奇波对决：最大尝试/连打次数（1–99）。</summary>
    public int KiboDuelMaxAttempts { get; init; } = 1;
    /// <summary>自动奇波对决：完成后点击「退出挑战」并返回大世界。</summary>
    public bool KiboDuelExitToWorld { get; init; } = true;
    /// <summary>允许自动填充、调整并保存当前对决阵容。</summary>
    public bool KiboDuelAllowLineupEdits { get; init; }
    /// <summary>自动奇波对决：保存诊断帧与决策轨迹日志。</summary>
    public bool KiboDuelSaveDiagnostics { get; init; }
    /// <summary>自动奇波对决：仅观察不操作（Dry-Run 调试模式）。</summary>
    public bool KiboDuelObserveOnly { get; init; }
    /// <summary>每日 Boss 速刷：使用的战斗模板名（留空=内置默认方案）。</summary>
    public string? BossCombatTemplate { get; init; }
    /// <summary>
    /// 纯跑图模式：只做「面板/追踪 → 走位」，到达后立刻换下一个点位，不开打。
    /// 用来单独检验走位质量、找出需要补中转点的点位。
    /// </summary>
    public bool BossFarmWalkOnly { get; init; } = true;
    public bool BossFarmStopOnSpecialKibo { get; init; }
    public bool BossFarmCounterMobs { get; init; } = true;
    /// <summary>
    /// 兼容旧版的文字名单。勾选新名单后清除此字段。
    /// 「指定位置：菜鸡」= 从菜鸡开始往后跑；「指定boss：菜鸡,森境鹿;」= 只跑这几只。排除boss：菜鸡,森境鹿 可反选。
    /// </summary>
    public string BossRunSpec { get; init; } = "";

    /// <summary>"Local" or "Cloud" (official web cloud game); applied on the next start.</summary>
    public string GameMode { get; init; } = GameModes.Local;
    /// <summary>A fixed 1920×1080 page viewport keeps the stream at the recognition reference size.</summary>
    public bool CloudLock1080p { get; init; } = true;
    public bool CloudGameMuted { get; init; }
    public int CloudPanelWidth { get; init; } = 640;
    public bool CloudSidebarCollapsed { get; init; }
    public string CloudCollapseHotkey { get; init; } = "F8";
    public string CloudFullscreenHotkey { get; init; } = "F11";
    /// <summary>Turn the camera from raw mouse input instead of the browser's locked movement.</summary>
    public bool CloudRawMouseFix { get; init; } = true;
    /// <summary>1 (or 0 = unset) turns as fast as Edge.</summary>
    public double CloudMouseSensitivity { get; init; }
    /// <summary>启动游戏 refuses below this many free minutes without a pass card; 0 = no check.</summary>
    public int CloudMinFreeMinutes { get; init; } = 30;
    /// <summary>"auto" (page worker with fallback) or "main" (the page's main thread).</summary>
    public string CloudCaptureMode { get; init; } = "auto";
    /// <summary>Saves hard frames (UID blacked out) to logs\cloud for offline replay.</summary>
    public bool CloudRealtimeSamples { get; init; } = true;
    /// <summary>Registered only while a recording draft is open.</summary>
    public string CloudRecordPointHotkey { get; init; } = "F7";
    public bool CloudNavigationSamples { get; init; } = true;
    public bool CloudNotifications { get; init; } = true;
    /// <summary>The assistant plays the sound itself, so do-not-disturb does not mute it.</summary>
    public bool CloudNotificationSound { get; init; } = true;

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsCloudMode => GameModes.IsCloud(GameMode);

    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasRealtimeSelection => HasRealtimeActions || HideUid;
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasRealtimeActions => AutoCombat || (!IsCloudMode && MinigamesEnabled && (AutoRhythm || AutoLadder || AutoLinkGame || AutoLockpick))
        || AutoSkipDialogue || AutoPickup || AutoMining || AutoLogging || AutoTeleport;
}
