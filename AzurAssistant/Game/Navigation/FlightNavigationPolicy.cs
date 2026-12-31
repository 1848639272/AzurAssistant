using AzurAssistant.Contracts;

namespace AzurAssistant.Game.Navigation;

// Exhausting the obstacle budget must not fall through to a new per-point or task retry.
internal sealed class WallStuckException(string message) : NavigationException(message);

internal sealed class FlightHeightResetRequested(string message) : Exception(message);

/// <summary>Accumulate only commanded ascent time. Time descending is not a height measurement.</summary>
public sealed class FlightHeightBudget
{
    public const double ResetLiftSeconds = 15;
    public double ClimbSeconds { get; private set; }
    public bool ShouldReset => ClimbSeconds >= ResetLiftSeconds;
    public void AddClimb(TimeSpan duration) => ClimbSeconds += Math.Max(0, duration.TotalSeconds);
    public void Reset() => ClimbSeconds = 0;
}

/// <summary>Route-owned recovery state, retained when positioning or a viewport change rebuilds the mover.</summary>
public sealed class FlightObstacleMemo
{
    internal const int MaxAttempts = 3;
    internal static readonly TimeSpan Lift = TimeSpan.FromSeconds(5);
    private string? _key;
    private MapPosition? _blockedAt;
    internal MapPosition? Target { get; private set; }
    internal int Attempts { get; private set; }
    internal int LiftsStarted { get; private set; }
    internal int LiftsCompleted { get; private set; }
    internal Func<MapPosition, int>? Preferred { get; init; }
    internal Action<MapPosition, int>? Escaped { get; init; }
    private int _maneuver = -1;
    private bool _rightFirst;
    internal void SideStarted(FlightMotion side) => _maneuver = side == FlightMotion.StrafeRight ? 2 : 1;
    internal void StartLift()
    {
        LiftsStarted++;
        if (_maneuver < 0) _maneuver = 0;
    }
    internal void CompleteLift() => LiftsCompleted++;

    public void Bind(string key, MapPosition target)
    {
        if (_key == key && Target == target) return;
        Clear();
        _key = key;
        Target = target;
    }

    public void Clear()
    {
        _maneuver = -1;
        _rightFirst = false;
        _key = null;
        Target = _blockedAt = null;
        Attempts = LiftsStarted = LiftsCompleted = 0;
    }

    internal TimeSpan Begin(MapPosition position)
    {
        if (Target is null || !Target.SameMap(position))
            throw new NavigationException("飞行受阻位置与当前目标地图不符。");
        if (Attempts >= MaxAttempts)
            throw new WallStuckException($"飞行脱困尝试 {Attempts} 次，开始抬升 {LiftsStarted} 次，完整抬升 {LiftsCompleted} 次，仍未脱离障碍，已停止路线。");
        // Charge before issuing input: losing localization during a maneuver must not restore an attempt.
        _maneuver = -1;
        _blockedAt ??= position;
        Attempts++;
        return TimeSpan.FromSeconds(Attempts switch { 1 => 1.2, 2 => 1.5, _ => 2 });
    }

    // A cancelled initial turn has not established that a straight climb is ineffective.
    internal FlightSidePass? PlanSidePass(MapPosition blocked)
    {
        if (LiftsStarted == 0 || Attempts < 2 || Target is null || !blocked.SameMap(Target)) return null;
        var distance = blocked.DistanceTo(Target);
        if (distance < 36 || !double.IsFinite(distance)) return null;
        // The initial straight climb is always attempted first. Only swap the two lateral passes.
        if (Attempts == 2) _rightFirst = _key != "resume" && Preferred?.Invoke(Target) == 2;
        return new(blocked, (Target.X - blocked.X) / distance, (Target.Y - blocked.Y) / distance,
            Math.Min(44, distance * .78), (Attempts == 2) != _rightFirst ? FlightMotion.StrafeLeft : FlightMotion.StrafeRight);
    }

    internal bool ConfirmEscape(MapPosition position)
    {
        // Backtracking alone can move far from the wall. Require real progress toward the bound target.
        if (_blockedAt is not { } at || Target is null || !position.SameMap(at)
            || position.DistanceTo(at) < 15 || at.DistanceTo(Target) - position.DistanceTo(Target) < 25)
            return false;
        if (_key != "resume" && _maneuver >= 0) Escaped?.Invoke(Target, _maneuver);
        _maneuver = -1;
        _rightFirst = false;
        _blockedAt = null;
        Attempts = LiftsStarted = LiftsCompleted = 0;
        return true;
    }
}


// Project against the original approach, not the reversing mount's minimap arrow.
// The offset is temporary and never becomes a route point or a checkpoint target.
internal sealed record FlightSidePass(MapPosition Origin, double ForwardX, double ForwardY,
    double PassDistance, FlightMotion Motion)
{
    internal static readonly TimeSpan MaxDuration = TimeSpan.FromMilliseconds(2300);
    internal bool Extended { get; init; }
    internal double DesiredOffset => Extended ? 96 : 60;

    // Allow one more turn radius only when moving sideways has actually worked
    // but the mount has already used up most of its backward clearance.
    internal bool CanExtend(MapPosition position, double initialOffset) =>
        !Extended && Offset(position) >= DesiredOffset && Offset(position) - initialOffset >= 30 &&
        Along(position) >= -35 && Along(position) < 0;
    private int Sign => Motion == FlightMotion.StrafeLeft ? -1 : 1;
    internal string Side => Sign < 0 ? "左" : "右";
    internal double Along(MapPosition position) =>
        (position.X - Origin.X) * ForwardX + (position.Y - Origin.Y) * ForwardY;
    internal double Offset(MapPosition position) =>
        Sign * ((position.Y - Origin.Y) * ForwardX - (position.X - Origin.X) * ForwardY);

    // Aim along the obstacle until the forward projection clears it. Gradually
    // correct drift instead of steering diagonally back into the same face.
    internal double Bearing(MapPosition position)
    {
        var correction = Math.Clamp((DesiredOffset + 6 - Offset(position)) * .6, -12, 18);
        return Math.Atan2(ForwardY, ForwardX) * 180 / Math.PI + Sign * correction;
    }
}
