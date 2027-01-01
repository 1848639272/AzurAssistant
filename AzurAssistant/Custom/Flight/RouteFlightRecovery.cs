using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;

namespace AzurAssistant.Features.Routes;

internal static class RouteFlightRecovery
{
    internal static Task<MapPosition> RestoreAsync(TaskContext context, NavigationSession session,
        CaptureRouteMount mount, INavigationRecognizer recognizer, CruiseAltitude? altitude, string mapId,
        int index, CancellationToken token) => RouteRecovery.ReobserveAsync(context, RoutePhase.Flight, async ct =>
    {
        var pose = await session.PrepareRouteAsync(ct, mapId, recoveringStep:true);
        var fix = CaptureRouteResumeState.ReliablePosition(pose, recognizer.Maps);
        if (!session.HasTravelHud(pose.Frame) || !NavigationSession.Fresh(pose.Frame) ||
            !context.Execution.IsObservationCurrent(pose.Frame)) throw new ObservationInvalidatedException();
        if (mount.Flying(pose.Frame))
        {
            session.SetMount(true,true);
            if (altitude is null || altitude.EstimatedHeightMeters is not null) return fix;
            if (!altitude.CanRebase(fix)) throw new TerrainObservationException("等待可定高位置");
            pose = await mount.LandForResumeAsync(fix,ct);
        }
        if (!mount.OnFoot(pose.Frame) && !mount.Riding(pose.Frame))
            throw new TerrainObservationException("等待确认骑乘状态");
        if (altitude is null)
        {
            if (!await mount.TryRestoreFlightAsync(mapId,ct,recheckOnFocus:true))
                throw new TerrainObservationException("等待复飞确认");
            return fix;
        }
        var actual = await mount.RelaunchRouteAsync(pose,index,ct,recheckLandingOnFocus:true);
        if (!session.Flying || altitude.EstimatedHeightMeters is null)
            throw new TerrainObservationException("等待复飞及高度确认");
        return actual;
    },token);
}
