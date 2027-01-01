using AzurAssistant.Runtime;

namespace AzurAssistant.Game.Combat;

/// <summary>
/// 单个任务持有一个调度器。调用方只在 Start 创建执行组，Continue 交回原组，
/// Wait 不授权新输入，Cancel 与 Stop 优先释放输入。执行器负责每一步的画面复核。
/// </summary>
internal sealed class CombatScheduler
{
    private readonly CombatRule[] _rules;
    private readonly Action<string> _log;
    internal SwitchMonitor Switches { get; }
    internal bool HealthVisible(int slot) => _view != null && _latest != null && (_latest.VisibleHealth & (1 << slot)) != 0;
    internal void SwitchFailed(int slot) => Switches.Failed(slot, _now, _log);
    private readonly TimeSpan _maximum;
    private readonly Action<CombatScheduleEvent>? _record;
    private readonly Dictionary<string, CombatRuleHistory> _history = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(int Slot, CombatSkill Skill), TimeSpan> _skills = new();
    private readonly HashSet<string> _served = new(StringComparer.OrdinalIgnoreCase);
    private CombatObservation? _latest;
    private CombatEvaluation? _view;
    private TimeSpan? _start, _entered, _returnedAt;
    private TimeSpan _now, _breakAfter;
    private bool _stopped, _breakVisible;
    private bool? _lastAction, _lastRule;
    private int _slot;
    private long _sequence;
    private Group? _active;

    private sealed class Group(CombatRule rule, long id, TimeSpan deadline)
    {
        public readonly CombatRule Rule = rule;
        public readonly long Id = id;
        public TimeSpan Deadline = deadline;
        public bool ReturningAfterTimeout;
        public bool FinishingSupport;
        public int Sequence;
        public CombatReceipt? Pending;
    }

    internal CombatScheduler(CombatStrategy strategy, Action<CombatScheduleEvent>? record = null,
        TimeSpan? maximumGroupTime = null, SwitchMonitor? switches = null, Action<string>? log = null)
    {
        CombatStrategyValidator.Validate(strategy);
        // 编辑器修改规则或动作数组时，运行中的策略仍使用开场快照。
        _rules = strategy.Rules.Select(rule => rule with
        {
            Actions = CopyActions(rule.Actions), When = CopyCondition(rule.When)
        }).ToArray();
        _record = record;
        Switches = switches ?? new();
        _log = log ?? (_ => { });
        _maximum = maximumGroupTime ?? TimeSpan.FromSeconds(45);
        if (_maximum <= TimeSpan.Zero || _maximum > TimeSpan.FromMinutes(5))
            throw new ArgumentOutOfRangeException(nameof(maximumGroupTime));
    }

    private static CombatInstruction[] CopyActions(CombatInstruction[] items) =>
        items.Select(a => a with
        {
            Until = a.Until == null ? null : CopyCondition(a.Until),
            Actions = a.Actions == null ? null : CopyActions(a.Actions)
        }).ToArray();

    private static CombatCondition CopyCondition(CombatCondition condition) =>
        condition with { Children = condition.Children?.Select(CopyCondition).ToArray() };

    internal CombatRuleHistory History(string ruleId) => _history.GetValueOrDefault(ruleId) ?? new();

    // 条件等待只在本次可用观察上求值，重复帧、失焦、遮挡等不能继续借用上一帧。
    internal bool? Test(CombatCondition condition) => _view?.Evaluate(condition).Value;

