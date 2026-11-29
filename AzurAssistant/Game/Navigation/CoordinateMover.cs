using AzurAssistant.Contracts;

namespace AzurAssistant.Game.Navigation;

/// <summary>Point movement inside an already confirmed route. Only the caller owns normal world-page boundaries.</summary>
public sealed class CoordinateMover(TaskContext context, NavigationSession session, NavigationObservation? prepared = null)
{
    // The same mover owns contiguous walking points; teleports begin a new camera calibration.
    private double? _turnGain;
    private long _gainGeneration = -1;
    private NavigationObservation? _lastVerified = prepared;
    private int _lastVerifiedGeneration = context.Execution.Generation;
    private LocalMapAnchor? _mapArrival;
    private readonly MapAssistedTravel _mapTravel = new(context, session);

    public async Task ConfirmArrivalAsync(MapPosition target, CancellationToken token)
    {
        if (_mapArrival is null)
        {
            try { await session.ConfirmArrivalAsync(target, token); return; }
            catch (NavigationWaitTimeoutException) when (_lastVerified?.Position is { } p && p.SameMap(target) && p.DistanceTo(target) <= 4)
            {
                _mapArrival = await session.RecoverLocalAnchorAsync(_lastVerified.Position!, _lastVerified.Frame, 8, _lastVerifiedGeneration, token);
                if (_mapArrival.Position.DistanceTo(target) > 4)
                    throw new NavigationException("结束移动时，大图未确认角色位于目标点。");
                return;
            }
        }
        var anchor = await session.RecoverLocalAnchorAsync(_mapArrival.Position, _mapArrival.World.Frame, 8, _mapArrival.Generation, token);
        if (anchor.Position.DistanceTo(target) > MapAssistedTravel.ArrivalRadius)
            throw new NavigationException("结束移动时，大图未再次确认角色位于目标点。");
        _mapArrival = anchor;
    }
    private sealed class TravelFixLost(NavigationObservation last, double speed, string reason, bool pendingPosition = false, double? releaseRadius = null) : Exception(reason)
    {
        public NavigationObservation Last { get; } = last;
        public double Speed { get; } = speed;
        public bool PendingPosition { get; } = pendingPosition;
        public double Radius { get; } = releaseRadius ?? NavigationSession.TravelRecoveryRadius(last, speed);
    }
    private sealed class BlockedAhead(NavigationObservation at) : Exception
    {
        public NavigationObservation At { get; } = at;
    }

