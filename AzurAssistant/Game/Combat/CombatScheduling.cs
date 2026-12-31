using AzurAssistant.Runtime;

namespace AzurAssistant.Game.Combat;

/// <summary>时间均来自可暂停的任务时钟。At 为时钟上的绝对时刻，窗口采集时间仅用来拒绝旧帧。</summary>
internal sealed record CombatRuleHistory(TimeSpan? LastAttempt = null, TimeSpan? LastSuccess = null,
    int Completions = 0, int Failures = 0, TimeSpan? RetryAt = null);

internal enum CombatDecisionKind { Wait, Start, Continue, Break, Cancel, Stop }
internal sealed record CombatRuleCheck(string Id, bool Selected, string Reason, TimeSpan? NextCheckAt);
internal sealed record CombatDecision(CombatDecisionKind Kind, string Reason,
    CombatRule? Rule = null, long GroupId = 0, CombatInstruction? NextAction = null,
    TimeSpan? NextCheckAt = null, IReadOnlyList<CombatRuleCheck>? Checks = null,
    TimeSpan? GroupDeadline = null)
{
    public string? RuleId => Rule?.Id;
}

/// <summary>按本场起点为零的时间轴手工预览。未提供的技能、锁定及历史结果为未知。</summary>
internal sealed record CombatSimulationInput(int Slot = 1, bool? E = null, bool? Q = null, bool? R = null,
    bool? Locked = null, bool? HasTarget = true, bool BreakPrompt = false,
    TimeSpan Elapsed = default, TimeSpan? OnField = null,
    IReadOnlyDictionary<string, CombatRuleHistory>? History = null,
    IReadOnlyDictionary<(int Slot, CombatSkill Skill), TimeSpan>? SkillSuccess = null,
    bool? LastActionSucceeded = null, bool? LastRuleSucceeded = null,
    TimeSpan? ConfirmedReturnAt = null);

internal enum CombatGate { Running, Paused, Unfocused, Stop, SpecialStop, Ended }

/// <summary>HasTarget 由调用方根据当前入口的目标证据授权。Boundary 仅在执行器已释放输入的动作间隙为真。</summary>
internal readonly record struct CombatTick(TimeSpan Elapsed, CombatObservation? Observation,
    bool? HasTarget, CombatGate Gate = CombatGate.Running, bool Boundary = false);

internal enum CombatOutcome { Attempted, Sent, Confirmed, Skipped, Failed, TimedOut, Cancelled }

/// <summary>组内序号从 1 递增，已发出与已确认使用同一槽位和技能。Final 表示本组完成并释放输入。</summary>
internal readonly record struct CombatReceipt(long GroupId, int Sequence, CombatOutcome Outcome,
    bool Final = false, int Slot = 0, CombatSkill? Skill = null);

internal readonly record struct CombatScheduleEvent(long GroupId, string RuleId, TimeSpan At,
    CombatOutcome Outcome, int Slot = 0, CombatSkill? Skill = null);