    internal CombatDecision Decide(CombatTick tick, CombatReceipt? receipt = null)
    {
        _view = null;
        if (_stopped || tick.Gate is CombatGate.Stop or CombatGate.SpecialStop)
        {
            _stopped = true;
            return Interrupt(CombatDecisionKind.Stop, tick.Gate == CombatGate.SpecialStop ? "发现特殊奇波" : "任务停止");
        }

        var frame = tick.Observation;
        bool fresh = frame != null && IsNew(frame);
        if (tick.Gate != CombatGate.Running)
        {
            if (fresh) _latest = frame;
            if (tick.Elapsed > _now) _now = tick.Elapsed;
            var result = Interrupt(CombatDecisionKind.Wait, tick.Gate switch
            {
                CombatGate.Ended => "确认脱战", CombatGate.Paused => "暂停", _ => "失去焦点"
            });
            _slot = 0;
            _entered = null;
            if (tick.Gate == CombatGate.Ended) EndBattle();
            return result;
        }
        if (tick.Elapsed < _now) return new(CombatDecisionKind.Wait, "任务时钟倒退");
        _now = tick.Elapsed;
        if (_active is { } expired && _now >= expired.Deadline)
        {
            if (fresh) _latest = frame;
            Finish(expired, CombatOutcome.TimedOut);
            return new(CombatDecisionKind.Cancel, "动作组已超时", expired.Rule, expired.Id);
        }
        // 发出记录属于前一次已授权的动作，动画遮住 HUD 或下一帧尚未到达时也要保留。
        // 只有新观察可以确认结果或授权下一步。
        if (_active is { } sending && receipt is { Outcome: CombatOutcome.Sent } sent &&
            sent.GroupId == sending.Id && sent.Sequence > sending.Sequence && !Accept(sending, sent))
            return Interrupt(CombatDecisionKind.Cancel, "动作发出记录不匹配");
        if (frame is null || !fresh) return new(CombatDecisionKind.Wait, "等待新帧", GroupDeadline: _active?.Deadline);
        var prior = _latest;
        _latest = frame;
        if (prior != null && (prior.Generation != frame.Generation || prior.Viewport != frame.Viewport))
        {
            _slot = 0;
            _entered = null;
            if (_active != null) return Interrupt(CombatDecisionKind.Cancel, "执行代次或视口改变");
        }
        if (tick.HasTarget == false) return Interrupt(CombatDecisionKind.Wait, "没有有效目标");
        if (tick.HasTarget is null) return new(CombatDecisionKind.Wait, "目标待确认", GroupDeadline: _active?.Deadline);
        _start ??= _now;
        if (frame.Panel.Slot is < 1 or > 3)
            return new(CombatDecisionKind.Wait, "出战位未知", GroupDeadline: _active?.Deadline);
        if (_slot != frame.Panel.Slot)
        {
            _returnedAt = null;
            _slot = frame.Panel.Slot;
            _entered = _now;
        }

        if (_active is { } current && receipt is { } update &&
            current.Id == update.GroupId && update.Sequence > current.Sequence)
        {
            if (!Accept(current, update))
                return Interrupt(CombatDecisionKind.Cancel, "动作回执不匹配");
        }
        Switches.Observe(frame.Panel.Slot, _now, _log, frame.VisibleHealth);
        var view = new CombatEvaluation(_now, _start.Value, _entered, frame.Panel, tick.HasTarget,
            frame.ConfirmedLock, frame.BreakPrompt, _lastAction, _lastRule, _history, _skills)
            { BlockedSlots = Switches.BlockedMask };
        _view = view;
        if (!frame.BreakPrompt) _breakVisible = false;
        if (frame.BreakPrompt && !_breakVisible && _now >= _breakAfter &&
            (_active == null || (tick.Boundary && _active.Pending == null &&
                _active.Rule.Interruption != CombatInterruption.AfterGroup)))
        {
            _breakVisible = true;
            _breakAfter = _now + TimeSpan.FromMilliseconds(400);
            return new(CombatDecisionKind.Break, "安全边界优先破韧", _active?.Rule, _active?.Id ?? 0,
                GroupDeadline: _active?.Deadline);
        }
        if (_active is { } group)
        {
            if (!group.ReturningAfterTimeout && !group.FinishingSupport && tick.Boundary && group.Pending == null &&
                group.Rule.Interruption == CombatInterruption.BetweenActions &&
                CombatSimulation.HigherPriorityReady(_rules, group.Rule, view, _served))
                return Interrupt(CombatDecisionKind.Cancel, "更高优先级的规则已就绪");
            return new(CombatDecisionKind.Continue, group.Pending == null ? "推进当前动作组" : "等待已发送动作的确认",
                group.Rule, group.Id, NextCheckAt: _now, GroupDeadline: group.Deadline);
        }

        var decision = CombatSimulation.Select(_rules, view, _served, returnedAt: _returnedAt);
        if (decision.Rule is not { } rule) return decision;
        _active = new Group(rule, ++_sequence, _now + _maximum);
        _history[rule.Id] = History(rule.Id) with { LastAttempt = _now };
        Emit(_active, CombatOutcome.Attempted);
        return decision with { GroupId = _active.Id, GroupDeadline = _active.Deadline };
    }

    private bool IsNew(CombatObservation sample) => _latest is not { } old ||
        sample.Generation >= old.Generation && sample.Timestamp > old.Timestamp &&
        (sample.Generation != old.Generation || sample.Viewport != old.Viewport || sample.FrameId > old.FrameId);

    // 只接受本次授权帧产生的回执。反馈不会触发第二次选组或另一次输入。
    internal void Report(CombatReceipt receipt, bool confirmedReturn = false)
    {
        if (_view is null || _active is not { } group || receipt.GroupId != group.Id ||
            receipt.Sequence <= group.Sequence || !Accept(group, receipt))
            throw new InvalidOperationException("本次战斗动作与调度回执不一致。");
        if (confirmedReturn && receipt.Outcome == CombatOutcome.Confirmed && receipt.Slot == _slot)
            _returnedAt = _now;
    }

    // 仅推迟普通规则抢占，破韧、超时与外部中断仍按原流程处理。
    internal void ProtectSupportReturn(long groupId)
    {
        if (_active is not { } group || group.Id != groupId || group.Pending != null)
            throw new InvalidOperationException("当前支援动作组已失效。");
        group.FinishingSupport = true;
    }

