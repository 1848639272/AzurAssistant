using AzurAssistant.Contracts;
using AzurAssistant.Runtime;

namespace AzurAssistant.Features.KiboDuel;

public enum DuelPage
{
    Unknown,
    World,
    Loading,
    Lobby,
    LineupEditor,
    StarterSelect,
    Battle,
    BattlePlacing,
    BattleReplace,
    BattleAbandon,
    Result,
    ResultLevelUp
}

public enum DuelMatchGoalKind
{
    SingleMatch,
    UntilVictory,
    RepeatCount
}

public enum DuelLineupMode
{
    KeepIfReady,
    FillMissingOnly,
    AlwaysOptimize
}

public enum DuelOutcomeKind
{
    Victory,
    Defeat,
    Stopped,
    Timeout,
    Interrupted,
    Failed
}

public enum DuelRoleTag
{
    Unknown,
    MeleeDps,
    RangedDps,
    Tank,
    Support
}

public enum DuelDeployZone
{
    Frontline,
    Backline
}

/// <summary>单张奇波卡牌的归一化描述，用于编队、台账与战斗策略决策。</summary>
public sealed record DuelCardDescriptor(
    string? Name,
    int? Level,
    int? Cost,
    bool IsTrial = false,
    DuelRoleTag Role = DuelRoleTag.Unknown,
    float[]? PortraitSignature = null,
    int RosterIndex = -1,
    IReadOnlyList<DuelElement>? Elements = null,
    float[]? PaletteSignature = null)
{
    public string NormalizedName => NormalizeName(Name);

    public static string NormalizeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        return name.Replace("·试用·", "", StringComparison.Ordinal)
            .Replace("试用", "", StringComparison.Ordinal)
            .Replace("·", "", StringComparison.Ordinal)
            .Replace(" ", "", StringComparison.Ordinal)
            .Trim()
            .ToLowerInvariant();
    }

    public int EffectiveLevel => Level ?? (IsTrial ? 20 : 1);
}

public sealed record RawLobbySlot(
    int SlotIndex,
    bool Occupied,
    bool IsTrial,
    string? Name = null,
    IReadOnlyList<DuelElement>? Elements = null);

public sealed record RawLobbyInfo(
    bool CanStartDirectly,
    ClientPoint StartDuelButton,
    ClientPoint EditLineupButton,
    ClientPoint CloseButton,
    string? OpponentName,
    IReadOnlyList<RawLobbySlot> PlayerSlots,
    IReadOnlyList<DuelCardDescriptor>? EnemyCards = null)
{
    public bool ReadyToStart => CanStartDirectly && PlayerSlots.Count == KiboDuelLayout.DeckSize
        && PlayerSlots.All(slot => slot.Occupied);
}

public sealed record RawEditorRightSlot(
    int SlotIndex,
    bool Occupied,
    bool IsTrial,
    string? Name,
    int? Level,
    int? Cost,
    ClientPoint RemovePoint,
    float[]? PortraitSignature = null,
    ClientPoint Center = default,
    bool IsFocused = false);

public sealed record RawEditorLeftCard(
    int RowIndex,
    int ColIndex,
    ClientPoint Center,
    bool AlreadySelected,
    bool IsTrial,
    string? Name,
    int? Level,
    int? Cost,
    float[]? PortraitSignature = null,
    IReadOnlyList<DuelElement>? Elements = null);

public sealed record RawEditorInfo(
    int? UsedCost,
    int? MaxCost,
    int? BoxPageNumber,
    bool CannotModifyToastVisible,
    IReadOnlyList<RawEditorRightSlot> RightSlots,
    IReadOnlyList<RawEditorLeftCard> VisibleLeftCards,
    bool IsCostOverLimit = false)
{
    public bool HasUnreadCandidates { get; init; }
}

public sealed record RawStarterCard(
    int SlotIndex,
    ClientPoint Center,
    DuelCardDescriptor Card);

public sealed record RawStarterInfo(
    ClientPoint ConfirmButton,
    int? CountdownSeconds,
    IReadOnlyList<RawStarterCard> Cards);

public sealed record RawActiveUnit(
    int SlotIndex,
    double HpRatio,
    float[]? PortraitSignature = null,
    float[]? PaletteSignature = null);

