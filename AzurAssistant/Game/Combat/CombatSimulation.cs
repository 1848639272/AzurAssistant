using AzurAssistant.Runtime;
using AzurAssistant.Vision;

namespace AzurAssistant.Game.Combat;

/// <summary>仅做一次规则选择，无取帧、输入或持久化。预览与实际调度共享判断及首动作提示。</summary>
internal static class CombatSimulation
{
    // 普攻键松开后仍有出招动作。仅在即将切人时预留间隙，不提前执行高优先级规则。
    internal static readonly TimeSpan AttackRecovery = TimeSpan.FromMilliseconds(450);
    // 回到原位后可能仍在入场动作中。只推迟下一次切人，普通技能和非切人组不受此间隔限制。
    internal static readonly TimeSpan ReturnRecovery = TimeSpan.FromMilliseconds(2250);

    internal static CombatDecision Preview(CombatStrategy strategy, CombatSimulationInput input)
    {
        CombatStrategyValidator.Validate(strategy);
        if (input.Slot is < 0 or > 3 || input.Elapsed < TimeSpan.Zero ||
            input.OnField < TimeSpan.Zero || input.OnField > input.Elapsed ||
            input.ConfirmedReturnAt < TimeSpan.Zero || input.ConfirmedReturnAt > input.Elapsed)
            throw new ArgumentOutOfRangeException(nameof(input), "请核对当前位、本场时间和出战时长。");
        var history = new Dictionary<string, CombatRuleHistory>(StringComparer.OrdinalIgnoreCase);
        if (input.History is not null)
            foreach (var (id, item) in input.History)
            {
                if (item.Completions < 0 || item.Failures < 0 || item.LastAttempt > input.Elapsed ||
                    item.LastSuccess > input.Elapsed || item.LastAttempt < TimeSpan.Zero || item.LastSuccess < TimeSpan.Zero)
                    throw new ArgumentException("规则历史不能是负数或来自未来。", nameof(input));
                history.Add(id, item);
            }
        if (input.SkillSuccess?.Any(item => item.Key.Slot is < 1 or > 3 ||
            !Enum.IsDefined(item.Key.Skill) || item.Value < TimeSpan.Zero || item.Value > input.Elapsed) == true)
            throw new ArgumentException("请检查技能所属槽位和上次成功时间。", nameof(input));
        var view = new CombatEvaluation(input.Elapsed, TimeSpan.Zero,
            input.Slot == 0 ? null : input.Elapsed - input.OnField,
            new CombatPanel(input.Slot, input.R, input.E, input.Q), input.HasTarget, input.Locked,
            input.BreakPrompt, input.LastActionSucceeded, input.LastRuleSucceeded, history,
            input.SkillSuccess ?? new Dictionary<(int, CombatSkill), TimeSpan>());
        var guard = Guard(view);
        if (guard is not null)
            return guard with { Checks = strategy.Rules.Select(r =>
                new CombatRuleCheck(r.Id, false, guard.Reason, null)).ToArray() };
        return Select(strategy.Rules, view, explain: true, returnedAt: input.ConfirmedReturnAt);
    }

    internal static CombatDecision? Guard(in CombatEvaluation view)
    {
        if (view.HasTarget != true)
            return new(CombatDecisionKind.Wait, view.HasTarget == false ? "没有有效目标" : "目标待确认");
        if (view.Panel.Slot is < 1 or > 3)
            return new(CombatDecisionKind.Wait, "出战位未知");
        if (view.BreakPrompt) return new(CombatDecisionKind.Break, "破韧提示优先");
        return null;
    }

