using AzurAssistant.Contracts;

namespace AzurAssistant.Game.Navigation;

/// <summary>Uses independent local-map observations during a sustained loss of minimap terrain.</summary>
internal sealed class MapAssistedTravel(TaskContext context, NavigationSession session)
{
    internal const double ArrivalRadius = NavigationSession.GroundArrivalRadius;
    internal double ArrivalTolerance => session.ArrivalRadius;
    public async Task<(LocalMapAnchor Anchor, NavigationObservation? Tracking)> RecoverAsync(
        MapPosition origin, FrameSnapshot reference, double radius, MapPosition target, double maximumDistance,
        double? turnGain, CancellationToken token, int? referenceGeneration = null, bool requireMapStep = false,
        Action<double>? verifiedDistance = null, CoordinateMover.ObstacleAttempts? obstacle = null)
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
        obstacle ??= new CoordinateMover.ObstacleAttempts();
        var correctedOvershoot = false;
        var poorTurns = 0;
        var step = 0;
        var calibrationMisses = 0;
        var staleInputs = 0;
        while (true)
        {
            // At rest keep the small arrival radius. Once W is dispatched it may travel up to this step's bounded radius.
            var reachable = 8d;
            try
            {
                var distance = anchor.Position.DistanceTo(target);
                verifiedDistance?.Invoke(distance);
                if (distance <= ArrivalTolerance) return (anchor, null);
                // A fix which repeatedly disappears at the same place must not send the mover back into the same loop.
                // Verify one bounded step with independent map readings before handing off to the minimap again.
                if (!requireMapStep || step > 0)
                {
                    try { return (anchor, await session.LocateNearAnchorAsync(anchor, token)); }
                    catch (MinimapUnavailableException) { }
                }
                if (step >= 16) throw new NavigationException("小地图持续缺少地形，分段复核已达上限，已原地停止。");

                if (stalled >= 2 && session.LandingDelay is { } landing && landing > TimeSpan.Zero)
                {
                    await context.Execution.DelayAsync(landing, token);
                    anchor = await session.RecoverLocalAnchorAsync(anchor.Position, anchor.World.Frame, CoordinateMover.JumpRadius, anchor.Generation, token);
                    continue;
                }
                var world = await session.WorldForInputAsync(anchor.World.Frame, token);
                if (anchor.FacingDegrees is not { } facing || world.FacingDegrees is not { } hud
                    || Math.Abs(CameraSteering.Difference(hud, facing)) > 12)
                    throw new NavigationException("大图与大世界箭头未同时确认相同朝向，已停止移动。");
                var bearing = CameraSteering.Bearing(anchor.Position, target);
                var error = CameraSteering.Difference(bearing, hud - 90);
                var turn = 0;
                if (Math.Abs(error) > 14)
                {
                    turn = turnGain is { } gain
                        ? CameraSteering.MouseDelta(error, gain)
                        : Math.Sign(error) * (session.Flying ? (calibrationMisses == 0 ? 160 : 256) : (calibrationMisses == 0 ? 64 : 112));
                    var sent = 0;
                    while (sent != turn)
                    {
                        var packet = Math.Clamp(turn - sent, -192, 192);
                        await context.Input.MovePointerRelativeAsync(world.Frame, packet, 0, token);
                        sent += packet;
                        await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(sent == turn ? 150 : 40), token);
                        world = await session.WorldForInputAsync(anchor.World.Frame, token);
                        if (context.Execution.Generation != anchor.Generation) throw new ObservationInvalidatedException();
                    }
                    // The character may still face its old direction until the short forward input.
                    if (world.FacingDegrees is not { } now || !CameraSteering.ConsistentDuringTurn(hud, now, turnGain * turn))
                        throw new NavigationException("转向后大世界箭头与预期不符，已停止移动。");
                }
                // W is always released before opening the map, including interruption or cancellation.
                var duration = turn != 0 ? (calibrationMisses == 0 ? 200 : 300) : (int)Math.Clamp(distance * 14, 60, step > 0 && stalled == 0 && distance >= 30 ? 450 : 250);
                context.Log($"大图分段复核 {step + 1}：距目标 {distance:F1}px，核对方向后继续前进");
                reachable = 6 + .16 * duration;
                step++;
                var jumped = !session.Flying && turn == 0 && stalled >= 2;
                if (jumped)
                {
                    var doubleJump = obstacle.NextIsDouble(anchor.Position, target);
                    // Two independent map-checked steps already established that W is obstructed in this direction.
                    using var forward = await context.Input.BeginKeyHoldAsync(world.Frame, GameKey.Forward, token);
                    await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(80), token);
                    await session.JumpAsync(forward, world.Frame, token, doubleJump);
                    obstacle.Record(anchor.Position);
                    reachable = CoordinateMover.JumpRadius;
                    context.Log($"地区地图复核前进受阻，在 ({anchor.Position.X:F1}, {anchor.Position.Y:F1}) 保持 W 进行{(doubleJump ? "二段跳" : "一段跳")}");
                    await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(180), token);
                }
                else if (session.Flying)
                {
                    var lastFix = await CoordinateMover.FlyTurnStepAsync(context, session,
                        world with { Position = anchor.Position }, target, bearing, error, token);
                    if (lastFix is not null) world = lastFix;
                    reachable = lastFix is null ? Math.Min(90, 8 + .12 * Math.Min(650, CoordinateMover.FlightTurnDuration(error))) : 45;
                }
                else await context.Input.HoldKeyAsync(world.Frame, GameKey.Forward, TimeSpan.FromMilliseconds(duration), token);
                var mapReference = session.Flying ? world.Position ?? anchor.Position : anchor.Position;
                var next = await session.RecoverLocalAnchorAsync(mapReference, world.Frame, reachable, anchor.Generation, token);
                if (anchor.Generation != next.Generation)
                {
                    anchor = next;
                    turnGain = null;
                    continue;
                }
                var remaining = next.Position.DistanceTo(target);
                if (remaining <= ArrivalTolerance) return (next, null);
                if (turn != 0)
                {
                    if (next.FacingDegrees is not { } after)
                        throw new NavigationException("短步后未确认大图箭头朝向，已停止。");
                    var change = CameraSteering.Difference(after, hud);
                    if (turnGain is { } previousGain) change = CameraSteering.UnwrapTurn(change, turn * previousGain);
                    var measured = change / turn;
                    if (!CameraSteering.ReliableGain(change, measured, turnGain * turn)
                        || turnGain is { } previous && Math.Sign(previous) != Math.Sign(measured))
                    {
                        context.Log($"地区地图转向复核：鼠标 {turn}，朝向 {hud:F1}° → {after:F1}°，移动 {next.Position.DistanceTo(anchor.Position):F1}px");
                        if (++calibrationMisses >= 2) throw new NavigationException("连续两次地区地图复核均未确认可靠转向，已停止。");
                        anchor = next;
                        turnGain = null;
                        continue;
                    }
                    calibrationMisses = 0;
                    var nextError = CameraSteering.Difference(CameraSteering.Bearing(next.Position, target), after - 90);
                    if (turnGain.HasValue && Math.Abs(nextError) >= Math.Abs(error) && remaining > ArrivalTolerance
                        && distance - remaining < 1)
                    {
                        if (++poorTurns >= 3) throw new NavigationException("重新校准后多次转向仍未接近目标，已停止。");
                        turnGain = null;
                        anchor = next;
                        context.Log("方向偏差未缩小，按最新位置重新校准转向");
                        continue;
                    }
                    if (distance - remaining >= 1 || turnGain.HasValue && Math.Abs(nextError) < Math.Abs(error)) poorTurns = 0;
                    turnGain = measured;
                    progressReference = remaining;
                    stalled = 0;
                }
                else
                {
                    if (remaining > distance + 2)
                    {
                        // A bounded forward step or jump can pass a close waypoint. Only re-approach
                        // after an independent map fix bounds the crossing, once per recovery.
                        if (correctedOvershoot || !PassedWaypoint(anchor.Position, next.Position, target))
                            throw new NavigationException("大图复核发现短步远离目标，已停止。");
                        correctedOvershoot = true;
                        anchor = next;
                        progressReference = remaining;
                        stalled = 0;
                        context.Log("前进后已越过目标，重新核对方向并接近点位");
                        continue;
                    }
                    if (progressReference - remaining >= 1)
                    {
                        progressReference = remaining;
                        stalled = 0;
                    }
                    else stalled++;
                }
                anchor = next;
            }
            catch (ObservationInvalidatedException invalid) when (invalid.ExpiredBeforeInput && staleInputs++ < 3)
            {
                context.Input.ReleaseAll();
                anchor = await session.RecoverLocalAnchorAsync(anchor.Position, anchor.World.Frame, reachable, anchor.Generation, token);
                turnGain = null;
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

    internal static bool PassedWaypoint(MapPosition from, MapPosition to, MapPosition target)
    {
        if (!from.SameMap(to) || !from.SameMap(target)) return false;
        var dx = to.X - from.X;
        var dy = to.Y - from.Y;
        var squared = dx * dx + dy * dy;
        if (squared <= 0 || squared > CoordinateMover.JumpRadius * CoordinateMover.JumpRadius) return false;
        var fraction = ((target.X - from.X) * dx + (target.Y - from.Y) * dy) / squared;
        return fraction is > 0 and < 1 && double.Hypot(from.X + fraction * dx - target.X,
            from.Y + fraction * dy - target.Y) <= ArrivalRadius;
    }
}
