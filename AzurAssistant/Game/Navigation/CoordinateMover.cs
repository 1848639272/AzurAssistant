using System.Diagnostics;
using AzurAssistant.Contracts;

namespace AzurAssistant.Game.Navigation;

internal sealed class HomeTurnRecoveryException(string message) : NavigationException(message);

/// <summary>Point movement inside an already confirmed route. Only the caller owns normal world-page boundaries.</summary>
public sealed class CoordinateMover(TaskContext context, NavigationSession session, NavigationObservation? prepared = null,
    Func<FrameSnapshot, bool>? confirmOnFoot = null, bool gatherAtPoint = false,
    FlightHeightBudget? flightHeight = null, FlightObstacleMemo? obstacleMemo = null)
{
    // Position and heading belong to this mover. A flight profile holds only the input scale.
    internal const double JumpRadius = 50;
    private enum RecoveryPhase { Cruise, Backpedal, Strafe, Realign, Lift }
    private static readonly TimeSpan RealignWindow = TimeSpan.FromMilliseconds(1850);
    private const double LiftHeadingLimit = 35;
    internal static bool WithinJumpRadius(MapPosition origin, MapPosition position) =>
        origin.SameMap(position) && position.DistanceTo(origin) <= JumpRadius;

    private double? _turnGain;
    private double? _measuredFlightSpeed;
    private bool _gainForMount;
    private bool _gainForFlight;
    private int _gainGeneration = -1;
    private NavigationObservation? _lastVerified = prepared;
    private int _lastVerifiedGeneration = context.Execution.Generation;
    private LocalMapAnchor? _mapArrival;
    private LocalMapAnchor? _departure;
    private MapPosition? _passedDuringRecovery;
    // This belongs to the interrupted move only. Never carry a brake into another task or client.
    private (nint Window, int Process, TimeSpan LastFrame)? _interruptedFlight;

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

    public Task<MapPosition> MoveAsync(MapPosition target, CancellationToken token, double maximumDistance = 250,
        Action<double>? verifiedMapDistance = null) =>
        MoveRouteAsync(target, token, maximumDistance, verifiedMapDistance, null);

    internal sealed record FlightPath(Func<MapPosition?> Peek, Action<MapPosition> Advance)
    {
        private MapPosition? _turnTarget;
        private double _turnDistance;
        private int _releases;

        internal void AdvanceTo(MapPosition next)
        {
            Advance(next);
            // A later leg may revisit exactly the same coordinates.
            _turnTarget = null;
        }

        internal int RecordTurnRelease(MapPosition target, double remaining)
        {
            if (_turnTarget != target || remaining < _turnDistance - 6)
            {
                _turnTarget = target;
                _turnDistance = remaining;
                _releases = 0;
            }
            return ++_releases;
        }
    }

    internal async Task<MapPosition> MoveRouteAsync(MapPosition target, CancellationToken token, double maximumDistance,
        Action<double>? verifiedMapDistance, FlightPath? path)
    {
        // 同一目标恢复时重新定位，仅按起跳位置和已用次数判断是否仍是同一个障碍。
        var obstacle = new ObstacleAttempts();
        var prior = _gainGeneration < 0 ? _lastVerifiedGeneration : _gainGeneration;
        while (true)
        {
            await context.Execution.WaitAsync(token);
            var generation = context.Execution.Generation;
            session.BeforeTravel?.Invoke();
            session.MovementGeneration = generation;
            session.MovementTarget = target;
            try
            {
                var result = await MoveInGenerationAsync(target, token, maximumDistance, verifiedMapDistance, generation, prior != generation, path, obstacle);
                await context.Execution.WaitAsync(token);
                session.CheckMovementGeneration();
                return result;
            }
            catch (Exception error) when (generation != context.Execution.Generation &&
                error is NavigationSession.MovementInterruptedException or ObservationInvalidatedException)
            {
                context.Input.ReleaseAll();
                target = session.MovementTarget ?? target;
                prior = generation;
            }
            finally { session.MovementTarget = null; session.MovementGeneration = null; }
        }
    }

    private async Task<MapPosition> MoveInGenerationAsync(MapPosition target, CancellationToken token, double maximumDistance,
        Action<double>? verifiedMapDistance, int generation, bool resumed, FlightPath? path, ObstacleAttempts obstacle)
    {
        if (resumed)
        {
            _lastVerified = null;
            _departure = _mapArrival = null;
            session.RestartMovementTracking();
        }
        if (_gainGeneration != generation || _gainForMount != session.Mounted || _gainForFlight != session.Flying)
        {
            _turnGain = session.Flying ? session.FlightCalibration?.Gain : null;
            _measuredFlightSpeed = null;
        }
        _gainForMount = session.Mounted;
        _gainForFlight = session.Flying;
        _gainGeneration = generation;
        NavigationObservation current;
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
            session.CheckMovementGeneration();
            if (result.Tracking is not null) return result.Tracking;
            _mapArrival = result.Anchor;
            _lastVerified = null;
            return null;
        }
        try
        {
            if (resumed)
            {
                current = await LocateAfterResumeAsync(target, token);
                context.Log($"移动恢复：新位置 ({current.Position!.X:F1}, {current.Position.Y:F1})，继续原目标 ({target.X:F1}, {target.Y:F1})");
            }
            else if (_departure is { } departure && session.Flying)
            {
                _departure = null;
                var fix = await Recover(departure.Position, departure.World.Frame, 15, departure.Generation, confirmed: departure);
                if (fix is null) return _mapArrival!.Position;
                current = fix;
            }
            else current = await LocateAsync("点位移动起点定位", token);
        }
        catch (MinimapUnavailableException) when (resumed)
        {
            var anchor = await session.RelocateAfterInterruptionAsync(target.MapId, token);
            if (session.Flying && !ConfirmedFlight(anchor.World.Frame))
                throw new NavigationException("地区地图复核后未确认飞行坐骑，已停止移动。");
            var fix = await Recover(anchor.Position, anchor.World.Frame, 10, anchor.Generation, confirmed: anchor);
            if (fix is null) return _mapArrival!.Position;
            current = fix;
        }
        catch (MinimapUnavailableException) when (previousAnchor is not null || _lastVerified?.Position is not null)
        {
            var origin = previousAnchor?.Position ?? _lastVerified!.Position!;
            var source = previousAnchor?.World.Frame ?? _lastVerified!.Frame;
            var fix = await Recover(origin, source, 10, previousAnchor?.Generation ?? _lastVerifiedGeneration);
            if (fix is null) return _mapArrival!.Position;
            current = fix;
        }
        if (session.Flying && MountHud.CanRead(current.Frame) &&
            (_mountHud ??= new MountHud()).Read(current.Frame) is not (MountHud.State.Flying or MountHud.State.Unknown))
        {
            current = await session.WaitAsync(o => o.Page == NavigationPage.World && o.Position is { } position &&
                position.SameMap(target) && ConfirmedFlight(o.Frame), "前进前重新确认飞行坐骑", token, 3, 180,
                NavigationStability.Position, minimapOnly: true, requestFreshFrame: true);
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
        FlightPath? flight = session.Flying && path is not null ? new(path.Peek, next =>
        {
            // Commit only a measured pass. Recovery, F9 and the map must all refer to the same leg.
            session.CheckMovementGeneration();
            path.Advance(next);
            target = next;
            session.MovementTarget = target;
            recoveryDistance = double.PositiveInfinity;
            lastRecoveryFix = null;
            recoveries = stalledRecoveries = shortStepsWithoutProgress = 0;
            triedMapStep = false;
        }) : null;
        for (var step = 0; step < 60; step++)
        {
            try
            {
                token.ThrowIfCancellationRequested();
                await context.Execution.WaitAsync(token);
                session.CheckMovementGeneration();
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
                if (NeedsCourseCorrection(error, current.Position!.DistanceTo(target), 12, session.ArrivalRadius))
                {
                    var turnMode = ApproachMode(current.Position!);
                    current = await SetModeAsync(turnMode, token);
                    // Travel heading comes from displacement. Use the stationary character heading to measure a turn.
                    if (current.FacingDegrees is null)
                        (current, motion) = await ForwardAsync(current, target, token, motion, gentleCalibration: UseGentleCalibration());
                    var calibration = session.Flying ? session.FlightCalibration : null;
                    var measuredStart = current.FacingDegrees.HasValue && !current.IsAnchorRelative;
                    var before = current.FacingDegrees is { } facing ? CameraSteering.Difference(facing - 90, 0) : motion.Heading;
                    bearing = CameraSteering.Bearing(current.Position!, target);
                    error = CameraSteering.Difference(bearing, before);
                    motion = motion with { Heading = before };
                    if (!NeedsCourseCorrection(error, current.Position!.DistanceTo(target), 12, session.ArrivalRadius)) continue;
                    if (++turns > 32) throw new NavigationException("分段转向仍未对准目标，已停止。");
                    var turnError = homeTurnRecoveries > 0 && !session.Mounted ? Math.Clamp(error, -55, 55) : error;
                    if (calibration?.Gain is { } learned) _turnGain = learned;
                    var dx = calibration is not null ? calibration.Plan(turnError, _turnGain, retryCalibration)
                        : _turnGain is { } gain
                        ? CameraSteering.MouseDelta(turnError, gain)
                        : (session.Flying ? (retryCalibration ? 256 : 160) : (retryCalibration ? 96 : 64)) * Math.Sign(error);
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
                    var turnNumber = turns;
                    var beforeSync = current.Position!;
                    double turnHeading;
                    if (session.Flying)
                    {
                        var turn = new FlightTurnWindow(error);
                        (current, motion) = await TravelAsync(current, target, motion, _turnGain, turnMode, obstacle, token, flight, turn);
                        if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
                        if (turn.SettledHeading is not { } stable || turn.ByMovement)
                        {
                            if (!turn.Follow) motion = null;
                            continue;
                        }
                        turnHeading = CameraSteering.Difference(stable, 0);
                        if (!turn.Follow && (_turnGain is null || current.FacingDegrees is { } after &&
                            Math.Abs(CameraSteering.Difference(after - 90, turnHeading)) > 3))
                        {
                            // A short probe can still drift after release. Measure the stopped rider before scaling a large turn.
                            var settled = await ConfirmReleasedTurnAsync(current, target, token);
                            if (settled is null) { motion = null; continue; }
                            current = settled;
                            turnHeading = CameraSteering.Difference(current.FacingDegrees!.Value - 90, 0);
                            motion = motion with { Heading = turnHeading };
                        }
                        if (turn.Follow) { turns = 0; retryCalibration = false; }
                    }
                    else
                    {
                        (current, motion) = await ForwardAsync(current, target, token, motion, bearing, error, UseGentleCalibration());
                        if (generation != context.Execution.Generation) continue;
                        turnHeading = motion.Heading;
                    }
                    if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
                    if (calibration is not null && measuredStart && !current.IsAnchorRelative)
                    {
                        token.ThrowIfCancellationRequested();
                        calibration.Observe(sent, CameraSteering.Difference(turnHeading, before), context.Log);
                        if (calibration.Gain is { } calibrated)
                        {
                            _turnGain = calibrated;
                            retryCalibration = false;
                            continue;
                        }
                    }
                    if (current.Position!.DistanceTo(target) <= session.ArrivalRadius) continue;
                    var change = CameraSteering.Difference(turnHeading, before);
                    var expected = _turnGain * dx;
                    if (expected is { } planned)
                        change = CameraSteering.UnwrapTurn(change, planned);
                    var measured = change / dx;
                    context.Log($"转向 {turnNumber} 结果：实发鼠标 dx={sent}，{before:F1}° → {turnHeading:F1}°，实测 {change:F1}°");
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
                else (current, motion) = await TravelAsync(current, target, motion, _turnGain, mode, obstacle, token, flight);
            }
            catch (TravelFixLost lost)
            {
                session.CheckMovementGeneration();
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
                session.CheckMovementGeneration();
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
                session.CheckMovementGeneration();
                motion = null;
            }
            catch (ObservationInvalidatedException)
            {
                context.Input.ReleaseAll();
                motion = null; _turnGain = null; turns = stalledCalibrationSteps = 0; retryCalibration = false;
                await context.Execution.WaitAsync(token);
                session.CheckMovementGeneration();
                context.Log("移动观察失效，已松开 W，重新核对当前位置");
                try { if (await RecoverMovingPosition(current, 0, false, 26)) return target; }
                catch (MinimapUnavailableException ex)
                {
                    var fix = await Recover(current.Position!, current.Frame, 26, generation, independentMapFix: ex is FlightRecoveryRadiusException);
                    if (fix is null) return _mapArrival!.Position;
                    current = fix;
                }
                session.CheckMovementGeneration();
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
        at = await session.ConfirmObstacleFacingAsync(NearObstacle, token);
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
        // Apply the arrival circle to the choice to steer, not the duration of an ongoing mount turn.
        if (angle >= 90 || !double.IsFinite(distance) || distance <= 0) return true;

        var crossTrackDistance = distance * Math.Sin(angle * Math.PI / 180);
        return crossTrackDistance > radius;
    }

    private static bool NearFlightTarget(double distance, double radius, double speed) =>
        distance <= radius + Math.Clamp(speed * .22, 5, 15);

    private MountHud? _mountHud;
    private bool ConfirmedFlight(FrameSnapshot frame) => MountHud.CanRead(frame) && session.HasTravelHud(frame)
        && (_mountHud ??= new MountHud()).Read(frame) == MountHud.State.Flying;

    private async Task<NavigationObservation> LocateAfterResumeAsync(MapPosition target, CancellationToken token)
    {
        var checkDrift = session.Flying && _interruptedFlight.HasValue;
        var drift = new FlightDriftWindow();
        var drifting = false;
        var sawPosition = false;
        bool Located(NavigationObservation sample)
        {
            if (checkDrift && _interruptedFlight is { } interrupted)
            {
                var frame = sample.Frame;
                if (frame.WindowHandle != interrupted.Window || frame.ProcessId != interrupted.Process)
                    throw new NavigationException("恢复飞行时游戏窗口已变化，已停止。");
                if (frame.SystemTimestamp <= interrupted.LastFrame || context.Input.HasObservationFocus(frame) != true)
                    return false;
            }
            if (sample.Page != NavigationPage.World || sample.IsAnchorRelative || sample.HasPendingPosition ||
                sample.Position is not { } fix) return false;
            sawPosition = true;
            if (!fix.SameMap(target)) throw new NavigationException("恢复移动时地图、层级或坐标版本已变化，已停止。");
            return !session.Flying || ConfirmedFlight(sample.Frame);
        }
        bool StillFlying(NavigationObservation sample)
        {
            drifting = drift.Observe(sample.Frame.SystemTimestamp, Located(sample) ? sample.Position : null, sample.FacingDegrees);
            return drifting;
        }
        NavigationObservation current;
        try
        {
            current = await session.WaitAsync(Located, "恢复移动后重新定位", token, 5, 350,
                checkDrift ? NavigationStability.Stationary : NavigationStability.Position, minimapOnly: true, requestFreshFrame: true,
                acceptImmediately: checkDrift ? StillFlying : null);
        }
        catch (NavigationWaitTimeoutException error) when (!sawPosition && !checkDrift)
        {
            throw new MinimapUnavailableException(error.Message);
        }
        if (drifting)
        {
            // Only a new, same-map flight observation may authorize this one tap after input has resumed.
            session.CheckMovementGeneration();
            if (!NavigationSession.Fresh(current.Frame) || context.Input.HasObservationFocus(current.Frame) != true ||
                !context.Execution.IsObservationCurrent(current.Frame))
                throw new ObservationInvalidatedException();
            await context.Input.HoldKeyAsync(current.Frame, GameKey.Forward, TimeSpan.FromMilliseconds(50), token);
            context.Log("恢复后确认飞行坐骑仍在前进，已短按 W 尝试取消自动飞行，重新确认位置");
            current = await session.WaitAsync(Located, "取消自动飞行后确认停稳", token, 5, 350,
                NavigationStability.Stationary, minimapOnly: true, requestFreshFrame: true);
            context.Log($"短按后已确认飞行停稳 ({current.Position!.X:F1}, {current.Position.Y:F1})");
        }
        _interruptedFlight = null;
        return current;
    }

    internal sealed class FlightDriftWindow
    {
        private (TimeSpan Time, MapPosition Fix)? _start;
        private int _forwardSamples;

        internal bool Observe(TimeSpan time, MapPosition? fix, double? heading)
        {
            if (fix is null || heading is not { } arrow || !double.IsFinite(arrow))
            {
                _start = null;
                _forwardSamples = 0;
                return false;
            }
            if (_start is not { } start) { _start = (time, fix); return false; }
            var seconds = (time - start.Time).TotalSeconds;
            if (seconds < .12 && seconds > 0) return false;
            _start = (time, fix);
            if (seconds <= 0 || seconds > .9 || !start.Fix.SameMap(fix))
            {
                _forwardSamples = 0;
                return false;
            }
            var distance = start.Fix.DistanceTo(fix);
            var bearing = CameraSteering.Bearing(start.Fix, fix);
            var forward = distance >= 2.5 && FlightDisplacementPlausible(distance, seconds)
                && Math.Abs(CameraSteering.Difference(bearing, arrow - 90)) <= 25;
            _forwardSamples = forward ? _forwardSamples + 1 : 0;
            return _forwardSamples >= 2;
        }
    }

    private static async Task<bool> BrakeNearTargetAsync(TaskContext context, NavigationSession session,
        NavigationObservation last, MapPosition target, int generation, bool longHold, double speed, CancellationToken token)
    {
        if (generation != context.Execution.Generation || token.IsCancellationRequested) return false;
        if (!longHold && (last.Position is not { } position || !position.SameMap(target) ||
            !NearFlightTarget(position.DistanceTo(target), session.ArrivalRadius, speed))) return false;
        var releasedAt = Stopwatch.GetElapsedTime(0);
        await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(50), token);
        using var deadline = context.Execution.CreateDeadline(token);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(600));
        FrameSnapshot? fresh;
        try { fresh = await context.Frames.ReadForInputCheckAsync(releasedAt, deadline.Token); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return false; }
        if (fresh is null || fresh.SystemTimestamp <= releasedAt || !fresh.SameViewport(last.Frame) || !NavigationSession.Fresh(fresh) ||
            generation != context.Execution.Generation || !context.Execution.IsObservationCurrent(fresh) ||
            !session.HasTravelHud(fresh)) return false;
        await context.Input.HoldKeyAsync(fresh, GameKey.Forward, TimeSpan.FromMilliseconds(50), token);
        return true;
    }

    // Consecutive fixes include a few pixels of registration jitter even at very short frame intervals.
    internal static bool FlightDisplacementPlausible(double distance, double seconds) =>
        seconds > 0 && distance <= 8 + 180 * seconds;

    internal static int FlightTurnDuration(double angle) =>
        (int)Math.Clamp(Math.Round(Math.Abs(angle) * 1000 / 180), 350, 1000);

    // Only samples captured under this W hold may confirm a turn. A stable but off-course
    // probe can calibrate the mouse without committing to straight flight.
    internal sealed class FlightTurnWindow(double angle, bool released = false)
    {
        private readonly List<(TimeSpan At, MapPosition Fix, double? Arrow)> _samples = [];
        private long? _lastId;
        private TimeSpan _lastTime;
        internal double Angle => angle;
        internal double? SettledHeading { get; private set; }
        internal bool Follow { get; private set; }
        internal bool ByMovement { get; private set; }
        internal int Count => _samples.Count;
        internal double SpanMs => Count < 2 ? 0 : (_samples[^1].At - _samples[0].At).TotalMilliseconds;

        internal bool Observe(long id, TimeSpan elapsed, MapPosition fix, double? heading, MapPosition target, double radius)
        {
            if ((!released && elapsed.TotalMilliseconds < 400) || id == _lastId || elapsed <= _lastTime) return false;
            if ((elapsed - _lastTime).TotalMilliseconds > 450) _samples.Clear();
            _lastId = id;
            _lastTime = elapsed;
            var arrow = heading is { } h && double.IsFinite(h) ? h : (double?)null;
            if (Count > 0 && _samples[^1].Arrow.HasValue != arrow.HasValue) _samples.Clear();
            if (arrow is { } value)
            {
                var conflict = _samples.FindLastIndex(s => Math.Abs(CameraSteering.Difference(value, s.Arrow!.Value)) > 8);
                if (conflict >= 0) _samples.RemoveRange(0, conflict + 1);
            }
            _samples.Add((elapsed, fix, arrow));
            while (Count > 3 && (elapsed - _samples[1].At).TotalMilliseconds >= (arrow.HasValue ? 200 : 450))
                _samples.RemoveAt(0);
            if (Count < 3 || SpanMs < 200) return false;

            var origin = _samples[0].Fix;
            var distance = fix.DistanceTo(target);
            var travelled = origin.DistanceTo(fix);
            var bearing = CameraSteering.Bearing(fix, target);
            var track = CameraSteering.Bearing(origin, fix);
            bool Aligned(double direction) =>
                !NeedsCourseCorrection(CameraSteering.Difference(bearing, direction), distance, 8, radius);

            if (arrow is { } measured)
            {
                // A slow sweep can stay inside the spread bound while still moving in one direction.
                if (Math.Abs(CameraSteering.Difference(measured, _samples[0].Arrow!.Value)) > 3) return false;
                // Ignore tiny displacements dominated by registration jitter.
                if (travelled >= 4 && Math.Abs(CameraSteering.Difference(track, measured)) > 25) return false;
                SettledHeading = measured;
                Follow = Aligned(measured) && (travelled < 4 ||
                    (distance < origin.DistanceTo(target) && !NeedsCourseCorrection(
                        CameraSteering.Difference(bearing, track), distance, 18, radius)));
                return true;
            }

            // No arrow: two independent legs must agree. Never learn mouse sensitivity from drift.
            if (travelled < 10 || !Aligned(track) || distance >= origin.DistanceTo(target)) return false;
            foreach (var (_, mid, _) in _samples)
            {
                if (origin.DistanceTo(mid) < 4 || mid.DistanceTo(fix) < 4) continue;
                if (Math.Abs(CameraSteering.Difference(CameraSteering.Bearing(origin, mid), CameraSteering.Bearing(mid, fix))) > 8) continue;
                ByMovement = Follow = true;
                SettledHeading = track;
                return true;
            }
            return false;
        }
    }

    private async Task<NavigationObservation?> ConfirmReleasedTurnAsync(NavigationObservation released, MapPosition target,
        CancellationToken token)
    {
        var generation = context.Execution.Generation;
        var window = new FlightTurnWindow(0, released: true);
        var start = released.Frame.SystemTimestamp;
        try
        {
            var stable = await session.WaitAsync(o =>
                o.Page == NavigationPage.World && !o.IsAnchorRelative && !o.HasPendingPosition &&
                o.Position is { } p && p.SameMap(target) && released.Position!.DistanceTo(p) <= 2.5 &&
                o.FacingDegrees is { } direction && NavigationSession.Fresh(o.Frame) &&
                window.Observe(o.Frame.Id, o.Frame.SystemTimestamp - start,
                    p, direction - 90, target, session.ArrivalRadius),
                "松键后复核飞行校准朝向", token, 1.1, 0, minimapOnly: true, requestFreshFrame: true);
            if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
            return stable;
        }
        catch (NavigationWaitTimeoutException)
        {
            context.Log("飞行转向未停稳，放弃本次校准");
            return null;
        }
    }

    private static async Task<NavigationObservation?> ObserveFlightTurnAsync(TaskContext context, NavigationSession session,
        NavigationObservation world, MapPosition target, FlightTurnWindow turn, IContinuousKeyHold held,
        TimeSpan pressedAt, double speed, CancellationToken token)
    {
        var generation = context.Execution.Generation;
        var previous = world;
        NavigationObservation? lastFix = null;
        var reason = "未稳定";
        var maxMs = FlightTurnDuration(turn.Angle) + 1250;
        using var budget = context.Execution.CreateDeadline(token);
        budget.CancelAfter(TimeSpan.FromMilliseconds(maxMs));
        try
        {
            while (true)
            {
                var next = await session.WaitAsync(_ => true, "飞行转向复核位置", budget.Token, .65, 0,
                    minimapOnly: true, requestFreshFrame: true, capturedAfter: pressedAt);
                if (context.Execution.Generation != generation || !next.Frame.SameViewport(world.Frame))
                    throw new ObservationInvalidatedException();
                if (next.Page != NavigationPage.World || next.Position is not { } fix || next.HasPendingPosition
                    || !NavigationSession.Fresh(next.Frame))
                    throw new MinimapUnavailableException("飞行转向定位暂不可用，已停步重新定位。");
                if (!fix.SameMap(target)) throw new NavigationException("飞行期间地图发生变化，已松开 W。");
                var delta = (next.Frame.SystemTimestamp - previous.Frame.SystemTimestamp).TotalSeconds;
                if (previous.Position is { } prior && (!prior.SameMap(fix)
                    || !FlightDisplacementPlausible(prior.DistanceTo(fix), delta)))
                    throw new MinimapUnavailableException("飞行转向坐标不连续，已停步重新定位。");
                lastFix = next;
                var distance = fix.DistanceTo(target);
                if (distance <= session.ArrivalRadius) { reason = "进入到点范围"; break; }
                if (NearFlightTarget(distance, session.ArrivalRadius, speed) &&
                    previous.Position!.DistanceTo(target) - distance > .5)
                {
                    reason = "接近目标，松键复核";
                    break;
                }
                budget.Token.ThrowIfCancellationRequested();
                if (!next.IsAnchorRelative && turn.Observe(next.Frame.Id, next.Frame.SystemTimestamp - pressedAt, fix,
                    next.FacingDegrees - 90, target, session.ArrivalRadius))
                {
                    reason = turn.ByMovement ? "位移方向稳定" : turn.Follow ? "朝向稳定" : "朝向稳定，仍需修正";
                    break;
                }
                previous = next;
                await held.RefreshAsync(next.Frame, budget.Token);
            }
        }
        catch (OperationCanceledException) when (budget.Token.IsCancellationRequested && !token.IsCancellationRequested) { }
        catch (NavigationWaitTimeoutException) { reason = "未取得新定位"; }
        token.ThrowIfCancellationRequested();
        if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
        var distanceText = lastFix?.Position is { } point ? $"距目标 {point.DistanceTo(target):F1}px" : "未取得新坐标";
        context.Log($"飞行转向：初始偏角 {turn.Angle:F1}°，W {(Stopwatch.GetElapsedTime(0) - pressedAt).TotalMilliseconds:F0}ms，{distanceText}，{reason}，{turn.Count} 帧/{turn.SpanMs:F0}ms");
        return lastFix;
    }

    internal static async Task<NavigationObservation?> FlyTurnStepAsync(TaskContext context, NavigationSession session,
        NavigationObservation world, MapPosition target, double cameraBearing, double turnAngle, CancellationToken token)
    {
        if (world.Position is { } start && start.SameMap(target) && start.DistanceTo(target) <= session.ArrivalRadius)
            return world;

        var generation = context.Execution.Generation;
        NavigationObservation? lastFix = null;
        var held = await context.Input.BeginKeyHoldAsync(world.Frame, GameKey.Forward, token);
        var started = context.Execution.Elapsed;
        var refreshExpired = false;
        try
        {
            lastFix = await ObserveFlightTurnAsync(context, session, world, target, new(turnAngle), held,
                Stopwatch.GetElapsedTime(0), 35, token);
        }
        catch (MovementFrameTimeoutException) { refreshExpired = true; }
        finally
        {
            held.Dispose();
            var heldFor = context.Execution.Elapsed - started;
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
                    ? (int)Math.Clamp((current.Position.DistanceTo(target) - 4) / Math.Max(.06, previousMotion.PixelsPerMillisecond), 120, 500)
                    : 120;
            if (gentleCalibration)
                syncDuration = Math.Min(syncDuration, current.Position!.DistanceTo(target) <= Math.Max(16, session.ArrivalRadius + 6) ? 60 : 100);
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
            NavigationObservation? facing = null;
            using (var deadline = context.Execution.CreateDeadline(token))
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(2.6));
                try
                {
                    facing = await session.WaitAsync(o => o.Position is not null && o.FacingDegrees is not null,
                        "确认短步后的稳定朝向", deadline.Token, 3, 200, NavigationStability.Facing, minimapOnly: true,
                        observationOnly: true, observe: session.WalkingFacingReader);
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
    internal const int FlightFixGapMilliseconds = 1200;
    internal static double TravelLimit(bool flying, bool missedOnce) => missedOnce ? 1.22 : flying ? 1.0 : .77;

    // Allow an in-flight read to finish just past the normal fix deadline, before the cloud key expires.
    internal static double TravelReadTimeout(bool flying, double limit, double remaining) =>
        flying ? Math.Min(.8, remaining + (limit == TravelLimit(true, false) ? .05 : 0)) : Math.Min(.55, remaining);

    internal static bool CanBridgeFlightMiss(double remaining, double radius, double speed, double headingError) =>
        remaining > radius + Math.Max(0, speed) * 1.22 && !NeedsCourseCorrection(headingError, remaining, 12, radius);

    // On launch the first small displacement can be dominated by position jitter.
    // Accumulate it only while fresh fixes approach the target and the arrow agrees.
    internal static bool AccumulateFlightStart(double travelled, double elapsed, double arrowError,
        double distance, double previousDistance, double radius) =>
        travelled < 12 && elapsed < 1.05 && distance > 2 * radius && distance < previousDistance &&
        double.IsFinite(arrowError) && arrowError <= 12;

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
            && current.Frame.IsFreshForNavigation(now) && gap.TotalMilliseconds <= FlightFixGapMilliseconds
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
        Func<FrameSnapshot, CancellationToken, Task<NavigationObservation>>? flightReader, Action? beforeCapture,
        bool recoveringFlight = false)
    {
        // During a short obstacle maneuver use a single sample every 120 ms. Do not wait for a 450 ms cruise
        // window or batch several near-target fixes before checking whether a held key needs to change.
        var count = recoveringFlight || far ? 1 : 3;
        var interval = recoveringFlight ? 120 : far ? FarTravelMilliseconds : NearTravelMilliseconds;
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
            var timeout = TravelReadTimeout(flightReader is not null, ageLimit, remaining);
            beforeCapture?.Invoke();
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

    // A camera command is not a measured heading. Suppress only the part not yet visible on the arrow.
    internal sealed class CruiseSteering
    {
        private double _pending, _heading;
        private TimeSpan? _sent, _first;
        public double Compensate(double error, double heading, TimeSpan stamp)
        {
            if (_sent is not { } sent || stamp - sent >= TimeSpan.FromMilliseconds(350))
                _pending = 0;
            else
            {
                var moved = CameraSteering.Difference(heading, _heading);
                if (moved * _pending > 0) _pending -= Math.CopySign(Math.Min(Math.Abs(moved), Math.Abs(_pending)), moved);
            }
            _heading = heading;
            if (_pending * error <= 0) return _pending == 0 ? error : 0;
            return Math.CopySign(Math.Max(0, Math.Abs(error) - Math.Abs(_pending)), error);
        }
        public void Sent(double degrees, double heading, TimeSpan stamp)
        {
            _first ??= stamp;
            _sent = stamp;
            _heading = heading;
            _pending = Math.Clamp(_pending + degrees, -180, 180);
        }
        public bool Expired(TimeSpan stamp, double error)
        {
            if (Math.Abs(error) <= 12) _first = null;
            return _first is { } start && stamp - start > TimeSpan.FromSeconds(2);
        }
    }

    private async Task<(NavigationObservation, ForwardMotion)> TravelAsync(NavigationObservation current, MapPosition target,
        ForwardMotion motion, double? gain, MovementMode mode, ObstacleAttempts obstacle, CancellationToken token,
        FlightPath? flight, FlightTurnWindow? turnWindow = null)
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
        bool startingFlight = session.Flying;
        var steering = new CruiseSteering();
        var turnGuard = flight is null ? null : new CruiseTurnGuard();
        var turnReleased = false;
        var cruiseLeg = 0;
        var following = flight?.Peek();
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
        // Only a bound route may start a backpedal; independent callers retain ordinary jump recovery.
        var recovery = session.Flying && flightHeight is not null ? obstacleMemo : null;
        var phase = RecoveryPhase.Cruise;
        FlightSidePass? sidePass = null;
        double initialOffset = 0;
        int alignedFrames = 0;
        double previousYaw = double.NaN;
        bool correctedYaw = false;
        TimeSpan phaseUntil = default;
        TimeSpan? climbStarted = null;
        IDisposable? recoverySuspension = null;
        void EndClimb()
        {
            if (climbStarted is not { } started) return;
            flightHeight!.AddClimb(context.Execution.Elapsed - started);
            climbStarted = null;
        }
        TimeSpan? heldSince = null;
        bool normalRelease = false;
        IContinuousKeyHold? activeHold = null;
        TimeSpan? requestedAt = null, captureTime = null, matchTime = null;
        FrameSnapshot? sampled = null;
        NavigationObservation? measured = null;
        void BeginCapture()
        {
            requestedAt = Stopwatch.GetElapsedTime(0);
            captureTime = matchTime = null;
            sampled = null;
            measured = null;
        }
        double HeadingError(NavigationObservation fix) => fix.FacingDegrees is { } direction && fix.Position is { } pos
            ? Math.Abs(CameraSteering.Difference(CameraSteering.Bearing(pos, target), direction - 90))
            : double.PositiveInfinity;
        void ReportLoss(string reason)
        {
            if (!session.Flying || context.Diagnostic is null) return;
            var now = Stopwatch.GetElapsedTime(0);
            var basis = measured?.Position is { } fix && fix.SameMap(previous.Position!) ? measured : previous;
            static string Ms(TimeSpan? t) => t is { } d ? d.TotalMilliseconds.ToString("F0") : "-";
            var error = HeadingError(basis);
            context.Diagnostic($"飞行松键诊断 路线={session.RouteStep ?? "坐标导航"} " +
                $"上一帧龄ms={Ms(now - previous.Frame.SystemTimestamp)} 新帧龄ms={Ms(now - sampled?.SystemTimestamp)} " +
                $"有效间隔ms={Ms(measured?.Position is null ? null : measured.Frame.SystemTimestamp - previous.Frame.SystemTimestamp)} " +
                $"取帧ms={Ms(captureTime ?? (now - requestedAt))} 识别ms={Ms(matchTime)} " +
                $"速度={speed:F1} 剩余={basis.Position!.DistanceTo(target):F1} 朝向误差={(double.IsFinite(error) ? error.ToString("F1") : "-")} " +
                $"新坐标={measured?.Position is not null} 云保护松键={activeHold?.CloudWatchdogReleased == true} 原因={reason}");
        }
        try
        {
            var hold = await context.Input.BeginKeyHoldAsync(current.Frame, GameKey.Forward, moveToken);
            activeHold = hold;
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
                sampled = sample;
                captureTime = Stopwatch.GetElapsedTime(0) - requestedAt;
                if (sample.SameViewport(previous.Frame) && NavigationSession.Fresh(sample)
                    && NavigationSession.Age(previous.Frame).TotalMilliseconds <= FlightFixGapMilliseconds
                    && session.HasTravelHud(sample))
                    await RenewAsync(sample, ct);
                var started = Stopwatch.GetTimestamp();
                try { return measured = await session.MinimapReader(sample, ct); }
                finally { matchTime = Stopwatch.GetElapsedTime(started); }
            }
            var inputAt = Stopwatch.GetElapsedTime(0);
            if (turnWindow is not null)
            {
                try
                {
                    var fix = await ObserveFlightTurnAsync(context, session, current, target, turnWindow, hold, inputAt, speed, moveToken);
                    if (fix is null) throw new TravelFixLost(previous, speed, "飞行转向未获得有效定位");
                    current = checkpoint = previous = fix;
                }
                catch (MinimapUnavailableException ex)
                {
                    throw new TravelFixLost(previous, speed, ex.Message, releaseRadius: 90);
                }
                if (turnWindow.SettledHeading is { } heading) motion = motion with { Heading = heading };
                if (turnWindow.Follow)
                {
                    await RenewAsync(current.Frame, moveToken);
                    lastObservation = current.Frame;
                    progress = new(current.Frame.SystemTimestamp, current.Position!.DistanceTo(target), _measuredFlightSpeed);
                    context.Log("飞行转向完成，保持 W 继续直飞");
                }
            }
            if (session.Flying && (turnWindow is null || turnWindow.Follow)) hold.BeginFlightCruise();
            while (turnWindow is null || turnWindow.Follow)
            {
                var far = previous.Position!.DistanceTo(target) > Math.Max(30, speed * 1.6);
                // Long uninterrupted forward input can latch automatic flight in the client.
                // Break the hold before that happens. A fresh observation must authorize the next leg.
                if (session.Flying && phase == RecoveryPhase.Cruise && sidePass is null &&
                    heldSince is { } since && context.Execution.Elapsed - since >= TimeSpan.FromMilliseconds(1850) &&
                    !missedOnce && !previous.HasPendingPosition && previous.Frame.Id == lastObservation.Id)
                {
                    hold.Dispose();
                    activeHold = null;
                    heldSince = null;
                    var released = Stopwatch.GetElapsedTime(0);
                    await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(95), moveToken);
                    var next = await context.Frames.ReadForInputCheckAsync(released, moveToken);
                    if (next is null || next.Id <= previous.Frame.Id || next.SystemTimestamp <= released || !next.SameViewport(previous.Frame) ||
                        generation != context.Execution.Generation || !context.Execution.IsObservationCurrent(next) ||
                        !NavigationSession.Fresh(next) || !session.HasTravelHud(next) ||
                        NavigationSession.Age(previous.Frame).TotalMilliseconds > FlightFixGapMilliseconds)
                        throw new TravelFixLost(previous, speed, "飞行换段未获得新画面，已松开前进键");
                    moveToken.ThrowIfCancellationRequested();
                    hold = await context.Input.BeginKeyHoldAsync(next, GameKey.Forward, moveToken);
                    activeHold = hold;
                    heldSince = context.Execution.Elapsed;
                    inputAt = Stopwatch.GetElapsedTime(0);
                    renewed = next;
                    hold.BeginFlightCruise();
                    context.Diagnostic?.Invoke($"飞行换段：连续前进 {(heldSince.Value - since).TotalMilliseconds - (inputAt - released).TotalMilliseconds:F0}ms，松键 {(inputAt - released).TotalMilliseconds:F0}ms");
                }
                var ageLimit = TravelLimit(session.Flying, missedOnce);
                requestedAt = captureTime = matchTime = null;
                sampled = null;
                measured = null;
                try { (current, lastObservation) = await ReadTravelAsync(far, lastObservation, previous, inputAt, ageLimit, moveToken,
                    session.Flying ? ReadFlightAsync : null, session.Flying ? BeginCapture : null,
                    recoveringFlight: phase != RecoveryPhase.Cruise); }
                catch (NavigationException ex) { throw new TravelFixLost(previous, speed, ex.Message); }
                if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
                if (current.Position is null && phase == RecoveryPhase.Cruise && far && !missedOnce && NavigationSession.Fresh(current.Frame)
                    && current.Frame.SameViewport(previous.Frame) && !current.HasPendingPosition
                    && (!session.Flying || (current.Page is NavigationPage.Unknown or NavigationPage.World
                        && (current.DisplayedMapId is null || current.DisplayedMapId == previous.Position.MapId)
                        && NavigationSession.Age(previous.Frame).TotalSeconds < ageLimit
                        && CanBridgeFlightMiss(previous.Position.DistanceTo(target), session.ArrivalRadius, speed, HeadingError(previous))))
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
                var distance = current.Position.DistanceTo(target);
                var headingError = HeadingError(current);
                var now = current.Frame.SystemTimestamp;
                if (phase != RecoveryPhase.Cruise)
                {
                    // Re-evaluate the trajectory throughout the hold, rather than flying blind for the full five seconds.
                    if (current.Frame.Id != lastObservation.Id || !FreshFlightContinuation(previous, current, Stopwatch.GetElapsedTime(0))
                        || current.IsAnchorRelative || current.HasPendingPosition || !session.HasTravelHud(current.Frame)
                        || recovery?.Target != target)
                        throw new TravelFixLost(current, speed, "脱困期间未能连续确认当前坐标");
                    await RenewAsync(current.Frame, moveToken);
                    session.CheckMovementGeneration();
                    var near = NearFlightTarget(distance, session.ArrivalRadius, speed);
                    bool timedOut = context.Execution.Elapsed >= phaseUntil;
                    var bearing = CameraSteering.Bearing(current.Position, target);
                    if (sidePass is not null)
                    {
                        var offset = sidePass.Offset(current.Position);
                        var along = sidePass.Along(current.Position);
                        if (Math.Abs(offset) > sidePass.DesiredOffset + 36 || along < -105)
                            throw new TravelFixLost(current, speed, "侧向脱困偏离受阻点过远，松键重新定位");
                        if (phase == RecoveryPhase.Strafe)
                        {
                            if (current.FacingDegrees is null || !ConfirmedFlight(current.Frame))
                                throw new TravelFixLost(current, speed, "侧移时未确认朝向或飞行坐骑");
                            if (near || along >= sidePass.PassDistance)
                                throw new TravelFixLost(current, speed, "侧移时已接近目标或越过受阻点，松键复核");
                            if (!timedOut && sidePass.CanExtend(current.Position, initialOffset))
                            {
                                sidePass = sidePass with { Extended = true };
                                phaseUntil += TimeSpan.FromMilliseconds(1300);
                                context.Log($"飞行脱困：转向余量 {-along:F1}px，延长{sidePass.Side}侧移，总时限 3.6 秒，目标横移 {sidePass.DesiredOffset:F0}px");
                            }
                        }
                        else if (phase is RecoveryPhase.Realign or RecoveryPhase.Lift)
                        {
                            bearing = sidePass.Bearing(current.Position);
                            headingError = current.FacingDegrees is { } facingAngle
                                ? Math.Abs(CameraSteering.Difference(bearing, facingAngle - 90)) : double.PositiveInfinity;
                        }
                    }
                    // With S held the minimap arrow points backwards. Only frames captured after
                    // restoring W can authorize a lift. A missing or unstable heading never counts.
                    if (phase == RecoveryPhase.Realign)
                    {
                        var forwardTime = context.Execution.Elapsed - heldSince!.Value;
                        if (!near && (timedOut || forwardTime.TotalMilliseconds >= 900 && !(headingError <= 70)))
                            throw new TravelFixLost(current, speed, "后退后恢复前进，未及时确认朝向，已取消本次抬升");
                        var yaw = current.FacingDegrees is { } arrowDegrees
                            ? CameraSteering.Difference(bearing, arrowDegrees - 90)
                            : double.NaN;
                        // A turn may displace the mount sideways. Allow one small calibrated adjustment
                        // only after the reverse heading has cleared and the remaining error is stable.
                        if (!near && !correctedYaw && forwardTime.TotalMilliseconds >= (sidePass is null ? 740 : 500) &&
                            headingError >= (sidePass is null ? 18 : 12) && headingError <= 65 && Math.Abs(yaw - previousYaw) <= 12 &&
                            current.Frame.SystemTimestamp > inputAt && ConfirmedFlight(current.Frame))
                        {
                            var profile = session.FlightCalibration;
                            var scale = profile?.Gain ?? gain;
                            var dx = profile?.Plan(yaw, scale, false) ??
                                (scale is { } units ? CameraSteering.MouseDelta(yaw, units) : Math.Sign(yaw) * 128);
                            var turn = Math.Clamp(dx, -192, 192);
                            if (turn != 0)
                            {
                                await context.Input.MovePointerRelativeAsync(current.Frame, turn, 0, moveToken);
                                session.CheckMovementGeneration();
                                inputAt = Stopwatch.GetElapsedTime(0);
                                correctedYaw = true;
                                context.Log($"飞行脱困：恢复前进后修正朝向 {yaw:F1}°，鼠标 dx={turn}，重新复核");
                            }
                        }
                        previousYaw = yaw;
                        var settled = current.Frame.SystemTimestamp - inputAt >
                            (correctedYaw ? TimeSpan.FromMilliseconds(180) : TimeSpan.Zero);
                        if (sidePass is { Extended: true } && forwardTime.TotalMilliseconds < 500) settled = false;
                        alignedFrames = settled && headingError <= LiftHeadingLimit ? alignedFrames + 1 : 0;
                    }
                    bool transition = phase switch
                    {
                        RecoveryPhase.Backpedal => timedOut,
                        RecoveryPhase.Strafe => timedOut || sidePass!.Offset(current.Position) >= sidePass.DesiredOffset,
                        RecoveryPhase.Realign => near || alignedFrames >= 2,
                        RecoveryPhase.Lift => timedOut || near || !(headingError <= LiftHeadingLimit) ||
                            (sidePass is not null && sidePass.Along(current.Position) >= sidePass.PassDistance),
                        _ => false
                    };
                    if (transition)
                    {
                        if (!ConfirmedFlight(current.Frame))
                            throw new TravelFixLost(current, speed, "脱困按键切换前未确认飞行坐骑");
                        if (phase == RecoveryPhase.Backpedal && sidePass is not null && !near &&
                            sidePass.Offset(current.Position) < sidePass.DesiredOffset)
                        {
                            if (current.FacingDegrees is null)
                                throw new TravelFixLost(current, speed, "后退后未确认朝向，取消侧移");
                            await hold.SetFlightMotionAsync(current.Frame, sidePass.Motion, moveToken);
                            recovery.SideStarted(sidePass.Motion);
                            phase = RecoveryPhase.Strafe;
                            initialOffset = sidePass.Offset(current.Position);
                            phaseUntil = context.Execution.Elapsed + FlightSidePass.MaxDuration;
                            context.Log($"飞行脱困：向{sidePass.Side}侧移，起始横移 {initialOffset:F1}px，初始时限 {FlightSidePass.MaxDuration.TotalSeconds:F1} 秒");
                        }
                        else if (phase is RecoveryPhase.Backpedal or RecoveryPhase.Strafe)
                        {
                            if (distance <= session.ArrivalRadius)
                                throw new TravelFixLost(current, speed, "后退时进入目标范围，需松键复核位置");
                            if (phase == RecoveryPhase.Strafe)
                            {
                                var offset = sidePass!.Offset(current.Position);
                                var keepOffset = offset >= 18 && offset - initialOffset >= 8;
                                context.Log($"飞行脱困：{sidePass.Side}侧移结束，横移 {offset:F1}px，新增 {offset - initialOffset:F1}px，" +
                                    (keepOffset ? "保持侧向偏移" : "侧移不足，恢复原目标"));
                                if (!keepOffset) sidePass = null;
                            }
                            await hold.SetFlightMotionAsync(current.Frame, FlightMotion.Forward, moveToken);
                            phase = RecoveryPhase.Realign;
                            previousYaw = double.NaN;
                            correctedYaw = false;
                            alignedFrames = 0;
                            heldSince = context.Execution.Elapsed;
                            phaseUntil = heldSince.Value + RealignWindow;
                            context.Log(sidePass is null
                                ? "飞行脱困：后退完成，恢复 W，等待新帧确认朝向"
                                : "飞行脱困：恢复 W，等待新帧确认绕行朝向");
                        }
                        else if (phase == RecoveryPhase.Realign && !near)
                        {
                            await hold.SetFlightMotionAsync(current.Frame, FlightMotion.Climb, moveToken);
                            recovery.StartLift();
                            phase = RecoveryPhase.Lift;
                            climbStarted = context.Execution.Elapsed;
                            phaseUntil = climbStarted.Value + FlightObstacleMemo.Lift;
                            context.Log($"飞行脱困：恢复前进后朝向误差 {headingError:F1}°，保持 W 开始抬升约 {FlightObstacleMemo.Lift.TotalSeconds:0} 秒");
                        }
                        else
                        {
                            if (phase == RecoveryPhase.Lift)
                            {
                                await hold.SetFlightMotionAsync(current.Frame, FlightMotion.Forward, moveToken);
                                var duration = context.Execution.Elapsed - climbStarted!.Value;
                                EndClimb();
                                if (timedOut) recovery.CompleteLift();
                                context.Log($"飞行脱困：已结束抬升，本次 {duration.TotalSeconds:F2} 秒，累计上升 {flightHeight!.ClimbSeconds:F1} 秒");
                            }
                            else context.Log("飞行脱困：恢复前进后已接近目标，跳过抬升");
                            phase = RecoveryPhase.Cruise;
                            cruiseLeg++;
                            recoverySuspension?.Dispose();
                            recoverySuspension = null;
                        }
                        inputAt = Stopwatch.GetElapsedTime(0);
                        progress = new(now, distance, _measuredFlightSpeed);
                        checkpoint = current;
                        pendingFlightDirection = 0;
                        pendingTurn = null;
                    }
                    if (phase != RecoveryPhase.Cruise)
                    {
                        previous = current;
                        continue;
                    }
                }
                if (recovery?.Target == target && !current.IsAnchorRelative && !current.HasPendingPosition
                    && current.Frame.Id == lastObservation.Id && FreshFlightContinuation(previous, current, Stopwatch.GetElapsedTime(0))
                    && recovery.ConfirmEscape(current.Position))
                {
                    context.Log("飞行脱困：已确认离开受阻位置并朝目标净前进至少 25px");
                    if (flightHeight!.ShouldReset)
                        throw new FlightHeightResetRequested("飞行受阻后已确认脱离，累计上升达到 15 秒，需落地重置高度。");
                }
                if (sidePass is not null)
                {
                    context.Log($"飞行脱困：结束{sidePass.Side}绕，横移 {sidePass.Offset(current.Position):F1}px，前移 {sidePass.Along(current.Position):F1}px，重新定位后转回目标");
                    if (current.FacingDegrees is { } finalHeading)
                        motion = motion with { Heading = CameraSteering.Difference(finalHeading - 90, 0) };
                    break;
                }
                if (session.Flying && dt * 1000 > FlightFixGapMilliseconds)
                    throw new TravelFixLost(current, speed, "飞行连续定位帧间隔超过 1200 ms");
                if (NavigationSession.Age(previous.Frame).TotalSeconds > ageLimit)
                {
                    if (!session.Flying || !FreshFlightContinuation(previous, current, Stopwatch.GetElapsedTime(0))
                        || !session.HasTravelHud(current.Frame))
                        throw new TravelFixLost(current, speed, "前进定位观察超时");
                    if (NeedsCourseCorrection(headingError, distance, 12, session.ArrivalRadius)) break;
                }
                if (distance <= session.ArrivalRadius)
                {
                    if (following is null || flight is null || flight.Peek() is null || current.Frame.Id != lastObservation.Id ||
                        current.IsAnchorRelative || current.HasPendingPosition || !NavigationSession.Fresh(current.Frame) ||
                        current.FacingDegrees is null || !current.Position.SameMap(following) ||
                        current.Position.DistanceTo(following) <= session.ArrivalRadius) break;
                    await RenewAsync(current.Frame, moveToken);
                    session.CheckMovementGeneration();
                    flight.AdvanceTo(following);
                    cruiseLeg++;
                    context.Log($"连续飞行过点：距离 {distance:F1}，保持 W 前往下一点");
                    target = following;
                    following = flight.Peek();
                    distance = current.Position.DistanceTo(target);
                    headingError = HeadingError(current);
                    progress = new(now, distance, _measuredFlightSpeed);
                    pendingFlightDirection = 0;
                    startingFlight = false;
                }
                // A precise approach still coasts while the next minimap sample is being read.
                // Release up to one sample earlier. Arrival and dismount both use their original radii.
                if (session.Flying && following is null)
                {
                    var approachRadius = session.ArrivalRadius + (session.PreciseFlightLanding
                        ? Math.Clamp(speed * .16, 0, 5) : 0);
                    if (!NearFlightTarget(previous.Position!.DistanceTo(target), approachRadius, speed)
                        && NearFlightTarget(distance, approachRadius, speed)) break;
                }
                if (current.Frame.Id != lastObservation.Id)
                {
                    pendingFlightDirection = 0;
                    var fallbackHeading = current.FacingDegrees is not null ? headingError :
                        Math.Abs(CameraSteering.Difference(CameraSteering.Bearing(current.Position, target), motion.Heading));
                    if (NeedsCourseCorrection(fallbackHeading, distance, session.Flying ? 12 : 40, session.ArrivalRadius)) break;
                    await RenewAsync(lastObservation, moveToken);
                    previous = current;
                    continue;
                }
                var wasWatching = progress.WatchingSlowFlight;
                var blocked = session.Flying
                    ? progress.ObserveFlight(now, distance, recovery?.Target == target ? current.Position : null)
                    : progress.Observe(now, distance);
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
                    if (recovery?.Target == target)
                    {
                        if (current.IsAnchorRelative || current.HasPendingPosition || !ConfirmedFlight(current.Frame))
                            throw new TravelFixLost(current, speed, "飞行受阻时未确认坐标或坐骑状态");
                        recoverySuspension = session.SuspendAmbientInput is { } suspend ? await suspend(moveToken) : null;
                        await RenewAsync(current.Frame, moveToken);
                        session.CheckMovementGeneration();
                        var backpedal = recovery.Begin(current.Position);
                        sidePass = recovery.PlanSidePass(current.Position);
                        await hold.SetFlightMotionAsync(current.Frame, FlightMotion.Backward, moveToken);
                        phase = RecoveryPhase.Backpedal;
                        heldSince = null;
                        phaseUntil = context.Execution.Elapsed + backpedal;
                        context.Log($"飞行受阻：在 ({current.Position.X:F1}, {current.Position.Y:F1}) 松开 W 后退 {backpedal.TotalSeconds:0.#} 秒（第 {recovery.Attempts}/{FlightObstacleMemo.MaxAttempts} 次）");
                        inputAt = Stopwatch.GetElapsedTime(0);
                        checkpoint = previous = current;
                        pendingTurn = null;
                        continue;
                    }
                    var doubleJump = obstacle.NextIsDouble(current.Position, target);
                    await RenewAsync(current.Frame, moveToken);
                    try
                    {
                        await session.JumpAsync(hold, current.Frame, moveToken, doubleJump);
                        obstacle.Record(current.Position);
                        if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
                    }
                    catch (ObservationInvalidatedException) when (generation != context.Execution.Generation)
                    {
                        throw new TravelFixLost(current, speed, "越障期间已中断，需要重新定位", releaseRadius: JumpRadius);
                    }
                    context.Log($"朝目标前进持续受阻，在 ({current.Position.X:F1}, {current.Position.Y:F1}) 保持 W 进行{(doubleJump ? "二段跳" : "一段跳")}");
                    inputAt = Stopwatch.GetElapsedTime(0);
                    progress = new(now, distance, session.Flying ? _measuredFlightSpeed : null);
                    checkpoint = previous = current;
                    pendingTurn = null;
                    continue;
                }
                if (wasWatching) context.Log("飞行已恢复接近目标，继续前进");
                var travelled = checkpoint.Position!.DistanceTo(current.Position);
                var elapsed = (current.Frame.SystemTimestamp - checkpoint.Frame.SystemTimestamp).TotalSeconds;
                if (startingFlight && AccumulateFlightStart(travelled, elapsed, headingError, distance,
                    previous.Position!.DistanceTo(target), session.ArrivalRadius))
                {
                    await RenewAsync(current.Frame, moveToken);
                    context.Log($"飞行起步继续观察：已移动 {travelled:F2}px，箭头偏差 {headingError:F1}°，距目标 {distance:F1}px");
                    previous = current;
                    continue;
                }
                startingFlight = false;
                var newDisplacement = travelled >= 2.5 && elapsed >= .2;
                if (newDisplacement)
                {
                    speed = travelled / elapsed;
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
                var error = CameraSteering.Difference(CameraSteering.Bearing(current.Position, target), motion.Heading);
                if (flight is not null && !current.IsAnchorRelative && !current.HasPendingPosition &&
                    current.FacingDegrees is { } arrow && double.IsFinite(arrow))
                {
                    var heading = CameraSteering.Difference(arrow - 90, 0);
                    var raw = CameraSteering.Difference(CameraSteering.Bearing(current.Position, target), heading);
                    var adjusted = steering.Compensate(raw, heading, now);
                    var calibration = session.FlightCalibration;
                    var scale = calibration?.Gain ?? gain;
                    if (NavigationSession.Age(current.Frame).TotalMilliseconds > 400 ||
                        Math.Abs(raw) > 130 || steering.Expired(now, raw)) break;
                    // Stop the current hold without committing the waypoint or advancing the route.
                    if (turnGuard!.Observe(cruiseLeg, target, current.Position))
                    {
                        turnReleased = true;
                        context.Log($"连续飞行转向过多，松开 W 重新定位，目标 ({target.X:F1}, {target.Y:F1})，距目标 {distance:F1}px");
                        break;
                    }
                    if (NeedsCourseCorrection(adjusted, distance, 12, session.ArrivalRadius))
                    {
                        var dx = calibration?.Plan(adjusted, scale, false) ??
                            (scale is { } g ? CameraSteering.MouseDelta(adjusted, g) : Math.Sign(adjusted) * 160);
                        var packet = Math.Clamp(dx, -192, 192);
                        if (packet != 0)
                        {
                            await context.Input.MovePointerRelativeAsync(current.Frame, packet, 0, moveToken);
                            session.CheckMovementGeneration();
                            var degrees = packet * (scale ?? .125);
                            steering.Sent(degrees, heading, Stopwatch.GetElapsedTime(0));
                            turnGuard.Sent(degrees);
                            context.Log($"连续飞行纠偏：偏差 {raw:F1}°，补偿后 {adjusted:F1}°，鼠标 dx={packet}，距目标 {distance:F1}");
                            inputAt = Stopwatch.GetElapsedTime(0);
                        }
                    }
                    pendingFlightDirection = 0;
                }
                else if (session.Flying ? FlightTrackNeedsCorrection(error, headingError, distance, session.ArrivalRadius,
                    newDisplacement, ref pendingFlightDirection) : NeedsCourseCorrection(error, distance, 40, session.ArrivalRadius))
                {
                    if (session.Flying)
                        context.Log($"飞行直线纠偏：航向偏差 {error:F2}°，箭头偏差 {headingError:F1}°，位移 {travelled:F2}px，距目标 {distance:F1}px");
                    break;
                }
                if (!session.Flying && pendingTurn is null && current.FacingDegrees is { } facing && gain is { } response && NeedsCourseCorrection(error, distance, 5, session.ArrivalRadius) && current.Frame.SystemTimestamp - lastTurn >= TimeSpan.FromMilliseconds(400))
                {
                    var dx = Math.Clamp((int)Math.Round(Math.Clamp(error, -15, 15) / response * .5), -120, 120);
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
        catch (TravelFixLost ex) when (session.Flying)
        {
            ReportLoss(ex.Message);
            throw;
        }
        catch (MovementFrameTimeoutException) when (session.Flying)
        {
            ReportLoss("飞行取帧超时，移动键已释放");
            throw new TravelFixLost(previous, speed, "飞行取帧超时，移动键已释放");
        }
        catch (ObservationInvalidatedException)
        {
            ReportLoss("前进输入帧已失效");
            throw new TravelFixLost(previous, speed, "前进输入帧已失效");
        }
        finally
        {
            activeHold?.Dispose();
            EndClimb();
            recoverySuspension?.Dispose();
            if (session.Flying && heldSince is { } start)
            {
                var longHold = context.Execution.Elapsed - start >= TimeSpan.FromSeconds(3);
                if (normalRelease || longHold)
                {
                    var sent = false;
                    try { sent = await BrakeNearTargetAsync(context, session, current, target, generation, longHold, speed, token); }
                    finally
                    {
                        if (longHold && !sent && (token.IsCancellationRequested || generation != context.Execution.Generation))
                            context.Log("长按飞行途中中断，尚未确认坐骑停稳。若已取消，请切回游戏确认是否仍在自动飞行。");
                        _interruptedFlight = longHold && !sent && !token.IsCancellationRequested &&
                            generation != context.Execution.Generation
                            ? (current.Frame.WindowHandle, current.Frame.ProcessId, current.Frame.SystemTimestamp)
                            : null;
                    }
                }
            }
        }
        var releaseRadius = NavigationSession.TravelRecoveryRadius(current, speed);
        try { current = await LocateAsync("松开W后重新定位", token, 250); }
        catch (MinimapUnavailableException ex) { throw new TravelFixLost(current, speed, ex.Message, releaseRadius: releaseRadius); }
        if (turnReleased && flight is not null && current.Position is { } turnFix &&
            turnFix.SameMap(target) && !current.IsAnchorRelative && !current.HasPendingPosition)
        {
            session.CheckMovementGeneration();
            var remaining = turnFix.DistanceTo(target);
            var count = flight.RecordTurnRelease(target, remaining);
            context.Log($"转向保护后定位 ({turnFix.X:F1}, {turnFix.Y:F1})，距目标 {remaining:F1}px，同点连续保护 {count}/3");
            if (remaining > session.ArrivalRadius && count >= 3)
                throw new WallStuckException("连续飞行在当前点位反复绕行，三次重新定位后仍未明显接近目标，已停止路线。");
        }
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
    private int _slowWindows;
    private TimeSpan? _flightSlowSince;

    internal bool WatchingSlowFlight => _flightSlowSince.HasValue;

    private MapPosition? _flightAnchor;
    private TimeSpan _flightAnchorAt;
    internal bool ObserveFlight(TimeSpan now, double distance, MapPosition? position = null)
    {
        if (position is not null)
        {
            if (_flightAnchor is null || !_flightAnchor.SameMap(position) || _flightAnchor.DistanceTo(position) >= 6)
            {
                _flightAnchor = position;
                _flightAnchorAt = now;
            }
            else if (now - _flightAnchorAt >= TimeSpan.FromSeconds(2)) return true;
        }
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
            _slowWindows = 0;
            return false;
        }
        if (seconds >= 1)
        {
            _windowStart = now;
            _windowDistance = distance;
        }
        return (now - since).TotalSeconds >= (position is null ? 5 : 2);
    }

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