public sealed record RawHandCard(
    int HandIndex,
    ClientPoint Center,
    bool IsAffordableLook,
    bool IsRecommended,
    float[]? PortraitSignature = null);

public sealed record RawReplaceSlot(
    int SlotNumber,
    ClientPoint Center,
    double HpRatio,
    float[]? PortraitSignature = null);

public sealed record RawBattleHud(
    double PlayerHpRatio,
    double EnemyHpRatio,
    int? TimerSeconds,
    int? Energy,
    double EnergyConfidence,
    int EnergyCardLitCount,
    bool LeftHudOccluded,
    bool RightHudOccluded,
    bool HasSummonCancelTarget,
    bool IsReplacePromptVisible,
    int? PlayerWaitingDiamonds,
    int? PlayerDeadDiamonds,
    int? EnemyActiveCount,
    int? EnemyWaitingDiamonds,
    IReadOnlyList<RawActiveUnit> PlayerActiveUnits,
    IReadOnlyList<RawHandCard> HandCards,
    IReadOnlyList<RawReplaceSlot> ReplaceSlots,
    bool EnergyTooltipOccluded = false,
    IReadOnlyList<RawActiveUnit>? EnemyActiveUnits = null,
    int? EnemyDeadDiamonds = null,
    bool HandTooltipVisible = false);

public sealed record RawResultInfo(
    bool? IsVictory,
    string? TitleText,
    ClientPoint RematchButton,
    ClientPoint ExitButton,
    bool RematchVisible = true,
    bool ExitVisible = true);

/// <summary>画面识别层单帧输出，无状态、无输入副作用。</summary>
public sealed record RawDuelObservation(
    long FrameId,
    TimeSpan Timestamp,
    DuelPage Page,
    string Diagnostic,
    RawLobbyInfo? Lobby = null,
    RawEditorInfo? Editor = null,
    RawStarterInfo? Starter = null,
    RawBattleHud? Battle = null,
    RawResultInfo? Result = null,
    bool HasWorldInteractPrompt = false);

public sealed record TrackedActiveUnit(
    int SlotIndex,
    double HpRatio,
    DuelCardDescriptor? Card,
    float[]? PortraitSignature);

public sealed record TrackedHandCard(
    int HandIndex,
    ClientPoint Center,
    bool IsRecommended,
    DuelCardDescriptor? Card,
    float[]? PortraitSignature);

public sealed record TrackedReplaceSlot(
    int SlotNumber,
    ClientPoint Center,
    double HpRatio,
    DuelCardDescriptor? Card);

/// <summary>信息汇总层产出的不可变对局状态快照，供策略层与日志回放消费。</summary>
public sealed record DuelState(
    DuelPage Page,
    DuelPage RawPage,
    TimeSpan Timestamp,
    long FrameId,
    IReadOnlyList<DuelCardDescriptor> DeckRoster,
    double PlayerHpRatio,
    double EnemyHpRatio,
    int? TimerSeconds,
    int Energy,
    bool LeftHudOccluded,
    bool RightHudOccluded,
    bool InActionCooldown,
    bool PendingDeployInProgress,
    DuelCardDescriptor? PendingDeployCard,
    DuelDeployZone? PendingDeployZone,
    IReadOnlyList<TrackedActiveUnit> ActiveAllies,
    IReadOnlyList<TrackedHandCard> HandCards,
    int PlayerWaitingCount,
    int PlayerDeadCount,
    int EnemyActiveCount,
    IReadOnlyList<TrackedReplaceSlot> ReplaceSlots,
    RawLobbyInfo? Lobby,
    RawEditorInfo? Editor,
    RawStarterInfo? Starter,
    RawResultInfo? Result,
    IReadOnlySet<int> LockedEditorSlots,
    IReadOnlySet<string> FailedEditorCardKeys,
    int EditorScrollCount,
    int EditorBoxTurnCount,
    int MatchesPlayed,
    int Victories,
    int Defeats,
    int ConsecutiveUnknownFrames,
    bool HasWorldInteractPrompt,
    string? OpponentName,
    IReadOnlySet<string>? AddedEditorCardKeys = null,
    int ReplaceEmptyStreak = 0,
    bool EnergyTooltipOccluded = false,
    IReadOnlySet<string>? RemovedEditorNames = null,
    int ConsecutiveSaveFailures = 0,
    int? AssumedFocusedEmptySlot = null,
    IReadOnlyList<DuelCardDescriptor>? EnemyRoster = null,
    IReadOnlyList<TrackedActiveUnit>? ActiveEnemies = null,
    int EnemyWaitingCount = 0,
    int EnemyDeadCount = 0,
    bool HandTooltipVisible = false,
    bool HandRecheckPending = false);

