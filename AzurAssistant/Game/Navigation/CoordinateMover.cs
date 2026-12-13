using System.Diagnostics;
using AzurAssistant.Contracts;

namespace AzurAssistant.Game.Navigation;

internal sealed class HomeTurnRecoveryException(string message) : NavigationException(message);

/// <summary>Point movement inside an already confirmed route. Only the caller owns normal world-page boundaries.</summary>
public sealed class CoordinateMover(TaskContext context, NavigationSession session, NavigationObservation? prepared = null,
    Func<FrameSnapshot, bool>? confirmOnFoot = null, bool gatherAtPoint = false)
{
    // The same mover owns contiguous walking points; teleports begin a new camera calibration.
    internal const double JumpRadius = 50;
    internal static bool WithinJumpRadius(MapPosition origin, MapPosition position) =>
        origin.SameMap(position) && position.DistanceTo(origin) <= JumpRadius;

    private double? _turnGain;
    private double? _measuredFlightSpeed;
    private bool _gainForMount;
    private bool _gainForFlight;
    private long _gainGeneration = -1;
    private NavigationObservation? _lastVerified = prepared;
    private int _lastVerifiedGeneration = context.Execution.Generation;
    private LocalMapAnchor? _mapArrival;
    private LocalMapAnchor? _departure;
    private MapPosition? _passedDuringRecovery;

    internal void ResumeFromMap(LocalMapAnchor anchor) => _departure = anchor;
    private readonly MapAssistedTravel _mapTravel = new(context, session);

    public async Task<MapPosition> ConfirmAfterToolAsync(MapPosition target, CancellationToken token)
    {
        _passedDuringRecovery = null;
        const double tolerance = 10;
        void Check(MapPosition position)
        {
            if (!position.SameMap(target) || position.DistanceTo(target) > tolerance)
                throw new NavigationException("工具采集后的位置偏离当前点位，已停步。");
        }
        if (_mapArrival is null)
        {
            try
            {
                var fix = await session.LocateMinimapAsync("工具采集后确认点位", token, 200, observationOnly: true);
                Check(fix.Position!);
                _lastVerified = fix;
                _lastVerifiedGeneration = context.Execution.Generation;
                return fix.Position!;
            }
            catch (NavigationException ex) when (_lastVerified?.Position is not null
                && ex is MinimapUnavailableException or NavigationWaitTimeoutException) { }
        }
        var origin = _mapArrival?.Position ?? _lastVerified!.Position!;
        var reference = _mapArrival?.World.Frame ?? _lastVerified!.Frame;
        var generation = _mapArrival?.Generation ?? _lastVerifiedGeneration;
        if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
        // Harvesting can outlast the old frame. The stationary route has sent no movement
        // since arrival; verify the current world and measure the actual offset on the map.
        var world = await session.WorldForInputAsync(reference, token);
        if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
        var anchor = await session.RecoverLocalAnchorAsync(origin, world.Frame, tolerance + 4, generation, token);
        Check(anchor.Position);
        _mapArrival = anchor;
        _lastVerified = null;
        return anchor.Position;
    }

    public async Task ConfirmArrivalAsync(MapPosition target, CancellationToken token)
    {
        if (session.Flying && _passedDuringRecovery == target && _lastVerified is { } passage
            && _lastVerifiedGeneration == context.Execution.Generation)
        {
            await session.WorldForInputAsync(passage.Frame, token);
            return;
        }
        if (_mapArrival is null)
        {
            try { await session.ConfirmArrivalAsync(target, token); return; }
            catch (NavigationWaitTimeoutException) when (_lastVerified?.Position is { } p && p.SameMap(target) && p.DistanceTo(target) <= session.ArrivalRadius)
            {
                _mapArrival = await session.RecoverLocalAnchorAsync(_lastVerified.Position!, _lastVerified.Frame, 8, _lastVerifiedGeneration, token);
                if (_mapArrival.Position.DistanceTo(target) > session.ArrivalRadius)
                    throw new NavigationException("结束移动时，大图未确认角色位于目标点。");
                return;
            }
        }
        var anchor = await session.RecoverLocalAnchorAsync(_mapArrival.Position, _mapArrival.World.Frame, 8, _mapArrival.Generation, token);
        if (anchor.Position.DistanceTo(target) > _mapTravel.ArrivalTolerance)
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
        Action<double>? verifiedMapDistance = null)
    {
        var generation = context.Execution.Generation;
        if (_gainGeneration != generation || _gainForMount != session.Mounted || _gainForFlight != session.Flying)
        {
            _turnGain = null;
            _measuredFlightSpeed = null;
        }
        _gainForMount = session.Mounted;
        _gainForFlight = session.Flying;
        _gainGeneration = generation;
        NavigationObservation current;
        var obstacle = new ObstacleAttempts();
        _passedDuringRecovery = null;
        var previousAnchor = _mapArrival;
        _mapArrival = null;
        MapPosition? lastRecoveryFix = null;
        int lastRecoveryGeneration = -1;
        async Task<NavigationObservation?> Recover(MapPosition origin, FrameSnapshot frame, double radius, int referenceGeneration,
            bool forceStep = false, bool independentMapFix = false, LocalMapAnchor? confirmed = null)
        {
            var repeat = referenceGeneration == lastRecoveryGeneration && lastRecoveryFix is { } last
                && last.SameMap(origin) && last.DistanceTo(origin) <= 4;
            var result = await _mapTravel.RecoverAsync(origin, frame, radius, target, maximumDistance, _turnGain, token,
                referenceGeneration, requireMapStep: forceStep || repeat, verifiedDistance: verifiedMapDistance,
                obstacle: obstacle, flightSpeed: _measuredFlightSpeed, independentMapFix: independentMapFix, confirmed: confirmed);
            lastRecoveryFix = result.Anchor.Position;
            lastRecoveryGeneration = result.Anchor.Generation;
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
        try
        {
            if (_departure is { } departure && session.Flying)
            {
                _departure = null;
                var fix = await Recover(departure.Position, departure.World.Frame, 15, departure.Generation, confirmed: departure);
                if (fix is null) return _mapArrival!.Position;
                current = fix;
            }
            else current = await LocateAsync("点位移动起点定位", token);
        }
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
        int? measuredGeneration = null;
        async Task<NavigationObservation> SetModeAsync(MovementMode mode, CancellationToken ct)
        {
            if (measuredGeneration != context.Execution.Generation)
            {
                try { return await session.SetMovementModeAsync(mode, ct); }
                catch (MovementModeUnavailableException) when (confirmOnFoot is not null && !session.Mounted)
                {
                    measuredGeneration = context.Execution.Generation;
                    context.Log("未见移动状态提示，核对步行界面后改用短步测量位移");
                }
            }
            var world = await session.LocateMinimapAsync("短步前核对坐标与朝向", ct, requestFreshFrame: true);
            if (world.Position is not null && world.FacingDegrees is not null && confirmOnFoot?.Invoke(world.Frame) == true)
                return world;
            // A dim or animated mount label can miss on a single frame even with a good position.
            // Verify the on-foot HUD independently before allowing the map-assisted movement branch.
            try
            {
                await session.WaitAsync(o => o.Page == NavigationPage.World && confirmOnFoot?.Invoke(o.Frame) == true,
                    "重新核对步行界面", ct, 3, 0, NavigationStability.Page, observe: session.WorldPageReader);
            }
            catch (NavigationWaitTimeoutException)
            {
                throw new NavigationException("连续新帧未确认步行界面，已停止移动。");
            }
            throw new MinimapUnavailableException("短步前的位置、朝向或步行提示未在同一帧确认，改用地区地图复核。");
        }
        bool NearWalkingTarget(MapPosition position) => !session.Mounted
            && session.WalkingArrivalRadius > NavigationSession.GroundArrivalRadius
            && position.DistanceTo(target) <= session.ArrivalRadius + 14;
        MovementMode ApproachMode(MapPosition position) =>
            NearWalkingTarget(position) || gatherAtPoint && position.DistanceTo(target) <= 16 ? MovementMode.Walk : MovementMode.Run;

        async Task<bool> RecoverMovingPosition(NavigationObservation last, double speed, bool pending, double radius)
        {
            current = await session.RecoverTravelFixAsync(last, speed, pending, token, radius, session.Flying ? target : null);
            if (!session.Flying || current.Position!.DistanceTo(target) > session.ArrivalRadius) return false;
            _lastVerified = current;
            _lastVerifiedGeneration = context.Execution.Generation;
            _passedDuringRecovery = target;
            context.Log("飞行恢复定位时连续确认进入点位范围，继续路线");
            return true;
        }

        ForwardMotion? motion = null;
        var turns = 0;
        var retryCalibration = false;
        var homeTurnRecoveries = 0;
        var stalledCalibrationSteps = 0;
        bool UseGentleCalibration() => !session.Mounted && (homeTurnRecoveries > 0 || NearWalkingTarget(current.Position!));
        async Task<NavigationObservation?> RecoverHomeTurnAsync()
        {
            const int limit = 3;
            var reason = "连续两段未测得可靠镜头转向响应";
            while (homeTurnRecoveries < limit)
            {
                token.ThrowIfCancellationRequested();
                context.Input.ReleaseAll();
                _turnGain = null;
                _measuredFlightSpeed = null;
                context.Log($"家园转向测量失准，松开 W，打开大地图复核位置和朝向（{++homeTurnRecoveries}/{limit}）");
                try
                {
                    var anchor = await session.LocateOnLocalMapAsync(target.MapId, current.Frame, token, requireHeading: true);
                    context.Log($"家园大地图复核 ({anchor.Position.X:F1}, {anchor.Position.Y:F1})，朝向 {anchor.FacingDegrees:F1}°，继续当前点位");
                    if (!session.Mounted && stalledCalibrationSteps >= 2 && anchor.HasConfirmedHeading
                        && anchor.Position.DistanceTo(current.Position!) <= 3)
                    {
                        var blocked = anchor.World with { Position = anchor.Position, FacingDegrees = anchor.FacingDegrees };
                        context.Log("连续两次校准短步无位移，大图复核仍在原位，尝试越障");
                        try { return await StepOverAsync(blocked, target, obstacle, token, confirmedCalibrationStall: true); }
                        catch (NavigationException error) when (error is NavigationWaitTimeoutException or MinimapUnavailableException)
                        {
                            context.Input.ReleaseAll();
                            context.Log("越障时小地图未能复核，改用大图确认当前位置");
                            return await Recover(anchor.Position, anchor.World.Frame, JumpRadius, anchor.Generation, independentMapFix: true);
                        }
                    }
                    return await Recover(anchor.Position, anchor.World.Frame, 8, anchor.Generation, confirmed: anchor);
                }
                catch (Exception error) when (!token.IsCancellationRequested && error is NavigationException or ObservationInvalidatedException)
                {
                    reason = error.Message;
                    context.Log($"本次家园大地图恢复未完成：{reason}");
                }
            }
            context.Input.ReleaseAll();
            throw new HomeTurnRecoveryException($"当前家园点位转向恢复 {limit} 次后仍未确认：{reason}");
        }
        var recoveries = 0;
        var shortStepsWithoutProgress = 0;
        var stalledRecoveries = 0;
        var triedMapStep = false;
        var recoveryDistance = current.Position.DistanceTo(target);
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
                if (current.Position!.DistanceTo(target) <= session.ArrivalRadius)
                {
                    current = await LocateAsync("停止后确认点位", token, 350);
                    if (current.Position!.DistanceTo(target) <= session.ArrivalRadius)
                    {
                        _lastVerified = current;
                        _lastVerifiedGeneration = context.Execution.Generation;
                        return target;
                    }
                }
                if (motion is null && session.Mounted && current.FacingDegrees is { } mountedHeading)
                    motion = new ForwardMotion(CameraSteering.Difference(mountedHeading - 90, 0), .035);
                if (motion is null)
                {
                    current = await SetModeAsync(ApproachMode(current.Position!), token);
                    if (measuredGeneration == context.Execution.Generation && current.FacingDegrees is { } angle)
                    {
                        motion = new ForwardMotion(CameraSteering.Difference(angle - 90, 0), .03);
                        continue;
                    }
                    context.Log("短按W同步角色朝向，随后确认稳定箭头方向");
                    (current, motion) = await ForwardAsync(current, target, token, gentleCalibration: UseGentleCalibration());
                    continue;
                }
                var bearing = CameraSteering.Bearing(current.Position, target);
                var error = CameraSteering.Difference(bearing, motion.Heading);
                var approachDistance = current.Position!.DistanceTo(target);
                // 步行（非骑乘非飞行）一律不进"站定转镜头"分支：方向靠连续前进时的小幅修正来收敛，
                // 途中绝不为了转向停下（这是走位走走停停、水里蠕动的根因）。
                var steerWhileMoving = !session.Flying && !session.Mounted && approachDistance > 45;
                var tooCloseToTurn = approachDistance <= 45;
                if (!steerWhileMoving && !tooCloseToTurn && NeedsCourseCorrection(error, approachDistance, 12, session.ArrivalRadius))
                {
                    var turnMode = ApproachMode(current.Position!);
                    current = await SetModeAsync(turnMode, token);
                    // Travel heading comes from displacement. Use the stationary character heading to measure a turn.
                    if (current.FacingDegrees is null)
                        (current, motion) = await ForwardAsync(current, target, token, motion, gentleCalibration: UseGentleCalibration());
                    var before = current.FacingDegrees is { } facing ? CameraSteering.Difference(facing - 90, 0) : motion.Heading;
                    bearing = CameraSteering.Bearing(current.Position!, target);
                    error = CameraSteering.Difference(bearing, before);
                    motion = motion with { Heading = before };
                    if (!NeedsCourseCorrection(error, current.Position!.DistanceTo(target), 12, session.ArrivalRadius)) continue;
                    if (++turns > 32) throw new NavigationException("分段转向仍未对准目标，已停止。");
                    var turnError = homeTurnRecoveries > 0 && !session.Mounted ? Math.Clamp(error, -55, 55) : error;
                    // 转向增益有可能测得离谱（动画帧、变形、箭头读歪都会），算出来的 dx 会像 4238 这种，
                    // 甩出去既没效果又会把后续判断带偏。计划值超过 600 就当没有增益，改用固定步长重测。
                    var plannedDx = _turnGain is { } plannedGain ? CameraSteering.MouseDelta(turnError, plannedGain) : 0;
                    var gainSane = _turnGain is not null && Math.Abs(plannedDx) <= 600;
                    if (_turnGain is not null && !gainSane)
                    {
                        context.Log($"转向增益不可信（{_turnGain:F4}°/px 算出 dx={plannedDx}），丢掉它改用固定步长");
                        _turnGain = null;
                    }
                    var dx = gainSane
                        ? plannedDx
                        : (session.Flying ? (retryCalibration ? 256 : 160) : (retryCalibration ? 160 : 240)) * Math.Sign(error);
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
                    var beforeSync = current.Position!;
                    (current, motion) = await ForwardAsync(current, target, token, motion, bearing, error, UseGentleCalibration());
                    if (generation != context.Execution.Generation) continue;
                    if (current.Position!.DistanceTo(target) <= session.ArrivalRadius) continue;
                    var change = CameraSteering.Difference(motion.Heading, before);
                    var expected = _turnGain * dx;
                    if (session.Flying && CameraSteering.PartialFlightResponse(expected, change))
                    {
                        var toTarget = CameraSteering.Bearing(current.Position, target);
                        var distance = current.Position.DistanceTo(target);
                        if (NeedsCourseCorrection(CameraSteering.Difference(toTarget, motion.Heading), distance, 12, session.ArrivalRadius)
                            && !NeedsCourseCorrection(CameraSteering.Difference(toTarget, bearing), distance, 12, session.ArrivalRadius))
                        {
                            // The camera was already commanded towards the waypoint. Give the rider one more
                            // forward observation before sending another relative mouse delta.
                            context.Log("镜头已转，飞行朝向仍在跟随，沿原视角复核一次");
                            (current, motion) = await ForwardAsync(current, target, token, motion, bearing,
                                CameraSteering.Difference(bearing, motion.Heading));
                            if (generation != context.Execution.Generation) continue;
                            if (current.Position!.DistanceTo(target) <= session.ArrivalRadius) continue;
                            change = CameraSteering.Difference(motion.Heading, before);
                        }
                    }
                    if (expected is { } planned)
                        change = CameraSteering.UnwrapTurn(change, planned);
                    var measured = change / dx;
                    context.Log($"转向 {turns} 结果：实发鼠标 dx={sent}，{before:F1}° → {motion.Heading:F1}°，实测 {change:F1}°");
                    stalledCalibrationSteps = target.MapId == HomeSceneReader.MapId && !session.Mounted && Math.Abs(change) < 3
                        && beforeSync.DistanceTo(current.Position!) <= .6 ? stalledCalibrationSteps + 1 : 0;
                    // A small, incomplete body turn underestimates how far the camera actually moved.
                    if (session.Flying && CameraSteering.PartialFlightResponse(expected, change)) continue;
                    if (!CameraSteering.ReliableGain(change, measured, expected) || _turnGain is { } prior && Math.Sign(prior) != Math.Sign(measured))
                    {
                        _turnGain = null;
                        var remainingError = CameraSteering.Difference(CameraSteering.Bearing(current.Position, target), motion.Heading);
                        if (!NeedsCourseCorrection(remainingError, current.Position.DistanceTo(target), 12, session.ArrivalRadius))
                        {
                            retryCalibration = false;
                            continue;
                        }
                        if (retryCalibration)
                        {
                            if (target.MapId != HomeSceneReader.MapId)
                                throw new NavigationException("连续两段未测得可靠镜头转向响应，已停止。");
                            var fix = await RecoverHomeTurnAsync();
                            if (fix is null) return _mapArrival!.Position;
                            current = fix;
                            motion = null;
                            turns = shortStepsWithoutProgress = stalledRecoveries = stalledCalibrationSteps = 0;
                            retryCalibration = false;
                            recoveryDistance = current.Position!.DistanceTo(target);
                            continue;
                        }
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
                turns = stalledCalibrationSteps = 0; retryCalibration = false;
                var mode = ApproachMode(current.Position!);
                current = await SetModeAsync(mode, token);
                if (measuredGeneration == context.Execution.Generation ||
                    (!session.Mounted && current.Position!.DistanceTo(target) <= 14))
                {
                    var origin = current.Position!;
                    var distance = origin.DistanceTo(target);
                    if (distance <= session.ArrivalRadius) continue;
                    var heading = current.FacingDegrees is { } arrow ? CameraSteering.Difference(arrow - 90, 0) : motion.Heading;
                    if (NeedsCourseCorrection(CameraSteering.Difference(CameraSteering.Bearing(origin, target), heading), distance, 15, session.ArrivalRadius))
                    {
                        motion = motion with { Heading = heading };
                        continue;
                    }
                    var estimatedSpeed = mode == MovementMode.Walk ? Math.Clamp(motion.PixelsPerMillisecond, .009, .035) : Math.Max(.06, motion.PixelsPerMillisecond);
                    var duration = NearWalkingTarget(origin)
                        ? (int)Math.Clamp((distance - session.ArrivalRadius) / estimatedSpeed, 45, 100)
                        : (int)Math.Clamp((distance - 3) / estimatedSpeed, mode == MovementMode.Walk ? 120 : 45, 180);
                    var inputFrame = await session.ShortStepFrameAsync(current, token);
                    await context.Input.HoldKeyAsync(inputFrame, GameKey.Forward, TimeSpan.FromMilliseconds(duration), token);
                    await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(150), token);
                    current = await LocateAsync("短步后核对实际位移", token, 160);
                    if (context.Execution.Generation != generation) throw new ObservationInvalidatedException();
                    var remaining = current.Position!.DistanceTo(target);
                    if (remaining <= session.ArrivalRadius) continue;
                    if (remaining >= distance - .6)
                    {
                        if (++shortStepsWithoutProgress >= 2)
                        {
                            shortStepsWithoutProgress = 0;
                            throw new BlockedAhead(current);
                        }
                        continue;
                    }
                    shortStepsWithoutProgress = 0;
                    // The distance can improve before the displacement is long enough to estimate a new bearing.
                    if (origin.DistanceTo(current.Position!) >= 1.2)
                        motion = ForwardMotion.Measure(origin, current.Position!, duration);
                }
                else (current, motion) = await TravelAsync(current, target, motion, _turnGain, mode, obstacle, token);
            }
            catch (TravelFixLost lost)
            {
                context.Log($"已松开W，原地重新定位（第 {++recoveries} 次）：{lost.Message}；最后可信位置 ({lost.Last.Position!.X:F1}, {lost.Last.Position.Y:F1})");
                var radius = lost.Radius;
                try { if (await RecoverMovingPosition(lost.Last, lost.Speed, lost.PendingPosition, radius)) return target; }
                catch (MinimapUnavailableException ex)
                {
                    var outsideRadius = ex is FlightRecoveryRadiusException;
                    if (outsideRadius) context.Log(ex.Message);
                    var fix = await Recover(lost.Last.Position, lost.Last.Frame, radius, generation, independentMapFix: outsideRadius);
                    if (fix is null) return _mapArrival!.Position;
                    current = fix;
                }
                if (generation != context.Execution.Generation)
                {
                    _turnGain = null;
                    _gainGeneration = generation = context.Execution.Generation;
                }
                var remaining = current.Position!.DistanceTo(target);
                if (recoveryDistance - remaining >= 4 || remaining <= session.ArrivalRadius)
                {
                    recoveryDistance = remaining;
                    stalledRecoveries = 0;
                }
                else if (++stalledRecoveries >= 3)
                {
                    if (triedMapStep) throw new NavigationException("地图分段复核后仍连续无法向本点位前进，已停止。");
                    triedMapStep = true;
                    var fix = await Recover(current.Position, current.Frame, radius, generation, forceStep: true);
                    if (fix is null) return _mapArrival!.Position;
                    current = fix;
                    stalledRecoveries = 0;
                }
                motion = null;
                turns = stalledCalibrationSteps = 0;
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
                turns = stalledCalibrationSteps = 0;
                retryCalibration = false;
                var remaining = current.Position!.DistanceTo(target);
                if (recoveryDistance - remaining >= 4) { recoveryDistance = remaining; stalledRecoveries = 0; }
                else if (++stalledRecoveries >= 3) throw new NavigationException("连续三次重新定位后仍未接近目标，已停止。");
            }
            catch (BlockedAhead blocked)
            {
                try { current = await StepOverAsync(blocked.At, target, obstacle, token); }
                catch (ObservationInvalidatedException)
                {
                    await context.Execution.WaitAsync(token);
                    try
                    {
                        if (await RecoverMovingPosition(blocked.At, 0, false, JumpRadius)) return target;
                    }
                    catch (MinimapUnavailableException ex)
                    {
                        var anchor = await session.RecoverLocalAnchorAsync(blocked.At.Position!, blocked.At.Frame, JumpRadius, generation, token,
                            independentMapFix: ex is FlightRecoveryRadiusException);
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
                motion = null; _turnGain = null; turns = stalledCalibrationSteps = 0; retryCalibration = false;
                await context.Execution.WaitAsync(token);
                context.Log("移动观察失效，已松开 W，重新核对当前位置");
                try { if (await RecoverMovingPosition(current, 0, false, 26)) return target; }
                catch (MinimapUnavailableException ex)
                {
                    var fix = await Recover(current.Position!, current.Frame, 26, generation, independentMapFix: ex is FlightRecoveryRadiusException);
                    if (fix is null) return _mapArrival!.Position;
                    current = fix;
                }
                generation = context.Execution.Generation;
                _gainGeneration = generation;
            }
        }
        throw new NavigationException("移动调整次数达到上限，尚未到达目标。");
    }

    private async Task<NavigationObservation> StepOverAsync(NavigationObservation blocked, MapPosition target, ObstacleAttempts obstacle,
        CancellationToken token, bool confirmedCalibrationStall = false)
    {
        var startingGeneration = context.Execution.Generation;
        var anchor = blocked.Position!;
        if (session.LandingDelay is { } landing && landing > TimeSpan.Zero) await context.Execution.DelayAsync(landing, token);
        bool NearObstacle(NavigationObservation o) => o.Position is { } p && p.SameMap(anchor) && p.DistanceTo(anchor) <= 8;
        await session.SetMovementModeAsync(MovementMode.Run, token);
        var at = await session.WaitAsync(o => o.Page == NavigationPage.World && NearObstacle(o),
            "越障前确认停步位置", token, 4, 250, NavigationStability.Position, observationOnly: true);
        at = await session.WaitAsync(o => NearObstacle(o) && o.FacingDegrees is not null,
            "越障按键前复核坐标和朝向", token, 2, 0, minimapOnly: true, requestFreshFrame: true);
        anchor = at.Position!;
        if (anchor.DistanceTo(target) <= session.ArrivalRadius || at.FacingDegrees is not { } facing
            || !confirmedCalibrationStall && NeedsCourseCorrection(CameraSteering.Difference(CameraSteering.Bearing(anchor, target), facing - 90),
                anchor.DistanceTo(target), 25, session.ArrivalRadius))
            return at;
        var lastAirborne = at;
        using (var forward = await context.Input.BeginKeyHoldAsync(at.Frame, GameKey.Forward, token))
        {
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(90), token);
            var approach = await session.WaitAsync(o => o.Position is { } p && p.SameMap(anchor) && p.DistanceTo(anchor) <= 8,
                "助跑后核对位置", token, .5, 0, minimapOnly: true, requestFreshFrame: true);
            // A clear approach can already resolve a calibration stall before any jump is needed.
            if (confirmedCalibrationStall && anchor.DistanceTo(approach.Position!) >= 1.2) return approach;
            await forward.RefreshAsync(approach.Frame, token);
            var takeoff = approach.Position!;
            var doubleJump = obstacle.NextIsDouble(takeoff, target);
            await session.JumpAsync(forward, approach.Frame, token, doubleJump);
            obstacle.Record(takeoff);
            context.Log($"近点受阻，在 ({takeoff.X:F1}, {takeoff.Y:F1}) 保持 W 进行{(doubleJump ? "二段跳" : "一段跳")}");
            var jumpGeneration = context.Execution.Generation;
            if (jumpGeneration != startingGeneration) throw new ObservationInvalidatedException();
            var until = context.Execution.Elapsed + TimeSpan.FromMilliseconds(850);
            while (context.Execution.Elapsed < until)
            {
                var moving = await session.WaitAsync(o => PlausibleJumpPosition(anchor, lastAirborne, o),
                    "越障行进定位", token, .6, 0, minimapOnly: true, requestFreshFrame: true);
                if (context.Execution.Generation != jumpGeneration) throw new ObservationInvalidatedException();
                lastAirborne = moving;
                if (moving.Position!.DistanceTo(target) <= session.ArrivalRadius || moving.Position.DistanceTo(anchor) >= 15) break;
                await forward.RefreshAsync(moving.Frame, token);
            }
        }
        NavigationObservation landed;
        try
        {
            landed = await session.WaitAsync(o => PlausibleJumpPosition(anchor, lastAirborne, o),
                "跳跃后松开W并原地重新定位", token, 5, 500, NavigationStability.Stationary, minimapOnly: true, observationOnly: true);
        }
        catch (NavigationWaitTimeoutException)
        {
            var fix = await session.RecoverLocalAnchorAsync(lastAirborne.Position!, lastAirborne.Frame, JumpRadius, startingGeneration, token);
            if (!WithinJumpRadius(anchor, fix.Position))
                throw new NavigationException("地区地图未确认角色位于本次跳跃的落点范围内。");
            landed = fix.World with { Position = fix.Position, FacingDegrees = fix.FacingDegrees };
        }
        var position = landed.Position!;
        context.Log(anchor.DistanceTo(target) - position.DistanceTo(target) >= 1
            ? "越障后已接近目标，继续导航" : "越障后仍在原地，重新确认通行方向");
        return landed;
    }

    internal static bool PlausibleJumpPosition(MapPosition takeoff, NavigationObservation previous, NavigationObservation current)
    {
        if (previous.Position is not { } last || current.Position is not { } next ||
            !WithinJumpRadius(takeoff, next) || !last.SameMap(next) || !current.Frame.SameViewport(previous.Frame)) return false;
        var elapsed = (current.Frame.SystemTimestamp - previous.Frame.SystemTimestamp).TotalSeconds;
        return elapsed > 0 &&
            next.DistanceTo(last) <= Math.Clamp(5 + elapsed * 110, 8, JumpRadius);
    }

    internal sealed class ObstacleAttempts
    {
        private MapPosition? _takeoff;
        private int _count;

        public bool NextIsDouble(MapPosition position, MapPosition target)
        {
            // Progress or a distinct location starts a new obstacle. Require actual positions
            // before escalating, even when navigation switches from the minimap to the region map.
            if (_takeoff is null || !_takeoff.SameMap(position) || _takeoff.DistanceTo(position) >= 6 ||
                _takeoff.DistanceTo(target) - position.DistanceTo(target) >= 3)
                _count = 0;
            if (_count >= 2) throw new NavigationException("同一障碍连续两次越障后仍未接近目标，建议在通行处补录点位。");
            return _count == 1;
        }

        public void Record(MapPosition takeoff)
        {
            _takeoff = takeoff;
            _count++;
        }
    }

    private Task<NavigationObservation> LocateAsync(string step, CancellationToken token, double stable = 0) =>
        session.LocateMinimapAsync(step, token, stable, observationOnly: true);

    private async Task<NavigationObservation> FreshAsync(NavigationObservation current, CancellationToken token)
    {
        if (!context.Execution.IsObservationCurrent(current.Frame)) throw new ObservationInvalidatedException();
        if (NavigationSession.Fresh(current.Frame, 350)) return current;
        var fresh = await session.LocateMinimapAsync("行动前重新定位", token, requestFreshFrame: true);
        if (current.Position!.DistanceTo(fresh.Position!) > 2) throw new ObservationInvalidatedException();
        return fresh;
    }

    // The HUD arrow follows the rider, while the mouse sets the camera immediately.
    internal static bool NeedsCourseCorrection(double errorDegrees, double distance, double angularTolerance, double radius)
    {
        var angle = Math.Abs(errorDegrees);
        if (!double.IsFinite(angle)) return true;
        if (angle <= angularTolerance) return false;
        // 快到目标时方位角本来就抖（离得越近，一点位置噪声就能算出上百度的偏差），
        // 这时候"背对着目标"也不该触发大转向——继续小步走过去就行。
        if (angle >= 90) return distance > Math.Max(45, radius * 3);
        // Apply the arrival circle to the choice to steer, not the duration of an ongoing mount turn.
        if (!double.IsFinite(distance) || distance <= 0) return true;

        var crossTrackDistance = distance * Math.Sin(angle * Math.PI / 180);
        return crossTrackDistance > radius;
    }

    private static bool NearFlightTarget(double distance, double radius, double speed) =>
        distance <= radius + Math.Clamp(speed * .22, 5, 15);

    private static async Task BrakeNearTargetAsync(TaskContext context, NavigationSession session,
        NavigationObservation last, MapPosition target, int generation, bool longHold, double speed, CancellationToken token)
    {
        if (generation != context.Execution.Generation || token.IsCancellationRequested) return;
        if (!longHold && (last.Position is not { } position || !position.SameMap(target) ||
            !NearFlightTarget(position.DistanceTo(target), session.ArrivalRadius, speed))) return;
        var releasedAt = Stopwatch.GetElapsedTime(0);
        await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(50), token);
        using var deadline = context.Execution.CreateDeadline(token);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(600));
        FrameSnapshot? fresh;
        try { fresh = await context.Frames.ReadForInputCheckAsync(releasedAt, deadline.Token); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return; }
        if (fresh is null || fresh.SystemTimestamp <= releasedAt || !fresh.SameViewport(last.Frame) || !NavigationSession.Fresh(fresh) ||
            generation != context.Execution.Generation || !context.Execution.IsObservationCurrent(fresh) ||
            !session.HasTravelHud(fresh)) return;
        await context.Input.HoldKeyAsync(fresh, GameKey.Forward, TimeSpan.FromMilliseconds(50), token);
    }

    // Consecutive fixes include a few pixels of registration jitter even at very short frame intervals.
    internal static bool FlightDisplacementPlausible(double distance, double seconds) =>
        seconds > 0 && distance <= 8 + 180 * seconds;

    internal static int FlightTurnDuration(double angle) =>
        (int)Math.Clamp(Math.Round(Math.Abs(angle) * 1000 / 180), 350, 1000);

    internal static async Task<NavigationObservation?> FlyTurnStepAsync(TaskContext context, NavigationSession session,
        NavigationObservation world, MapPosition target, double cameraBearing, double turnAngle, CancellationToken token)
    {
        if (world.Position is { } start && start.SameMap(target) && start.DistanceTo(target) <= session.ArrivalRadius)
            return world;

        var generation = context.Execution.Generation;
        var previous = world;
        NavigationObservation? lastFix = null;
        var bestError = Math.Abs(turnAngle);
        var alignmentTolerance = Math.Clamp(bestError * .2, 3, 8);
        var nominal = FlightTurnDuration(turnAngle);
        var held = await context.Input.BeginKeyHoldAsync(world.Frame, GameKey.Forward, token);
        var started = context.Execution.Elapsed;
        var heldFor = TimeSpan.Zero;
        var stopReason = "观察窗口结束";
        var refreshExpired = false;
        var until = started + TimeSpan.FromMilliseconds(nominal);
        using var budget = context.Execution.CreateDeadline(token);
        budget.CancelAfter(TimeSpan.FromMilliseconds(nominal));
        try
        {
            while (true)
            {
                var next = await session.WaitAsync(o => o.Page == NavigationPage.World && o.Position is not null,
                    "飞行转向复核位置", budget.Token, .65, 0, minimapOnly: true, requestFreshFrame: true);
                if (context.Execution.Generation != generation) throw new ObservationInvalidatedException();
                var fix = next.Position!;
                if (!fix.SameMap(target)) throw new NavigationException("飞行期间地图发生变化，已松开 W。");
                var delta = (next.Frame.SystemTimestamp - previous.Frame.SystemTimestamp).TotalSeconds;
                if (previous.Position is { } prior && (delta <= 0 || !prior.SameMap(fix)
                    || !FlightDisplacementPlausible(prior.DistanceTo(fix), delta)))
                    throw new MinimapUnavailableException("飞行转向坐标不连续，已停步重新定位。");
                lastFix = previous = next;
                if (fix.DistanceTo(target) <= session.ArrivalRadius) { stopReason = "进入到点范围"; break; }
                if (next.FacingDegrees is { } arrow)
                {
                    var heading = arrow - 90;
                    var residual = Math.Abs(CameraSteering.Difference(cameraBearing, heading));
                    var targetError = Math.Abs(CameraSteering.Difference(CameraSteering.Bearing(fix, target), heading));
                    if (targetError <= alignmentTolerance || residual <= Math.Min(5, alignmentTolerance))
                    {
                        stopReason = "朝向收敛";
                        break;
                    }
                    if (bestError - residual >= 2)
                    {
                        bestError = residual;
                        var now = context.Execution.Elapsed;
                        var extension = now + TimeSpan.FromMilliseconds(400);
                        if (extension > until)
                        {
                            until = extension;
                            budget.CancelAfter(until - now);
                        }
                    }
                }
                await held.RefreshAsync(next.Frame, budget.Token);
            }
        }
        catch (OperationCanceledException) when (budget.Token.IsCancellationRequested && !token.IsCancellationRequested) { }
        catch (NavigationWaitTimeoutException) { stopReason = "未取得新定位"; }
        catch (MovementFrameTimeoutException) { refreshExpired = true; }
        finally
        {
            held.Dispose();
            heldFor = context.Execution.Elapsed - started;
            await BrakeNearTargetAsync(context, session, lastFix ?? world, target, generation,
                heldFor >= TimeSpan.FromSeconds(3), 0, token);
        }
        if (refreshExpired)
        {
            token.ThrowIfCancellationRequested();
            if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
            context.Log("飞行转向续按超时，已松开 W，重新确认位置和朝向");
            var reference = (lastFix ?? world);
            var releasedAt = Stopwatch.GetElapsedTime(0);
            try
            {
                var pose = await session.WaitAsync(o => o.Page == NavigationPage.World && !o.IsAnchorRelative &&
                    o.Position is { } p && p.SameMap(target) && reference.Position!.DistanceTo(p) <= 90 &&
                    o.FacingDegrees is double heading && double.IsFinite(heading) && o.Frame.SameViewport(world.Frame),
                    "松键后确认新的飞行位置与朝向", token, 2, 150, NavigationStability.Position,
                    minimapOnly: true, requestFreshFrame: true, capturedAfter: releasedAt);
                if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
                context.Log($"飞行转向已重新定位，朝向 {pose.FacingDegrees:F1}°，距原目标 {pose.Position!.DistanceTo(target):F1}");
                return pose;
            }
            catch (NavigationWaitTimeoutException)
            {
                throw new MinimapUnavailableException("松键后未确认飞行位置和朝向，改用地区地图复核。");
            }
        }
        var distanceText = lastFix?.Position is { } point ? $"距目标 {point.DistanceTo(target):F1}px" : "未取得新坐标";
        var headingText = lastFix?.FacingDegrees is { } lastArrow
            ? $"，相对计划朝向剩余 {CameraSteering.Difference(cameraBearing, lastArrow - 90):F1}°" : "";
        context.Log($"飞行转向：初始偏角 {turnAngle:F1}°，W {heldFor.TotalMilliseconds:F0}ms，{distanceText}，{stopReason}{headingText}");
        return lastFix;
    }

    private async Task<(NavigationObservation, ForwardMotion)> ForwardAsync(NavigationObservation current, MapPosition target, CancellationToken token,
        ForwardMotion? previousMotion = null, double? cameraBearing = null, double? turnAngle = null, bool gentleCalibration = false)
    {
        var origin = current;
        var generation = context.Execution.Generation;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (session.Mounted || !NavigationSession.Fresh(current.Frame, 1500)) current = await FreshAsync(current, token);
            var bearing = cameraBearing ?? CameraSteering.Bearing(current.Position!, target);
            var angle = turnAngle ?? (current.FacingDegrees is { } arrow ? CameraSteering.Difference(bearing, arrow - 90) : 90);
            var syncDuration = session.Flying ? FlightTurnDuration(angle) : session.Mounted
                ? (int)Math.Clamp((current.Position!.DistanceTo(target) - 3) / Math.Max(.035, previousMotion?.PixelsPerMillisecond ?? .035), 55, 1000)
                : previousMotion is not null && current.Position!.DistanceTo(target) > 16
                    ? (int)Math.Clamp((current.Position.DistanceTo(target) - 4) / Math.Max(.06, previousMotion.PixelsPerMillisecond), 200, 500)
                    : 300;
            if (gentleCalibration)
                syncDuration = Math.Min(syncDuration, current.Position!.DistanceTo(target) <= Math.Max(16, session.ArrivalRadius + 6) ? 120 : 250);
            if (session.Flying)
            {
                current = await FlyTurnStepAsync(context, session, current, target, bearing, angle, token) ?? current;
            }
            else if (session.Mounted)
            {
                using var hold = await context.Input.BeginKeyHoldAsync(current.Frame, GameKey.Forward, token);
                var until = context.Execution.Elapsed + TimeSpan.FromMilliseconds(syncDuration);
                while (context.Execution.Elapsed < until)
                {
                    current = await session.WaitAsync(o => o.Page == NavigationPage.World && o.Position is not null,
                        "骑乘短步同步朝向", token, .65, 0, minimapOnly: true, requestFreshFrame: true);
                    await hold.RefreshAsync(current.Frame, token);

                }
            }
            else
            {
                var inputFrame = await session.ShortStepFrameAsync(current, token);
                await context.Input.HoldKeyAsync(inputFrame, GameKey.Forward, TimeSpan.FromMilliseconds(syncDuration), token);
            }
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(120), token);
            try { current = await LocateAsync("短步后等待位置稳定", token, 200); }
            catch (MinimapUnavailableException ex) when (session.Flying)
            {
                throw new TravelFixLost(current, previousMotion?.PixelsPerMillisecond * 1000 ?? 35,
                    ex.Message, releaseRadius: 90);
            }
            if (session.Flying && current.Position!.DistanceTo(target) <= session.ArrivalRadius)
                return (current, previousMotion ?? new ForwardMotion(bearing, .035));
            // 这一小步已经挪出足够距离时，直接用位移方向当朝向，不必再等最长 2.6 秒的朝向确认——
            // 水里/大世界那种"划一下、浮着张望、再划一下"就是这个等待造成的。
            var stepDisplacement = origin.Position!.DistanceTo(current.Position!);
            if (stepDisplacement > (session.Mounted ? 160 : 35)) throw new NavigationException("短步期间坐标发生不可信跳变，已停止。");
            if (!session.Flying && !session.Mounted && stepDisplacement >= 2.5)
            {
                var measuredStep = ForwardMotion.Measure(origin.Position!, current.Position!, syncDuration);
                context.Log($"短步位移确认：{stepDisplacement:F2}px，前进方向 {measuredStep.Heading:F1}°");
                return (current, measuredStep);
            }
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
            if (displacement > (session.Mounted ? 160 : 35)) throw new NavigationException("短步期间坐标发生不可信跳变，已停止。");
            if (facing?.FacingDegrees is { } heading)
            {
                // Heading confirmation does not require travel. Speed is updated from actual continuous motion later.
                var motion = new ForwardMotion(CameraSteering.Difference(heading - 90, 0), previousMotion?.PixelsPerMillisecond ?? .015);
                context.Log($"短步朝向确认：累计位移 {displacement:F2}px，前进方向 {motion.Heading:F1}°");
                return (current, motion);
            }
            if (displacement >= 1.2)
            {
                var measured = ForwardMotion.Measure(origin.Position!, current.Position!, (attempt + 1) * syncDuration);
                context.Log($"箭头暂未确认，使用累计步行位移 {displacement:F2}px 确认方向 {measured.Heading:F1}°");
                return (current, measured);
            }
            if (attempt == 0) context.Log("箭头持续不清晰且位移不足以判断方向，重新定位后仅补一次短步同步");
        }
        throw new NavigationException("两次短步后箭头方向仍不清晰，累计位移也不足以确认方向；已停止，未判定为障碍。");
    }

    // Count from capture, including recognition time. Reserve one capture and recognition
    // cycle before the held movement must be released for an expired position.
    internal static TimeSpan TravelObservationDelay(TimeSpan interval, TimeSpan sampleAge, TimeSpan fixAge, TimeSpan limit) =>
        TimeSpan.FromMilliseconds(Math.Max(0, Math.Min((interval - sampleAge).TotalMilliseconds,
            (limit - fixAge).TotalMilliseconds - 320)));

    internal const int NearTravelMilliseconds = 150;
    internal const int FarTravelMilliseconds = 450;

    internal static bool FlightTrackNeedsCorrection(double error, double arrowError, double distance,
        double radius, bool newDisplacement, ref int pendingDirection)
    {
        if (!NeedsCourseCorrection(error, distance, 12, radius))
        {
            pendingDirection = 0;
            return false;
        }
        if (Math.Abs(error) > 18 || NeedsCourseCorrection(arrowError, distance, 12, radius)) return true;
        if (!newDisplacement) return false;
        int direction = Math.Sign(error);
        bool confirmed = pendingDirection == direction;
        pendingDirection = direction;
        return confirmed;
    }

    internal static bool FreshFlightContinuation(NavigationObservation previous, NavigationObservation current, TimeSpan now)
    {
        var gap = current.Frame.SystemTimestamp - previous.Frame.SystemTimestamp;
        return previous.Position is { } before && current.Page == NavigationPage.World && current.Position is { } after
            && !current.HasPendingPosition && !current.IsAnchorRelative && before.SameMap(after)
            && previous.Frame.SameViewport(current.Frame) && current.Frame.Id > previous.Frame.Id
            && current.Frame.IsFreshForNavigation(now) && gap.TotalMilliseconds <= 2 * FarTravelMilliseconds
            && FlightDisplacementPlausible(before.DistanceTo(after), gap.TotalSeconds);
    }

    internal static NavigationObservation SelectNearFix(NavigationObservation newest, NavigationObservation? prior, bool onWorldHud)
    {
        if (newest.Position is not null || prior?.Position is not { } position || !onWorldHud
            || newest.Page is not (NavigationPage.Unknown or NavigationPage.World)
            || newest.DisplayedMapId is { } map && map != position.MapId
            || !prior.Frame.SameViewport(newest.Frame) || newest.Frame.Id <= prior.Frame.Id)
            return newest;
        var gap = newest.Frame.SystemTimestamp - prior.Frame.SystemTimestamp;
        return gap > TimeSpan.Zero && gap <= TimeSpan.FromMilliseconds(NearTravelMilliseconds) ? prior : newest;
    }

    private async Task<(NavigationObservation Fix, FrameSnapshot Latest)> ReadTravelAsync(bool far,
        FrameSnapshot lastSample, NavigationObservation previous, TimeSpan inputAt, double ageLimit, CancellationToken token,
        Func<FrameSnapshot, CancellationToken, Task<NavigationObservation>>? flightReader)
    {
        // Sample near movement in chronological order so the terrain matcher never consumes frames backwards.
        var count = far ? 1 : 3;
        var interval = far ? FarTravelMilliseconds : NearTravelMilliseconds;
        var generation = context.Execution.Generation;
        NavigationObservation? fix = null;
        var latest = lastSample;
        for (var index = 1; index <= count; index++)
        {
            var due = TimeSpan.FromMilliseconds(interval * index / count);
            var wait = TravelObservationDelay(due, NavigationSession.Age(lastSample),
                NavigationSession.Age(previous.Frame), TimeSpan.FromSeconds(ageLimit));
            if (wait > TimeSpan.Zero) await context.Execution.DelayAsync(wait, token);
            if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
            var remaining = ageLimit - NavigationSession.Age(previous.Frame).TotalSeconds;
            if (remaining <= 0) throw new NavigationException("上一张前进定位帧已过期");
            var dueAt = lastSample.SystemTimestamp + due;
            var now = Stopwatch.GetElapsedTime(0);
            var after = dueAt < now ? dueAt : now;
            if (after < latest.SystemTimestamp) after = latest.SystemTimestamp;
            if (after < inputAt) after = inputAt;
            // Keep the capture cadence. A fresh HUD can renew the flight hold before terrain matching finishes.
            var timeout = flightReader is null ? Math.Min(.55, remaining) : Math.Min(.8, remaining + .25);
            var observation = await session.WaitAsync(_ => true, "持续前进定位", token, timeout, 0,
                minimapOnly: true, requestFreshFrame: true, capturedAfter: after, observe: flightReader);
            if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
            latest = observation.Frame;
            var mayReuse = !far && observation.Position is null && session.HasTravelHud(latest);
            fix = SelectNearFix(observation, fix, mayReuse);
            if (fix.Position is null && !mayReuse || latest.SystemTimestamp - lastSample.SystemTimestamp >= TimeSpan.FromMilliseconds(interval))
                break;
        }
        return (fix!, latest);
    }

    private async Task<(NavigationObservation, ForwardMotion)> TravelAsync(NavigationObservation current, MapPosition target,
        ForwardMotion motion, double? gain, MovementMode mode, ObstacleAttempts obstacle, CancellationToken token)
    {
        current = await FreshAsync(current, token);
        var generation = context.Execution.Generation;
        var checkpoint = current;
        var progress = new ForwardProgress(current.Frame.SystemTimestamp, current.Position!.DistanceTo(target),
            session.Flying ? _measuredFlightSpeed : null);
        var previous = current;
        var missedOnce = false;
        var lastObservation = current.Frame;
        var lastTurn = current.Frame.SystemTimestamp;
        (int Dx, double Heading)? pendingTurn = null;
        int pendingFlightDirection = 0;
        // 已经连续就地修正了多少次镜头；只要还在前进就清零，避免长距离被误判"改成走不动了"。
        var movingSteers = 0;
        void LogTravelTurn(NavigationObservation result)
        {
            if (pendingTurn is not { } turn || result.Frame.SystemTimestamp - lastTurn < TimeSpan.FromMilliseconds(150)
                || result.FacingDegrees is not { } facing) return;
            context.Log($"行进微调结果：鼠标 dx={turn.Dx}，{turn.Heading:F1}° → {CameraSteering.Difference(facing - 90, 0):F1}°");
            pendingTurn = null;
        }
        var loggedAt = current.Frame.SystemTimestamp;
        var speed = mode == MovementMode.Walk ? Math.Min(15, motion.PixelsPerMillisecond * 1000) : motion.PixelsPerMillisecond * 1000;
        var moveToken = token;
        TimeSpan? heldSince = null;
        bool normalRelease = false;
        // 这一拍连续补取了几次帧（取帧跟不上时不清 W）。
        var sampleRetries = 0;
        try
        {
            using var hold = await context.Input.BeginKeyHoldAsync(current.Frame, GameKey.Forward, moveToken);
            heldSince = context.Execution.Elapsed;
            var renewed = current.Frame;
            async Task RenewAsync(FrameSnapshot sample, CancellationToken ct)
            {
                if (sample.Id == renewed.Id) return;
                await hold.RefreshAsync(sample, ct);
                renewed = sample;
            }
            async Task<NavigationObservation> ReadFlightAsync(FrameSnapshot sample, CancellationToken ct)
            {
                if (sample.SameViewport(previous.Frame) && NavigationSession.Fresh(sample)
                    && NavigationSession.Age(previous.Frame).TotalMilliseconds <= 2 * FarTravelMilliseconds
                    && session.HasTravelHud(sample))
                    await RenewAsync(sample, ct);
                return await session.MinimapReader(sample, ct);
            }
            // A buffered frame may already show the held movement. Keep samples after the last input.
            var inputAt = Stopwatch.GetElapsedTime(0);
            // 行进中就地修正镜头：鼠标转视角，W 一直按着不松开。
            // 只要还测得动、方向也能用，就绝不为"转镜头"停下来——这是走位走走停停的根源。
            async Task<bool> SteerWhileMovingAsync(NavigationObservation observation, double degrees)
            {
                if (session.Flying || observation.FacingDegrees is not { } arrow) return false;
                // 45 像素内不要再修方向：最后这一段直接走过去，方位角噪声会让修正变成原地乱转。
                if (observation.Position is not { } here || here.DistanceTo(target) <= 45) return false;
                if (++movingSteers > 60) return false;
                // 没有可信增益时按 0.07°/px 估（实测这一档最接近），保证"边走边修"始终可用。
                var response = gain is { } measured && measured > .02 ? measured : .07;
                // 小幅修正：一次最多 120 像素，偏了就在下一拍继续修，绝不停下来。
                var dx = Math.Clamp((int)Math.Round(degrees / response * .6), -120, 120);
                if (dx == 0) return false;
                context.Log($"行进中小幅修正方向：鼠标 dx={dx}（偏差 {degrees:F1}°），W 保持按住");
                try { await context.Input.MovePointerRelativeAsync(observation.Frame, dx, 0, moveToken); }
                catch (ObservationInvalidatedException) { return false; }
                inputAt = lastTurn = observation.Frame.SystemTimestamp + NavigationSession.Age(observation.Frame);
                pendingTurn = (dx, CameraSteering.Difference(arrow - 90, 0));
                checkpoint = observation;
                return true;
            }
            while (true)
            {
                var far = previous.Position!.DistanceTo(target) > Math.Max(30, speed * 1.6);
                var ageLimit = missedOnce ? 1.22 : .77;
                sampleRetries = 0;
                try
                {
                    // 取帧偶尔会跟不上（前面的鼠标修正和连续识别把画面源挤住了）。
                    // 这时候**不要松开 W**：按住等一两帧就好，松开再"重新定位"就是水里
                    // "游着游着突然不动、开始蠕动"的来源。
                    while (true)
                    {
                        try
                        {
                            (current, lastObservation) = await ReadTravelAsync(far, lastObservation, previous, inputAt, ageLimit,
                                moveToken, session.Flying ? ReadFlightAsync : null);
                            break;
                        }
                        catch (NavigationWaitTimeoutException ex) when (sampleRetries < 3 && !token.IsCancellationRequested)
                        {
                            sampleRetries++;
                            context.Log($"行进取帧没跟上（第 {sampleRetries} 次），保持 W 再等一帧：{ex.Message}");
                            await RenewAsync(lastObservation, moveToken);
                            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(100 + 80 * sampleRetries), moveToken);
                        }
                    }
                }
                catch (NavigationException ex) { throw new TravelFixLost(previous, speed, ex.Message); }
                if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
                if (current.Position is null && far && !missedOnce && NavigationSession.Fresh(current.Frame)
                    && current.Frame.SameViewport(previous.Frame) && !current.HasPendingPosition
                    && session.HasTravelHud(current.Frame)
                    && generation == context.Execution.Generation && NavigationSession.Fresh(current.Frame))
                {
                    await RenewAsync(current.Frame, moveToken);
                    missedOnce = true;
                    pendingFlightDirection = 0;
                    continue;
                }
                if (current.Page != NavigationPage.World || current.Position is null) throw new TravelFixLost(previous, speed, current.Diagnostic, current.HasPendingPosition);
                missedOnce = false;
                LogTravelTurn(current);
                var dt = (current.Frame.SystemTimestamp - previous.Frame.SystemTimestamp).TotalSeconds;
                if (dt <= 0 || !current.Position.SameMap(previous.Position!) || (session.Flying
                    ? !FlightDisplacementPlausible(current.Position.DistanceTo(previous.Position!), dt)
                    : current.Position.DistanceTo(previous.Position!) > Math.Max(8, dt * 180)))
                    throw new TravelFixLost(previous, speed, "行进坐标与上一张定位帧不连续");
                if (NavigationSession.Age(previous.Frame).TotalSeconds > ageLimit + sampleRetries * .6
                    && !(session.Flying && FreshFlightContinuation(previous, current, Stopwatch.GetElapsedTime(0))))
                    throw new TravelFixLost(current, speed, "前进定位观察超时");
                var distance = current.Position.DistanceTo(target);
                var headingError = current.FacingDegrees is { } arrow
                    ? Math.Abs(CameraSteering.Difference(CameraSteering.Bearing(current.Position, target), arrow - 90))
                    : double.PositiveInfinity;
                var now = current.Frame.SystemTimestamp;
                if (distance <= session.ArrivalRadius) break;
                if (session.Flying && !NearFlightTarget(previous.Position!.DistanceTo(target), session.ArrivalRadius, speed)
                    && NearFlightTarget(distance, session.ArrivalRadius, speed)) break;
                if (current.Frame.Id != lastObservation.Id)
                {
                    pendingFlightDirection = 0;
                    var signedHeading = CameraSteering.Difference(CameraSteering.Bearing(current.Position, target),
                        current.FacingDegrees is { } facingNow ? CameraSteering.Difference(facingNow - 90, 0) : motion.Heading);
                    if (NeedsCourseCorrection(Math.Abs(signedHeading), distance, session.Flying ? 12 : 40, session.ArrivalRadius)
                        && !await SteerWhileMovingAsync(current, signedHeading)) break;
                    await RenewAsync(lastObservation, moveToken);
                    previous = current;
                    continue;
                }
                var wasWatching = progress.WatchingSlowFlight;
                var blocked = session.Flying ? progress.ObserveFlight(now, distance) : progress.Observe(now, distance);
                if (blocked || progress.WatchingSlowFlight)
                {
                    if (NeedsCourseCorrection(headingError, distance, 25, session.ArrivalRadius))
                    {
                        // The new facing must be known before deciding whether to steer around or jump.
                        if (current.FacingDegrees is null) throw new NavigationException("前进受阻，未确认朝向，已停止。");
                        motion = motion with { Heading = CameraSteering.Difference(current.FacingDegrees.Value - 90, 0) };
                        break;
                    }
                    if (!blocked)
                    {
                        if (!wasWatching) context.Log("飞行接近速度偏低，保持 W 观察能否通过");
                        await RenewAsync(current.Frame, moveToken);
                        checkpoint = previous = current;
                        continue;
                    }
                    if (session.LandingDelay > TimeSpan.Zero)
                    {
                        await RenewAsync(current.Frame, moveToken);
                        previous = current;
                        continue;
                    }
                    if (distance <= 8) throw new BlockedAhead(current);
                    if (!NavigationSession.Fresh(current.Frame)) throw new TravelFixLost(current, speed, "越障定位帧已过期");
                    var doubleJump = obstacle.NextIsDouble(current.Position, target);
                    await RenewAsync(current.Frame, moveToken);
                    // 顶到障碍：保持 W 的同时按住 Shift 提速，空格两下（二段跳）尝试翻过去。
                    var sprintDuringJump = hold.TapAsync(current.Frame, GameKey.Sprint, moveToken, TimeSpan.FromMilliseconds(700));
                    try
                    {
                        await session.JumpAsync(hold, current.Frame, moveToken, true);
                        obstacle.Record(current.Position);
                        if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
                    }
                    catch (ObservationInvalidatedException) when (generation != context.Execution.Generation)
                    {
                        throw new TravelFixLost(current, speed, "越障期间已中断，需要重新定位", releaseRadius: JumpRadius);
                    }
                    finally
                    {
                        try { await sprintDuringJump; }
                        catch (Exception ex) when (ex is ObservationInvalidatedException or InvalidOperationException
                            or NotSupportedException) { }
                    }
                    context.Log($"朝目标前进持续受阻，在 ({current.Position.X:F1}, {current.Position.Y:F1}) 保持 W+Shift 二段跳翻越{(doubleJump ? "" : "（一次不行会再试）")}");
                    inputAt = Stopwatch.GetElapsedTime(0);
                    progress = new(now, distance, session.Flying ? _measuredFlightSpeed : null);
                    checkpoint = previous = current;
                    pendingTurn = null;
                    continue;
                }
                if (wasWatching) context.Log("飞行已恢复接近目标，继续前进");
                var travelled = checkpoint.Position!.DistanceTo(current.Position);
                var elapsed = (current.Frame.SystemTimestamp - checkpoint.Frame.SystemTimestamp).TotalSeconds;
                var newDisplacement = travelled >= 2.5 && elapsed >= .2;
                if (newDisplacement)
                {
                    speed = travelled / elapsed;
                    movingSteers = 0;
                    if (session.Flying && speed is >= 4 and <= 180) _measuredFlightSpeed = speed;
                    var travelHeading = CameraSteering.Bearing(checkpoint.Position, current.Position);
                    // A fence can deflect displacement sideways while the character still faces the target.
                    if (headingError <= 25 && Math.Abs(CameraSteering.Difference(travelHeading, current.FacingDegrees!.Value - 90)) > 40)
                        travelHeading = CameraSteering.Difference(current.FacingDegrees.Value - 90, 0);
                    motion = new(travelHeading, speed / 1000);
                    checkpoint = current;
                }
                // Release once for the final walking approach; normal observation never lifts and presses W again.
                var observationLag = Math.Max(0, NavigationSession.Age(current.Frame).TotalSeconds);
                if (!session.Flying && distance <= (mode == MovementMode.Run ? Math.Max(12, speed * (.25 + observationLag))
                    : Math.Max(2.5, speed * (.12 + observationLag)))) break;
                await RenewAsync(current.Frame, moveToken);
                // 方向参考优先用画面上的朝向箭头（也就是玩家眼里"对准了"的那个方向），
                // 位移估出来的航向在短距离/水里会滞后，用它容易误判成"偏了"然后停下来大转。
                var error = CameraSteering.Difference(CameraSteering.Bearing(current.Position, target),
                    current.FacingDegrees is { } facingNow2 ? CameraSteering.Difference(facingNow2 - 90, 0) : motion.Heading);
                if (session.Flying ? FlightTrackNeedsCorrection(error, headingError, distance, session.ArrivalRadius,
                    newDisplacement, ref pendingFlightDirection) : NeedsCourseCorrection(error, distance, 90, session.ArrivalRadius))
                {
                    // 大角度偏航也别松 W：原地甩鼠标把镜头带过去，键盘一直按着。
                    if (await SteerWhileMovingAsync(current, error))
                    {
                        previous = current;
                        continue;
                    }
                    break;
                }
                if (!session.Flying && pendingTurn is null && current.FacingDegrees is { } facing && gain is { } response && NeedsCourseCorrection(error, distance, 8, session.ArrivalRadius) && current.Frame.SystemTimestamp - lastTurn >= TimeSpan.FromMilliseconds(250))
                {
                    var dx = Math.Clamp((int)Math.Round(Math.Clamp(error, -25, 25) / response * .6), -200, 200);
                    if (dx != 0)
                    {
                        var before = CameraSteering.Difference(facing - 90, 0);
                        context.Log($"行进微调：鼠标 dx={dx}，转前 {before:F1}°");
                        await context.Input.MovePointerRelativeAsync(current.Frame, dx, 0, moveToken);
                        inputAt = lastTurn = current.Frame.SystemTimestamp + NavigationSession.Age(current.Frame);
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
            normalRelease = true;
        }
        catch (MovementFrameTimeoutException) when (session.Flying)
        {
            throw new TravelFixLost(previous, speed, "飞行取帧超时，移动键已释放");
        }
        catch (ObservationInvalidatedException)
        {
            throw new TravelFixLost(previous, speed, "前进输入帧已失效");
        }
        finally
        {
            if (session.Flying && heldSince is { } start)
            {
                var longHold = context.Execution.Elapsed - start >= TimeSpan.FromSeconds(3);
                if (normalRelease || longHold)
                    await BrakeNearTargetAsync(context, session, current, target, generation, longHold, speed, token);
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

// A window covers one continuous hold in one movement mode, using validated minimap positions only.
internal sealed class ForwardProgress(TimeSpan start, double initialDistance, double? measuredSpeed = null)
{
    private TimeSpan _lastGain = start, _windowStart = start;
    private double _best = initialDistance, _windowDistance = initialDistance;
    private double _normalSpeed = measuredSpeed ?? 0, _previousSpeed = measuredSpeed ?? 0;
    private TimeSpan? _flightSlowSince;

    internal bool WatchingSlowFlight => _flightSlowSince.HasValue;

    internal bool ObserveFlight(TimeSpan now, double distance)
    {
        if (_flightSlowSince is not { } since)
        {
            if (Observe(now, distance))
            {
                _flightSlowSince = _windowStart = now;
                _windowDistance = distance;
            }
            return false;
        }

        // A slide along an obstacle can still carry the mount towards the waypoint.
        // Keep the normal-speed reference fixed while checking the recent approach.
        var seconds = (now - _windowStart).TotalSeconds;
        var gain = _windowDistance - distance;
        if (seconds > 0 && gain > Math.Max(.8, Math.Max(4, _normalSpeed) * .5 * seconds))
        {
            _flightSlowSince = null;
            _windowStart = _lastGain = now;
            _windowDistance = _best = distance;
            return false;
        }
        if (seconds >= 1)
        {
            _windowStart = now;
            _windowDistance = distance;
        }
        return (now - since).TotalSeconds >= 5;
    }

    public bool Observe(TimeSpan now, double distance)
    {
        if (distance < _best - .8) { _best = distance; _lastGain = now; }
        _windowStart = now;
        _windowDistance = distance;
        // 规则：只要还在朝目标挪动就不算卡。速度慢（游泳、上坡）一律不当作障碍，
        // 连续 3 秒坐标几乎没变才判定被卡，再去考虑跳/绕。
        return (now - _lastGain).TotalSeconds >= 3;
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
    internal static bool PartialFlightResponse(double? planned, double observed) =>
        planned is { } angle && Math.Abs(angle) <= 30 && Math.Abs(observed) >= 1 &&
        Math.Sign(observed) == Math.Sign(angle) && Math.Abs(angle) - Math.Abs(observed) > 5;

    public static double Difference(double target, double current) => (target - current + 540) % 360 - 180;
    public static double Bearing(MapPosition from, MapPosition to)
    { _ = from.DistanceTo(to); return Math.Atan2(to.Y - from.Y, to.X - from.X) * 180 / Math.PI; }
    internal static double UnwrapTurn(double observed, double expected) =>
        expected + Difference(observed, expected);

    internal static bool ConsistentDuringTurn(double before, double observed, double? expected)
    {
        var delta = Difference(observed, before);
        if (Math.Abs(delta) <= 15) return true;
        if (expected is not { } planned) return false;
        return Math.Abs(Difference(observed, before + planned)) <= 15 ||
            Math.Sign(delta) == Math.Sign(planned) && Math.Abs(delta) <= Math.Abs(planned);
    }

    public static bool ReliableGain(double change, double gain, double? expectedChange = null)
    {
        if (!double.IsFinite(gain) || Math.Abs(gain) is < .03 or > 2) return false;
        var angle = Math.Abs(change);
        if (expectedChange is { } expected && Math.Sign(expected) != Math.Sign(change)) return false;
        if (angle is >= 3 and <= 120) return true;
        // Near a half-turn the signed arrow angle wraps. Only accept a response consistent with calibration.
        if (expectedChange is not { } planned) return false;
        if (angle > 160) return Math.Abs(planned) >= 100 && Math.Abs(planned - change) <= 25;
        return angle > 120 && Math.Abs(planned) >= 60 && Math.Abs(planned - change) <= Math.Abs(planned) * .45;
    }
    public static double MeasureGain(double before, double after, int delta)
    {
        var change = Difference(after, before);
        var gain = change / delta;
        return ReliableGain(change, gain) ? gain : throw new NavigationException("未测得可靠镜头转向响应。");
    }
    public static int MouseDelta(double error, double gain)
    {
        // The caller supplies the shortest signed turn. Packet size bounds each input, not the target angle.
        if (!double.IsFinite(error) || !double.IsFinite(gain) || Math.Abs(gain) is < .03 or > 2)
            throw new NavigationException("转向角度或标定增益无效，需重新观测。");
        var delta = error / gain;
        return Math.Sign(delta) * Math.Max(1, (int)Math.Round(Math.Abs(delta)));
    }
}
