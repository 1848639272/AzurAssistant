using AzurAssistant.Runtime;
using AzurAssistant.Vision;

namespace AzurAssistant.Game.Combat;

/// <summary>Controls one encounter. Only confirmed on-field time starts a slot's turn.</summary>
internal sealed class SlotRotation
{
    private static readonly CombatAction[] Priority = [CombatAction.R, CombatAction.E, CombatAction.Q];
    private static readonly TimeSpan Turn = TimeSpan.FromSeconds(10);
    private int _target, _candidate, _used, _switchAttempts;
    private TimeSpan _candidateSince, _next, _turnStart, _sent, _lastSample;
    private bool _onField;
    private CombatAction? _pending;
    private CombatPanel _previous;

    public SlotRotation() => Reset();

    public void Reset()
    {
        _target = 1;
        _candidate = _used = _switchAttempts = 0;
        _onField = false;
        _pending = null;
        _next = _lastSample = TimeSpan.Zero;
        _previous = default;
    }

    public CombatAction? Observe(CombatPanel panel, TimeSpan now)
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

        if (panel.Slot != _target)
        {
            _onField = false;
            if (now < _next || _switchAttempts >= 3) return null;
            _switchAttempts++;
            _next = now + TimeSpan.FromMilliseconds(900);
            return _target switch { 1 => CombatAction.Slot1, 2 => CombatAction.Slot2, _ => CombatAction.Slot3 };
        }

        if (!_onField)
        {
            _onField = true;
            _turnStart = now;
            _used = _switchAttempts = 0;
            _pending = null;
        }
        if (now < _next) return null;
        if (_pending is { } cast)
        {
            // A changed indicator acknowledges the press. Wait through a hidden HUD and guard
            // persistent charge indicators, which can stay lit after a successful cast.
            if (panel.Available(cast) != previous.Available(cast) ||
                (panel.Available(cast) != false && now - _sent < TimeSpan.FromSeconds(2.5))) return null;
            _pending = null;
        }
        var age = now - _turnStart;
        if (age >= Turn)
        {
            _target = _target % 3 + 1;
            _onField = false;
            _switchAttempts = 1;
            _next = now + TimeSpan.FromMilliseconds(900);
            return _target switch { 1 => CombatAction.Slot1, 2 => CombatAction.Slot2, _ => CombatAction.Slot3 };
        }
        if (age < Turn - TimeSpan.FromSeconds(1))
        {
            for (int i = 0; i < Priority.Length; i++)
            {
                var skill = Priority[i];
                if ((_used & (1 << i)) != 0 || panel.Available(skill) != true || previous.Available(skill) != true) continue;
                _used |= 1 << i;
                _sent = now;
                _pending = skill;
                _next = now + TimeSpan.FromMilliseconds(skill == CombatAction.R ? 1100 : 700);
                return skill;
            }
        }
        _next = now + TimeSpan.FromMilliseconds(190);
        return CombatAction.Attack;
    }
}