// ---- 决策对象 ----

public enum LineupActionKind
{
    Wait,
    StartDirectly,
    OpenEditor,
    SelectRightSlot,
    AddLeftCard,
    RemoveRightSlot,
    ScrollLeftDown,
    NextBoxPage,
    SaveLineup
}

public sealed record LineupDecision(
    LineupActionKind Kind,
    ClientPoint? TargetPoint = null,
    int SlotIndex = -1,
    string? CardKey = null,
    DuelCardDescriptor? Card = null,
    string Reason = "");

public enum StarterActionKind
{
    Wait,
    SelectStarter
}

public sealed record StarterDecision(
    StarterActionKind Kind,
    int SlotIndex = -1,
    ClientPoint? TargetPoint = null,
    DuelCardDescriptor? Card = null,
    string Reason = "");

public enum BattleActionKind
{
    Wait,
    DeployCard,
    ClickDeployPoint,
    ConfirmReplace,
    CancelReplace,
    DismissAbandonModal,
    DismissHoverTooltip
}

public sealed record BattleDecision(
    BattleActionKind Kind,
    int HandIndex = -1,
    ClientPoint? HandPoint = null,
    DuelDeployZone Zone = DuelDeployZone.Frontline,
    int ReplaceSlotNumber = -1,
    ClientPoint? ReplacePoint = null,
    DuelCardDescriptor? Card = null,
    string Reason = "",
    bool ParkHandOnly = false);

public enum PostMatchActionKind
{
    Wait,
    DismissLevelUp,
    Rematch,
    ExitToWorld,
    StopHere
}

public sealed record PostMatchDecision(
    PostMatchActionKind Kind,
    ClientPoint? TargetPoint = null,
    string Reason = "");

/// <summary>执行层向汇总层反馈的动作回执。</summary>
public sealed record ActionReceipt(
    bool Succeeded,
    string ActionTag,
    TimeSpan Timestamp,
    bool ConsumedEnergy = false,
    bool TriggeredReplace = false,
    bool CannotModifySlot = false,
    int? EditorSlotIndex = null,
    string? FailedEditorCardKey = null,
    string? AddedEditorCardKey = null,
    int? OccupiedBeforeAction = null,
    bool ScrolledEditor = false,
    bool TurnedEditorBox = false,
    DuelCardDescriptor? DeployedCard = null,
    DuelDeployZone? DeployedZone = null,
    bool ClickedRematch = false,
    bool ClickedExit = false,
    string Message = "",
    string? RemovedEditorCardName = null,
    int? ReplaceSlotNumber = null);

/// <summary>对外调用请求，支持独立实用工具与未来自动寻路/连续挑战调用。</summary>
public sealed record KiboDuelRequest(
    DuelMatchGoalKind GoalKind = DuelMatchGoalKind.UntilVictory,
    int MaxAttempts = 1,
    DuelLineupMode LineupMode = DuelLineupMode.KeepIfReady,
    bool ExitToWorldWhenDone = true,
    bool EnterFromWorldPrompt = false,
    bool SaveDiagnostics = false,
    bool ObserveOnly = false,
    int MaxEditorScrollsPerBox = 6,
    int MaxEditorBoxTurns = 4,
    TimeSpan? MaxTotalDuration = null,
    bool AllowLineupEdits = false);

/// <summary>对外返回的结构化结果。</summary>
public sealed record KiboDuelOutcome(
    DuelOutcomeKind Kind,
    int MatchesPlayed,
    int Victories,
    int Defeats,
    bool ReturnedToWorld,
    string? OpponentName,
    DuelPage FinalPage,
    string Message)
{
    public bool Success => Kind == DuelOutcomeKind.Victory;
}

