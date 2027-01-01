using AzurAssistant.Runtime;
using AzurAssistant.Vision;

namespace AzurAssistant.Game.Combat;

internal readonly record struct CombatCommand(CombatAction Action, int HoldMs = 0);

/// <summary>每次仅处理调度器授权的一帧。Next 不发输入，调用方完成受控输入后才调用 Sent。</summary>
internal sealed class CombatActionExecutor(CombatScheduler scheduler, Action<string>? diagnostic = null)
{
    private CombatInstruction[] _actions = [];
    private CombatRule? _rule;
    private long _group;
    private int _origin, _expected, _index, _sequence, _taps, _candidate, _stable, _confirmed;
    private bool _waiting, _retry, _performed, _failed;
    private int _originHealthFrames;
    private int _readySamples, _coolingSamples, _unknownSamples;
    private TimeSpan _resume, _lastSeen, _switchAfter;
    private TimeSpan? _began, _sentAt;
    private readonly Dictionary<(int Slot, CombatSkill Skill), TimeSpan> _blocked = new();

    internal bool Boundary => _rule != null && !_waiting && _index < _actions.Length &&
        (_index > 0 && _began == null || _taps > 0 && _actions[_index].Kind == InstructionKind.Attack);
    private static TimeSpan Ms(int value) => TimeSpan.FromMilliseconds(value);

    internal void Discard(bool ended = false, string? reason = null)
    {
        if (_rule != null && reason != null)
            diagnostic?.Invoke($"战斗策略 {_rule.Id} 中断，原因={reason}，位置={_candidate}，待确认={_waiting}");
        _rule = null;
        _candidate = _stable = 0;
        if (!ended) return;
        _blocked.Clear();
        _switchAfter = default;
    }

    // 展开数量及嵌套深度已由策略校验器限制。重复块的后置等待在整个块结束后执行一次。
    private static IEnumerable<CombatInstruction> Expand(CombatInstruction[] actions)
    {
        foreach (var item in actions)
        {
            if (item.Kind != InstructionKind.Repeat) { yield return item; continue; }
            for (int i = 0; i < item.Count; i++)
                foreach (var nested in Expand(item.Actions!)) yield return nested;
            if (item.AfterMs > 0) yield return new(InstructionKind.Wait, DurationMs: item.AfterMs);
        }
    }

    private void Start(CombatDecision decision, int slot)
    {
        _rule = decision.Rule!;
        _group = decision.GroupId;
        _origin = _expected = slot;
        var actions = Expand(_rule.Actions).TakeWhile(a => a.Kind != InstructionKind.EndGroup).ToList();
        if (_rule.Target != CombatTarget.Current && (int)_rule.Target != slot)
            actions.Insert(0, new(InstructionKind.Switch, Slot: (int)_rule.Target));
        _actions = actions.ToArray();
        _index = _sequence = 0;
        _performed = _failed = false;
        _resume = TimeSpan.Zero;
        ResetStep();
    }

    private void ResetStep()
    {
        _taps = _confirmed = 0;
        _readySamples = _coolingSamples = _unknownSamples = 0;
        _began = _sentAt = null;
        _waiting = _retry = false;
    }

    private void Advance(TimeSpan now)
    {
        var completed = _actions[_index++];
        _resume = now + Ms(completed.AfterMs);
        ResetStep();
        // 已换到支援位后，保留明确的单技能回切尾段，避免下一组将支援位当作起点。
        // 使用实际展开的动作，不按模板名称、规则编号或角色位置判断。
        if (_expected != _origin && _actions[^1].Kind == InstructionKind.Return &&
            ((_index == _actions.Length - 2 && completed.Kind == InstructionKind.Switch &&
              _actions[_index].Kind is InstructionKind.E or InstructionKind.Q or InstructionKind.R) ||
             (_index == _actions.Length - 1 && completed.Kind is InstructionKind.E or InstructionKind.Q or InstructionKind.R)))
            scheduler.ProtectSupportReturn(_group);
        if (_index == _actions.Length && now >= _resume) Complete();
    }

    private void Complete()
    {
        scheduler.Complete(_group, _failed ? CombatOutcome.Failed :
            _performed ? CombatOutcome.Confirmed : CombatOutcome.Skipped);
        _rule = null;
    }

    private void Report(CombatOutcome outcome, bool final = false, int slot = 0, CombatSkill? skill = null) =>
        scheduler.Report(new(_group, ++_sequence, outcome, final, slot, skill));

    private bool TryReturnAfterTimeout(TimeSpan now)
    {
        if (_origin == _expected || scheduler.Switches.Blocked(_origin)) return false;
        // 只执行本段明确要求的回切，不跨下一次换人或显式结束，不再派发技能。
        for (int i = _index + 1; i < _actions.Length; i++)
        {
            if (_actions[i].Kind == InstructionKind.Switch) return false;
            if (_actions[i].Kind != InstructionKind.Return) continue;
            scheduler.BeginReturnAfterTimeout(_group);
            _actions = [_actions[i]];
            _index = 0;
            _failed = true;
            ResetStep();
            _stable = 0;
            Trace("技能超时后回切", now);
            return true;
        }
        return false;
    }

