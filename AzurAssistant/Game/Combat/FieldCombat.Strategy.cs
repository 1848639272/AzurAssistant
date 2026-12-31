using System.Diagnostics;
using AzurAssistant.Contracts;
using AzurAssistant.Runtime;

namespace AzurAssistant.Game.Combat;

internal sealed partial class FieldCombat
{
    private CombatStrategySession? _session;
    private CombatActionExecutor? _executor;
    private bool _engaged;
    private string? _diagnosis;

    // 页面离开、入口丢失控制权时取消未确认操作，遇到短暂遮挡不清除整场计数。
    internal void SuspendStrategy(string reason = "入口暂停战斗")
    {
        if (_session == null) return;
        _session.Decide(null, new(CombatGate.Unfocused));
        _executor!.Discard(reason: reason);
        _clearSince = _lastClear = null;
    }

    private async Task<bool> ObserveStrategyAsync(FrameSnapshot frame, TaskContext context, CancellationToken token,
        bool pickupPending)
    {
        var entry = confirmedBoss ? CombatEntry.Boss : followLock ? CombatEntry.LockedRoute :
            resetAfterGap ? CombatEntry.Realtime : CombatEntry.Route;
        _session ??= new CombatStrategySession(entry, template.Strategy!, context.Execution,
            worldHud ?? (f => DefaultHud.Value.HasWorldHud(f)), ev =>
            {
                if (ev.Outcome is not (CombatOutcome.Failed or CombatOutcome.TimedOut or CombatOutcome.Cancelled)) return;
                var reason = ev.Outcome == CombatOutcome.Cancelled ? "中断" :
                    ev.Outcome == CombatOutcome.TimedOut ? "确认超时" : "未完成";
                var message = $"战斗策略 {ev.RuleId} {reason}";
                if (_diagnosis != message) context.Log(message);
                _diagnosis = message;
            }, switches, context.Log);
        _executor ??= new(_session.Scheduler, context.Diagnostic);
        var decision = _session.Decide(frame, new(Boundary: _executor.Boundary,
            PickupPending: pickupPending, BossConfirmed: confirmedBoss), cancellation: token);
        if (decision.Kind is CombatDecisionKind.Cancel or CombatDecisionKind.Stop)
            _executor.Discard(reason: decision.Reason);
        token.ThrowIfCancellationRequested();
        var observation = _session.Observation;
        ConfirmingTarget = _session.Target == FieldTargetState.Pending;
        if (observation == null) return _engaged || !resetAfterGap;
        if (pickupPending && !observation.BreakPrompt)
        {
            _clearSince = _lastClear = null;
            return false;
        }
        if (_session.Target == FieldTargetState.Absent)
        {
            if (!resetAfterGap || !_engaged) return false;
            var stamp = frame.SystemTimestamp;
            if (_lastClear == null || stamp - _lastClear > TimeSpan.FromMilliseconds(800))
                _clearSince = null;
            _lastClear = stamp;
            if (_signals.Value.Match(frame, "combat-combo") is not null) { _clearSince = null; return true; }
            _clearSince ??= stamp;
            if (stamp - _clearSince >= TimeSpan.FromSeconds(3))
            {
                _session.Decide(null, new(CombatGate.Ended));
                _executor.Discard(true);
                _engaged = false;
                _diagnosis = null;
                _nextLook = default;
                _clearSince = _lastClear = null;
                return false;
            }
            await SearchViewAsync(frame, context, token);
            return true;
        }
        _clearSince = _lastClear = null;
        if (ConfirmingTarget) { _executor.Next(decision, observation.Panel, context.Execution.Elapsed); return true; }
        _engaged = true;
        var now = context.Execution.Elapsed;
        var command = _executor.Next(decision, observation.Panel, now);
        if (decision.Kind != CombatDecisionKind.Break && command == null) return true;
        if (!context.Execution.IsObservationCurrent(frame) || observation.Generation != context.Execution.Generation ||
            !frame.IsFreshForNavigation(Stopwatch.GetElapsedTime(0)) ||
            decision.GroupDeadline is { } end && context.Execution.Elapsed >= end)
        {
            SuspendStrategy("画面、代次或执行期限失效");
            return true;
        }

        try
        {
            if (decision.Kind == CombatDecisionKind.Break)
            {
                await BreakAsync(frame, context, token);
                return true;
            }
            var input = command!.Value;
            if (input.HoldMs > 0)
                await context.Input.HoldCurrentMouseAsync(frame, TimeSpan.FromMilliseconds(input.HoldMs), token);
            else await context.Input.PressKeyAsync(frame, Enum.Parse<GameKey>(input.Action.ToString()), token);
            var sentAt = context.Execution.Elapsed;
            if (input.Action is CombatAction.Attack or CombatAction.HeavyAttack or CombatAction.E or CombatAction.Q or CombatAction.R)
                LastAttackAt = DateTimeOffset.Now;
            _executor.Sent(input, sentAt);
        }
        catch
        {
            context.Input.ReleaseAll();
            SuspendStrategy("输入未完成");
            throw;
        }
        return true;
    }
}