    internal static CombatDecision Select(CombatRule[] rules, in CombatEvaluation view,
        HashSet<string>? served = null, bool explain = false, TimeSpan? returnedAt = null)
    {
        List<CombatRuleCheck>? checks = explain ? new(rules.Length) : null;
        CombatRule? first = null, deferred = null;
        TimeSpan? next = null;
        foreach (var rule in rules)
        {
            var status = Check(rule, view);
            next = CombatEvaluation.Earlier(next, status.Next);
            if (status.Reason is not null)
                checks?.Add(new(rule.Id, false, status.Reason, status.Next));
            else if (served?.Contains(rule.Id) == true)
                deferred ??= rule;
            else if (first is null)
            {
                first = rule;
                if (!explain) break;
                checks!.Add(new(rule.Id, true, "条件满足，优先级最高", null));
            }
            else checks?.Add(new(rule.Id, false, "已有更高优先级的规则满足", null));
        }
        // 无间隔且不限次数的组成功后，让其他已就绪的规则各获得一次机会。
        if (first is null && deferred is not null)
        {
            served!.Clear();
            first = deferred;
        }
        // 在建组前等待，既不占用尝试次数，也不沿用先前的条件和目标授权。
        var returnUntil = returnedAt + ReturnRecovery;
        if (returnUntil > view.Now && first != null &&
            FirstAction(first, view.Panel.Slot) is { Kind: InstructionKind.Switch, Slot: { } destination } &&
            destination != view.Panel.Slot)
        {
            const string reason = "刚回到原位，等待入场动作结束后复核切人";
            if (checks != null)
                checks[Array.IndexOf(rules, first)] = new(first.Id, false, reason, returnUntil);
            return new(CombatDecisionKind.Wait, reason,
                NextCheckAt: CombatEvaluation.Earlier(next, returnUntil), Checks: checks);
        }
        var reserveUntil = view.Now + AttackRecovery;
        if (returnUntil > reserveUntil) reserveUntil = returnUntil.Value;
        if (first is { Target: CombatTarget.Current, Interruption: CombatInterruption.BetweenActions,
                Actions: [{ Kind: InstructionKind.Attack }] } && next <= reserveUntil)
        {
            foreach (var prior in rules)
            {
                if (ReferenceEquals(prior, first)) break;
                if (served?.Contains(prior.Id) == true || !prior.Enabled ||
                    FirstAction(prior, view.Panel.Slot) is not { Kind: InstructionKind.Switch, Slot: { } slot } ||
                    slot == view.Panel.Slot || Check(prior, view).Next is not { } due ||
                    due <= view.Now || due > reserveUntil ||
                    Check(prior, view with { Now = due }).Reason != null) continue;
                const string reason = "即将切人，暂不插入普攻";
                if (checks != null)
                    checks[Array.IndexOf(rules, first)] = new(first.Id, false, reason, due);
                return new(CombatDecisionKind.Wait, reason, NextCheckAt: next, Checks: checks);
            }
        }
        return first is null
            ? new(CombatDecisionKind.Wait, "暂无可执行规则", NextCheckAt: next, Checks: checks)
            : new(CombatDecisionKind.Start, "按优先级执行", first,
                NextAction: FirstAction(first, view.Panel.Slot), NextCheckAt: view.Now, Checks: checks);
    }

    // 只在执行器报告的动作间隙调用。已让出本轮的常驻规则不能马上抢回执行权。
    internal static bool HigherPriorityReady(CombatRule[] rules, CombatRule active,
        in CombatEvaluation view, HashSet<string> served)
    {
        foreach (var rule in rules)
        {
            if (ReferenceEquals(rule, active)) break;
            if (!served.Contains(rule.Id) && Check(rule, view).Reason == null) return true;
        }
        return false;
    }

    private static (string? Reason, TimeSpan? Next) Check(CombatRule rule, in CombatEvaluation view)
    {
        if (!rule.Enabled) return ("规则已停用", null);
        if (view.BlockedSlots != 0 &&
            FirstAction(rule, view.Panel.Slot) is { Kind: InstructionKind.Switch, Slot: { } slot } &&
            slot != view.Panel.Slot && view.Blocked(slot))
            return ("该号位连续切换未确认", null);
        var past = view.History.GetValueOrDefault(rule.Id);
        if ((past?.Completions ?? 0) >= rule.MaxCompletions) return ("已达到完成次数上限", null);
        var due = view.Started + TimeSpan.FromMilliseconds(rule.FirstDelayMs);
        string reason = "尚未到首次执行时间";
        if (past?.LastAttempt + TimeSpan.FromMilliseconds(rule.MinIntervalMs) is { } attempt && attempt > due)
        {
            due = attempt;
            reason = "尚未达到最短间隔";
        }
        if (past?.RetryAt is { } retry && retry > due)
        {
            due = retry;
            reason = "上次未完成，等待重试";
        }
        if (view.Now < due) return (reason, due);
        var condition = view.Evaluate(rule.When);
        if (condition.Value != true)
            return (condition.Value is null ? "条件所需的画面或历史未知" : "条件未满足", condition.Next);

        // 只有一个技能的组在不可执行时让给下一个候选。多动作组由执行器按动作逐项复核。
        if (rule.Actions is [var first] && (rule.Target == CombatTarget.Current || (int)rule.Target == view.Panel.Slot) &&
            first.Kind is InstructionKind.E or InstructionKind.Q or InstructionKind.R)
        {
            var skill = first.Kind switch
            {
                InstructionKind.E => CombatSkill.E, InstructionKind.Q => CombatSkill.Q, _ => CombatSkill.R
            };
            var ready = view.Available(skill);
            if (ready is null) return ("当前技能状态未知", null);
            if (!ready.Value && first.OnlyIfReady != false) return ("当前技能冷却中", null);
            if (view.Skills.TryGetValue((view.Panel.Slot, skill), out var last))
            {
                // 确认后的短时亮起可能是显示残留。之后仍以新画面为准，不推算冷却。
                var until = last + TimeSpan.FromMilliseconds(2500);
                if (view.Now < until) return ("刚确认过该技能，等待画面更新", until);
            }
        }
        return (null, null);
    }

    private static CombatInstruction FirstAction(CombatRule rule, int slot)
    {
        if (rule.Target != CombatTarget.Current && (int)rule.Target != slot)
            return new(InstructionKind.Switch, Slot: (int)rule.Target);
        var first = rule.Actions[0];
        while (first.Kind == InstructionKind.Repeat) first = first.Actions![0];
        return first;
    }
}
