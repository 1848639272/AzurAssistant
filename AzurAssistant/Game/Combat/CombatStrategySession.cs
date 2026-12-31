using System.Diagnostics;
using AzurAssistant.Contracts;
using AzurAssistant.Runtime;

namespace AzurAssistant.Game.Combat;

internal enum CombatEntry { Realtime, Route, LockedRoute, Boss }

/// <summary>入口只提供自己能确认的事实。BossConfirmed 由本场首领确认流程给出，不能从残留血槽推断。</summary>
internal readonly record struct CombatEntrySignals(CombatGate Gate = CombatGate.Running,
    bool Boundary = false, bool PickupPending = false, bool BossConfirmed = false);

/// <summary>把当前任务提供的单帧和动作回执交给调度器。无取帧、输入或独立任务循环。</summary>
internal sealed class CombatStrategySession
{
    private readonly TaskExecution _execution;
    private readonly CombatObserver _observer;
    private readonly CombatScheduler _scheduler;
    private readonly CombatEntry _entry;
    private readonly FieldTargetTracker _targets = new();
    private FrameSnapshot? _previous;
    private TimeSpan _notBefore = TimeSpan.MinValue;
    private int _generation;
    private bool _stopped;

    internal CombatObservation? Observation { get; private set; }
    internal FieldTargetState Target { get; private set; } = FieldTargetState.Pending;
    internal CombatRuleHistory History(string id) => _scheduler.History(id);
    internal CombatScheduler Scheduler => _scheduler;
    internal bool? Test(CombatCondition condition) => _scheduler.Test(condition);

    internal CombatStrategySession(CombatEntry entry, CombatStrategy strategy, TaskExecution execution,
        Func<FrameSnapshot, bool> hasWorldHud, Action<CombatScheduleEvent>? record = null,
        SwitchMonitor? switches = null, Action<string>? log = null)
    {
        if (!Enum.IsDefined(entry)) throw new ArgumentOutOfRangeException(nameof(entry));
        _entry = entry;
        _execution = execution;
        _generation = execution.Generation;
        _observer = new CombatObserver(hasWorldHud);
        _scheduler = new CombatScheduler(strategy, record, switches: switches, log: log);
    }

    internal CombatDecision Decide(FrameSnapshot? frame, CombatEntrySignals signals = default,
        CombatReceipt? receipt = null, CancellationToken cancellation = default)
    {
        Observation = null;
        Target = FieldTargetState.Pending;
        if (cancellation.IsCancellationRequested || _stopped) return Interrupt(CombatGate.Stop);
        if (signals.Gate != CombatGate.Running) return Interrupt(signals.Gate);

        int generation = _execution.Generation;
        if (generation != _generation || frame != null && _previous != null && !_previous.SameViewport(frame))
            return Interrupt(CombatGate.Unfocused);
        if (frame == null) return Wait(receipt);
        if (!_execution.IsObservationCurrent(frame)) return Interrupt(CombatGate.Unfocused);
        if (frame.SystemTimestamp <= _notBefore || !frame.IsFreshForNavigation(Stopwatch.GetElapsedTime(0)))
            return Wait(receipt);

        // 有些来源会给冻结画面分配新的帧号。冻结期间不能确认锁定、出战位置或动作成功。
        if (_previous is { } prior && (frame.Id <= prior.Id || frame.SystemTimestamp <= prior.SystemTimestamp ||
            frame.Pixels.Span.SequenceEqual(prior.Pixels.Span)))
            return Wait(receipt);
        var observed = _observer.Observe(frame, generation);
        if (cancellation.IsCancellationRequested) return Interrupt(CombatGate.Stop);
        if (generation != _execution.Generation || !_execution.IsObservationCurrent(frame))
            return Interrupt(CombatGate.Unfocused);
        if (observed == null || !frame.IsFreshForNavigation(Stopwatch.GetElapsedTime(0)))
        {
            _observer.Reset();
            _targets.Reset();
            return Wait(receipt);
        }

        _previous = frame;
        Observation = observed;
        Target = ResolveTarget(_entry, observed, signals, _targets);
        bool? authorized = Target switch
        {
            FieldTargetState.Present => true,
            FieldTargetState.Absent => false,
            _ => null
        };
        return _scheduler.Decide(new(_execution.Elapsed, observed, authorized, Boundary: signals.Boundary), receipt);
    }

    // 普通路线不接受单独的锁星。仅在已授权的锁敌路线中，连续锁星可以早于血条。
    internal static FieldTargetState ResolveTarget(CombatEntry entry, CombatObservation observation,
        CombatEntrySignals signals, FieldTargetTracker targets)
    {
        if (entry == CombatEntry.Boss)
        {
            if (!signals.BossConfirmed)
            {
                targets.Reset();
                return FieldTargetState.Absent;
            }
            return targets.Observe(observation.Timestamp, observation.BossGauge, null);
        }
        if (!observation.WorldHud)
        {
            targets.Reset();
            return FieldTargetState.Pending;
        }
        if (entry == CombatEntry.Realtime && signals.PickupPending && !observation.BreakPrompt)
        {
            targets.Reset();
            return FieldTargetState.Absent;
        }
        bool bar = observation.BossBar || observation.FloatingBar;
        var marker = entry == CombatEntry.LockedRoute ? observation.Marker : null;
        var result = targets.Observe(observation.Timestamp, bar, marker);
        if (!bar && marker != null && observation.ConfirmedLock != true) return FieldTargetState.Pending;
        return result;
    }

    private CombatDecision Wait(CombatReceipt? receipt) =>
        _scheduler.Decide(new(_execution.Elapsed, null, null), receipt);

    private CombatDecision Interrupt(CombatGate gate)
    {
        _stopped |= gate is CombatGate.Stop or CombatGate.SpecialStop;
        _notBefore = Stopwatch.GetElapsedTime(0);
        _previous = null;
        _generation = _execution.Generation;
        _observer.Reset();
        _targets.Reset();
        return _scheduler.Decide(new(_execution.Elapsed, null, null, gate));
    }
}