    private void Fail(TimeSpan now, bool allowSkip, bool timedOut = true)
    {
        Trace(timedOut ? "超时" : "位置不符", now);
        // 切人未确认或实际位置偏离时，即使配置了跳过也不向其他角色发送后续技能。
        bool skip = allowSkip && _rule!.Failure == CombatFailure.Skip;
        if (timedOut && !skip && _actions[_index].Kind is (InstructionKind.E or InstructionKind.Q or InstructionKind.R) &&
            TryReturnAfterTimeout(now)) return;
        Report(timedOut && !skip ? CombatOutcome.TimedOut : CombatOutcome.Failed, !skip);
        _failed = true;
        if (skip) Advance(now);
        else _rule = null;
    }

    internal CombatCommand? Next(CombatDecision decision, CombatPanel panel, TimeSpan now)
    {
        if (decision.Kind is CombatDecisionKind.Cancel or CombatDecisionKind.Stop) { Discard(reason: decision.Reason); return null; }
        if (decision.Kind is not (CombatDecisionKind.Start or CombatDecisionKind.Continue))
        {
            _confirmed = _stable = 0;
            return null;
        }
        if (decision.Kind == CombatDecisionKind.Start) Start(decision, panel.Slot);
        if (_rule is null || decision.GroupId != _group) throw new InvalidOperationException("战斗动作组已失效。");
        if (_candidate != panel.Slot || now - _lastSeen > Ms(500))
        {
            _candidate = panel.Slot;
            _stable = _confirmed = 0;
        }
        _lastSeen = now;
        _stable++;
        _originHealthFrames = scheduler.HealthVisible(_origin) ? Math.Min(_stable, _originHealthFrames + 1) : 0;
        if (now < _resume) return null;
        if (_index == _actions.Length) { Complete(); return null; }

        var action = _actions[_index];
        var kind = action.Kind;
        _began ??= now;
        var age = now - _began.Value;
        bool change = kind is InstructionKind.Switch or InstructionKind.Return;
        bool cast = kind is InstructionKind.E or InstructionKind.Q or InstructionKind.R;
        int destination = kind == InstructionKind.Return ? _origin : action.Slot ?? 0;
        var timeout = action.TimeoutMs is { } limit ? Ms(limit) :
            change ? SlotRotation.SwitchTimeout : Ms(2400);
        if (_stable < 2) return null;
        if (decision.GroupDeadline is { } deadline && kind == InstructionKind.HeavyAttack &&
            now + Ms(action.DurationMs!.Value) > deadline)
        {
            Fail(now, false);
            return null;
        }
        if (change)
        {
            if (panel.Slot == destination)
            {
                Trace(_waiting ? "确认" : "已在目标位", now);
                if (_waiting)
                {
                    bool returned = kind == InstructionKind.Return;
                    scheduler.Report(new(_group, ++_sequence, CombatOutcome.Confirmed, Slot: destination), returned);
                    // 同一动作组内也可能在回切后直接指定下一位。
                    if (returned) _switchAfter = now + CombatSimulation.ReturnRecovery;
                    _performed = true;
                }
                else Report(CombatOutcome.Skipped);
                _expected = destination;
                Advance(now);
                return null;
            }
            if (panel.Slot != _expected) { Fail(now, false, false); return null; }
            // 组内显式切换、重复和回切也要复核，不能把后续技能发给错误的角色。
            if (!_waiting && scheduler.Switches.Blocked(destination))
            {
                Trace("号位暂停切入", now);
                Report(CombatOutcome.Cancelled, true);
                _rule = null;
                return null;
            }
            if (_waiting)
            {
                if (now - _sentAt < timeout) return null;
                // 默认支援收尾只补一次回切。连续两帧仍是支援位，且两帧都看见原位血条才允许。
                // 不扩展自定义期限，不重放技能，也不改变试探、普通换人和显式重试策略。
                bool restore = kind == InstructionKind.Return && _index > 0 && _index == _actions.Length - 1 &&
                    _rule.Failure == CombatFailure.EndGroup && action.TimeoutMs == null &&
                    _actions[_index - 1].Kind is (InstructionKind.E or InstructionKind.Q or InstructionKind.R) &&
                    _originHealthFrames >= 2;
                if ((!restore && _rule.Failure != CombatFailure.RetryOnce) || _retry ||
                    scheduler.Switches.IsProbe(destination) || scheduler.Switches.Blocked(destination))
                {
                    scheduler.SwitchFailed(destination);
                    Fail(now, false);
                    return null;
                }
                // 仅连续确认仍在原位且保护期已过，才能重试一次。共用同一个待确认请求。
                if (now < _switchAfter) return null;
                if (restore) Trace("原位仍有血条，复核后补回切", now);
                _retry = true;
            }
            if (now < _switchAfter) return null;
            return new(CombatAction.Slot1 + (destination - 1));
        }
        if (panel.Slot != _expected) { Fail(now, false, false); return null; }
        if (cast)
        {
            var key = Button(kind);
            var skill = Skill(kind);
            bool? ready = panel.Available(key);
            if (_waiting)
            {
                if (ready == true) _readySamples++;
                else if (ready == false) _coolingSamples++;
                else _unknownSamples++;
                _confirmed = ready == false ? _confirmed + 1 : 0;
                if (_confirmed >= 2)
                {
                    Trace("冷却确认", now);
                    Report(CombatOutcome.Confirmed, slot: _expected, skill: skill);
                    _blocked[(_expected, skill)] = now + Ms(2500);
                    _performed = true;
                    Advance(now);
                }
                else if (now - _sentAt >= timeout) Fail(now, true);
                return null;
            }
            if (ready is null)
            {
                if (age >= timeout) Fail(now, true);
                return null;
            }
            if (ready == false || now < _blocked.GetValueOrDefault((_expected, skill)))
            {
                if (action.OnlyIfReady != false) { Trace("冷却或保护期跳过", now); Report(CombatOutcome.Skipped); Advance(now); }
                else if (age >= timeout) Fail(now, true);
                return null;
            }
            return new(key);
        }
        switch (kind)
        {
            case InstructionKind.Attack:
                if (_taps != 0 && action.DurationMs is { } window && now - _sentAt >= Ms(window))
                { Advance(now); return null; }
                return new(CombatAction.Attack, 22);
            case InstructionKind.HeavyAttack:
                return new(CombatAction.HeavyAttack, action.DurationMs!.Value);
            case InstructionKind.Wait:
                if (age >= Ms(action.DurationMs!.Value)) { _performed = true; Advance(now); }
                break;
            case InstructionKind.WaitUntil:
                if (scheduler.Test(action.Until!) == true) { _performed = true; Advance(now); }
                else if (age >= timeout)
                {
                    if (!_retry && _rule.Failure == CombatFailure.RetryOnce) { _retry = true; _began = now; }
                    else Fail(now, true);
                }
                break;
            default: throw new InvalidOperationException("不支持的战斗指令。");
        }
        return null;
    }

