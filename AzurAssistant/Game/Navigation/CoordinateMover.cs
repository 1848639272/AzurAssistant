using AzurAssistant.Contracts;
using AzurAssistant.Game.Interaction;

namespace AzurAssistant.Game.Navigation;

/// <summary>Point movement inside an already confirmed route. Only the caller owns normal world-page boundaries.</summary>
public sealed class CoordinateMover(TaskContext context, NavigationSession session, NavigationObservation? prepared = null, NavigationPickup? pickup = null,
    bool lastResortJump = false)
{
    // The same mover owns contiguous walking points; teleports begin a new camera calibration.
    private double? _turnGain;
    private long _gainGeneration = -1;
    private NavigationObservation? _lastVerified = prepared;
    private int _lastVerifiedGeneration = context.Execution.Generation;
    private LocalMapAnchor? _mapArrival;
    private readonly MapAssistedTravel _mapTravel = new(context, session, pickup);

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
    private sealed class CollectibleAhead(FrameSnapshot prompt, PickupObservation selection, NavigationObservation last) : Exception
    {
        public FrameSnapshot Prompt { get; } = prompt;
        public PickupObservation Selection { get; } = selection;
        public NavigationObservation Last { get; } = last;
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
            if (fix is null) return _mapArrival!.Position;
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
        var obstacle = new ObstacleAttempts();
        var lastResortTried = false;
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
                if (pickup?.ShouldStop(current.Frame) == true)
                {
                    var near = current.Position!.DistanceTo(target) <= 8;
                    var collected = await pickup.InteractAsync(current.Frame, token);
                    if (collected is not null)
                    {
                        current = await LocateAsync("采集后重新定位", token, 200);
                        if (near && collected is (AzurAssistant.Game.Interaction.PickupKind.Mining or AzurAssistant.Game.Interaction.PickupKind.Logging)
                            && current.Position!.SameMap(target) && current.Position.DistanceTo(target) <= 10)
                        {
                            _lastVerified = current;
                            _lastVerifiedGeneration = generation;
                            return current.Position;
                        }
                        motion = null;
                    }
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
                    // A distant correction can reuse running speed once the turn gain is known.
                    var turnMode = _turnGain.HasValue && current.Position!.DistanceTo(target) > 50
                        ? MovementMode.Run : MovementMode.Walk;
                    current = await session.SetMovementModeAsync(turnMode, token);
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
                (current, motion) = await TravelAsync(current, target, motion, _turnGain, mode, obstacle, confirmBlockedArrival is not null, token);
            }
            catch (CollectibleAhead found)
            {
                // Leaving TravelAsync disposes the W hold before resolving the selected row.
                var kind = await pickup!.InteractAsync(found.Prompt, token, found.Selection);
                try { current = await LocateAsync("沿途采集后重新定位", token, 200); }
                catch (MinimapUnavailableException)
                {
                    var fix = await Recover(found.Last.Position!, found.Last.Frame, 25, generation);
                    if (fix is null) return _mapArrival!.Position;
                    current = fix;
                }
                if (kind is AzurAssistant.Game.Interaction.PickupKind.Mining or AzurAssistant.Game.Interaction.PickupKind.Logging
                    && found.Last.Position!.DistanceTo(target) <= 8 && current.Position!.SameMap(target)
                    && current.Position.DistanceTo(target) <= 10)
                {
                    _lastVerified = current;
                    _lastVerifiedGeneration = generation;
                    return current.Position;
                }
                if (kind is not null) motion = null;
            }
            catch (TravelFixLost lost)
            {
                context.Log($"已松开W，原地重新定位（第 {++recoveries} 次）：{lost.Message}；最后可信位置 ({lost.Last.Position!.X:F1}, {lost.Last.Position.Y:F1})");
                var radius = lost.Radius;
                try { current = await session.RecoverTravelFixAsync(lost.Last, lost.Speed, lost.PendingPosition, token, radius); }
                catch (MinimapUnavailableException)
                {
                    var fix = await Recover(lost.Last.Position, lost.Last.Frame, radius, generation);
                    if (fix is null) return _mapArrival!.Position;
                    current = fix;
                }
                if (generation != context.Execution.Generation)
                {
                    _turnGain = null;
                    _gainGeneration = generation = context.Execution.Generation;
                }
                var remaining = current.Position!.DistanceTo(target);
                if (recoveryDistance - remaining >= 4 || remaining <= 4)
                {
                    recoveryDistance = remaining;
                    stalledRecoveries = 0;
                }
                else if (++stalledRecoveries >= 3)
                {
                    if (!lastResortJump || lastResortTried)
                        throw new NavigationException("已连续三次原地重获坐标，仍未向本点位取得实质进展，已停止。");
                    lastResortTried = true;
                    current = await LastResortJumpAsync(current, target, obstacle, token);
                    remaining = current.Position!.DistanceTo(target);
                    if (recoveryDistance - remaining >= 4 || remaining <= 4) { recoveryDistance = remaining; stalledRecoveries = 0; }
                    else stalledRecoveries = 2;
                }
                motion = null;
                turns = 0;
                retryCalibration = false;
                context.Log($"已在新帧重新确认位置 ({current.Position!.X:F1}, {current.Position.Y:F1})，重新判断至当前点位的方向");
            }
            catch (MinimapUnavailableException)
            {
                // Outside continuous travel, only a brief heading-sync step may have moved the character.
                var fix = await Recover(current.Position!, current.Frame, 26, generation);
                if (fix is null) return _mapArrival!.Position;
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
                obstacle.Check(distance);
                try { current = await StepOverAsync(blocked.At, target, () => obstacle.Record(distance), token); }
                catch (ObservationInvalidatedException)
                {
                    await context.Execution.WaitAsync(token);
                    try
                    {
                        current = await session.RecoverTravelFixAsync(blocked.At, 0, false, token, releaseRadius: 25);
                    }
                    catch (MinimapUnavailableException)
                    {
                        var anchor = await session.RecoverLocalAnchorAsync(blocked.At.Position!, blocked.At.Frame, 25, generation, token);
                        var fix = await Recover(anchor.Position, anchor.World.Frame, 8, anchor.Generation);
                        if (fix is null) return _mapArrival!.Position;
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
                await context.Execution.WaitAsync(token);
                context.Log("移动观察失效，已松开 W，重新核对当前位置");
                try { current = await session.RecoverTravelFixAsync(current, 0, false, token, releaseRadius: 26); }
                catch (MinimapUnavailableException)
                {
                    var fix = await Recover(current.Position!, current.Frame, 26, generation);
                    if (fix is null) return _mapArrival!.Position;
                    current = fix;
                }
                generation = context.Execution.Generation;
                _gainGeneration = generation;
            }
        }
        throw new NavigationException("移动调整次数达到上限，尚未到达目标。");
    }

    /// <summary>A late-confirmed cloud minimap can end the hold before the blocked check jumps; step over once before stopping.</summary>
    private async Task<NavigationObservation> LastResortJumpAsync(NavigationObservation current, MapPosition target,
        ObstacleAttempts obstacle, CancellationToken token)
    {
        const string stopped = "已连续三次原地重获坐标，仍未向本点位取得实质进展";
        var distance = current.Position!.DistanceTo(target);
        obstacle.Check(distance);
        context.Log("[云模式] 原地重获坐标三次仍无进展：停止前按越障做法尝试一次二段跳");
        var jumped = false;
        try
        {
            var landed = await StepOverAsync(current, target, () => { jumped = true; obstacle.Record(distance); }, token);
            if (!jumped) context.Log("[云模式] 越障前未确认朝向目标，没有跳跃");
            return landed;
        }
        catch (ObservationInvalidatedException)
        {
            context.Input.ReleaseAll();
            throw new NavigationException($"{stopped}；云模式越障时画面失效，已停止。");
        }
        catch (NavigationException ex)
        {
            throw new NavigationException($"{stopped}；云模式越障没有完成（{ex.Message}），已停止。");
        }
    }

    private async Task<NavigationObservation> StepOverAsync(NavigationObservation blocked, MapPosition target, Action jumpSent, CancellationToken token)
    {
        var startingGeneration = context.Execution.Generation;
        var anchor = blocked.Position!;
        bool NearObstacle(NavigationObservation o) => o.Position is { } p && p.SameMap(anchor) && p.DistanceTo(anchor) <= 8;
        await session.SetMovementModeAsync(MovementMode.Run, token);
        var at = await session.WaitAsync(o => o.Page == NavigationPage.World && NearObstacle(o),
            "越障前确认停步位置", token, 4, 250, NavigationStability.Position, observationOnly: true);
        at = await session.WaitAsync(NearObstacle, "越障按键前复核坐标", token, 2, 0, minimapOnly: true, requestFreshFrame: true);
        anchor = at.Position!;
        if (anchor.DistanceTo(target) <= 4 || at.FacingDegrees is not { } facing
            || Math.Abs(CameraSteering.Difference(CameraSteering.Bearing(anchor, target), facing - 90)) > 25)
            return at;
        context.Log($"持续前进受阻，已确认朝向目标，在 ({anchor.X:F1}, {anchor.Y:F1}) 保持 W 并尝试二段跳");
        using (var forward = await context.Input.BeginKeyHoldAsync(at.Frame, GameKey.Forward, token))
        {
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(90), token);
            var approach = await session.WaitAsync(o => o.Position is { } p && p.SameMap(anchor) && p.DistanceTo(anchor) <= 8,
                "助跑后核对位置", token, .5, 0, minimapOnly: true, requestFreshFrame: true);
            await forward.RefreshAsync(approach.Frame, token);
            await forward.JumpAsync(approach.Frame, token);
            jumpSent();
            var jumpGeneration = context.Execution.Generation;
            if (jumpGeneration != startingGeneration) throw new ObservationInvalidatedException();
            var until = context.Execution.Elapsed + TimeSpan.FromMilliseconds(850);
            while (context.Execution.Elapsed < until)
            {
                var moving = await session.WaitAsync(o => o.Position is { } p && p.SameMap(anchor) && p.DistanceTo(anchor) <= 25,
                    "越障行进定位", token, .6, 0, minimapOnly: true, requestFreshFrame: true);
                if (context.Execution.Generation != jumpGeneration) throw new ObservationInvalidatedException();
                if (moving.Position!.DistanceTo(target) <= 4 || moving.Position.DistanceTo(anchor) >= 15) break;
                await forward.RefreshAsync(moving.Frame, token);
            }
        }
        var landed = await session.WaitAsync(o => o.Position is { } p && p.SameMap(anchor) && p.DistanceTo(anchor) <= 25,
            "跳跃后松开W并原地重新定位", token, 5, 500, NavigationStability.Stationary, minimapOnly: true, observationOnly: true);
        var position = landed.Position!;
        context.Log(anchor.DistanceTo(target) - position.DistanceTo(target) >= 1
            ? "越障后已接近目标，继续导航" : "越障后仍在原地，重新确认通行方向");
        return landed;
    }

    private sealed class ObstacleAttempts
    {
        private double _firstDistance;
        private int _count;

        public void Check(double distance)
        {
            if (_count != 0 && distance < _firstDistance - 6) _count = 0;
            if (_count >= 2) throw new NavigationException("同一障碍连续两次越障后仍未接近目标，建议在通行处补录点位。");
        }

        public void Record(double distance)
        {
            if (_count++ == 0) _firstDistance = distance;
        }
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
        ForwardMotion motion, double? gain, MovementMode mode, ObstacleAttempts obstacle, bool checkNearbyPickup, CancellationToken token)
    {
        current = await FreshAsync(current, token);
        var generation = context.Execution.Generation;
        var checkpoint = current;
        var progress = new ForwardProgress(current.Frame.SystemTimestamp, current.Position!.DistanceTo(target));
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
        await using var probe = pickup?.ObserveWhileMoving(token);
        var speed = mode == MovementMode.Walk ? Math.Min(15, motion.PixelsPerMillisecond * 1000) : motion.PixelsPerMillisecond * 1000;
        try
        {
            using var hold = await context.Input.BeginKeyHoldAsync(current.Frame, GameKey.Forward, token);
            while (true)
            {
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(70), token);
                if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
                var remaining = .72 - NavigationSession.Age(previous.Frame).TotalSeconds;
                if (remaining <= 0) throw new TravelFixLost(previous, speed, "上一张前进定位帧已过期");
                try { current = await session.WaitAsync(_ => true, "持续前进定位", token, Math.Min(.55, remaining), 0, minimapOnly: true); }
                catch (NavigationException ex) { throw new TravelFixLost(previous, speed, ex.Message); }
                if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
                if (current.Page != NavigationPage.World || current.Position is null) throw new TravelFixLost(previous, speed, current.Diagnostic, current.HasPendingPosition);
                LogTravelTurn(current);
                var dt = (current.Frame.SystemTimestamp - previous.Frame.SystemTimestamp).TotalSeconds;
                if (dt <= 0 || !current.Position.SameMap(previous.Position!) || current.Position.DistanceTo(previous.Position!) > Math.Max(8, dt * 180))
                    throw new TravelFixLost(previous, speed, "行进坐标与上一张定位帧不连续");
                if (NavigationSession.Age(previous.Frame).TotalSeconds > .72)
                    throw new TravelFixLost(current, speed, "前进定位观察超时");
                var distance = current.Position.DistanceTo(target);
                var headingError = current.FacingDegrees is { } arrow
                    ? Math.Abs(CameraSteering.Difference(CameraSteering.Bearing(current.Position, target), arrow - 90))
                    : double.PositiveInfinity;
                var now = current.Frame.SystemTimestamp;
                if (probe?.Observe(current.Frame) is { } match)
                    throw new CollectibleAhead(match.Frame, match.Selection, current);
                if (distance > 4 && progress.Observe(now, distance))
                {
                    if (headingError > 25)
                    {
                        // The new facing must be known before deciding whether to steer around or jump.
                        if (current.FacingDegrees is null) throw new NavigationException("前进受阻，未确认朝向，已停止。");
                        motion = motion with { Heading = CameraSteering.Difference(current.FacingDegrees.Value - 90, 0) };
                        break;
                    }
                    if (checkNearbyPickup && distance <= 8) throw new BlockedAhead(current);
                    if (!NavigationSession.Fresh(current.Frame)) throw new TravelFixLost(current, speed, "越障定位帧已过期");
                    obstacle.Check(distance);
                    await hold.RefreshAsync(current.Frame, token);
                    try
                    {
                        await hold.JumpAsync(current.Frame, token);
                        obstacle.Record(distance);
                        if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
                    }
                    catch (ObservationInvalidatedException) when (generation != context.Execution.Generation)
                    {
                        throw new TravelFixLost(current, speed, "越障期间已中断，需要重新定位", releaseRadius: 25);
                    }
                    context.Log("朝目标前进持续受阻，保持 W 并尝试二段跳");
                    progress = new(now, distance);
                    checkpoint = previous = current;
                    pendingTurn = null;
                    continue;
                }
                var travelled = checkpoint.Position!.DistanceTo(current.Position);
                var elapsed = (current.Frame.SystemTimestamp - checkpoint.Frame.SystemTimestamp).TotalSeconds;
                if (travelled >= 2.5 && elapsed >= .2)
                {
                    speed = travelled / elapsed;
                    var travelHeading = CameraSteering.Bearing(checkpoint.Position, current.Position);
                    // A fence can deflect displacement sideways while the character still faces the target.
                    if (headingError <= 25 && Math.Abs(CameraSteering.Difference(travelHeading, current.FacingDegrees!.Value - 90)) > 40)
                        travelHeading = CameraSteering.Difference(current.FacingDegrees.Value - 90, 0);
                    motion = new(travelHeading, speed / 1000);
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
        catch (ObservationInvalidatedException)
        {
            throw new TravelFixLost(previous, speed, "前进输入帧已失效");
        }
        var releaseRadius = NavigationSession.TravelRecoveryRadius(current, speed);
        try { current = await LocateAsync("松开W后重新定位", token, 250); }
        catch (MinimapUnavailableException ex) { throw new TravelFixLost(current, speed, ex.Message, releaseRadius: releaseRadius); }
        LogTravelTurn(current);
        if (pendingTurn is not null) context.Log("行进微调结束时未确认新的朝向");
        return (current, motion);
    }
}

// A window covers one continuous hold in one movement mode, using validated minimap positions only.
internal sealed class ForwardProgress(TimeSpan start, double initialDistance)
{
    private TimeSpan _lastGain = start, _windowStart = start;
    private double _best = initialDistance, _windowDistance = initialDistance;
    private double _normalSpeed, _previousSpeed;
    private int _slowWindows;

    public bool Observe(TimeSpan now, double distance)
    {
        if (distance < _best - .8) { _best = distance; _lastGain = now; }
        if ((now - _lastGain).TotalSeconds >= 1.8) return true;
        var seconds = (now - _windowStart).TotalSeconds;
        if (seconds < 1) return false;
        var speed = Math.Max(0, (_windowDistance - distance) / seconds);
        _windowStart = now;
        _windowDistance = distance;
        if (_normalSpeed >= 4 && speed <= _normalSpeed * .5)
            return ++_slowWindows >= 2;
        _slowWindows = 0;
        // Learn from two consecutive windows, so one noisy position cannot set an inflated reference.
        _normalSpeed = Math.Min(_previousSpeed, speed);
        _previousSpeed = speed;
        return false;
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
