using AzurAssistant.Contracts;

namespace AzurAssistant.Game.Navigation;

/// <summary>Uses independent local-map observations during a sustained loss of minimap terrain.</summary>
internal sealed class CaptureMapAssistedTravel(TaskContext context, NavigationSession session)
{
    internal const double ArrivalRadius = NavigationSession.GroundArrivalRadius;
    internal double ArrivalToleranceFor(MapPosition target) => session.ArrivalRadiusFor(target);
    private const double MaxSegmentAdvance = 56;
    // 单点行程不足一次地图短步时，先按剩余距离限时松键。小地图可能直到飞过终点才恢复。
    internal static bool ShouldFlyUntilTracked(double distance, double radius) =>
        distance > radius && distance - radius * .75 > MaxSegmentAdvance;

    public async Task<(LocalMapAnchor Anchor, NavigationObservation? Tracking)> RecoverAsync(
        MapPosition origin, FrameSnapshot reference, double radius, MapPosition target, double maximumDistance,
        double? turnGain, CancellationToken token, int? referenceGeneration = null, bool requireMapStep = false,
        Action<double>? verifiedDistance = null, CaptureCoordinateMover.ObstacleAttempts? obstacle = null, double? flightSpeed = null,
        bool independentMapFix = false, LocalMapAnchor? confirmed = null)
    {
        if (!origin.SameMap(target))
            throw new NavigationException("最后可信坐标与目标不在同一张地图，已停止。");
        var initialGeneration = referenceGeneration ?? context.Execution.Generation;
        var anchor = confirmed is not null && confirmed.Generation == context.Execution.Generation
            && NavigationSession.Fresh(confirmed.World.Frame, 600) && context.Execution.IsObservationCurrent(confirmed.World.Frame)
            ? confirmed : await session.RecoverLocalAnchorAsync(origin, reference, radius, initialGeneration, token, independentMapFix);
        if (anchor.Generation != initialGeneration) { turnGain = null; flightSpeed = null; }
        if (anchor.Position.DistanceTo(target) > maximumDistance)
            throw new NavigationException("重新定位的起点超出本次移动允许的距离。");
        if (session.Flying && session.RouteStep is not null && ShouldFlyUntilTracked(anchor.Position.DistanceTo(target), ArrivalToleranceFor(target)))
            return (anchor, await FlyUntilTrackedAsync(anchor,target,turnGain,token));
        var progressReference = anchor.Position.DistanceTo(target);
        var stalled = 0;
        obstacle ??= new CaptureCoordinateMover.ObstacleAttempts();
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
                if (distance <= ArrivalToleranceFor(target)) return (anchor, null);
                // A fix which repeatedly disappears at the same place must not send the mover back into the same loop.
                // Verify one bounded step with independent map readings before handing off to the minimap again.
                var confirmedFlightHeading = session.Flying && anchor.HasConfirmedHeading;
                if (!confirmedFlightHeading && (!requireMapStep || step > 0))
                {
                    try { return (anchor, await session.LocateNearAnchorAsync(anchor, token)); }
                    catch (MinimapUnavailableException) { }
                }
                if (step >= 16) throw new NavigationException("小地图持续缺少地形，分段复核已达上限，已原地停止。");

                if (stalled >= 2 && session.LandingDelay is { } landing && landing > TimeSpan.Zero)
                {
                    await context.Execution.DelayAsync(landing, token);
                    anchor = await session.RecoverLocalAnchorAsync(anchor.Position, anchor.World.Frame, CaptureCoordinateMover.JumpRadius, anchor.Generation, token);
                    continue;
                }
                var world = confirmedFlightHeading && NavigationSession.Fresh(anchor.World.Frame, 350)
                    && context.Execution.IsObservationCurrent(anchor.World.Frame) ? anchor.World
                    : await session.WorldForInputAsync(anchor.World.Frame, token);
                if (anchor.FacingDegrees is not { } facing || world.FacingDegrees is not { } hud
                    || Math.Abs(CaptureCameraSteering.Difference(hud, facing)) > 12)
                    throw new NavigationException("大图与大世界箭头未同时确认相同朝向，已停止移动。");
                var bearing = CaptureCameraSteering.Bearing(anchor.Position, target);
                var error = CaptureCameraSteering.Difference(bearing, hud - 90);
                var turn = 0;
                if (Math.Abs(error) > 14)
                {
                    turn = turnGain is { } gain
                        ? CaptureCameraSteering.MouseDelta(error, gain)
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
                    if (world.FacingDegrees is not { } now || !CaptureCameraSteering.ConsistentDuringTurn(hud, now, turnGain * turn))
                        throw new NavigationException("转向后大世界箭头与预期不符，已停止移动。");
                }
                // W is always released before opening the map, including interruption or cancellation.
                var duration = turn != 0 ? (calibrationMisses == 0 ? 200 : 300) : (int)Math.Clamp(distance * 14, 60, step > 0 && stalled == 0 && distance >= 30 ? 450 : 250);
                context.Log($"大图分段复核 {step + 1}：距目标 {distance:F1}px，核对方向后继续前进");
                reachable = 6 + .16 * duration;
                step++;
                var jumped = !session.Flying && turn == 0 && stalled >= 2;
                double heldSeconds = 0;
                if (jumped)
                {
                    var doubleJump = obstacle.NextIsDouble(anchor.Position, target);
                    // Two independent map-checked steps already established that W is obstructed in this direction.
                    using var forward = await context.Input.BeginKeyHoldAsync(world.Frame, GameKey.Forward, token);
                    await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(80), token);
                    await session.JumpAsync(forward, world.Frame, token, doubleJump);
                    obstacle.Record(anchor.Position);
                    reachable = CaptureCoordinateMover.JumpRadius;
                    context.Log($"地区地图复核前进受阻，在 ({anchor.Position.X:F1}, {anchor.Position.Y:F1}) 保持 W 进行{(doubleJump ? "二段跳" : "一段跳")}");
                    await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(180), token);
                }
                else if (session.Flying && turn == 0)
                {
                    var budget = FlightSegmentBudget(distance, flightSpeed, ArrivalToleranceFor(target));
                    // The independent map check includes room for inertial drift after W is released.
                    reachable = 90;
                    var segment = await FlyStraightAsync(anchor, world, target, bearing, budget, token);
                    heldSeconds = segment.HeldSeconds;
                    if (segment.Tracking is { } tracking)
                    {
                        context.Log($"飞行直进中小地图已恢复，距目标 {tracking.Position!.DistanceTo(target):F1}px");
                        return (anchor, tracking);
                    }
                    context.Log($"飞行直进后打开地区地图复核（W {heldSeconds:F2} 秒，预算 {budget.TotalSeconds:F2} 秒）");
                }
                else if (session.Flying)
                {
                    NavigationObservation? lastFix;
                    try
                    {
                        lastFix = await CaptureCoordinateMover.FlyTurnStepAsync(context, session,
                            world with { Position = anchor.Position }, target, bearing, error, token);
                    }
                    catch (MinimapUnavailableException)
                    {
                        anchor = await session.RecoverLocalAnchorAsync(anchor.Position, world.Frame, 90, anchor.Generation, token);
                        turnGain = null;
                        continue;
                    }
                    if (lastFix is not null)
                    {
                        if (!lastFix.IsAnchorRelative && NavigationSession.Fresh(lastFix.Frame)
                            && context.Execution.IsObservationCurrent(lastFix.Frame))
                            return (anchor, lastFix);
                        world = lastFix;
                    }
                    reachable = lastFix is null ? Math.Min(90, 8 + .12 * Math.Min(650, CaptureCoordinateMover.FlightTurnDuration(error))) : 45;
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
                if (heldSeconds >= .2 && anchor.Position.DistanceTo(next.Position) >= 3)
                {
                    var measured = anchor.Position.DistanceTo(next.Position) / heldSeconds;
                    if (measured is >= 4 and <= 180) flightSpeed = measured;
                }
                if (remaining <= ArrivalToleranceFor(target)) return (next, null);
                if (turn != 0)
                {
                    if (next.FacingDegrees is not { } after)
                        throw new NavigationException("短步后未确认大图箭头朝向，已停止。");
                    var change = CaptureCameraSteering.Difference(after, hud);
                    if (turnGain is { } previousGain) change = CaptureCameraSteering.UnwrapTurn(change, turn * previousGain);
                    var measured = change / turn;
                    if (!CaptureCameraSteering.ReliableGain(change, measured, turnGain * turn)
                        || turnGain is { } previous && Math.Sign(previous) != Math.Sign(measured))
                    {
                        context.Log($"地区地图转向复核：鼠标 {turn}，朝向 {hud:F1}° → {after:F1}°，移动 {next.Position.DistanceTo(anchor.Position):F1}px");
                        if (++calibrationMisses >= 2) throw new NavigationException("连续两次地区地图复核均未确认可靠转向，已停止。");
                        anchor = next;
                        turnGain = null;
                        continue;
                    }
                    calibrationMisses = 0;
                    var nextError = CaptureCameraSteering.Difference(CaptureCameraSteering.Bearing(next.Position, target), after - 90);
                    if (turnGain.HasValue && Math.Abs(nextError) >= Math.Abs(error) && remaining > ArrivalToleranceFor(target)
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

    internal async Task<NavigationObservation> FlyUntilTrackedAsync(LocalMapAnchor anchor, MapPosition target,
        double? turnGain, CancellationToken token)
    {
        var generation = context.Execution.Generation;
        if (anchor.Generation != generation || !anchor.Position.SameMap(target) || !anchor.MapFrame.SameViewport(anchor.World.Frame))
            throw new ObservationInvalidatedException();
        var hud = new MountHud();
        var bearing = CaptureCameraSteering.Bearing(anchor.Position,target);
        var gain = turnGain ?? session.FlightCalibration?.Gain ?? .125;
        var world = await session.WorldForInputAsync(anchor.World.Frame,token);
        void Validate(NavigationObservation o)
        {
            token.ThrowIfCancellationRequested();
            session.CheckMovementGeneration();
            if (context.Execution.Generation != generation || !anchor.World.Frame.SameViewport(o.Frame)
                || !context.Execution.IsObservationCurrent(o.Frame) || !NavigationSession.Fresh(o.Frame)
                || o.Page != NavigationPage.World || o.IsInHome || !MountHud.CanRead(o.Frame) || !hud.IsFlying(o.Frame))
                throw new ObservationInvalidatedException();
        }
        Validate(world);
        var yaw = world.FacingDegrees ?? anchor.FacingDegrees ?? anchor.World.FacingDegrees;
        if (yaw is not {} heading || !double.IsFinite(heading)) throw new ObservationInvalidatedException();
        var error = CaptureCameraSteering.Difference(bearing,heading-90);
        // The character arrow may not rotate before W. Send one correction, split only for input limits.
        var remaining = Math.Abs(error)>10 ? CaptureCameraSteering.MouseDelta(error,gain) : 0;
        while (remaining!=0)
        {
            var dx=Math.Clamp(remaining,-192,192);
            await context.Input.MovePointerRelativeAsync(world.Frame,dx,0,token);
            remaining-=dx;
            world=await session.WorldForInputAsync(world.Frame,token);
            Validate(world);
        }
        context.Log($"失锁脱离：大图定向 {bearing:F1}°，保持 W 直至小地图恢复");
        using var work=CancellationTokenSource.CreateLinkedTokenSource(token);
        var hold=await context.Input.BeginKeyHoldAsync(world.Frame,GameKey.Forward,token);
        var started=System.Diagnostics.Stopwatch.GetElapsedTime(0);
        var nextTurn=started+TimeSpan.FromMilliseconds(600);
        var last=world.Frame;
        Task<NavigationObservation>? probe=null;
        NavigationObservation? candidate=null;
        try
        {
            while(true)
            {
                var frame=await context.Frames.ReadForInputCheckAsync(last.SystemTimestamp,token);
                if(frame is null || frame.Id<=last.Id || frame.SystemTimestamp<=last.SystemTimestamp) throw new ObservationInvalidatedException();
                var live=await session.FlightHudReader(frame,token);
                Validate(live);
                last=frame;
                await hold.RefreshAsync(frame,token);
                if(probe is {IsCompleted:true})
                {
                    var sample=await probe;
                    probe=null;
                    if(sample.Position is {} other && !other.SameMap(target)) throw new NavigationException("脱离期间地图变化，已松键");
                    if(sample is {Page:NavigationPage.World,Position:{} p,HasPendingPosition:false,IsAnchorRelative:false,IsInHome:false}
                        && sample.Frame.SameViewport(frame) && NavigationSession.Fresh(sample.Frame)
                        && context.Execution.IsObservationCurrent(sample.Frame) && sample.Frame.SystemTimestamp>world.Frame.SystemTimestamp
                        && CaptureCoordinateMover.FlightDisplacementPlausible(anchor.Position.DistanceTo(p),(sample.Frame.SystemTimestamp-world.Frame.SystemTimestamp).TotalSeconds))
                    {
                        if(candidate?.Position is {} before && sample.Frame.Id>candidate.Frame.Id
                            && (sample.Frame.SystemTimestamp-candidate.Frame.SystemTimestamp).TotalMilliseconds<=CaptureCoordinateMover.FlightFixGapMilliseconds
                            && CaptureCoordinateMover.FlightDisplacementPlausible(before.DistanceTo(p),(sample.Frame.SystemTimestamp-candidate.Frame.SystemTimestamp).TotalSeconds))
                        {
                            context.Log($"小地图独立定位已恢复 ({p.X:F1},{p.Y:F1})，结束失锁直进");
                            return sample;
                        }
                        candidate=sample;
                    }
                    else candidate=null;
                }
                if(probe is null) probe=Task.Run(()=>session.MinimapReader(frame,work.Token),work.Token);
                if(frame.SystemTimestamp>=nextTurn && live.FacingDegrees is {} angle && double.IsFinite(angle))
                {
                    var drift=CaptureCameraSteering.Difference(bearing,angle-90);
                    if(Math.Abs(drift)>14) await context.Input.MovePointerRelativeAsync(frame,Math.Clamp(CaptureCameraSteering.MouseDelta(drift,gain),-96,96),0,token);
                    nextTurn=frame.SystemTimestamp+TimeSpan.FromMilliseconds(350);
                }
            }
        }
        finally
        {
            hold.Dispose();
            work.Cancel();
            if(probe!=null) try {await probe;} catch(OperationCanceledException) when(work.IsCancellationRequested) { }
            if(System.Diagnostics.Stopwatch.GetElapsedTime(0)-started>=TimeSpan.FromSeconds(CaptureCoordinateMover.FlightCruiseHoldSeconds)
                && generation==context.Execution.Generation && !await CaptureCoordinateMover.CancelFlightCruiseAsync(context,last,token) && !token.IsCancellationRequested)
                throw new CaptureCruiseStopUnconfirmedException("失锁直进后未确认自动巡航已解除");
        }
    }

    internal static TimeSpan FlightSegmentBudget(double distance, double? measuredSpeed,
        double arrivalRadius = NavigationSession.FlightArrivalRadius)
    {
        // Start with a short speed measurement if this mount has no recent travel samples.
        var speed = measuredSpeed is >= 4 and <= 180 ? measuredSpeed.Value : 180;
        // Match the active flight arrival check so a precise landing cannot stall inside the normal braking margin.
        var advance = Math.Clamp(distance - arrivalRadius * .75, 0, MaxSegmentAdvance);
        return TimeSpan.FromSeconds(Math.Min(measuredSpeed is >= 4 and <= 180 ? 2 : .30, advance / speed));
    }

    internal async Task<(NavigationObservation? Tracking, double HeldSeconds)> FlyStraightAsync(
        LocalMapAnchor anchor, NavigationObservation world, MapPosition target, double bearing,
        TimeSpan budget, CancellationToken token, bool cruise = false)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        var hold = await context.Input.BeginKeyHoldAsync(world.Frame, GameKey.Forward, limit.Token);
        var started = context.Execution.Elapsed;
        limit.CancelAfter(budget);
        var previous = world.Frame;
        Task<NavigationObservation>? probe = null;
        NavigationObservation? tracking = null;
        bool confirmed = !cruise;
        double heldSeconds;
        try
        {
            while (true)
            {
                var hud = await session.WaitAsync(_ => true, "地图定位后的飞行直进", limit.Token,
                    budget.TotalSeconds + .1, 0, requestFreshFrame: true, observe: session.FlightHudReader,
                    capturedAfter: previous.SystemTimestamp);
                if (context.Execution.Generation != anchor.Generation || !anchor.World.Frame.SameViewport(hud.Frame))
                    throw new ObservationInvalidatedException();
                if (hud.Page != NavigationPage.World || (cruise && (hud.IsInHome || hud.FacingDegrees is not {} yaw || !double.IsFinite(yaw)
                    || !session.HasTravelHud(hud.Frame) || !MountHud.CanRead(hud.Frame))) || hud.FacingDegrees is { } facing
                    && Math.Abs(CaptureCameraSteering.Difference(bearing, facing - 90)) > 14)
                {
                    tracking = null;
                    break;
                }
                previous = hud.Frame;
                await hold.RefreshAsync(hud.Frame, limit.Token);
                if (probe is { IsCompleted: true })
                {
                    var sample = await probe;
                    probe = null;
                    if (sample.Position is { } p && !p.SameMap(target))
                        throw new NavigationException("直进期间地图已变化，已松开 W。");
                    var candidate = tracking;
                    tracking = null;
                    if (sample.Page == NavigationPage.World && sample.Position is { } point && !sample.IsAnchorRelative
                        && !sample.HasPendingPosition && !sample.IsInHome && anchor.World.Frame.SameViewport(sample.Frame)
                        && NavigationSession.Fresh(sample.Frame) && context.Execution.IsObservationCurrent(sample.Frame))
                    {
                        var displacement = point.DistanceTo(anchor.Position);
                        var elapsed = (sample.Frame.SystemTimestamp - world.Frame.SystemTimestamp).TotalSeconds;
                        var maxDistance = cruise ? 8 + 180 * elapsed : Math.Min(90, 8 + 180 * elapsed);
                        if (elapsed > 0 && displacement <= maxDistance && (displacement <= 8
                            || Math.Abs(CaptureCameraSteering.Difference(CaptureCameraSteering.Bearing(anchor.Position, point), bearing)) <= 30))
                        {
                            tracking = sample;
                            if (!cruise && point.DistanceTo(target) <= ArrivalToleranceFor(target)) break;
                            if (cruise && candidate?.Position is {} before && sample.Frame.Id>candidate.Frame.Id
                                && sample.Frame.SystemTimestamp-candidate.Frame.SystemTimestamp <= TimeSpan.FromMilliseconds(CaptureCoordinateMover.FlightFixGapMilliseconds)
                                && CaptureCoordinateMover.FlightDisplacementPlausible(before.DistanceTo(point),
                                    (sample.Frame.SystemTimestamp-candidate.Frame.SystemTimestamp).TotalSeconds))
                            {
                                confirmed=true;
                                break;
                            }
                        }
                    }
                }
                // Terrain registration is optional during a bounded, independently map-confirmed flight.
                // Only the foreground loop owns W. It keeps validating real HUD frames while registration runs.
                if (probe is null)
                {
                    var frame = hud.Frame;
                    probe = Task.Run(() => session.MinimapReader(frame, limit.Token), limit.Token);
                }
            }
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested && !token.IsCancellationRequested) { }
        catch (MovementFrameTimeoutException) { tracking = null; context.Log("飞行直进画面超时，已松开 W，重新核对地区地图"); }
        finally
        {
            hold.Dispose();
            heldSeconds = (context.Execution.Elapsed - started).TotalSeconds;
            limit.Cancel();
            if (probe is not null)
            {
                try { await probe; }
                catch (OperationCanceledException) when (limit.IsCancellationRequested) { }
            }
        }
        token.ThrowIfCancellationRequested();
        return (confirmed && tracking is not null && NavigationSession.Fresh(tracking.Frame)
            && context.Execution.IsObservationCurrent(tracking.Frame) ? tracking : null, heldSeconds);
    }

    internal static bool PassedWaypoint(MapPosition from, MapPosition to, MapPosition target)
    {
        if (!from.SameMap(to) || !from.SameMap(target)) return false;
        var dx = to.X - from.X;
        var dy = to.Y - from.Y;
        var squared = dx * dx + dy * dy;
        if (squared <= 0 || squared > CaptureCoordinateMover.JumpRadius * CaptureCoordinateMover.JumpRadius) return false;
        var fraction = ((target.X - from.X) * dx + (target.Y - from.Y) * dy) / squared;
        return fraction is > 0 and < 1 && double.Hypot(from.X + fraction * dx - target.X,
            from.Y + fraction * dy - target.Y) <= ArrivalRadius;
    }
}