    private void Trace(string stage, TimeSpan now)
    {
        if (diagnostic == null) return;
        var step = _actions[_index];
        int target = step.Kind == InstructionKind.Return ? _origin : step.Slot ?? _expected;
        var samples = _waiting && step.Kind is (InstructionKind.E or InstructionKind.Q or InstructionKind.R)
            ? $"，可用/冷却/未知={_readySamples}/{_coolingSamples}/{_unknownSamples}" : "";
        diagnostic($"战斗动作 {_rule!.Id} {step.Kind} {stage}，任务时钟={now.TotalMilliseconds:F0}ms，" +
            $"原位={_expected}，目标={target}，观测={_candidate}，稳定位帧={_stable}，冷却帧={_confirmed}，" +
            $"已发={_waiting}，等待={(_sentAt is { } sent ? now - sent : TimeSpan.Zero).TotalMilliseconds:F0}ms，组起点={_origin}{samples}");
    }

    internal void Sent(CombatCommand command, TimeSpan now)
    {
        var action = _actions[_index];
        if (action.Kind is InstructionKind.Switch or InstructionKind.Return)
        {
            int destination = action.Kind == InstructionKind.Return ? _origin : action.Slot!.Value;
            if (!_waiting) Report(CombatOutcome.Sent, slot: destination);
            _waiting = true;
            _sentAt = now;
            _switchAfter = now + SlotRotation.SwitchTimeout;
            if (diagnostic != null) Trace($"按键已发 {command.Action}", now);
            _stable = 0;
        }
        else if (action.Kind is InstructionKind.E or InstructionKind.Q or InstructionKind.R)
        {
            var skill = Skill(action.Kind);
            Report(CombatOutcome.Sent, slot: _expected, skill: skill);
            _waiting = true;
            _sentAt = now;
            _blocked[(_expected, skill)] = now + Ms(2500);
            if (diagnostic != null) Trace($"按键已发 {command.Action}", now);
        }
        else
        {
            // 鼠标回执仅代表这一按已经松开，不推断伤害或命中。
            Report(CombatOutcome.Sent, slot: _expected);
            Report(CombatOutcome.Confirmed, slot: _expected);
            _performed = true;
            _sentAt ??= now;
            _taps++;
            // 不可预知的抢占也不能在最后一击刚松开时切人。确认窗仍从实际发键开始。
            if (command.Action == CombatAction.Attack && _switchAfter < now + CombatSimulation.AttackRecovery)
                _switchAfter = now + CombatSimulation.AttackRecovery;
            if (command.Action == CombatAction.HeavyAttack || action.Count == _taps) Advance(now);
            else _resume = now + Ms(30);
        }
    }

    private static CombatSkill Skill(InstructionKind kind) => kind switch
    {
        InstructionKind.E => CombatSkill.E, InstructionKind.Q => CombatSkill.Q,
        InstructionKind.R => CombatSkill.R, _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static CombatAction Button(InstructionKind kind) => kind switch
    {
        InstructionKind.E => CombatAction.E, InstructionKind.Q => CombatAction.Q,
        InstructionKind.R => CombatAction.R, _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };
}
