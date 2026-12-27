namespace AzurAssistant.Game.Navigation;

/// <summary>Accumulate only commanded ascent time. Time descending is not a height measurement.</summary>
public sealed class FlightHeightBudget
{
    public const double ResetLiftSeconds = 15;
    public double ClimbSeconds { get; private set; }
    public bool ShouldReset => ClimbSeconds >= ResetLiftSeconds;
    public void AddClimb(TimeSpan duration) => ClimbSeconds += Math.Max(0, duration.TotalSeconds);
    public void Reset() => ClimbSeconds = 0;
}
