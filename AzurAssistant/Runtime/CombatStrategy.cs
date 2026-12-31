namespace AzurAssistant.Runtime;

/// <summary>规则按数组顺序选择，引用使用稳定 ID。所有时间均为毫秒。</summary>
internal sealed record CombatStrategy(string Name, CombatRule[] Rules, string? Author = null,
    string? Description = null, int Version = 3);

internal enum CombatTarget { Current, Slot1, Slot2, Slot3 }
internal enum CombatInterruption { BetweenActions, EmergencyOnly, AfterGroup }
internal enum CombatFailure { EndGroup, Skip, RetryOnce }
internal enum CombatSkill { E, Q, R }

/// <summary>最小间隔从上一次尝试算起，完成次数只统计成功的组。目标位置是组开始前需确认的位置。</summary>
internal sealed record CombatRule(string Id, string Name, CombatCondition When, CombatInstruction[] Actions,
    CombatTarget Target = CombatTarget.Current, bool Enabled = true, int FirstDelayMs = 0, int MinIntervalMs = 0,
    int? MaxCompletions = null, CombatInterruption Interruption = CombatInterruption.BetweenActions,
    CombatFailure Failure = CombatFailure.EndGroup);

internal enum ConditionKind
{
    Always, All, Any, Not, ActiveSlot, SkillReady, SkillCooling, HasTarget, Locked, BreakPrompt,
    BattleElapsed, OnFieldElapsed, SinceAttempt, SinceSuccess, SinceSkillSuccess, CompletionCount,
    LastActionSucceeded, LastRuleSucceeded
}

/// <summary>Value 为下限。技能就绪与冷却只读取当前位。未开始的时间记录不视为成功。</summary>
internal sealed record CombatCondition(ConditionKind Kind, int? Slot = null, CombatSkill? Skill = null,
    int? Value = null, string? RuleId = null, CombatCondition[]? Children = null);

internal enum InstructionKind { Switch, Return, Attack, HeavyAttack, E, Q, R, Wait, WaitUntil, Repeat, EndGroup }

/// <summary>持续普攻与指定次数二选一。等待时间、确认超时与动作后等待互相独立。</summary>
internal sealed record CombatInstruction(InstructionKind Kind, int? Slot = null, int? DurationMs = null,
    int? Count = null, int AfterMs = 0, int? TimeoutMs = null, bool? OnlyIfReady = null,
    CombatCondition? Until = null, CombatInstruction[]? Actions = null);

internal sealed record StrategyIssue(string Code, string Path, string Message, bool Warning = false);
