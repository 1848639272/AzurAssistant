using AzurAssistant.Contracts;

namespace AzurAssistant.Game.Navigation;

internal sealed class MapInformationLostException(string message) : MinimapUnavailableException(message);

public sealed partial class NavigationSession
{
    internal async Task<NavigationObservation> ConfirmMountPoseAsync(MapPosition reference,
        Func<FrameSnapshot,bool> matches, string step, CancellationToken token,
        bool airborne = false, Action<LocalMapAnchor>? onAnchor = null)
    {
        var generation = context.Execution.Generation;
        var misses = 0;
        bool Accept(NavigationObservation o)
        {
            if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
            if (o.Position is null && !o.HasPendingPosition && o.Page is NavigationPage.Unknown or NavigationPage.World)
            {
                if (++misses >= 6) throw new MapInformationLostException(step);
                return false;
            }
            misses = 0;
            if (o.Position is { } p && !p.SameMap(reference)) throw new NavigationException("落点地图或楼层发生变化");
            return o is {Page:NavigationPage.World, Position:not null, HasPendingPosition:false, IsAnchorRelative:false}
                && matches(o.Frame) && Fresh(o.Frame);
        }
        try
        {
            return await WaitAsync(Accept, step, token, airborne ? 6 : 8, airborne ? 0 : 500,
                NavigationStability.Position, minimapOnly:true, observationOnly:true, requestFreshFrame:true);
        }
        catch (Exception ex) when (ex is MapInformationLostException or NavigationWaitTimeoutException)
        {
            token.ThrowIfCancellationRequested();
            if (generation != context.Execution.Generation || MovementGeneration is not null || MovementTarget is not null
                || _identity is null || _recovering) throw;
            context.Input.ReleaseAll();
            var anchor = await RelocateAfterInterruptionAsync(reference.MapId,token);
            CheckMapEpoch(anchor.MapFrame,generation,anchor.World.Frame);
            if (anchor.Generation != generation || !anchor.Position.SameMap(reference)
                || !(anchor.Position.DistanceTo(reference) <= FlightArrivalRadius))
                throw new NavigationException("静止复核位置超出落点范围，重新定位");
            var world = await WaitAsync(o =>
            {
                CheckMapEpoch(anchor.MapFrame,generation,o.Frame);
                if (o.Position is { } seen && (!seen.SameMap(anchor.Position) || seen.DistanceTo(anchor.Position)>8))
                    throw new NavigationException("关图后角色位置与地图不符");
                return o.Page==NavigationPage.World && !o.HasPendingPosition && !o.IsAnchorRelative
                    && Fresh(o.Frame) && matches(o.Frame);
            }, step + "（地区地图与骑乘状态）", token, 4, airborne ? 200 : 500,
                NavigationStability.Page, requestFreshFrame:true, observe:WorldPageReader);
            token.ThrowIfCancellationRequested();
            CheckMapEpoch(anchor.MapFrame,generation,world.Frame);
            if (!Fresh(anchor.MapFrame,15000)) throw new ObservationInvalidatedException();
            var pose = world with { Position=anchor.Position, Diagnostic="地区地图和骑乘状态已确认" };
            if (airborne) onAnchor?.Invoke(anchor with {World=pose});
            context.Log($"{step} 已确认，采用地区地图坐标 ({anchor.Position.X:F1}, {anchor.Position.Y:F1})");
            return pose;
        }
    }

    private async Task<NavigationObservation> LocateStationaryAsync(string step, CancellationToken token,
        double stableMilliseconds, bool observationOnly, bool requestFreshFrame)
    {
        var generation = context.Execution.Generation;
        var misses = 0;
        var firstMiss = TimeSpan.Zero;
        bool Accept(NavigationObservation sample)
        {
            token.ThrowIfCancellationRequested();
            if (generation != context.Execution.Generation)
            {
                generation = context.Execution.Generation;
                misses = 0;
            }
            if (sample.Position is not null || sample.HasPendingPosition || sample.Page != NavigationPage.Unknown)
            {
                misses = 0;
                return sample.Position is not null;
            }
            if (misses++ == 0) firstMiss = sample.Frame.SystemTimestamp;
            if (misses >= 6 || sample.Frame.SystemTimestamp - firstMiss >= TimeSpan.FromSeconds(1.5))
                throw new MapInformationLostException($"{step}：小地图连续丢失地形信息");
            return false;
        }

        Task<NavigationObservation> LocateAsync() => WaitAsync(Accept, step, token, 5, stableMilliseconds,
            NavigationStability.Stationary, minimapOnly: true, observationOnly: observationOnly,
            requestFreshFrame: requestFreshFrame);
        try { return await LocateAsync(); }
        catch (MapInformationLostException)
        {
            token.ThrowIfCancellationRequested();
            // Movement and cruise own their holds, cleanup and map recovery.
            var mapId = RecoveryMapId;
            if (_recovering || MovementGeneration is not null || MovementTarget is not null ||
                string.IsNullOrWhiteSpace(mapId)) throw;
            _recovering = true;
            try
            {
                context.Log($"{step}：小地图失锁，停步使用地区地图重新定位");
                var anchor = await RelocateAfterInterruptionAsync(mapId, token);
                token.ThrowIfCancellationRequested();
                CheckMapEpoch(anchor.MapFrame, generation, anchor.World.Frame);
                BeginLocalization(anchor.Position);
                try
                {
                    // The anchor constrains the search. Only fresh observations can satisfy the caller.
                    misses = 0;
                    return await WaitAsync(o =>
                    {
                        CheckMapEpoch(anchor.MapFrame, generation, o.Frame);
                        if (!Accept(o) || o.Page != NavigationPage.World || o.IsAnchorRelative || o.HasPendingPosition) return false;
                        if (!o.Position!.SameMap(anchor.Position) || o.Position.DistanceTo(anchor.Position) > (Flying ? FlightArrivalRadius : 8))
                            throw new MapInformationLostException("恢复后小地图与地区地图位置不符");
                        return true;
                    }, step, token, 5, stableMilliseconds, NavigationStability.Stationary, minimapOnly: true,
                        observationOnly: observationOnly, requestFreshFrame: requestFreshFrame);
                }
                finally { recognizer.FinishLanding(); }
            }
            finally { _recovering = false; }
        }
    }
}
