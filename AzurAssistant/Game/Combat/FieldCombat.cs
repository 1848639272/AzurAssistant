using System.Diagnostics;
using System.IO;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Interaction;
using AzurAssistant.Runtime;
using AzurAssistant.Vision;

namespace AzurAssistant.Game.Combat;

/// <summary>Executes the configured rotation using only the caller's input and fresh fight observations.</summary>
internal sealed class FieldCombat(CombatTemplate template, Func<FrameSnapshot, bool>? worldHud = null,
    bool resetAfterGap = true, bool followLock = false, bool confirmedBoss = false, SwitchMonitor? switches = null)
{
    internal bool AttackIssued => LastAttackAt.HasValue;
    internal DateTimeOffset? LastAttackAt { get; private set; }
    private static readonly Lazy<InteractionAssets> DefaultHud = new(() =>
        InteractionAssets.Load(Path.Combine(AppContext.BaseDirectory, "assets", "realtime")));
    private readonly SlotRotation? _slots = template.Version == 2 ? new() : null;
    private TimeSpan _nextBreak, _nextLook;
    private readonly Lazy<TemplateCatalog> _signals = new(() =>
        new TemplateCatalog(Path.Combine(AppContext.BaseDirectory, "assets", "preview-actions")));
    private TimeSpan? _clearSince, _lastClear;
    private int _step, _generation = -1;
    private TimeSpan _next, _last = TimeSpan.MinValue;
    private long _lastId;
    private FrameSnapshot? _surface;
    private ClientPoint? _marker;
    private TimeSpan? _lockOnlySince, _lastMarkerAt;
    private bool _lostTarget;
    internal bool ConfirmingTarget { get; private set; }

    public async Task<bool> ObserveAsync(FrameSnapshot frame, TaskContext context, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ConfirmingTarget = false;
        if (!context.Execution.IsObservationCurrent(frame)) return true;
        var newSurface = _generation != context.Execution.Generation || _surface is null || !_surface.SameViewport(frame);
        if (!newSurface && (frame.Id <= _lastId || frame.SystemTimestamp <= _last)) return true;
        var shield = CombatHud.BreakPrompt(frame);
        if (newSurface || shield) ResetTarget();
        if (!shield && !HasTarget(frame))
        {
            if (!resetAfterGap || _surface is null) return false;
            var previous = _lastClear ?? _last;
            if (newSurface || frame.SystemTimestamp <= previous || frame.SystemTimestamp - previous > TimeSpan.FromMilliseconds(800) ||
                !(worldHud?.Invoke(frame) ?? DefaultHud.Value.HasWorldHud(frame)))
            {
                _surface = null;
                return false;
            }
            _lastClear = frame.SystemTimestamp;
            if (_signals.Value.Match(frame, "combat-combo") is not null) { _clearSince = null; return true; }
            _clearSince ??= frame.SystemTimestamp;
            if (frame.SystemTimestamp - _clearSince >= TimeSpan.FromSeconds(3)) { _surface = null; return false; }
            await SearchViewAsync(frame, context, token);
            return true;
        }
        if (ConfirmingTarget && !newSurface) return true;
        _lastClear = _clearSince = null;
        _nextLook = TimeSpan.Zero;
        if (newSurface || (_slots is null && resetAfterGap && frame.SystemTimestamp - _last > TimeSpan.FromSeconds(2)))
        {
            _generation = context.Execution.Generation;
            _surface = frame;
            _step = 0;
            _nextBreak = TimeSpan.Zero;
            _slots?.Reset();
            switches?.Reset();
            _next = TimeSpan.Zero;
            _last = frame.SystemTimestamp;
            _lastId = frame.Id;
            if (shield) await BreakAsync(frame, context, token);
            return true;
        }
        _last = frame.SystemTimestamp;
        _lastId = frame.Id;
        if (shield) { await BreakAsync(frame, context, token); return true; }
        var panel = _slots != null || switches != null ? CombatHud.Read(frame) : default;
        switches?.Observe(panel.Slot, context.Execution.Elapsed, context.Log);
        if (_slots is not null)
        {
            var action = _slots.Observe(panel, context.Execution.Elapsed, context.Log);
            if (action is CombatAction.Attack) await context.Input.HoldCurrentMouseAsync(frame, TimeSpan.FromMilliseconds(30), token);
            else if (action is { } key) await context.Input.PressKeyAsync(frame, Enum.Parse<GameKey>(key.ToString()), token);
            if (action is { } issued) switches?.Issued(issued, context.Execution.Elapsed);
            if (action is CombatAction.Attack or CombatAction.R or CombatAction.E or CombatAction.Q) LastAttackAt = DateTimeOffset.Now;
            return true;
        }
        if (context.Execution.Elapsed < _next) return true;
        var move = template.Steps[_step];
        if (move.Action == CombatAction.Attack)
        {
            var start = context.Execution.Elapsed;
            var duration = TimeSpan.FromMilliseconds(move.DelayMs);
            var finalTap = start + duration - TimeSpan.FromMilliseconds(62);
            var current = frame;
            var release = start;
            while (context.Execution.Elapsed <= finalTap)
            {
                token.ThrowIfCancellationRequested();
                if (_generation != context.Execution.Generation || !context.Execution.IsObservationCurrent(current)) break;
                if (Stopwatch.GetElapsedTime(0) - current.SystemTimestamp > TimeSpan.FromMilliseconds(150))
                {
                    var fresh = await context.Frames.ReadForInputCheckAsync(current.SystemTimestamp, token);
                    if (fresh is null || !frame.SameViewport(fresh) || fresh.Id <= current.Id ||
                        fresh.SystemTimestamp <= current.SystemTimestamp || !context.Execution.IsObservationCurrent(fresh) ||
                        !(worldHud?.Invoke(fresh) ?? DefaultHud.Value.HasWorldHud(fresh))) break;
                    if (CombatHud.BreakPrompt(fresh)) { await BreakAsync(fresh, context, token); return true; }
                    if (!HasTarget(fresh) || ConfirmingTarget) break;
                    current = fresh;
                }
                if (context.Execution.Elapsed > finalTap) break;
                var nextTap = context.Execution.Elapsed + TimeSpan.FromMilliseconds(50);
                await context.Input.HoldCurrentMouseAsync(current, TimeSpan.FromMilliseconds(12), token);
                LastAttackAt = DateTimeOffset.Now;
                release = context.Execution.Elapsed;
                if (nextTap > release) await context.Execution.DelayAsync(nextTap - release, token);
            }
            _last = current.SystemTimestamp;
            _lastId = current.Id;
            _next = start + duration;
            if (_next - release < TimeSpan.FromMilliseconds(50)) _next = release + TimeSpan.FromMilliseconds(50);
        }
        else
        {
            if (move.Action == CombatAction.HeavyAttack)
                await context.Input.HoldCurrentMouseAsync(frame, TimeSpan.FromSeconds(1), token);
            else await context.Input.PressKeyAsync(frame, Enum.Parse<GameKey>(move.Action.ToString()), token);
            switches?.Issued(move.Action, context.Execution.Elapsed);
            if (move.Action is CombatAction.HeavyAttack or CombatAction.R or CombatAction.E or CombatAction.Q) LastAttackAt = DateTimeOffset.Now;
            _next = context.Execution.Elapsed + TimeSpan.FromMilliseconds(move.DelayMs);
        }
        _step = (_step + 1) % template.Steps.Length;
        return true;
    }

    internal async Task SearchViewAsync(FrameSnapshot frame, TaskContext context, CancellationToken token)
    {
        if (frame.SystemTimestamp < _nextLook) return;
        await context.Input.MovePointerRelativeAsync(frame, 80, 0, token);
        _nextLook = frame.SystemTimestamp + TimeSpan.FromMilliseconds(180);
    }

    private void ResetTarget()
    {
        _lostTarget = false;
        _marker = null;
        _lastMarkerAt = _lockOnlySince = null;
    }

    private bool HasTarget(FrameSnapshot frame)
    {
        var stamp = frame.SystemTimestamp;
        if (confirmedBoss ? EnemyHealthBars.BossGauge(frame) : EnemyHealthBars.Visible(frame))
        {
            // After a gap a single returning bar can be a flash. Wait for another target observation.
            ConfirmingTarget = _lostTarget;
            ResetTarget();
            return true;
        }

        var marker = followLock ? TargetLockMarker.Find(frame) : null;
        if (marker is null)
        {
            _marker = null;
            _lostTarget = true;
            return false;
        }

        var continuous = _lastMarkerAt is { } previous && stamp > previous &&
            stamp - previous <= TimeSpan.FromMilliseconds(500) && _marker is { } last &&
            TargetLockMarker.Nearby(last, marker.Value);
        _lastMarkerAt = stamp;
        _marker = marker;
        _lostTarget = false;
        _lockOnlySince ??= stamp;
        ConfirmingTarget = !continuous;

        // Stop feeding skill effects back into detection. Only a stable reticle in fresh, quiet frames can rearm.
        var elapsed = stamp - _lockOnlySince.Value;
        if (elapsed >= TimeSpan.FromSeconds(2))
        {
            ConfirmingTarget = true;
            if (elapsed >= TimeSpan.FromMilliseconds(2600) && continuous)
                _lockOnlySince = stamp;
        }
        return true;
    }

    private async Task BreakAsync(FrameSnapshot frame, TaskContext context, CancellationToken token)
    {
        if (context.Execution.Elapsed < _nextBreak) return;
        await context.Input.PressKeyAsync(frame, GameKey.Interact, token);
        _nextBreak = context.Execution.Elapsed + TimeSpan.FromMilliseconds(400);
    }
}