/// <summary>本地客户端与云游戏共用一套架构，仅通过此时间参数对象区分容差。</summary>
public sealed record KiboDuelTiming(
    TimeSpan PollInterval,
    TimeSpan ClickSettle,
    TimeSpan DeployConfirmTimeout,
    TimeSpan ReplaceConfirmTimeout,
    TimeSpan LoadingTimeout,
    TimeSpan PageTransitionTimeout,
    TimeSpan ActionCooldown,
    TimeSpan SummonOcclusionWindow,
    TimeSpan MaxMatchDuration,
    double TemplateThresholdOffset,
    TimeSpan EditorActionCooldown = default,
    TimeSpan FocusLostBackoff = default,
    TimeSpan ReplaceEntrySettle = default,
    TimeSpan ReplacePostConfirmCooldown = default)
{
    public TimeSpan EffectiveEditorActionCooldown => EditorActionCooldown > TimeSpan.Zero ? EditorActionCooldown : TimeSpan.FromMilliseconds(850);
    public TimeSpan EffectiveFocusLostBackoff => FocusLostBackoff > TimeSpan.Zero ? FocusLostBackoff : TimeSpan.FromMilliseconds(750);
    public TimeSpan EffectiveReplaceEntrySettle => ReplaceEntrySettle > TimeSpan.Zero ? ReplaceEntrySettle : TimeSpan.FromMilliseconds(450);
    public TimeSpan EffectiveReplacePostConfirmCooldown => ReplacePostConfirmCooldown > TimeSpan.Zero ? ReplacePostConfirmCooldown : TimeSpan.FromMilliseconds(2600);

    public static KiboDuelTiming ForMode(ResponseTiming response, bool isCloud) => isCloud
        ? new(
            PollInterval: response.Scale(TimeSpan.FromMilliseconds(220)),
            ClickSettle: response.Scale(TimeSpan.FromMilliseconds(550)),
            DeployConfirmTimeout: response.Scale(TimeSpan.FromMilliseconds(1800)),
            ReplaceConfirmTimeout: response.Scale(TimeSpan.FromMilliseconds(1500)),
            LoadingTimeout: response.Scale(TimeSpan.FromSeconds(75)),
            PageTransitionTimeout: response.Scale(TimeSpan.FromSeconds(18)),
            ActionCooldown: response.Scale(TimeSpan.FromMilliseconds(2700)),
            SummonOcclusionWindow: TimeSpan.FromMilliseconds(2700),
            MaxMatchDuration: TimeSpan.FromMinutes(8),
            TemplateThresholdOffset: -0.05,
            EditorActionCooldown: response.Scale(TimeSpan.FromMilliseconds(1100)),
            FocusLostBackoff: response.Scale(TimeSpan.FromMilliseconds(900)),
            ReplaceEntrySettle: response.Scale(TimeSpan.FromMilliseconds(650)),
            ReplacePostConfirmCooldown: TimeSpan.FromMilliseconds(3200))
        : new(
            PollInterval: response.Scale(TimeSpan.FromMilliseconds(160)),
            ClickSettle: response.Scale(TimeSpan.FromMilliseconds(380)),
            DeployConfirmTimeout: response.Scale(TimeSpan.FromMilliseconds(1300)),
            ReplaceConfirmTimeout: response.Scale(TimeSpan.FromMilliseconds(1100)),
            LoadingTimeout: response.Scale(TimeSpan.FromSeconds(40)),
            PageTransitionTimeout: response.Scale(TimeSpan.FromSeconds(12)),
            ActionCooldown: response.Scale(TimeSpan.FromMilliseconds(2600)),
            SummonOcclusionWindow: TimeSpan.FromMilliseconds(2200),
            MaxMatchDuration: TimeSpan.FromMinutes(7),
            TemplateThresholdOffset: 0.0,
            EditorActionCooldown: response.Scale(TimeSpan.FromMilliseconds(850)),
            FocusLostBackoff: response.Scale(TimeSpan.FromMilliseconds(750)),
            ReplaceEntrySettle: response.Scale(TimeSpan.FromMilliseconds(450)),
            ReplacePostConfirmCooldown: TimeSpan.FromMilliseconds(2600));
}