    // 技能确认超时后只保留原组的回切权限。丢失目标、失焦、代次变化等仍按原路径撤销。
    internal void BeginReturnAfterTimeout(long groupId)
    {
        if (_view is null || _active is not { } group || groupId != group.Id ||
            group.ReturningAfterTimeout || group.Pending is { Skill: null })
            throw new InvalidOperationException("当前动作组不能转入超时回切。");
        group.Pending = null;
        group.ReturningAfterTimeout = true;
        _lastAction = false;
        var limit = _now + TimeSpan.FromSeconds(5);
        if (group.Deadline > limit) group.Deadline = limit;
    }

    internal void Complete(long groupId, CombatOutcome outcome)
    {
        if (_view is null || _active is not { } group || group.Id != groupId || group.Pending != null ||
            outcome is not (CombatOutcome.Confirmed or CombatOutcome.Skipped or CombatOutcome.Failed))
            throw new InvalidOperationException("动作组尚未完成，不能结算。");
        Finish(group, outcome);
    }

    private bool Accept(Group group, CombatReceipt receipt)
    {
        group.Sequence = receipt.Sequence;
        switch (receipt.Outcome)
        {
            case CombatOutcome.Sent:
                if (receipt.Final || group.Pending != null || receipt.Slot is < 0 or > 3 ||
                    receipt.Skill is { } skill && (receipt.Slot == 0 || !Enum.IsDefined(skill))) return false;
                group.Pending = receipt;
                _lastAction = null;
                Emit(group, receipt.Outcome, receipt);
                return true;
            case CombatOutcome.Confirmed:
                if (group.Pending is not { } sent || receipt.Slot != sent.Slot || receipt.Skill != sent.Skill)
                    return false;
                if (sent.Skill is { } confirmed) _skills[(sent.Slot, confirmed)] = _now;
                group.Pending = null;
                _lastAction = true;
                if (receipt.Final) Finish(group, CombatOutcome.Confirmed, receipt);
                else Emit(group, receipt.Outcome, receipt);
                return true;
            case CombatOutcome.Skipped:
                if (group.Pending != null) return false;
                _lastAction = null;
                if (!receipt.Final) Emit(group, receipt.Outcome, receipt);
                else Finish(group, CombatOutcome.Skipped, receipt);
                return true;
            case CombatOutcome.Failed when !receipt.Final && group.Rule.Failure == CombatFailure.Skip:
                group.Pending = null;
                _lastAction = false;
                Emit(group, receipt.Outcome, receipt);
                return true;
            case CombatOutcome.Failed:
            case CombatOutcome.TimedOut:
            case CombatOutcome.Cancelled:
                if (!receipt.Final) return false;
                Finish(group, receipt.Outcome, receipt);
                return true;
            default:
                return false;
        }
    }

    private void Emit(Group group, CombatOutcome outcome, CombatReceipt? receipt = null) =>
        _record?.Invoke(new(group.Id, group.Rule.Id, _now, outcome, receipt?.Slot ?? 0, receipt?.Skill));

    private void Finish(Group group, CombatOutcome outcome, CombatReceipt? receipt = null)
    {
        // 回到原位只说明切换成功，不能把未确认的技能记入成功历史。
        if (group.ReturningAfterTimeout && outcome != CombatOutcome.Cancelled)
            outcome = CombatOutcome.TimedOut;
        var rule = group.Rule;
        var past = History(rule.Id);
        if (outcome == CombatOutcome.Confirmed)
        {
            _lastRule = true;
            _history[rule.Id] = past with
            {
                LastSuccess = _now, Completions = past.Completions + 1, Failures = 0, RetryAt = null
            };
            if (rule.MinIntervalMs == 0 && rule.MaxCompletions == null) _served.Add(rule.Id);
        }
        else
        {
            bool failed = outcome is CombatOutcome.Failed or CombatOutcome.TimedOut;
            _lastAction = _lastRule = failed ? false : null;
            int failures = failed ? past.Failures + 1 : past.Failures;
            int delay = failed ? 500 << Math.Min(3, failures - 1) : 500;
            _history[rule.Id] = past with { Failures = failures, RetryAt = _now + TimeSpan.FromMilliseconds(delay) };
        }
        _active = null;
        Emit(group, outcome, receipt);
    }

    private CombatDecision Interrupt(CombatDecisionKind kind, string reason)
    {
        _view = null;
        if (_active is not { } group) return new(kind, reason);
        Finish(group, CombatOutcome.Cancelled);
        return new(kind == CombatDecisionKind.Stop ? kind : CombatDecisionKind.Cancel, reason, group.Rule, group.Id);
    }

    private void EndBattle()
    {
        _returnedAt = null;
        Switches.Reset();
        _start = null;
        _now = TimeSpan.Zero;
        _breakAfter = default;
        _breakVisible = false;
        _lastAction = _lastRule = null;
        _served.Clear();
        _skills.Clear();
        _history.Clear();
    }
}
