using AzurAssistant.Contracts;

namespace AzurAssistant.Game.Navigation;

/// <summary>Uses independent local-map observations during a sustained loss of minimap terrain.</summary>
internal sealed class MapAssistedTravel(TaskContext context, NavigationSession session, NavigationPickup? pickup = null)
{
    // Reserve half the normal waypoint tolerance for map-to-ground projection uncertainty.
    internal const double ArrivalRadius = 2;
    public async Task<(LocalMapAnchor Anchor, NavigationObservation? Tracking)> RecoverAsync(
        MapPosition origin, FrameSnapshot reference, double radius, MapPosition target, double maximumDistance,
        double? turnGain, CancellationToken token, int? referenceGeneration = null)
    {
        if (!origin.SameMap(target))
            throw new NavigationException("最后可信坐标与目标不在同一张地图，已停止。");
        var initialGeneration = referenceGeneration ?? context.Execution.Generation;
        var anchor = await session.RecoverLocalAnchorAsync(origin, reference, radius, initialGeneration, token);
        if (anchor.Generation != initialGeneration) turnGain = null;
        if (anchor.Position.DistanceTo(target) > maximumDistance)
            throw new NavigationException("重新定位的起点超出本次移动允许的距离。");
        var progressReference = anchor.Position.DistanceTo(target);
        var stalled = 0;
        var jumpAttempts = 0;
        var step = 0;
        while (true)
        {
            // At rest keep the small arrival radius. Once W is dispatched it may travel up to this step's bounded radius.
            var reachable = 8d;
            try
            {
                var distance = anchor.Position.DistanceTo(target);
                try { return (anchor, await session.LocateNearAnchorAsync(anchor, token)); }
                catch (MinimapUnavailableException) { }
                if (distance <= ArrivalRadius) return (anchor, null);
                if (step >= 16) throw new NavigationException("小地图持续缺少地形，分段复核已达上限，已原地停止。");

                var world = await session.WorldForInputAsync(anchor.World.Frame, token);
                if (pickup?.ShouldStop(world.Frame) == true && await pickup.InteractAsync(world.Frame, token) is { } kind)
                {
                    var before = anchor;
                    anchor = await session.RecoverLocalAnchorAsync(before.Position, world.Frame, 14, before.Generation, token);
                    if (kind != AzurAssistant.Game.Interaction.PickupKind.Gather && distance <= 8 && anchor.Position.DistanceTo(target) <= 10)
                        return (anchor, null);
                    continue;
                }
                if (anchor.FacingDegrees is not { } facing || world.FacingDegrees is not { } hud
                    || Math.Abs(CameraSteering.Difference(hud, facing)) > 12)
                    throw new NavigationException("大图与大世界箭头未同时确认相同朝向，已停止移动。");
                var bearing = CameraSteering.Bearing(anchor.Position, target);
                var error = CameraSteering.Difference(bearing, hud - 90);
                var turn = 0;
                if (Math.Abs(error) > 14)
                {
                    turn = turnGain is { } gain
                        ? Math.Clamp(CameraSteering.MouseDelta(Math.Clamp(error, -65, 65), gain), -192, 192)
                        : Math.Sign(error) * 64;
                    await context.Input.MovePointerRelativeAsync(world.Frame, turn, 0, token);
                    await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(150), token);
                    world = await session.WorldForInputAsync(anchor.World.Frame, token);
                    // The character may still face its old direction until the short forward input.
                    if (world.FacingDegrees is not { } now || Math.Min(Math.Abs(CameraSteering.Difference(now, hud)),
                        Math.Abs(CameraSteering.Difference(now, hud + turn * (turnGain ?? 0)))) > 15)
                        throw new NavigationException("转向后大世界箭头与预期不符，已停止移动。");
                }
                // W is always released before opening the map, including interruption or cancellation.
                var duration = turn != 0 ? 120 : (int)Math.Clamp(distance * 14, 60, 250);
                context.Log($"大图分段复核 {step + 1}：距目标 {distance:F1}px，核对方向后继续前进");
                reachable = 6 + .16 * duration;
                step++;
                if (turn == 0 && stalled >= 2)
                {
                    if (jumpAttempts >= 2) throw new NavigationException("地区地图连续确认越障后仍未前进，已停步。");
                    // Two independent map-checked steps already established that W is obstructed in this direction.
                    using var forward = await context.Input.BeginKeyHoldAsync(world.Frame, GameKey.Forward, token);
                    await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(80), token);
                    await forward.JumpAsync(world.Frame, token);
                    jumpAttempts++;
                    reachable = 52;
                    context.Log("地区地图复核前进受阻，保持 W 并尝试二段跳");
                    await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(180), token);
                }
                else await context.Input.HoldKeyAsync(world.Frame, GameKey.Forward, TimeSpan.FromMilliseconds(duration), token);
                var next = await session.RecoverLocalAnchorAsync(anchor.Position, world.Frame, reachable, anchor.Generation, token);
                if (anchor.Generation != next.Generation)
                {
                    anchor = next;
                    turnGain = null;
                    continue;
                }
                var remaining = next.Position.DistanceTo(target);
                if (turn != 0)
                {
                    if (next.FacingDegrees is not { } after)
                        throw new NavigationException("短步后未确认大图箭头朝向，已停止。");
                    var change = CameraSteering.Difference(after, hud);
                    var measured = change / turn;
                    if (!CameraSteering.ReliableGain(change, measured, turnGain * turn)
                        || turnGain is { } previous && Math.Sign(previous) != Math.Sign(measured))
                        throw new NavigationException("大图未确认可靠的转向响应，已停止。");
                    var nextError = CameraSteering.Difference(CameraSteering.Bearing(next.Position, target), after - 90);
                    if (turnGain.HasValue && Math.Abs(nextError) >= Math.Abs(error) && remaining > ArrivalRadius)
                        throw new NavigationException("大图复核发现转向未接近目标方向，已停止。");
                    turnGain = measured;
                    progressReference = remaining;
                    stalled = 0;
                }
                else
                {
                    if (remaining > distance + 2)
                        throw new NavigationException("大图复核发现短步远离目标，已停止。");
                    if (progressReference - remaining >= 1)
                    {
                        if (progressReference - remaining >= 6) jumpAttempts = 0;
                        progressReference = remaining;
                        stalled = 0;
                    }
                    else stalled++;
                }
                anchor = next;
            }
            catch (ObservationInvalidatedException)
            {
                await context.Execution.WaitAsync(token);
                if (anchor.Generation == context.Execution.Generation) throw;
                context.Input.ReleaseAll();
                anchor = await session.RecoverLocalAnchorAsync(anchor.Position, anchor.World.Frame, reachable, anchor.Generation, token);
                turnGain = null;
            }
        }
    }
}
