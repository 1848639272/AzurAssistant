using AzurAssistant.Runtime;
using AzurAssistant.Vision;

namespace AzurAssistant.Game.Combat;

/// <summary>一个决策周期内的只读视图。时刻与间隔均使用任务时钟，技能观测仅对当前位有效。</summary>
internal readonly record struct CombatEvaluation(
    TimeSpan Now, TimeSpan Started, TimeSpan? Entered, CombatPanel Panel, bool? HasTarget,
    bool? Locked, bool BreakPrompt, bool? LastAction, bool? LastRule,
    IReadOnlyDictionary<string, CombatRuleHistory> History,
    IReadOnlyDictionary<(int Slot, CombatSkill Skill), TimeSpan> Skills)
{
    internal int BlockedSlots { get; init; }
    internal bool Blocked(int slot) => (BlockedSlots & (1 << slot)) != 0;

    internal bool? Available(CombatSkill skill) => Panel.Slot is < 1 or > 3 ? null : skill switch
    {
        CombatSkill.E => Panel.E, CombatSkill.Q => Panel.Q, CombatSkill.R => Panel.R, _ => null
    };

    internal static TimeSpan? Earlier(TimeSpan? a, TimeSpan? b) =>
        a is null || b < a ? b : a;

    internal ConditionResult Evaluate(CombatCondition condition)
    {
        var kind = condition.Kind;
        if (kind is ConditionKind.All or ConditionKind.Any)
        {
            bool all = kind == ConditionKind.All;
            bool? value = all;
            TimeSpan? next = null;
            foreach (var child in condition.Children!)
            {
                var item = Evaluate(child);
                next = Earlier(next, item.Next);
                value = all ? value & item.Value : value | item.Value;
            }
            return new(value, next);
        }
        if (kind == ConditionKind.Not)
        {
            var inner = Evaluate(condition.Children![0]);
            return new(!inner.Value, inner.Next);
        }

        int threshold = condition.Value.GetValueOrDefault();
        var history = condition.RuleId is { } id ? History.GetValueOrDefault(id) : null;
        return kind switch
        {
            ConditionKind.Always => new(true),
            ConditionKind.ActiveSlot => new(Panel.Slot is >= 1 and <= 3 ? Panel.Slot == condition.Slot : null),
            ConditionKind.SkillReady => new(Available(condition.Skill!.Value)),
            ConditionKind.SkillCooling => new(!Available(condition.Skill!.Value)),
            ConditionKind.HasTarget => new(HasTarget),
            ConditionKind.Locked => new(Locked),
            ConditionKind.BreakPrompt => new(BreakPrompt),
            ConditionKind.BattleElapsed => Reached(Started, threshold),
            ConditionKind.OnFieldElapsed => Reached(Entered, threshold),
            ConditionKind.SinceAttempt => Reached(history?.LastAttempt, threshold),
            ConditionKind.SinceSuccess => Reached(history?.LastSuccess, threshold),
            ConditionKind.SinceSkillSuccess => Reached(
                Skills.TryGetValue((condition.Slot!.Value, condition.Skill!.Value), out var at) ? at : null, threshold),
            ConditionKind.CompletionCount => new((history?.Completions ?? 0) >= threshold),
            ConditionKind.LastActionSucceeded => new(LastAction),
            ConditionKind.LastRuleSucceeded => new(LastRule),
            _ => new(null)
        };
    }

    private ConditionResult Reached(TimeSpan? start, int threshold)
    {
        if (start is null || start > Now) return new(null);
        var due = start.Value + TimeSpan.FromMilliseconds(threshold);
        return Now >= due ? new(true) : new(false, due);
    }
}

internal readonly record struct ConditionResult(bool? Value, TimeSpan? Next = null);
