using AzurAssistant.Runtime;
using AzurAssistant.Vision;

namespace AzurAssistant.Game.Combat;

/// <summary>Uses the confirmed on-field slot until its ready skills have been handled.</summary>
internal sealed class SlotRotation
{
    private static readonly CombatAction[] Priority = [CombatAction.R, CombatAction.E, CombatAction.Q];
    private static readonly CombatAction[] SwitchActions = [CombatAction.Slot1, CombatAction.Slot2, CombatAction.Slot3];
    private static readonly TimeSpan AttackWindow = TimeSpan.FromMilliseconds(450);
    internal static readonly TimeSpan SwitchTimeout = TimeSpan.FromMilliseconds(1350);
    private static readonly TimeSpan RecentlyLeft = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan StayAfterFailedSwitch = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RetryFailedSlotAfter = TimeSpan.FromSeconds(8);
    private readonly TimeSpan[] _canEnterAt = new TimeSpan[SwitchActions.Length];

    private int _slot, _candidate, _switchTarget, _attempted;
    private TimeSpan _candidateSince, _lastSample, _nextAction, _nextSwitch, _switchDeadline, _skillDeadline;
    private CombatAction? _pendingSkill;
    private CombatPanel _previous;

    public void Reset()
    {
        Array.Clear(_canEnterAt);
        _slot = _candidate = _switchTarget = _attempted = 0;
        _lastSample = _nextAction = _nextSwitch = TimeSpan.Zero;
        _pendingSkill = null;
        _previous = default;
    }

    public CombatAction? Observe(CombatPanel panel, TimeSpan now, Action<string>? report = null, int blockedSlots = 0)
    {
        var previous = _previous;
        _previous = panel;
        if (panel.Slot == 0 || panel.Slot != _candidate || now - _lastSample > TimeSpan.FromMilliseconds(850))
        {
            _candidate = panel.Slot;
            _candidateSince = _lastSample = now;
            return null;
        }
        _lastSample = now;
        if (now - _candidateSince < TimeSpan.FromMilliseconds(120)) return null;

        if (panel.Slot != _slot) ConfirmSlot(panel.Slot, now);
        if (_switchTarget != 0)
        {
            if (now < _switchDeadline) return null;
            report?.Invoke($"切换 {_switchTarget} 号位未确认，继续使用 {_slot} 号位。");
            _canEnterAt[_switchTarget - 1] = now + RetryFailedSlotAfter;
            _switchTarget = 0;
            _nextSwitch = now + StayAfterFailedSwitch;
        }

        // A skill can be used again once its icon has shown a stable unavailable state.
        for (int i = 0; i < Priority.Length; i++)
            if (panel.Available(Priority[i]) == false && previous.Available(Priority[i]) == false)
                _attempted &= ~(1 << i);

        if (now < _nextAction) return null;
        if (_pendingSkill is { } cast)
        {
            var consumed = panel.Available(cast) == false && previous.Available(cast) == false;
            if (!consumed && now < _skillDeadline) return null;

            // A multi-charge skill can stay lit after a cast. Leave it alone until it visibly re-arms.
            _pendingSkill = null;
            _nextSwitch = now + AttackWindow;
        }

        bool checkingReadiness = false;
        for (int i = 0; i < Priority.Length; i++)
        {
            var skill = Priority[i];
            if ((_attempted & (1 << i)) != 0 || panel.Available(skill) != true) continue;
            if (previous.Available(skill) != true)
            {
                checkingReadiness = true;
                continue;
            }
            _attempted |= 1 << i;
            _pendingSkill = skill;
            _nextAction = now + TimeSpan.FromMilliseconds(skill == CombatAction.R ? 1100 : 700);
            _skillDeadline = now + TimeSpan.FromSeconds(2.5);
            return skill;
        }

        if (!checkingReadiness && now >= _nextSwitch && TrySwitch(now, blockedSlots) is { } action) return action;
        _nextAction = now + TimeSpan.FromMilliseconds(190);
        return CombatAction.Attack;
    }

    private void ConfirmSlot(int slot, TimeSpan now)
    {
        if (_slot != 0) _canEnterAt[_slot - 1] = now + RecentlyLeft;
        _slot = slot;
        _attempted = _switchTarget = 0;
        _pendingSkill = null;
        _nextAction = now;
        _nextSwitch = now + AttackWindow;
    }

    private CombatAction? TrySwitch(TimeSpan now, int blockedSlots)
    {
        for (int offset = 1; offset < SwitchActions.Length; offset++)
        {
            var index = (_slot - 1 + offset) % SwitchActions.Length;
            if (now < _canEnterAt[index] || (blockedSlots & (1 << (index + 1))) != 0) continue;
            _switchTarget = index + 1;
            _switchDeadline = now + SwitchTimeout;
            return SwitchActions[index];
        }
        return null;
    }
}