    public async Task<MapPosition> MoveAsync(MapPosition target, CancellationToken token, double maximumDistance = 250,
        Func<MapPosition, CancellationToken, Task<MapPosition?>>? confirmBlockedArrival = null)
    {
        var generation = context.Execution.Generation;
        if (_gainGeneration != generation) _turnGain = null;
        _gainGeneration = generation;
        NavigationObservation current;
        var previousAnchor = _mapArrival;
        _mapArrival = null;
        async Task<NavigationObservation?> Recover(MapPosition origin, FrameSnapshot frame, double radius, int referenceGeneration)
        {
            var result = await _mapTravel.RecoverAsync(origin, frame, radius, target, maximumDistance, _turnGain, token, referenceGeneration);
            if (generation != result.Anchor.Generation)
            {
                _turnGain = null;
                _gainGeneration = generation = result.Anchor.Generation;
            }
            if (result.Tracking is not null) return result.Tracking;
            _mapArrival = result.Anchor;
            _lastVerified = null;
            return null;
        }
        try { current = await LocateAsync("点位移动起点定位", token); }
        catch (MinimapUnavailableException) when (previousAnchor is not null || _lastVerified?.Position is not null)
        {
            var origin = previousAnchor?.Position ?? _lastVerified!.Position!;
            var source = previousAnchor?.World.Frame ?? _lastVerified!.Frame;
            var fix = await Recover(origin, source, 10, previousAnchor?.Generation ?? _lastVerifiedGeneration);
            if (fix is null) return target;
            current = fix;
        }
        if (!current.Position!.SameMap(target) || current.Position.DistanceTo(target) > maximumDistance)
            throw new NavigationException("本轮只支持起点250参考像素内的短距离移动；远距离及绕障尚未接入。");
        ForwardMotion? motion = null;
        var turns = 0;
        var retryCalibration = false;
        var recoveries = 0;
        var stalledRecoveries = 0;
        var recoveryDistance = current.Position.DistanceTo(target);
        var attemptedJump = false;
        for (var step = 0; step < 60; step++)
        {
            try
            {
                token.ThrowIfCancellationRequested();
                await context.Execution.WaitAsync(token);
                if (generation != context.Execution.Generation)
                {
                    throw new ObservationInvalidatedException();
                }
                if (current.Position!.DistanceTo(target) <= 4)
                {
                    current = await LocateAsync("停止后确认点位", token, 350);
                    if (current.Position!.DistanceTo(target) <= 4)
                    {
                        _lastVerified = current;
                        _lastVerifiedGeneration = context.Execution.Generation;
                        return target;
                    }
                }
                if (motion is null)
                {
                    current = await session.SetMovementModeAsync(MovementMode.Walk, token);
                    context.Log("短按W同步角色朝向，随后确认稳定箭头方向");
                    (current, motion) = await ForwardAsync(current, token);
                    continue;
                }
                var bearing = CameraSteering.Bearing(current.Position, target);
                var error = CameraSteering.Difference(bearing, motion.Heading);
                if (Math.Abs(error) > 12)
                {
                    current = await session.SetMovementModeAsync(MovementMode.Walk, token);
                    // Travel heading comes from displacement. Use the stationary character heading to measure a turn.
                    if (current.FacingDegrees is null) (current, motion) = await ForwardAsync(current, token, motion);
                    var before = current.FacingDegrees is { } facing ? CameraSteering.Difference(facing - 90, 0) : motion.Heading;
                    bearing = CameraSteering.Bearing(current.Position!, target);
                    error = CameraSteering.Difference(bearing, before);
                    motion = motion with { Heading = before };
                    if (Math.Abs(error) <= 12) continue;
                    if (++turns > 32) throw new NavigationException("分段转向仍未对准目标，已停止。");
                    var dx = _turnGain is { } gain ? CameraSteering.MouseDelta(error, gain) : (retryCalibration ? 96 : 64) * Math.Sign(error);
                    context.Log($"转向 {turns}：计划鼠标 dx={dx}，转前 {before:F1}°，目标 {bearing:F1}°，剩余 {error:F1}°");
                    var sent = 0;
                    while (sent != dx)
                    {
                        current = await FreshAsync(current, token);
                        if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
                        var packet = Math.Clamp(dx - sent, -192, 192);
                        await context.Input.MovePointerRelativeAsync(current.Frame, packet, 0, token);
                        sent += packet;
                        await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(sent == dx ? 150 : 40), token);
                        current = await LocateAsync("转向期间更新定位", token);
                        if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
                    }
                    // The minimap arrow represents the character. Sync it once after the whole camera turn.
                    (current, motion) = await ForwardAsync(current, token, motion);
                    if (generation != context.Execution.Generation) continue;
                    var change = CameraSteering.Difference(motion.Heading, before);
                    var measured = change / dx;
                    context.Log($"转向 {turns} 结果：实发鼠标 dx={sent}，{before:F1}° → {motion.Heading:F1}°，实测 {change:F1}°");
                    if (!CameraSteering.ReliableGain(change, measured, _turnGain * dx) || _turnGain is { } prior && Math.Sign(prior) != Math.Sign(measured))
                    {
                        _turnGain = null;
                        if (retryCalibration) throw new NavigationException("连续两段未测得可靠镜头转向响应，已停止。");
                        retryCalibration = true;
                    }
                    else
                    {
                        // Long turns give a more precise gain than a small probe on a quantized arrow.
                        var weight = Math.Abs(change) >= 30 ? .75 : .5;
                        _turnGain = _turnGain is { } previous ? previous + weight * (measured - previous) : measured;
                        retryCalibration = false;
                    }
                    continue;
                }
                turns = 0; retryCalibration = false;
                var mode = current.Position!.DistanceTo(target) > 16 ? MovementMode.Run : MovementMode.Walk;
                current = await session.SetMovementModeAsync(mode, token);
                (current, motion) = await TravelAsync(current, target, motion, _turnGain, mode, token);
            }
            catch (TravelFixLost lost)
            {
                context.Log($"已松开W，原地重新定位（第 {++recoveries} 次）：{lost.Message}；最后可信位置 ({lost.Last.Position!.X:F1}, {lost.Last.Position.Y:F1})");
                var radius = lost.Radius;
                try { current = await session.RecoverTravelFixAsync(lost.Last, lost.Speed, lost.PendingPosition, token, radius); }
                catch (MinimapUnavailableException)
                {
                    var fix = await Recover(lost.Last.Position, lost.Last.Frame, radius, generation);
                    if (fix is null) return target;
                    current = fix;
                }
                var remaining = current.Position!.DistanceTo(target);
                if (recoveryDistance - remaining >= 4 || remaining <= 4)
                {
                    recoveryDistance = remaining;
                    stalledRecoveries = 0;
                }
                else if (++stalledRecoveries >= 3)
                    throw new NavigationException("已连续三次原地重获坐标，仍未向本点位取得实质进展，已停止。");
                motion = null;
                turns = 0;
                retryCalibration = false;
                context.Log($"已在新帧重新确认位置 ({current.Position!.X:F1}, {current.Position.Y:F1})，重新判断至当前点位的方向");
            }
            catch (MinimapUnavailableException)
            {
                // Outside continuous travel, only a brief heading-sync step may have moved the character.
                var fix = await Recover(current.Position!, current.Frame, 26, generation);
                if (fix is null) return target;
                current = fix;
                motion = null;
                turns = 0;
                retryCalibration = false;
                var remaining = current.Position!.DistanceTo(target);
                if (recoveryDistance - remaining >= 4) { recoveryDistance = remaining; stalledRecoveries = 0; }
                else if (++stalledRecoveries >= 3) throw new NavigationException("连续三次重新定位后仍未接近目标，已停止。");
            }
            catch (BlockedAhead blocked)
            {
                var distance = blocked.At.Position!.DistanceTo(target);
                if (distance <= 8 && confirmBlockedArrival is not null
                    && await confirmBlockedArrival(target, token) is { } stopped)
                    return stopped;
                if (distance <= 6) throw new NavigationException("紧邻目标仍受阻，已松开W；未确认可采集交互。");
                if (attemptedJump) throw new NavigationException("该路段跳跃后再次受阻，已松开W并停止。");
                try { current = await StepOverAsync(blocked.At, target, () => attemptedJump = true, token); }
                catch (ObservationInvalidatedException)
                {
                    await context.Execution.WaitAsync(token);
                    if (generation == context.Execution.Generation) throw;
                    try
                    {
                        current = await session.RecoverTravelFixAsync(blocked.At, 0, false, token, releaseRadius: 25);
                        if (attemptedJump) VerifyJumpProgress(blocked.At.Position!, target, current.Position!);
                    }
                    catch (MinimapUnavailableException)
                    {
                        var anchor = await session.RecoverLocalAnchorAsync(blocked.At.Position!, blocked.At.Frame, 25, generation, token);
                        if (attemptedJump) VerifyJumpProgress(blocked.At.Position!, target, anchor.Position);
                        var fix = await Recover(anchor.Position, anchor.World.Frame, 8, anchor.Generation);
                        if (fix is null) return target;
                        current = fix;
                    }
                }
                if (generation != context.Execution.Generation)
                {
                    _turnGain = null;
                    _gainGeneration = generation = context.Execution.Generation;
                }
                motion = null;
            }
            catch (ObservationInvalidatedException)
            {
                context.Input.ReleaseAll();
                motion = null; _turnGain = null; turns = 0; retryCalibration = false;
                _lastVerified = null; _mapArrival = null;
                // A resumed session is a new route boundary, not a regular intermediate waypoint.
                current = await session.PrepareRouteAsync(token, target.MapId);
                recoveryDistance = current.Position!.DistanceTo(target);
                stalledRecoveries = 0;
                generation = context.Execution.Generation;
                _gainGeneration = generation;
            }
        }
        throw new NavigationException("移动调整次数达到上限，尚未到达目标。");
    }

    private async Task<NavigationObservation> StepOverAsync(NavigationObservation blocked, MapPosition target, Action jumpSent, CancellationToken token)
    {
        var anchor = blocked.Position!;
        bool Aligned(NavigationObservation o) => o.Position is { } p && p.SameMap(anchor) && p.DistanceTo(anchor) <= 2
            && o.FacingDegrees is { } facing && Math.Abs(CameraSteering.Difference(CameraSteering.Bearing(p, target), facing - 90)) <= 25;
        var at = await session.WaitAsync(o => o.Page == NavigationPage.World && Aligned(o), "越障前确认大世界与原地朝向", token, 4, 250,
            NavigationStability.Stationary, observationOnly: true);
        if (!NavigationSession.Fresh(at.Frame))
            at = await session.WaitAsync(Aligned, "越障按键前复核坐标", token, 2, 0, minimapOnly: true, requestFreshFrame: true);
        context.Log($"持续前进但坐标保持原地，朝向目标，在 ({anchor.X:F1}, {anchor.Y:F1}) 尝试一次W+空格");
        using (var forward = await context.Input.BeginKeyHoldAsync(at.Frame, GameKey.Forward, token))
        {
            await forward.JumpAsync(at.Frame, token);
            jumpSent();
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(250), token);
        }
        var landed = await session.WaitAsync(o => o.Position is { } p && p.SameMap(anchor) && p.DistanceTo(anchor) <= 25,
            "跳跃后松开W并原地重新定位", token, 5, 500, NavigationStability.Stationary, minimapOnly: true, observationOnly: true);
        var position = landed.Position!;
        VerifyJumpProgress(anchor, target, position);
        context.Log($"跳跃后位置已稳定并接近目标，重新规划剩余路段，位置 ({position.X:F1}, {position.Y:F1})");
        return landed;
    }

    private static void VerifyJumpProgress(MapPosition origin, MapPosition target, MapPosition landed)
    {
        if (origin.DistanceTo(target) - landed.DistanceTo(target) < 1)
            throw new NavigationException("一次W+空格后未确认向目标产生位移，已停止。");
    }

    private Task<NavigationObservation> LocateAsync(string step, CancellationToken token, double stable = 0) =>
        session.LocateMinimapAsync(step, token, stable, observationOnly: true);

    private async Task<NavigationObservation> FreshAsync(NavigationObservation current, CancellationToken token)
    {
        if (!context.Execution.IsObservationCurrent(current.Frame)) throw new ObservationInvalidatedException();
        if (NavigationSession.Fresh(current.Frame)) return current;
        var fresh = await session.LocateMinimapAsync("行动前重新定位", token, requestFreshFrame: true);
        if (current.Position!.DistanceTo(fresh.Position!) > 2) throw new ObservationInvalidatedException();
        return fresh;
    }

    private async Task<(NavigationObservation, ForwardMotion)> ForwardAsync(NavigationObservation current, CancellationToken token,
        ForwardMotion? previousMotion = null)
    {
        current = await FreshAsync(current, token);
        var origin = current;
        var generation = context.Execution.Generation;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            current = await FreshAsync(current, token);
            await context.Input.HoldKeyAsync(current.Frame, GameKey.Forward, TimeSpan.FromMilliseconds(120), token);
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(120), token);
            current = await LocateAsync("短步后等待位置稳定", token, 200);
            NavigationObservation? facing = null;
            using (var deadline = context.Execution.CreateDeadline(token))
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(2.6));
                try
                {
                    facing = await session.WaitAsync(o => o.Position is not null && o.FacingDegrees is not null,
                        "确认短步后的稳定朝向", deadline.Token, 3, 200, NavigationStability.Facing, minimapOnly: true, observationOnly: true);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            }
            if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
            current = facing ?? await LocateAsync("朝向暂未确认，重新定位", token);
            var displacement = origin.Position!.DistanceTo(current.Position!);
            if (displacement > 35) throw new NavigationException("短步期间坐标发生不可信跳变，已停止。");
            if (facing?.FacingDegrees is { } heading)
            {
                // Heading confirmation does not require travel. Speed is updated from actual continuous motion later.
                var motion = new ForwardMotion(CameraSteering.Difference(heading - 90, 0), previousMotion?.PixelsPerMillisecond ?? .015);
                context.Log($"短步朝向确认：累计位移 {displacement:F2}px，前进方向 {motion.Heading:F1}°");
                return (current, motion);
            }
            if (displacement >= 1.2)
            {
                var measured = ForwardMotion.Measure(origin.Position!, current.Position!, (attempt + 1) * 120);
                context.Log($"箭头暂未确认，使用累计步行位移 {displacement:F2}px 确认方向 {measured.Heading:F1}°");
                return (current, measured);
            }
            if (attempt == 0) context.Log("箭头持续不清晰且位移不足以判断方向，重新定位后仅补一次短步同步");
        }
        throw new NavigationException("两次短步后箭头方向仍不清晰，累计位移也不足以确认方向；已停止，未判定为障碍。");
    }

    private async Task<(NavigationObservation, ForwardMotion)> TravelAsync(NavigationObservation current, MapPosition target,
        ForwardMotion motion, double? gain, MovementMode mode, CancellationToken token)
    {
        current = await FreshAsync(current, token);
        var generation = context.Execution.Generation;
        var checkpoint = current;
        var progressAt = current.Frame.SystemTimestamp;
        var stationarySince = current;
        var bestDistance = current.Position!.DistanceTo(target);
        var previous = current;
        var lastTurn = current.Frame.SystemTimestamp;
        (int Dx, double Heading)? pendingTurn = null;
        void LogTravelTurn(NavigationObservation result)
        {
            if (pendingTurn is not { } turn || result.Frame.SystemTimestamp - lastTurn < TimeSpan.FromMilliseconds(150)
                || result.FacingDegrees is not { } facing) return;
            context.Log($"行进微调结果：鼠标 dx={turn.Dx}，{turn.Heading:F1}° → {CameraSteering.Difference(facing - 90, 0):F1}°");
            pendingTurn = null;
        }
        var loggedAt = current.Frame.SystemTimestamp;
        var speed = mode == MovementMode.Walk ? Math.Min(15, motion.PixelsPerMillisecond * 1000) : motion.PixelsPerMillisecond * 1000;
        using (var hold = await context.Input.BeginKeyHoldAsync(current.Frame, GameKey.Forward, token))
        {
            while (true)
            {
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(70), token);
                if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
                var remaining = .72 - NavigationSession.Age(previous.Frame).TotalSeconds;
                if (remaining <= 0) throw new TravelFixLost(previous, speed, "上一张前进定位帧已过期");
                try { current = await session.WaitAsync(_ => true, "持续前进定位", token, Math.Min(.55, remaining), 0, minimapOnly: true); }
                catch (NavigationException ex) { throw new TravelFixLost(previous, speed, ex.Message); }
                if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
                if (current.Position is null) throw new TravelFixLost(previous, speed, current.Diagnostic, current.HasPendingPosition);
                LogTravelTurn(current);
                var dt = (current.Frame.SystemTimestamp - previous.Frame.SystemTimestamp).TotalSeconds;
                if (dt <= 0 || !current.Position.SameMap(previous.Position!) || current.Position.DistanceTo(previous.Position!) > Math.Max(8, dt * 180))
                    throw new TravelFixLost(previous, speed, "行进坐标与上一张定位帧不连续");
                if (NavigationSession.Age(previous.Frame).TotalSeconds > .72)
                    throw new TravelFixLost(current, speed, "前进定位观察超时");
                var distance = current.Position.DistanceTo(target);
                if (current.Position.DistanceTo(stationarySince.Position!) > 1)
                    stationarySince = current;
                if (distance < bestDistance - .8) { bestDistance = distance; progressAt = current.Frame.SystemTimestamp; }
                if (current.Frame.SystemTimestamp - progressAt > TimeSpan.FromSeconds(1.8))
                {
                    if (current.Frame.SystemTimestamp - stationarySince.Frame.SystemTimestamp >= TimeSpan.FromSeconds(1.3)
                        && current.FacingDegrees is { } arrow
                        && Math.Abs(CameraSteering.Difference(CameraSteering.Bearing(current.Position, target), arrow - 90)) <= 25)
                        throw new BlockedAhead(current);
                    throw new NavigationException("持续前进未接近目标，可能被障碍阻挡，已松开W。");
                }
                var travelled = checkpoint.Position!.DistanceTo(current.Position);
                var elapsed = (current.Frame.SystemTimestamp - checkpoint.Frame.SystemTimestamp).TotalSeconds;
                if (travelled >= 2.5 && elapsed >= .2)
                {
                    speed = travelled / elapsed;
                    motion = new(CameraSteering.Bearing(checkpoint.Position, current.Position), speed / 1000);
                    checkpoint = current;
                }
                // Release once for the final walking approach; normal observation never lifts and presses W again.
                var observationLag = Math.Max(0, NavigationSession.Age(current.Frame).TotalSeconds);
                if (distance <= (mode == MovementMode.Run ? Math.Max(12, speed * (.25 + observationLag))
                    : Math.Max(2.5, speed * (.12 + observationLag)))) break;
                await hold.RefreshAsync(current.Frame, token);
                var error = CameraSteering.Difference(CameraSteering.Bearing(current.Position, target), motion.Heading);
                if (Math.Abs(error) > 40) break;
                if (pendingTurn is null && current.FacingDegrees is { } facing && gain is { } response && Math.Abs(error) > 5 && current.Frame.SystemTimestamp - lastTurn >= TimeSpan.FromMilliseconds(400))
                {
                    var dx = Math.Clamp((int)Math.Round(Math.Clamp(error, -15, 15) / response * .5), -120, 120);
                    if (dx != 0)
                    {
                        var before = CameraSteering.Difference(facing - 90, 0);
                        context.Log($"行进微调：鼠标 dx={dx}，转前 {before:F1}°");
                        await context.Input.MovePointerRelativeAsync(current.Frame, dx, 0, token);
                        lastTurn = current.Frame.SystemTimestamp + NavigationSession.Age(current.Frame);
                        pendingTurn = (dx, before);
                        checkpoint = current;
                    }
                }
                if (current.Frame.SystemTimestamp - loggedAt >= TimeSpan.FromSeconds(1))
                {
                    context.Log($"持续前进：({current.Position.X:F1}, {current.Position.Y:F1})，距目标 {distance:F1}px");
                    loggedAt = current.Frame.SystemTimestamp;
                }
                previous = current;
            }
        }
        var releaseRadius = NavigationSession.TravelRecoveryRadius(current, speed);
        try { current = await LocateAsync("松开W后重新定位", token, 250); }
        catch (MinimapUnavailableException ex) { throw new TravelFixLost(current, speed, ex.Message, releaseRadius: releaseRadius); }
        LogTravelTurn(current);
        if (pendingTurn is not null) context.Log("行进微调结束时未确认新的朝向");
        return (current, motion);
    }
}

