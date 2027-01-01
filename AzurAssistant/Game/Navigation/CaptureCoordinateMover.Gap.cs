using AzurAssistant.Contracts;

namespace AzurAssistant.Game.Navigation;

public sealed partial class CaptureCoordinateMover
{
    private async Task<NavigationObservation?> FlyOutOfGapAsync(LocalMapAnchor anchor,
        IReadOnlyList<MapPosition> targets, int index, Action<int> announce, CancellationToken token)
    {
        session.Altitude?.Release();
        flightHeight?.BreakTrack();
        var at=anchor.Position;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            session.CheckMovementGeneration();
            session.MovementTarget=targets[index];
            announce(index);
            if (!at.SameMap(targets[index])) throw new NavigationException("失锁恢复地图不一致");
            if (at.DistanceTo(targets[index]) <= FlightCruiseArrivalRadius)
            {
                if (index==targets.Count-1)
                {
                    _mapArrival=anchor;
                    _lastVerified=null;
                    return null;
                }
            }
            else if (!CruiseSteering.PassedStraight(targets,index,at)) break;
            index++;
        }
        return await _mapTravel.FlyUntilTrackedAsync(anchor,targets[index],session.FlightCalibration?.Gain ?? _turnGain,token);
    }
}