public sealed record ForwardMotion(double Heading, double PixelsPerMillisecond)
{
    public static ForwardMotion Measure(MapPosition before, MapPosition after, int milliseconds)
    {
        var distance = before.DistanceTo(after);
        if (distance is < 1.2 or > 35)
            throw new NavigationException("W前进未得到可靠位移，可能被阻挡或发生位置跳变；已停止。");
        return new(CameraSteering.Bearing(before, after), distance / milliseconds);
    }
}

public static class CameraSteering
{
    public static double Difference(double target, double current) => (target - current + 540) % 360 - 180;
    public static double Bearing(MapPosition from, MapPosition to)
    { _ = from.DistanceTo(to); return Math.Atan2(to.Y - from.Y, to.X - from.X) * 180 / Math.PI; }
    public static bool ReliableGain(double change, double gain, double? expectedChange = null)
    {
        if (!double.IsFinite(gain) || Math.Abs(gain) is < .03 or > 2) return false;
        var angle = Math.Abs(change);
        if (angle is >= 3 and <= 120) return true;
        // A large planned turn can exceed the probe range. Reject a reversal or an ambiguous half-turn.
        return angle is > 120 and < 160 && expectedChange is { } expected && Math.Abs(expected) >= 60
            && Math.Sign(expected) == Math.Sign(change) && Math.Abs(change - expected) <= Math.Abs(expected) * .45;
    }
    public static double MeasureGain(double before, double after, int delta)
    {
        var change = Difference(after, before);
        var gain = change / delta;
        return ReliableGain(change, gain) ? gain : throw new NavigationException("未测得可靠镜头转向响应。");
    }
    public static int MouseDelta(double error, double gain)
    {
        // Turn most of the measured error before syncing the character. Leave room for gain variation.
        var value = Math.Clamp(error * .85, -105, 105) / gain;
        return Math.Sign(value) * Math.Clamp((int)Math.Round(Math.Abs(value)), 1, 1536);
    }
}
