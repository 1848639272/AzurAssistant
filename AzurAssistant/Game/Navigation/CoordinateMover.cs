using System.Diagnostics;
using AzurAssistant.Contracts;
using AzurAssistant.Features.Routes;

namespace AzurAssistant.Game.Navigation;

internal sealed class CruiseStopUnconfirmedException(string message) : NavigationException(message);
internal sealed class HomeTurnRecoveryException(string message) : NavigationException(message);

/// <summary>同一处连续 3 次后退+抬升仍在原地，判定卡墙。独立类型：必须直接停+记断点，
/// 不能被路线任务的通用恢复重试（stepRetries / daily retryCount）吞掉再重跑点位。</summary>
internal sealed class WallStuckException(string message) : NavigationException(message);

/// <summary>飞行卡墙后已离开受阻点（确认脱离）：把控制权交回上层（路线任务）下坐骑落地重置高度、重新起飞，
/// 再继续本次点位移动。不继承 NavigationException，避免被当作普通移动失败吞掉重试计数。</summary>
public sealed class FlightHeightResetRequested(string message, int step = -1, MapPosition? target = null)
    : Exception(message)
{
    /// <summary>本次成功脱离用的是飞行受阻序列的第几步（从 0 起）：上层据此做自动修正，下次到该点直接执行这一步。</summary>
    public int Step { get; } = step;
    /// <summary>本次移动的路线点位（自动修正的键）。</summary>
    public MapPosition? Target { get; } = target;
}

/// <summary>Point movement inside an already confirmed route. Only the caller owns normal world-page boundaries.</summary>
public sealed partial class CoordinateMover(TaskContext context, NavigationSession session, NavigationObservation? prepared = null,
    Func<FrameSnapshot, bool>? confirmOnFoot = null, bool gatherAtPoint = false,
    FlightHeightBudget? flightHeight = null, Action<MapPosition, int>? onFlightEscape = null)
{
    // Position and heading belong to this mover. A flight profile holds only the input scale.
    internal const double JumpRadius = 50;
    /// <summary>飞行受阻后离开受阻点这么远（画布 px）才允许判定脱离。</summary>
    internal const double EscapeConfirmPixels = 15;
    /// <summary>判定脱离还要求在目标方向相对受阻时有净前进（px）：后退 1.2 秒就已经离受阻点 60+px，
    /// 只看「离受阻点距离」会把刚退开当成已绕过（真机 18:23 后退即判脱离，随后又撞回同一堵墙）。</summary>
    internal const double EscapeProgressPixels = 25;
    internal const double ObstacleAdvanceMeters = 60;
    /// <summary>侧偏时过滤定位抖动的噪声门限（画布单位，只用于判断「这一拍有没有挪动」）。</summary>
    internal const double SideSampleNoise = 3;
    /// <summary>侧偏要沿侧偏方向离开受阻点这么远（米，用地图自身 MetersPerPixel 换算；不用画布 px，地图大小会变）。</summary>
    internal const double SideEscapeMeters = 100;
    /// <summary>侧偏长按单段时长（秒）：到点只是重新按下一段，绝不因为时间到就松手回头（真机 22:10：60 秒到点才 72.8 米 → 回头又撞原墙）。</summary>
    internal const double SideMaxSeconds = 60;
    /// <summary>侧偏途中坐标 3 秒没有新增前进就「加大侧偏角度」：朝侧偏方向再转 20° 后松开 A/D 重按继续（W 不断）；不后退、不回头。</summary>
    internal const double SideStallSeconds = 3;
    internal const double SideStallMeters = 1;
    /// <summary>每次卡住向侧偏方向多转的角度（度）与最多加几次（20°×4=80°，接近纯侧移）。</summary>
    internal const double SideWidenDegrees = 20;
    internal const int SideWidenMaxTurns = 4;
    /// <summary>单次鼠标转向包上限（与飞行转向分段一致）。</summary>
    internal const int SideWidenMaxPacket = 192;
    /// <summary>同一次侧偏里「加角度重按」最多连续次数，超过才报错（不回头、不换边）。</summary>
    internal const int SideMaxStalls = 8;
    /// <summary>轨迹判墙安全间距（米）：直线到目标的最近墙点距离小于它就算「直线会穿墙」，继续侧偏不回头。</summary>
    internal const double WallClearanceMeters = 12;
    /// <summary>侧偏兜底上限（米）：沿侧偏方向偏到这么远直线仍被墙点挡住，才按直线飞目标。</summary>
    internal const double SideFallbackMeters = 300;
    /// <summary>墙点去重距离（米）：同一堵墙上相距不到这么远的受阻点只记一个。</summary>
    internal const double WallDedupeMeters = 5;
    /// <summary>地图画布单位 → 米（各地图不同，是变量；未知地图退回新芽山谷比例）。</summary>
    internal static double MetersPerPixel(MapPosition position) => position.MapId switch
    {
        "101000" => 2500.0 / 8192,
        "200000" => 350.0 / 2048,
        _ => 2100.0 / 8192,
    };
    private static (double X, double Y) UnitVector(MapPosition from, MapPosition to)
    {
        var dx = to.X - from.X;
        var dy = to.Y - from.Y;
        var length = Math.Sqrt(dx * dx + dy * dy);
        return length < 0.001 ? (1, 0) : (dx / length, dy / length);
    }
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
    private bool _checkFlightDrift;
    /// <summary>当前移动的卡墙进度记忆（由 MoveAsync 传入，TravelAsync 受阻分支读写）。</summary>
    private FlightObstacleMemo? _obstacleMemo;
    private bool _allowFlightHeightReset;

    private void TrackObstacle(NavigationObservation observation, MapPosition target)
    {
        if (!session.Flying) return;
        if (NavigationSession.Fresh(observation.Frame) && context.Execution.IsObservationCurrent(observation.Frame)
            && _obstacleMemo?.ConfirmCruiseProgress(observation, target) is { } step)
        {
            context.Log($"巡航后续定位确认脱困，记忆第 {step+1} 步，继续累计有效前进里程");
            onFlightEscape?.Invoke(target,step);
        }
        if (flightHeight?.Observe(observation, target) != true || !_allowFlightHeightReset) return;
        if (observation.Position is { } fix && session.Altitude?.UnsafeLanding(fix) != true)
        {
            context.Log($"避障后小地图有效前进 {flightHeight.AdvanceMeters:F1} 米，落地重置高度");
            throw new FlightHeightResetRequested("避障后有效前进60米，落地重置高度");
        }
    }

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
            catch (NavigationWaitTimeoutException) when (_lastVerified?.Position is { } p && p.SameMap(target) && p.DistanceTo(target) <= session.ArrivalRadiusFor(target))
            {
                _mapArrival = await session.RecoverLocalAnchorAsync(_lastVerified.Position!, _lastVerified.Frame, 8, _lastVerifiedGeneration, token);
                if (_mapArrival.Position.DistanceTo(target) > session.ArrivalRadiusFor(target))
                    throw new NavigationException("结束移动时，大图未确认角色位于目标点。");
                return;
            }
        }
        var anchor = await session.RecoverLocalAnchorAsync(_mapArrival.Position, _mapArrival.World.Frame, 8, _mapArrival.Generation, token);
        if (anchor.Position.DistanceTo(target) > _mapTravel.ArrivalToleranceFor(target))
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
        Action<double>? verifiedMapDistance = null, int bendSide = 0, int preferredFlightStep = -1,
        FlightObstacleMemo? obstacleMemo = null, string? obstacleKey = null, bool allowFlightHeightReset = false) =>
        MoveRouteAsync(target, token, maximumDistance, verifiedMapDistance, null, bendSide, preferredFlightStep,
            obstacleMemo, obstacleKey, allowFlightHeightReset);

    internal sealed record FlightPath(Func<MapPosition?> Peek, Action<MapPosition> Advance);

    internal async Task<MapPosition> MoveRouteAsync(MapPosition target, CancellationToken token, double maximumDistance,
        Action<double>? verifiedMapDistance, FlightPath? path, int bendSide = 0, int preferredFlightStep = -1,
        FlightObstacleMemo? obstacleMemo = null, string? obstacleKey = null, bool allowFlightHeightReset = false)
    {
        _allowFlightHeightReset = allowFlightHeightReset;
        var prior = _gainGeneration < 0 ? _lastVerifiedGeneration : _gainGeneration;
        while (true)
        {
            await context.Execution.WaitAsync(token);
            var generation = context.Execution.Generation;
            session.MovementGeneration = generation;
            session.MovementTarget = target;
            try
            {
                var result = await MoveInGenerationAsync(target, token, maximumDistance, verifiedMapDistance, generation,
                    prior != generation, bendSide, preferredFlightStep, obstacleMemo, obstacleKey, path);
                await context.Execution.WaitAsync(token);
                session.CheckMovementGeneration();
                return result;
            }
            catch (Exception error) when (generation != context.Execution.Generation &&
                error is NavigationSession.MovementInterruptedException or ObservationInvalidatedException)
            {
                context.Input.ReleaseAll();
                if (path is not null && session.MovementTarget is { } active && active != target)
                {
                    target = active;
                    obstacleKey = null;
                    preferredFlightStep = -1;
                }
                prior = generation;
            }
            finally { session.MovementTarget = null; session.MovementGeneration = null; }
        }
    }

    /// <summary>守卫版时间差（to − from）：帧时间戳异常时 OverflowException 不再崩掉整条巡航（真机 2026-12-22 15:03 巡航启动 1 秒即崩 ×2），
    /// 记一次两个时间戳的实际值供下次定位根因，按「无间隔」处理（停滞看门狗不触发、测速样本被跳过、日志节流不满足）。</summary>
    private TimeSpan GuardedElapsed(TimeSpan from, TimeSpan to, string what)
    {
        try
        {
            var d = to - from;
            return d >= TimeSpan.Zero ? d : TimeSpan.Zero;
        }
        catch (OverflowException)
        {
            context.Log($"飞行巡航时间戳溢出已守卫（{what}）：from={from.TotalSeconds:F3}s to={to.TotalSeconds:F3}s，按无间隔处理");
            return TimeSpan.Zero;
        }
    }

    /// <summary>飞行自动巡航：长按 W 4 秒松开进入游戏自动巡航，随后只用鼠标转向逐个飞过 targets。
    /// 到达 ArrivalRadius 不刹车、不重新定位、不重按，直接切下一个目标（onPointStarted 回调逐点更新进度、不跳点）；
    /// 巡航停滞时先短时确认前进，仍受阻就直接执行后退和分段抬升，脱困后继续巡航。
    /// 退出（完成/异常/取消/暂停）时短按 W 取消自动巡航，避免角色继续自动向前飞。
    /// 暂停恢复/观察代际变化时与 MoveAsync 一样自动重试（从最近一个已开始的点位继续，不回头）；遇敌（RouteEncounter）照常上抛。</summary>
    public async Task<MapPosition> CruiseAsync(IReadOnlyList<MapPosition> targets, Action<int> onPointStarted,
        CancellationToken token, FlightObstacleMemo? obstacleMemo = null, Func<int, string>? obstacleKey = null)
    {
        if (targets.Count == 0) throw new ArgumentOutOfRangeException(nameof(targets));
        _allowFlightHeightReset = true;
        // started：最近一次已开始巡航的点位下标（回调时更新）；代际变化恢复后从当前点继续，不回头飞已过的点。
        var started = 0;
        var prior = _gainGeneration < 0 ? _lastVerifiedGeneration : _gainGeneration;
        obstacleMemo ??= new FlightObstacleMemo();
        var recoverWithMap = _departure is not null;
        var announce = true;
        TimeSpan? lastMap = null;
        while (true)
        {
            await context.Execution.WaitAsync(token);
            var generation = context.Execution.Generation;
            session.MovementGeneration = generation;
            session.MovementTarget = targets[Math.Clamp(started, 0, targets.Count - 1)];
            try
            {
                NavigationObservation? seed = null;
                if (recoverWithMap)
                {
                    // Give the minimap a chance to recover before opening M again.
                    if (lastMap is { } previous && context.Execution.Elapsed - previous < TimeSpan.FromSeconds(15))
                    {
                        var wait = TimeSpan.FromSeconds(15) - (context.Execution.Elapsed - previous);
                        try
                        {
                            seed = await session.WaitAsync(o => o.Page == NavigationPage.World && o.Position is { } p
                                && p.SameMap(targets[started]) && !o.IsAnchorRelative, "巡航等待小地图恢复", token,
                                Math.Max(.1, wait.TotalSeconds), 0, minimapOnly: true, requestFreshFrame: true);
                        }
                        catch (NavigationWaitTimeoutException) { }
                    }
                    if (seed is null)
                    {
                        seed = await RecoverCruiseTerrainAsync(targets[started], token);
                        lastMap = context.Execution.Elapsed;
                    }
                    var next = CruiseRejoinIndex(targets, started, seed.Position!);
                    announce |= next != started;
                    started = next;
                    recoverWithMap = false;
                }
                var result = await CruiseInGenerationAsync(targets, started, i => { started = i; announce = false; }, onPointStarted,
                    token, generation, resumed: prior != generation, obstacleMemo, obstacleKey, seed, announce);
                await context.Execution.WaitAsync(token);
                session.CheckMovementGeneration();
                return result;
            }
            catch (Exception error) when (generation != context.Execution.Generation &&
                error is NavigationSession.MovementInterruptedException or ObservationInvalidatedException)
            {
                context.Input.ReleaseAll();
                prior = generation;
            }
            catch (MinimapUnavailableException ex) when (!recoverWithMap)
            {
                context.Input.ReleaseAll();
                context.Log($"巡航暂时失锁，独立复核位置后接回前方路线：{ex.Message}");
                recoverWithMap = true;
            }
            catch (OverflowException error)
            {
                // 时间戳运算溢出的兜底降级：巡航启动即崩 ×2（真机 2026-12-22）不能再见——转恢复流程，点位重试/卡墙停接管。
                context.Input.ReleaseAll();
                throw new NavigationException("飞行巡航时间戳运算溢出，退出巡航交恢复流程：" + error.Message);
            }
            finally { session.MovementTarget = null; session.MovementGeneration = null; }
        }
    }

    private async Task<NavigationObservation> RecoverCruiseTerrainAsync(MapPosition target, CancellationToken token)
    {
        context.Input.ReleaseAll();
        await context.Execution.WaitAsync(token);
        var anchor = _departure;
        _departure = null;
        if (anchor is null || anchor.Generation != context.Execution.Generation
            || !NavigationSession.Fresh(anchor.World.Frame, 600) || !context.Execution.IsObservationCurrent(anchor.World.Frame))
            anchor = await session.RelocateAfterInterruptionAsync(target.MapId, token);
        if (!ConfirmedFlight(anchor.World.Frame))
            throw new NavigationException("巡航失锁后地区地图已定位，但未确认飞行坐骑，已停止移动。");
        if (!anchor.Position.SameMap(target)) throw new NavigationException("巡航复核地图与当前路线不一致。");
        _lastVerified = null;
        return anchor.World with { Position = anchor.Position, FacingDegrees = anchor.World.FacingDegrees ?? anchor.FacingDegrees };
    }

    // Project onto the local forward polyline, never onto a later lap at a crossing.
    internal static int CruiseRejoinIndex(IReadOnlyList<MapPosition> targets, int current, MapPosition fix)
        => CruiseRejoin.Nearest(targets,current,fix).Index;

    private async Task<MapPosition> CruiseInGenerationAsync(IReadOnlyList<MapPosition> targets, int startIndex,
        Action<int> onStarted, Action<int> onPointStarted, CancellationToken token, int generation, bool resumed,
        FlightObstacleMemo? obstacleMemo, Func<int, string>? obstacleKey, NavigationObservation? seed, bool announce)
    {
        if (resumed)
        {
            // 暂停恢复/观察代际变化后重新开始：清掉上一代的轨迹与定位锚点，重新取新鲜帧定位（保持当前点位继续巡航）。
            _lastVerified = null;
            session.RestartMovementTracking();
        }
        // 巡航不用 MoveInGenerationAsync 的 _departure/_mapArrival 锚点；残留旧锚点会让结束时的 ConfirmArrivalAsync 用过期大图帧复核。
        _departure = null;
        _mapArrival = null;
        _passedDuringRecovery = null;
        if (_gainGeneration != generation || _gainForMount != session.Mounted || _gainForFlight != session.Flying)
        {
            _turnGain = session.Flying ? session.FlightCalibration?.Gain : null;
            _measuredFlightSpeed = null;
        }
        _gainForMount = session.Mounted;
        _gainForFlight = session.Flying;
        _gainGeneration = generation;
        _obstacleMemo = obstacleMemo;
        var calibration = session.FlightCalibration;
        var cruising = false;
        var terrainLost = false;
        IContinuousKeyHold? hold = null;
        NavigationObservation? last = null;
        try
        {
            if (resumed || seed is not null) flightHeight?.BreakTrack();
            var orbit = new CruiseTurnGuard();
            var index = startIndex;
            var target = targets[startIndex];
            void StartPoint(int next, bool announce)
            {
                index = next;
                target = targets[next];
                session.MovementTarget = target;
                obstacleMemo?.Bind(obstacleKey?.Invoke(next) ?? $"{target.MapId}:{target.Floor}:{target.X:F1},{target.Y:F1}", target);
                if (!announce) return;
                onStarted(next);
                onPointStarted(next);
            }
            // 代际变化重试时当前点位的进度/日志/轨迹已写过一次，不重复写（只重设 MovementTarget）。
            StartPoint(startIndex, announce);
            if (seed is not null) context.Log($"已重新定位于 ({seed.Position!.X:F1}, {seed.Position.Y:F1})，接回前方巡航目标 ({target.X:F1}, {target.Y:F1})");
            // 起始/重按定位要拿新鲜帧（≤600 ms），BeginKeyHoldAsync 会校验帧龄；observationOnly 允许 2000 ms 旧帧，不能直接用。
            async Task<NavigationObservation> LocateFreshAsync(string step, CancellationToken ct) =>
                await session.LocateMinimapAsync(step, ct, 0, observationOnly: false, requestFreshFrame: true);
            var current = seed ?? await LocateFreshAsync("飞行巡航开始定位", token);
            last = current;
            if (current.Position is not { } start || current.Page != NavigationPage.World || !start.SameMap(target))
                throw new NavigationException("飞行巡航开始定位失败：未确认飞行位置。");
            var steeringControl = new CruiseSteering();
            var stallAnchor = start;
            var stallAt = current.Frame.SystemTimestamp;
            var checkingForward = false;
            var nextBypass = TimeSpan.Zero;
            var cruiseMemo = obstacleMemo ?? new FlightObstacleMemo();
            // 用可空而不是 TimeSpan.MinValue：stamp（秒表时间）− MinValue 会抛 OverflowException。
            TimeSpan? loggedAt = null;
            TimeSpan? steerLoggedAt = null;
            var steering = 0;
            // 开始蓄力：按住 W 4 秒（期间照常转向/过点），松开后游戏保持自动巡航。
            hold = await context.Input.BeginKeyHoldAsync(current.Frame, GameKey.Forward, token);
            hold.BeginFlightCruise();
            var holdStarted = Stopwatch.GetElapsedTime(0);
            context.Log($"飞行巡航：长按 W {FlightCruiseHoldSeconds:0.#} 秒后松开进入自动巡航");
            async Task<NavigationObservation> ReadCruiseAsync(NavigationObservation previous, CancellationToken ct)
            {
                var gap = false;
                var nextProbe = TimeSpan.Zero;
                var lastCorrection = TimeSpan.Zero;
                var course = index > 0 && targets[index - 1].SameMap(target)
                    ? CameraSteering.Bearing(targets[index - 1], target)
                    : CameraSteering.Bearing(previous.Position!, target);
                async Task<NavigationObservation> RenewAndRead(FrameSnapshot sample, CancellationToken inner)
                {
                    if (hold is not null && sample.SameViewport(previous.Frame) && NavigationSession.Fresh(sample))
                        await hold.RefreshAsync(sample, inner);
                    if (sample.SystemTimestamp >= nextProbe)
                    {
                        var observed = await session.MinimapReader(sample, inner);
                        if (NavigationSession.Fresh(sample) && observed.Page == NavigationPage.World
                            && observed.Position is not null && (!gap || !observed.IsAnchorRelative)) return observed;
                        if (!gap)
                        {
                            gap = true;
                            flightHeight?.BreakTrack();
                            session.Altitude?.Release();
                            context.Log("小地图暂时失锁，按箭头保持航向，等待坐标恢复");
                        }
                        nextProbe = Stopwatch.GetElapsedTime(0) + TimeSpan.FromMilliseconds(300);
                    }
                    return await session.FlightHudReader(sample, inner);
                }
                while (true)
                {
                    var observed = await session.WaitAsync(o => o.Page == NavigationPage.World && (o.Position is not null
                        || o.FacingDegrees is { } degrees && double.IsFinite(degrees)),
                        "飞行巡航定位和方向", ct, 2.0, 0, minimapOnly: true, observe: RenewAndRead);
                    if (observed.Position is { } recovered)
                    {
                        if (gap && recovered.SameMap(target))
                        {
                            var next = CruiseRejoinIndex(targets, index, recovered);
                            if (next != index) StartPoint(next, true);
                            context.Log($"小地图坐标已恢复，接回前方目标 ({target.X:F1}, {target.Y:F1})");
                            stallAnchor = recovered;
                            stallAt = observed.Frame.SystemTimestamp;
                            steeringControl.Reset();
                        }
                        return observed;
                    }
                    var stamp = observed.Frame.SystemTimestamp;
                    if (stamp - previous.Frame.SystemTimestamp >= TimeSpan.FromSeconds(6))
                        throw new MinimapUnavailableException("仅有方向已持续6秒，需要独立定位");
                    if (hold is not null && Stopwatch.GetElapsedTime(0) - holdStarted >= TimeSpan.FromSeconds(FlightCruiseHoldSeconds))
                    {
                        hold.Dispose();
                        hold = null;
                        cruising = true;
                    }
                    // Heading-only observations never count as positions or advance the waypoint.
                    var difference = CameraSteering.Difference(course, observed.FacingDegrees!.Value - 90);
                    if (Math.Abs(difference) > FlightCruiseSteerDeadband && stamp - lastCorrection >= TimeSpan.FromMilliseconds(350)
                        && NavigationSession.Fresh(observed.Frame, 350))
                    {
                        var dx = Math.Clamp(CameraSteering.MouseDelta(difference, _turnGain ?? .125), -96, 96);
                        if (dx != 0) await context.Input.MovePointerRelativeAsync(observed.Frame, dx, 0, ct);
                        lastCorrection = stamp;
                    }
                }
            }
            while (true)
            {
                token.ThrowIfCancellationRequested();
                await context.Execution.WaitAsync(token);
                if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
                if (current.Position is not { } fix || current.Page != NavigationPage.World || !fix.SameMap(target))
                    throw new NavigationException("飞行巡航期间位置或地图无效，已退出巡航。");
                if (hold is not null)
                {
                    // 续期在取帧回调里用刚抓到的同视口新帧完成（见 ReadCruiseAsync），这里不再拿手里的旧帧 RefreshAsync。
                    if (Stopwatch.GetElapsedTime(0) - holdStarted >= TimeSpan.FromSeconds(FlightCruiseHoldSeconds))
                    {
                        hold.Dispose();
                        hold = null;
                        cruising = true;
                        stallAnchor = fix;
                        stallAt = current.Frame.SystemTimestamp;
                        context.Log($"飞行巡航：已长按 W {FlightCruiseHoldSeconds:0.#} 秒并松开，进入自动巡航");
                    }
                }
                if (!ReferenceEquals(current, seed)) TrackObstacle(current, target);
                // 到点：不刹车、不重定位、不重新按 W，直接切下一个目标；最后一个点结束巡航。
                if (FlightCruiseReached(fix.DistanceTo(target), FlightCruiseArrivalRadius)
                    || !current.IsAnchorRelative && CruiseSteering.PassedStraight(targets, index, fix))
                {
                    _lastVerified = current;
                    _lastVerifiedGeneration = generation;
                    if (index == targets.Count - 1)
                    {
                        // 末点不刹车，松开巡航后会滑行一小段：按「飞行经过点位范围」确认（WorldForInputAsync 复核世界画面），
                        // 不再要求原地停稳 650ms（否则 ConfirmArrivalAsync 容易超时/滑出半径）。
                        _passedDuringRecovery = target;
                        last = current;
                        break;
                    }
                    StartPoint(index + 1, announce: true);
                }
                var stamp = current.Frame.SystemTimestamp;
                if (!fix.SameMap(stallAnchor) || fix.DistanceTo(stallAnchor) >= FlightCruiseStallPixels)
                {
                    stallAnchor = fix;
                    stallAt = stamp;
                    checkingForward = false;
                }
                if (!checkingForward && stamp >= nextBypass && session.Altitude is { } avoidance
                    && current is { IsAnchorRelative: false, HasPendingPosition: false, FacingDegrees: { } facingNow }
                    && NavigationSession.Fresh(current.Frame, 350) && ConfirmedFlight(current.Frame)
                    && avoidance.OverheadAhead(fix, target, facingNow) is { } obstruction)
                {
                    nextBypass = stamp + TimeSpan.FromMilliseconds(600);
                    var planned = FlightBypass.Choose(current, obstruction, target, 0, 1, avoidance.CanFlyLevel, true);
                    if (planned.HasValue)
                    {
                        avoidance.Release();
                        if (hold is null)
                        {
                            hold = await context.Input.BeginKeyHoldAsync(current.Frame, GameKey.Forward, token);
                            hold.BeginFlightCruise();
                            holdStarted = Stopwatch.GetElapsedTime(0);
                            cruising = false;
                        }
                        context.Log("前方悬空实体与当前高度相交，提前侧飞");
                        current = last = await FollowBypassAsync(hold, current, target, planned.Value, token);
                        nextBypass = current.Frame.SystemTimestamp + TimeSpan.FromSeconds(2);
                        stallAnchor = current.Position!;
                        stallAt = current.Frame.SystemTimestamp;
                        steeringControl.Reset();
                        continue;
                    }
                }
                var stalledFor = GuardedElapsed(stallAt, stamp, "位移停滞");
                if (checkingForward ? stalledFor >= TimeSpan.FromMilliseconds(650)
                    : FlightCruiseStalled(stalledFor, fix.DistanceTo(stallAnchor)))
                {
                    session.Altitude?.Release();
                    if (hold is null)
                    {
                        // A cancelled game cruise can resume on W alone. Recheck before backing up.
                        context.Log("巡航位移停滞，短按前进复核是否受阻");
                        if (!NavigationSession.Fresh(current.Frame))
                            current = await LocateFreshAsync("巡航受阻前定位", token);
                        hold = await context.Input.BeginKeyHoldAsync(current.Frame, GameKey.Forward, token);
                        hold.BeginFlightCruise();
                        holdStarted = Stopwatch.GetElapsedTime(0);
                        cruising = false;
                        checkingForward = true;
                        stallAnchor = current.Position!;
                        stallAt = current.Frame.SystemTimestamp;
                    }
                    else
                    {
                        checkingForward = false;
                        var escape = await EscapeDuringCruiseAsync(hold, current, target, cruiseMemo, token);
                        current = last = escape.Observation;
                        session.CheckMovementGeneration();
                        holdStarted = escape.ForwardStarted;
                        stallAnchor = current.Position!;
                        stallAt = current.Frame.SystemTimestamp;
                        steeringControl.Reset();
                        if (escape.Passed && index + 1 < targets.Count)
                        {
                            var next = Math.Max(index + 1, CruiseRejoinIndex(targets, index, stallAnchor));
                            StartPoint(next, true);
                        }
                        continue;
                    }
                }
                var distance = fix.DistanceTo(target);
                double? arrow = !current.IsAnchorRelative && current.FacingDegrees is { } facing && double.IsFinite(facing)
                    ? CameraSteering.Difference(facing - 90, 0) : null;
                if (calibration?.Gain is { } learned) _turnGain = learned;
                var stableFix = !current.IsAnchorRelative && !current.HasPendingPosition
                    && context.Execution.IsObservationCurrent(current.Frame) && NavigationSession.Fresh(current.Frame,350);
                if (stableFix)
                {
                    var passed = CruiseRejoin.PassedIndex(targets,index,fix);
                    if (passed > index)
                    {
                        StartPoint(passed,true);
                        steeringControl.Reset();
                        distance = fix.DistanceTo(target);
                        context.Log($"巡航已进入前方直线航段，改追 ({target.X:F1},{target.Y:F1})");
                    }
                    if (orbit.Observe(index,target,fix))
                    {
                        var hit = CruiseRejoin.Nearest(targets,index,fix);
                        if (hit.Index <= index || hit.Distance > FlightCruiseArrivalRadius || hit.Projection.DistanceTo(fix)+6 >= distance)
                            throw new NavigationException("巡航累计转向过大且没有有效进展，制动后重新定位并单点接近");
                        StartPoint(hit.Index,true);
                        steeringControl.Reset();
                        distance = fix.DistanceTo(target);
                        context.Log($"巡航停止绕点，接回已到达的前方航段 ({target.X:F1},{target.Y:F1})");
                    }
                }
                var packet = steeringControl.Plan(targets, index, fix, stamp, arrow,
                    session.CruiseSpeed?.Invoke() / MetersPerPixel(fix), _turnGain, out var error, out var aimDistance);
                if (!stableFix) packet = 0;
                if (packet != 0 && NavigationSession.Fresh(current.Frame, 400))
                {
                    await context.Input.MovePointerRelativeAsync(current.Frame, packet, 0, token);
                    if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
                    var now = Stopwatch.GetElapsedTime(0);
                    steeringControl.Sent(now, error);
                    orbit.Sent(steeringControl.CommandDegrees);
                    steering++;
                    if (steerLoggedAt is null || now - steerLoggedAt.Value >= TimeSpan.FromMilliseconds(350))
                    {
                        context.Log($"飞行巡航转向（第 {steering} 次）：偏差 {error:F1}°，鼠标 dx={packet}，距目标 {distance:F1}px，前瞻 {aimDistance:F1}px");
                        steerLoggedAt = now;
                    }
                    await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(40), token);
                }
                if (loggedAt is null || GuardedElapsed(loggedAt.Value, stamp, "定位日志节流") >= TimeSpan.FromSeconds(1))
                {
                    var phase = hold is not null ? "蓄力按住 W" : "自动巡航";
                    context.Log($"飞行巡航（{phase}）：({fix.X:F1}, {fix.Y:F1}) 距目标 {distance:F1}");
                    loggedAt = stamp;
                }
                // 取下一帧定位（经 session.WaitAsync：自带地形追踪、轨迹记录与现场标记识别；蓄力期间顺带给 W 续期）。
                if (session.Altitude is { } altitude)
                {
                    await altitude.UpdateAsync(current, hold, cruising, token);
                    if (altitude.SprintReady(stableFix && packet == 0 && arrow.HasValue && Math.Abs(error) <= 6
                        && aimDistance * MetersPerPixel(fix) >= 20 && index + 1 < targets.Count
                        && Math.Abs(CameraSteering.Difference(CameraSteering.Bearing(target, targets[index + 1]),
                            CameraSteering.Bearing(fix, target))) <= 12) && ConfirmedFlight(current.Frame))
                    {
                        using var gate = await session.SuspendAmbientAsync(token);
                        if (NavigationSession.Fresh(current.Frame, 350) && generation == context.Execution.Generation)
                        {
                            await context.Input.PressKeyAsync(current.Frame, GameKey.Sprint, token);
                            altitude.Sprint.Sent(context.Execution.Elapsed);
                            context.Log("平稳直线巡航：坐骑冲刺，冷却6秒");
                        }
                    }
                }
                try
                {
                    current = await ReadCruiseAsync(current, token);
                }
                catch (NavigationWaitTimeoutException ex)
                {
                    throw new MinimapUnavailableException("飞行巡航定位超时，退出巡航：" + ex.Message);
                }
                catch (MovementFrameTimeoutException) when (!token.IsCancellationRequested && generation == context.Execution.Generation)
                {
                    throw new MinimapUnavailableException("巡航定位帧超时，松开前进后复核位置并接回前方路线");
                }
                if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
                last = current;
            }
            return target;
        }
        catch (MinimapUnavailableException)
        {
            terrainLost = true;
            throw;
        }
        catch (NavigationSession.MovementInterruptedException)
        {
            throw new ObservationInvalidatedException();
        }
        finally
        {
            if (hold is not null)
            {
                try { hold.Dispose(); }
                catch (Exception cleanupError)
                {
                    if (terrainLost)
                    {
                        try { context.Input.ReleaseAll(); } catch { }
                        token.ThrowIfCancellationRequested();
                        throw new InputUnavailableException("地形失锁后未能松开巡航按键，已停止恢复：" + cleanupError.Message);
                    }
                }
                finally { hold = null; }
            }
            session.Altitude?.Release();
            if (cruising && !await CancelFlightCruiseAsync(last, token) && !token.IsCancellationRequested)
                throw new CruiseStopUnconfirmedException("未确认自动巡航已停止，已退出本段导航。");
            _obstacleMemo = null;
        }
    }

    /// <summary>退出巡航时短按 W 取消游戏的自动巡航（按住 4 秒后的自动前进不是按键状态，松键/ReleaseAll 停不下来）。
    /// 用最近一帧或在 900ms 内取同视口新帧；任务已取消/暂停时仍用独立超时尽量发出一次短按，失败只忽略。</summary>
    private async Task<bool> CancelFlightCruiseAsync(NavigationObservation? anchor, CancellationToken token)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(
                token.IsCancellationRequested ? CancellationToken.None : token);
            cts.CancelAfter(TimeSpan.FromMilliseconds(900));
            var frame = anchor?.Frame;
            // 留 250 ms 余量：HoldKeyAsync 走输入协调器，交互延迟最长约 100 ms 后后端还会再校验 600 ms 帧龄。
            if (frame is null || !NavigationSession.Fresh(frame, 250) || !context.Execution.IsObservationCurrent(frame))
            {
                try { frame = await context.Frames.ReadForInputCheckAsync(Stopwatch.GetElapsedTime(0), cts.Token); }
                catch (RouteEncounter) { throw; }
                catch { frame = anchor?.Frame; }
            }
            if (frame is null || !NavigationSession.Fresh(frame, 250) || !context.Execution.IsObservationCurrent(frame)
                || anchor is not null && !frame.SameViewport(anchor.Frame))
                return false;
            await context.Input.HoldKeyAsync(frame, GameKey.Forward, TimeSpan.FromMilliseconds(50), cts.Token);
            return true;
        }
        catch (RouteEncounter) when (!token.IsCancellationRequested) { throw; }
        catch { return false; }
    }

    private async Task<MapPosition> MoveInGenerationAsync(MapPosition target, CancellationToken token, double maximumDistance,
        Action<double>? verifiedMapDistance, int generation, bool resumed, int bendSide, int preferredFlightStep,
        FlightObstacleMemo? obstacleMemo, string? obstacleKey, FlightPath? path)
    {
        if (resumed)
        {
            _lastVerified = null;
            flightHeight?.BreakTrack();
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
        _obstacleMemo = obstacleMemo;
        obstacleMemo?.Bind(obstacleKey ?? $"{target.MapId}:{target.Floor}:{target.X:F1},{target.Y:F1}", target);
        // 卡墙进度跨重建恢复：同一点位上次已推进到第几步（含跨 RunPointAsync 重入）继续沿用，不回第 1 步抬升。
        // 卡墙判定已改由 TravelAsync 内的连续抬升计数（_liftAttempts）独立完成，这里只钳制后退时长步号的合法范围，
        // 不再按 startStep 判死/回退（避免干扰每次卡墙都有 3 次机会的语义）。
        var startStep = preferredFlightStep;
        if (obstacleMemo is { Step: >= 0 } memo) startStep = Math.Max(startStep, memo.Step);
        if (startStep < 0) startStep = 0;
        var obstacle = new ObstacleAttempts(bendSide, preferredFlightStep, startStep, obstacleMemo);
        if (obstacleMemo is not null) obstacle.Restore(obstacleMemo);
        _passedDuringRecovery = null;
        var previousAnchor = _mapArrival;
        _mapArrival = null;
        MapPosition? lastRecoveryFix = null;
        int lastRecoveryGeneration = -1;
        async Task<NavigationObservation?> Recover(MapPosition origin, FrameSnapshot frame, double radius, int referenceGeneration,
            bool forceStep = false, bool independentMapFix = false, LocalMapAnchor? confirmed = null)
        {
            flightHeight?.BreakTrack();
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
            flightHeight?.BreakTrack();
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
            obstacleMemo?.Bind($"{target.MapId}:{target.Floor}:{target.X:F1},{target.Y:F1}", target);
            obstacle.ResetFlightLift();
            obstacle.ClearFlightEscape();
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
                TrackObstacle(current, target);
                if (current.Position!.DistanceTo(target) <= session.ArrivalRadius)
                {
                    current = await LocateAsync("停止后确认点位", token, 350);
                    if (current.Position!.DistanceTo(target) <= session.ArrivalRadius)
                    {
                        _lastVerified = current;
                        _lastVerifiedGeneration = context.Execution.Generation;
                        obstacleMemo?.Clear();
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

    internal static bool ClearedCruiseObstacle(MapPosition blocked, MapPosition target, MapPosition fix, out bool passed)
    {
        passed = false;
        if (!blocked.SameMap(fix) || !blocked.SameMap(target)) return false;
        var initial = blocked.DistanceTo(target);
        if (initial <= FlightCruiseArrivalRadius) return false;
        var dx = (target.X - blocked.X) / initial;
        var dy = (target.Y - blocked.Y) / initial;
        var progress = (fix.X - blocked.X) * dx + (fix.Y - blocked.Y) * dy;
        var lateral = Math.Abs((fix.X - blocked.X) * dy - (fix.Y - blocked.Y) * dx);
        var distance = fix.DistanceTo(target);
        passed = progress >= initial && lateral <= FlightCruiseArrivalRadius;
        return passed || progress >= FlightCruiseStallPixels && distance <= FlightCruiseArrivalRadius
            || blocked.DistanceTo(fix) >= EscapeConfirmPixels && initial - distance >= EscapeProgressPixels;
    }

    private sealed class EndObstacleLift : Exception;

    internal async Task<(NavigationObservation Observation, TimeSpan ForwardStarted, bool Passed)> EscapeDuringCruiseAsync(
        IContinuousKeyHold forward, NavigationObservation blocked, MapPosition target, FlightObstacleMemo memo, CancellationToken token)
    {
        using var suspended = await session.SuspendAmbientAsync(token);
        var origin = blocked.Position!;
        memo.CancelPendingCruise();
        var attempts = new ObstacleAttempts(startStep: memo.Step, memo: memo);
        attempts.Restore(memo);
        attempts.NextIsDouble(origin, target, flying: true);
        var move = attempts.NextFlightManeuver();
        flightHeight?.BeginObstacle(blocked, target);
        memo.RecordWall(origin);
        context.Log($"巡航避障 {attempts.LiftAttempts + 1}/{ObstacleAttempts.FlightLiftAttempts}：({origin.X:F1}, {origin.Y:F1}) 后退 {move.Backpedal.TotalSeconds:0.#} 秒，复核左右和上方净空");
        var frame = blocked.Frame;
        if (!NavigationSession.Fresh(frame, 350)) frame = await NextFrameAsync(frame, token);
        await forward.BackpedalAsync(frame, move.Backpedal, NextFrameAsync, token);
        var started = Stopwatch.GetElapsedTime(0);
        var current = await LocateHeldAsync(forward, frame, "巡航后退后定位", token);
        TrackObstacle(current, target);
        var bypass = await TryBypassAsync(forward, current, origin, target, attempts, token);
        attempts.Record(origin);
        attempts.NoteLift();
        memo.RecordBlocked(origin, attempts.NextStep);
        var lift = TimeSpan.Zero;
        if (bypass is not null) current = bypass;
        else
        {
            var result = await LiftPastObstacleAsync(forward, current, origin, target, attempts.LiftAttempts, move.Lift, token);
            current = result.Observation;
            lift = result.Elapsed;
        }
        var fix = current.Position!;
        var cleared = ClearedCruiseObstacle(origin, target, fix, out var passed);
        if (lift > TimeSpan.Zero || bypass is not null && origin.DistanceTo(fix)>0)
        {
            memo.AwaitCruiseProgress(origin,attempts.LastStep,blocked.Frame.SystemTimestamp);
            if (memo.ConfirmCruiseProgress(current,target) is { } step)
            {
                onFlightEscape?.Invoke(target,step);
                context.Log($"巡航已脱困，成功步骤 {step+1}，抬升 {lift.TotalSeconds:0.##} 秒，继续累计有效前进里程");
            }
        }
        if (!cleared)
        {
            session.Altitude?.GuardObstacle(origin,target);
            context.Log("避障动作结束，保留当前步骤，等待前进定位确认脱困");
        }
        return (current, started, passed);
    }

    private async Task<NavigationObservation?> TryBypassAsync(IContinuousKeyHold forward, NavigationObservation at,
        MapPosition blocked, MapPosition target, ObstacleAttempts attempts, CancellationToken token)
    {
        var altitude = session.Altitude;
        if (at.Position is not { } fix || !session.Flying || !fix.SameMap(blocked)) return null;
        var ceiling = altitude?.ClimbBlocked(fix, 5) == true || altitude?.ClimbBlocked(blocked, 5) == true;
        var plan = FlightBypass.Choose(at, blocked, target, Math.Max(attempts.LiftAttempts,attempts.LastStep), attempts.PlannedSide,
            altitude?.EstimatedHeightMeters is null ? null : altitude.CanFlyLevel, ceiling);
        if (plan is not { } lane)
        {
            if (!ceiling) return null;
            context.Log("头顶有悬空结构且侧向通道不足，保持高度重新定位");
            return at;
        }
        return await FollowBypassAsync(forward, at, target, lane, token);
    }

    internal async Task<NavigationObservation> FollowBypassAsync(IContinuousKeyHold forward, NavigationObservation at,
        MapPosition target, FlightBypass lane, CancellationToken token)
    {
        using var suspended = await session.SuspendAmbientAsync(token);
        var altitude = session.Altitude;
        var blocked = lane.From;
        var current = at;
        var started = context.Execution.Elapsed;
        var generation = context.Execution.Generation;
        context.Log($"避障向{(lane.Side > 0 ? "右" : "左")}侧飞，计划横移 {lane.SideMeters:0.#} 米，按小地图复核");
        var stale = 0;
        for (var n = 0; n < 20 && context.Execution.Elapsed - started < TimeSpan.FromSeconds(6); n++)
        {
            token.ThrowIfCancellationRequested();
            session.CheckMovementGeneration();
            var frame = current.Frame;
            if (generation != context.Execution.Generation || !context.Execution.IsObservationCurrent(frame)
                || !NavigationSession.Fresh(frame) || !at.Frame.SameViewport(frame)) throw new ObservationInvalidatedException();
            if (MountHud.CanRead(frame) && !ConfirmedFlight(frame)) break;
            var before = lane.Progress(current.Position!);
            var lateral = before.Lateral < lane.SideMeters;
            if (!lateral && before.Forward >= lane.ForwardMeters) break;
            if (before.Lateral < -2 || before.Lateral > lane.SideMeters + 5) break;
            if (lateral)
                await forward.LongPressAsync(frame, lane.Key, TimeSpan.FromMilliseconds(320), NextFrameAsync, token);
            else
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(160), token);
            var next = await LocateHeldAsync(forward, frame, "侧飞后小地图复核", token);
            var seconds = (next.Frame.SystemTimestamp - frame.SystemTimestamp).TotalSeconds;
            if (generation != context.Execution.Generation || !at.Frame.SameViewport(next.Frame)) throw new ObservationInvalidatedException();
            if (next.Page != NavigationPage.World || next.IsAnchorRelative || next.HasPendingPosition
                || next.Position is not { } p || !p.SameMap(blocked) || seconds * 1000 > FlightFixGapMilliseconds
                || !FlightDisplacementPlausible(current.Position!.DistanceTo(p), seconds))
                throw new MinimapUnavailableException("侧飞定位不连续，结束本次动作");
            current = next;
            TrackObstacle(current, target);
            var after = lane.Progress(p);
            var gain = lateral ? after.Lateral - before.Lateral : after.Forward - before.Forward;
            stale = gain < .35 ? stale + 1 : 0;
            if (stale >= 3 || p.DistanceTo(target) <= session.ArrivalRadius ||
                altitude?.EstimatedHeightMeters is not null && !altitude.CanFlyLevel(p)) break;
        }
        var moved = lane.Progress(current.Position!);
        context.Log($"侧飞结束，实测横移 {moved.Lateral:0.#} 米、向前 {moved.Forward:0.#} 米，重新对准原航点");
        return current;
    }

    private async Task<(NavigationObservation Observation, TimeSpan Elapsed)> LiftPastObstacleAsync(
        IContinuousKeyHold hold, NavigationObservation current, MapPosition blocked, MapPosition target,
        int attempt, TimeSpan maximum, CancellationToken token)
    {
        var generation = context.Execution.Generation;
        var lifted = TimeSpan.Zero;
        while (lifted < maximum)
        {
            token.ThrowIfCancellationRequested();
            session.CheckMovementGeneration();
            if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
            if (current.Page != NavigationPage.World || current.HasPendingPosition || current.IsAnchorRelative
                || current.Position is not { } fix || !fix.SameMap(target) || !NavigationSession.Fresh(current.Frame, 350))
                throw new MinimapUnavailableException("避障抬升前未确认同图位置");
            if (fix.DistanceTo(target) <= session.ArrivalRadius || ClearedCruiseObstacle(blocked, target, fix, out _)) break;
            var altitude = session.Altitude;
            var remaining = altitude?.ObstacleLiftLimit(fix, blocked, target, attempt, maximum - lifted) ?? maximum - lifted;
            var continuous = altitude?.ContinuousObstacleLift == true;
            var slice = continuous ? remaining : TimeSpan.FromMilliseconds(Math.Min(450, remaining.TotalMilliseconds));
            if (slice <= TimeSpan.Zero || altitude?.ClimbBlocked(fix, slice.TotalSeconds) == true) break;
            var started = context.Execution.Elapsed;
            var lastProbe = started;
            var sampleAt = current;
            var stopLift = false;
            async Task<FrameSnapshot> RenewLift(FrameSnapshot previous, CancellationToken ct)
            {
                var frame = await NextFrameAsync(previous,ct);
                session.CheckMovementGeneration();
                if (!context.Execution.IsObservationCurrent(frame) || !NavigationSession.Fresh(frame,350))
                    throw new ObservationInvalidatedException();
                if (context.Execution.Elapsed-lastProbe < TimeSpan.FromMilliseconds(240)) return frame;
                lastProbe = context.Execution.Elapsed;
                var sample = await session.MinimapReader(frame,ct);
                var gap = frame.SystemTimestamp-sampleAt.Frame.SystemTimestamp;
                if (sample is not { Page:NavigationPage.World, IsAnchorRelative:false, HasPendingPosition:false, Position:{ } at }
                    || !at.SameMap(target) || gap.TotalMilliseconds > FlightFixGapMilliseconds
                    || !FlightDisplacementPlausible(sampleAt.Position!.DistanceTo(at),gap.TotalSeconds)
                    || !NavigationSession.Fresh(frame,400)) throw new EndObstacleLift();
                sampleAt = sample;
                if (at.DistanceTo(target) <= session.ArrivalRadius || ClearedCruiseObstacle(blocked,target,at,out _)
                    || altitude!.ClimbBlocked(at,(context.Execution.Elapsed-started).TotalSeconds+.55))
                    throw new EndObstacleLift();
                return frame;
            }
            try { await hold.LongPressAsync(current.Frame, GameKey.Jump, slice, continuous ? RenewLift : NextFrameAsync, token); }
            catch (EndObstacleLift) { stopLift = true; }
            current = sampleAt;
            fix = current.Position!;
            token.ThrowIfCancellationRequested();
            if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
            var elapsed = context.Execution.Elapsed - started;
            if (elapsed <= TimeSpan.Zero) throw new ObservationInvalidatedException();
            if (lifted == TimeSpan.Zero) flightHeight?.CompletedLift();
            lifted += elapsed;
            flightHeight?.AddClimb(elapsed);
            altitude?.ObstacleClimb(elapsed);
            var prior = current.Frame;
            current = await LocateHeldAsync(hold, prior, "抬升后复核净空和位置", token);
            session.CheckMovementGeneration();
            var gap = current.Frame.SystemTimestamp - prior.SystemTimestamp;
            if (current.Page != NavigationPage.World || current.IsAnchorRelative || current.HasPendingPosition
                || current.Position is not { } next || !next.SameMap(target) || !prior.SameViewport(current.Frame)
                || gap.TotalMilliseconds > FlightFixGapMilliseconds || !FlightDisplacementPlausible(fix.DistanceTo(next), gap.TotalSeconds))
                throw new MinimapUnavailableException("避障抬升后定位不连续，停止抬升");
            TrackObstacle(current, target);
            if (stopLift || continuous) break;
        }
        context.Log($"避障实按抬升 {lifted.TotalSeconds:0.##} 秒，受阻点距目标 {blocked.DistanceTo(target) * MetersPerPixel(blocked):0.#} 米");
        return (current, lifted);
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
            var flying = session.Flying;
            var doubleJump = obstacle.NextIsDouble(takeoff, target, flying);
            if (flying)
            {
                var lift = obstacle.NextLift();
                flightHeight?.BeginObstacle(approach, target);
                var bypass = await TryBypassAsync(forward, approach, takeoff, target, obstacle, token);
                obstacle.Record(takeoff);
                obstacle.NoteLift();
                _obstacleMemo?.RecordBlocked(takeoff, obstacle.NextStep);
                if (bypass is not null) return bypass;
                var result = await LiftPastObstacleAsync(forward, approach, takeoff, target, obstacle.LiftAttempts, lift, token);
                lastAirborne = result.Observation;
            }
            else
            {
                await session.JumpAsync(forward, approach.Frame, token, doubleJump);
                obstacle.Record(takeoff);
                _obstacleMemo?.RecordBlocked(takeoff, obstacle.NextStep);
                context.Log($"近点受阻，在 ({takeoff.X:F1}, {takeoff.Y:F1}) 保持 W 进行{(doubleJump ? "二段跳" : "一段跳")}");
            }
            var jumpGeneration = context.Execution.Generation;
            if (jumpGeneration != startingGeneration) throw new ObservationInvalidatedException();
            var until = context.Execution.Elapsed + TimeSpan.FromMilliseconds(850);
            while (context.Execution.Elapsed < until)
            {
                var moving = await session.WaitAsync(o => PlausibleJumpPosition(anchor, lastAirborne, o),
                    "越障行进定位", token, .6, 0, minimapOnly: true, requestFreshFrame: true);
                if (context.Execution.Generation != jumpGeneration) throw new ObservationInvalidatedException();
                lastAirborne = moving;
                TrackObstacle(moving, target);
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
            landed = fix.World with { Position = fix.Position, FacingDegrees = fix.FacingDegrees, IsAnchorRelative = true };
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

    /// <summary>长按补键（如飞行抬升）期间取一帧新的同视口画面，给输入层续期。</summary>
    private async Task<FrameSnapshot> NextFrameAsync(FrameSnapshot previous, CancellationToken token)
    {
        await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(60), token);
        var next = await context.Frames.ReadForInputCheckAsync(previous.SystemTimestamp, token);
        if (next is null || next.Id <= previous.Id || !previous.SameViewport(next)) throw new ObservationInvalidatedException();
        return next;
    }

    private Task<NavigationObservation> LocateAsync(string step, CancellationToken token, double stable = 0) =>
        session.LocateMinimapAsync(step, token, stable, observationOnly: true);

    /// <summary>保持 W 长按期间的定位：后台每 60ms 用同视口新帧给 hold 续期。
    /// 输入看门狗（本地非巡航 800ms / 飞行巡航 1000ms；云游戏 1100ms）收不到续期会松开 W 并把 hold 置为失效，
    /// 随后的抬升/侧偏入口抛 ObservationInvalidatedException，受阻动作被打断、整段走恢复（「前进输入帧已失效」）。
    /// 只用于受阻步内 W 仍按住的 4 处重新定位。</summary>
    private async Task<NavigationObservation> LocateHeldAsync(IContinuousKeyHold hold, FrameSnapshot anchor,
        string step, CancellationToken token, double stable = 0)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        Exception? renewFault = null;
        var renewer = Task.Run(async () =>
        {
            var previous = anchor;
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(60, cts.Token).ConfigureAwait(false);
                    var next = await context.Frames.ReadForInputCheckAsync(previous.SystemTimestamp, cts.Token).ConfigureAwait(false);
                    if (next is null || next.Id <= previous.Id || !previous.SameViewport(next)) throw new ObservationInvalidatedException();
                    await hold.RefreshAsync(next, cts.Token).ConfigureAwait(false);
                    previous = next;
                }
                catch (OperationCanceledException) { return; }
                catch (Exception error)
                {
                    renewFault = error;
                    cts.Cancel();
                    return;
                }
            }
        });
        try
        {
            return await session.LocateMinimapAsync(step, cts.Token, stable, observationOnly: true);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && renewFault is not null)
        {
            // 续期本身失败了（画面过期/视口变化/看门狗）：按续期的真实异常抛出，交上层走原有恢复路径。
            if (renewFault is NavigationException or InputUnavailableException or OperationCanceledException) throw renewFault;
            throw new InputUnavailableException(renewFault.Message);
        }
        finally
        {
            cts.Cancel();
            try { await renewer; } catch { }
        }
    }

    /// <summary>轨迹判墙：已记录墙点（卡墙/卡住时坐标不动的位置）到「from→to」直线段的最近距离（米）；没有墙点返回 +∞。</summary>
    private double WallDistanceMeters(MapPosition from, MapPosition to)
    {
        var walls = _obstacleMemo?.WallSnapshot();
        if (walls is null || walls.Length == 0 || !from.SameMap(to)) return double.PositiveInfinity;
        var mpp = MetersPerPixel(from);
        var dx = to.X - from.X;
        var dy = to.Y - from.Y;
        var lengthSq = dx * dx + dy * dy;
        if (lengthSq < 1e-6) return double.PositiveInfinity;
        var min = double.PositiveInfinity;
        foreach (var wall in walls)
        {
            if (!wall.SameMap(from)) continue;
            // 墙点本身就在目标旁边（≤ 安全间距）：它堵的是终点不是直线中段，靠侧偏清不掉，忽略。
            if (wall.DistanceTo(to) * mpp <= WallClearanceMeters) continue;
            var t = ((wall.X - from.X) * dx + (wall.Y - from.Y) * dy) / lengthSq;
            if (t < 0) t = 0; else if (t > 1) t = 1;
            var px = from.X + dx * t;
            var py = from.Y + dy * t;
            var distance = Math.Sqrt((wall.X - px) * (wall.X - px) + (wall.Y - py) * (wall.Y - py)) * mpp;
            if (distance < min) min = distance;
        }
        return min;
    }

    /// <summary>当前位置直飞目标是否不穿已知墙（最近墙点 ≥ 12 米）。</summary>
    private bool StraightLineClear(MapPosition from, MapPosition to) => WallDistanceMeters(from, to) >= WallClearanceMeters;

    /// <summary>侧向偏离（受阻步 / 落地重置高度后继续卡墙 / 轨迹判墙预检共用）：保持 W 按住 A/D 斜走。
    /// 结束条件 = 沿侧偏方向离开 ≥ 100 米，且「当前位置→目标」直线与所有已记录墙点的最近距离 ≥ 12 米（轨迹判墙：
    /// 卡墙/卡住的位置就是墙，直线还穿墙就继续往同一侧偏，绝不回头撞同一面墙）；
    /// 每段长按 60 秒只是续按，不因时间到就回头；途中坐标 3 秒不增长就记下墙点、加大侧偏角度（20°×4）重按继续（不后退、不回头）；
    /// 沿侧偏方向偏到 300 米仍清不掉直线才按兜底直线飞目标。结束后保持 W 直线飞向目标（转折点）。</summary>
    private async Task<NavigationObservation> SideEscapeAsync(NavigationObservation current, MapPosition target,
        IContinuousKeyHold hold, int side, CancellationToken moveToken)
    {
        var generation = context.Execution.Generation;
        var goal = target;
        var sideKey = side > 0 ? GameKey.Right : GameKey.Left;
        var sideName = side > 0 ? "D（右）" : "A（左）";
        var sideStart = current.Position!;
        var metersPerCanvas = MetersPerPixel(sideStart);
        var (ux, uy) = UnitVector(sideStart, goal);
        // 面朝目标的右手边（画布坐标 y 向下）：右 = (-uy, ux)，左 = (uy, -ux)。
        var sx = side > 0 ? -uy : uy;
        var sy = side > 0 ? ux : -ux;
        double LateralMeters(NavigationObservation at)
        {
            if (at.Position is not { } p || !p.SameMap(sideStart)) return 0;
            return ((p.X - sideStart.X) * sx + (p.Y - sideStart.Y) * sy) * metersPerCanvas;
        }
        context.Log($"受阻后侧向偏离：保持 W 按住 {sideName} 一直斜走，直到沿侧偏方向离开 ({sideStart.X:F1}, {sideStart.Y:F1}) 满 {SideEscapeMeters:0} 米、且直线到目标不再穿过已知墙点（最近墙点 ≥ {WallClearanceMeters:0} 米），再松开 {sideName} 直线飞向目标 ({goal.X:F1}, {goal.Y:F1})（不到条件不松手、不回头）");
        var stalls = 0;
        var widenTurns = 0;
        var lastStallMeters = double.NaN;
        var lineWarned = 0;
        while (true)
        {
            var escaped = false;
            var stalled = false;
            using var sideCts = CancellationTokenSource.CreateLinkedTokenSource(moveToken);
            var sideToken = sideCts.Token;
            var best = LateralMeters(current);
            var progressAt = Stopwatch.GetElapsedTime(0);
            var watcher = Task.Run(async () =>
            {
                while (!sideToken.IsCancellationRequested)
                {
                    try { await Task.Delay(320, sideToken); }
                    catch (OperationCanceledException) { return; }
                    try
                    {
                        using var locateCts = CancellationTokenSource.CreateLinkedTokenSource(sideToken);
                        locateCts.CancelAfter(TimeSpan.FromSeconds(2));
                        var at = await LocateAsync("受阻侧偏中检查位置", locateCts.Token);
                        if (generation != context.Execution.Generation || sideToken.IsCancellationRequested) return;
                        var lateral = LateralMeters(at);
                        if (lateral >= SideEscapeMeters)
                        {
                            // 轨迹判墙：100 米只是底线；直线到目标还穿过已记录的墙点就继续往同一侧偏，绝不回头撞同一面墙。
                            var lineClear = true;
                            var lineDistance = double.PositiveInfinity;
                            if (at.Position is { } here && here.SameMap(goal))
                            {
                                lineDistance = WallDistanceMeters(here, goal);
                                lineClear = lineDistance >= WallClearanceMeters;
                            }
                            if (lineClear || lateral >= SideFallbackMeters)
                            {
                                escaped = true;
                                sideCts.Cancel();
                                return;
                            }
                            if (Interlocked.Exchange(ref lineWarned, 1) == 0)
                                context.Log($"轨迹判墙：已沿侧偏方向离开 {lateral:0.#} 米，但直线到目标 ({goal.X:F1}, {goal.Y:F1}) 距已知墙点仅 {lineDistance:0.#} 米（需 ≥ {WallClearanceMeters:0} 米），不回头，继续往同一侧（{sideName}）侧偏到直线不穿墙");
                        }
                        var now = Stopwatch.GetElapsedTime(0);
                        if (lateral > best + SideStallMeters)
                        {
                            best = lateral;
                            progressAt = now;
                        }
                        else if (now - progressAt >= TimeSpan.FromSeconds(SideStallSeconds))
                        {
                            // 轨迹判墙：侧偏途中坐标不动的位置本身也是墙点，记下来供直线检查用。
                            if (at.Position is { } wallAt) _obstacleMemo?.RecordWall(wallAt);
                            stalled = true;
                            sideCts.Cancel();
                            return;
                        }
                    }
                    catch (OperationCanceledException) { if (sideToken.IsCancellationRequested) return; }
                    catch (Exception ex) when (ex is NavigationException or ObservationInvalidatedException) { }
                }
            });
            try
            {
                await hold.LongPressAsync(current.Frame, sideKey, TimeSpan.FromSeconds(SideMaxSeconds),
                    (previous, ct) => NextFrameAsync(previous, ct), sideToken);
            }
            catch (OperationCanceledException) when ((escaped || stalled) && !moveToken.IsCancellationRequested) { }
            finally
            {
                sideCts.Cancel();
                try { await watcher; } catch { }
            }
            if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
            current = await LocateHeldAsync(hold, current.Frame, "受阻侧偏后重新定位", moveToken);
            if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
            var movedMeters = LateralMeters(current);
            if (escaped) break;
            if (movedMeters >= SideEscapeMeters && current.Position is { } reached
                && (movedMeters >= SideFallbackMeters || StraightLineClear(reached, goal))) break;
            // 这一段长按只是到点（没到 100 米、或直线还穿墙、也没卡住）：重新按下一段继续往同一侧偏，绝不回头。
            if (!stalled) { stalls = 0; continue; }
            if (!double.IsNaN(lastStallMeters) && movedMeters > lastStallMeters + SideStallMeters * 2) stalls = 0;
            lastStallMeters = movedMeters;
            if (++stalls > SideMaxStalls)
                throw new NavigationException($"受阻侧偏往{sideName}连续 {SideMaxStalls} 次加角度仍只离开 {movedMeters:0.#} 米（未到 {SideEscapeMeters:0} 米），未回头，请在通行处补录点位。");
            if (widenTurns < SideWidenMaxTurns)
            {
                // 侧偏途中卡住 = 当前斜走角度不够绕开：加大侧偏角度（朝侧偏方向再转 20°），再继续往同一侧斜走（不后退、不回头）。
                widenTurns++;
                var widen = side * SideWidenDegrees;
                var gain = session.FlightCalibration?.Gain ?? _turnGain;
                var dx = gain is { } widenGain ? CameraSteering.MouseDelta(widen, widenGain) : (int)Math.Round(widen * 8);
                var packet = Math.Clamp(dx, -SideWidenMaxPacket, SideWidenMaxPacket);
                await context.Input.MovePointerRelativeAsync(current.Frame, packet, 0, moveToken);
                if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
                context.Log($"受阻侧偏途中坐标不动：({current.Position!.X:F1}, {current.Position.Y:F1}) 沿侧偏方向停在 {movedMeters:0.#} 米（未到 {SideEscapeMeters:0} 米），加大侧偏角度：朝{(side > 0 ? "右" : "左")}再转约 {SideWidenDegrees:0}°（鼠标 dx={packet}，累计第 {widenTurns} 次），松开 {sideName} 重按继续往同一侧偏（不后退、不回头）");
            }
            else
            {
                context.Log($"受阻侧偏途中坐标仍不动：({current.Position!.X:F1}, {current.Position.Y:F1}) 沿侧偏方向停在 {movedMeters:0.#} 米（侧偏角度已加满 {SideWidenMaxTurns} 次），松开 {sideName} 重按继续往同一侧偏（不后退、不回头）");
            }
        }
        var end = current.Position!;
        var moved = LateralMeters(current);
        var endClearance = WallDistanceMeters(end, goal);
        context.Log($"受阻侧偏结束：({end.X:F1}, {end.Y:F1})，已沿侧偏方向离开 {moved:0.#} 米，直线到目标最近墙点 {(double.IsInfinity(endClearance) ? "无" : $"{endClearance:0.#} 米")}，松开 {sideName}，保持 W 直线飞向目标 ({goal.X:F1}, {goal.Y:F1})");
        var remainingMeters = end.SameMap(goal) ? end.DistanceTo(goal) * metersPerCanvas : 0;
        context.Log($"受阻侧偏后位置 ({end.X:F1}, {end.Y:F1})，距目标 {remainingMeters:0.#} 米，继续朝目标飞");
        return current;
    }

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
        var checkDrift = session.Flying && _checkFlightDrift;
        NavigationObservation? start = null;
        var forwardSamples = 0;
        var drifting = false;
        var sawPosition = false;
        bool Located(NavigationObservation sample)
        {
            if (sample.Page != NavigationPage.World || sample.IsAnchorRelative || sample.HasPendingPosition ||
                sample.Position is not { } fix) return false;
            sawPosition = true;
            if (!fix.SameMap(target)) throw new NavigationException("恢复移动时地图、层级或坐标版本已变化，已停止。");
            return !session.Flying || ConfirmedFlight(sample.Frame);
        }
        bool StillFlying(NavigationObservation sample)
        {
            if (!Located(sample) || sample.FacingDegrees is not { } arrow)
            {
                start = null;
                forwardSamples = 0;
                return false;
            }
            if (start is null) { start = sample; return false; }
            var seconds = (sample.Frame.SystemTimestamp - start.Frame.SystemTimestamp).TotalSeconds;
            if (seconds < .12) return false;
            var distance = start.Position!.DistanceTo(sample.Position!);
            var bearing = CameraSteering.Bearing(start.Position, sample.Position!);
            start = sample;
            var forward = seconds <= .9 && distance >= 2.5 && FlightDisplacementPlausible(distance, seconds)
                && Math.Abs(CameraSteering.Difference(bearing, arrow - 90)) <= 25;
            forwardSamples = forward ? forwardSamples + 1 : 0;
            drifting = forwardSamples >= 2;
            return drifting;
        }
        NavigationObservation current;
        try
        {
            current = await session.WaitAsync(Located, "恢复移动后重新定位", token, 5, 350,
                NavigationStability.Position, minimapOnly: true, requestFreshFrame: true,
                acceptImmediately: checkDrift ? StillFlying : null);
        }
        catch (NavigationWaitTimeoutException error) when (!sawPosition && !checkDrift)
        {
            throw new MinimapUnavailableException(error.Message);
        }
        if (drifting)
        {
            // Only a new, same-map flight observation may authorize this one tap after input has resumed.
            if (!NavigationSession.Fresh(current.Frame)) throw new NavigationException("复核飞行时画面已过期，未发送移动输入。");
            await context.Input.HoldKeyAsync(current.Frame, GameKey.Forward, TimeSpan.FromMilliseconds(50), token);
            _checkFlightDrift = false;
            context.Log("恢复后确认飞行坐骑仍在前进，已短按 W 尝试取消自动飞行，重新确认位置");
            current = await session.WaitAsync(Located, "取消自动飞行后确认停稳", token, 5, 350,
                NavigationStability.Position, minimapOnly: true, requestFreshFrame: true);
        }
        _checkFlightDrift = false;
        return current;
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
        Func<FrameSnapshot, CancellationToken, Task<NavigationObservation>>? flightReader, Action? beforeCapture)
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
    internal sealed class ThroughFlightSteering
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
        TrackObstacle(current, target);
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
        var steering = new ThroughFlightSteering();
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
            using var hold = await context.Input.BeginKeyHoldAsync(current.Frame, GameKey.Forward, moveToken);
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
                    TrackObstacle(current, target);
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
            // 飞行受阻先复核定位，再依据通道净空选侧飞或抬升。
            while (turnWindow is null || turnWindow.Follow)
            {
                var far = previous.Position!.DistanceTo(target) > Math.Max(30, speed * 1.6);
                var ageLimit = TravelLimit(session.Flying, missedOnce);
                requestedAt = captureTime = matchTime = null;
                sampled = null;
                measured = null;
                try { (current, lastObservation) = await ReadTravelAsync(far, lastObservation, previous, inputAt, ageLimit, moveToken,
                    session.Flying ? ReadFlightAsync : null, session.Flying ? BeginCapture : null); }
                catch (NavigationException ex) { throw new TravelFixLost(previous, speed, ex.Message); }
                if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
                if (current.Position is null && far && !missedOnce && NavigationSession.Fresh(current.Frame)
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
                if (session.Flying && session.Altitude is { } altitude)
                    await altitude.UpdateAsync(current, hold, false, moveToken);
                LogTravelTurn(current);
                var dt = (current.Frame.SystemTimestamp - previous.Frame.SystemTimestamp).TotalSeconds;
                if (dt <= 0 || !current.Position.SameMap(previous.Position!) || (session.Flying
                    ? !FlightDisplacementPlausible(current.Position.DistanceTo(previous.Position!), dt)
                    : current.Position.DistanceTo(previous.Position!) > Math.Max(8, dt * 180)))
                    throw new TravelFixLost(previous, speed, "行进坐标与上一张定位帧不连续");
                var distance = current.Position.DistanceTo(target);
                TrackObstacle(current, target);
                var headingError = HeadingError(current);
                var now = current.Frame.SystemTimestamp;
                // （原「离开受阻点 + 朝目标净前进 → 判脱离 → 自动修正/重置高度」一段随卡墙流程简化删除。）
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
                    flight.Advance(following);
                    context.Log($"连续飞行过点：距离 {distance:F1}，保持 W 前往下一点");
                    target = following;
                    following = flight.Peek();
                    distance = current.Position.DistanceTo(target);
                    headingError = HeadingError(current);
                    progress = new(now, distance, _measuredFlightSpeed);
                    pendingFlightDirection = 0;
                    startingFlight = false;
                }
                if (session.Flying && following is null && !NearFlightTarget(previous.Position!.DistanceTo(target), session.ArrivalRadius, speed)
                    && NearFlightTarget(distance, session.ArrivalRadius, speed)) break;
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
                var blocked = session.Flying ? progress.ObserveFlight(now, distance, current.Position) : progress.Observe(now, distance);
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
                    var flying = session.Flying;
                    var blockedAt = current.Position;
                    if (flying)
                    {
                        // 重新定位后按左右和上方净空选路，重置高度仍独立看有效前进里程。
                        _obstacleMemo?.RecordWall(blockedAt);
                        var stuck = progress.FlightStuckInPlace
                            ? $"小地图坐标 {ForwardProgress.WallStuckSeconds:0} 秒内几乎没动"
                            : "接近速度偏低";
                        // 计数：换目标才重置、同一目标下只增不减；到 3 次仍未脱离 → 抛 NavigationException 停+记断点。
                        obstacle.NextIsDouble(blockedAt, target, flying: true);
                        var move = obstacle.NextFlightManeuver();
                        flightHeight?.BeginObstacle(current, target);
                        await RenewAsync(current.Frame, moveToken);
                        try
                        {
                            // 后退：松开 W、单独按 S（输入层结束后自动恢复 W）。
                            await hold.BackpedalAsync(current.Frame, move.Backpedal,
                                (previous, ct) => NextFrameAsync(previous, ct), moveToken);
                            // 后退后用新帧快速定位（stable=0，不进看门狗超时）。
                            current = await LocateAsync("受阻后退后重新定位", moveToken);
                            if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
                            await RenewAsync(current.Frame, moveToken);
                            var bypass = await TryBypassAsync(hold, current, blockedAt, target, obstacle, moveToken);
                            if (bypass is null)
                            {
                                var lift = await LiftPastObstacleAsync(hold, current, blockedAt, target,
                                    obstacle.LiftAttempts + 1, move.Lift, moveToken);
                                current = lift.Observation;
                            }
                            else current = bypass;
                            obstacle.Record(blockedAt);
                            obstacle.NoteLift();
                            _obstacleMemo?.RecordBlocked(blockedAt, obstacle.NextStep);
                            if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
                            context.Log($"朝目标前进受阻（{stuck}）：({blockedAt.X:F1}, {blockedAt.Y:F1}) 后退 {move.Backpedal.TotalSeconds:0.#} 秒，{(bypass is null ? "抬升" : "检查侧向通道")}（第 {obstacle.LiftAttempts}/{ObstacleAttempts.FlightLiftAttempts} 次），接回原目标");
                        }
                        catch (ObservationInvalidatedException) when (generation != context.Execution.Generation)
                        {
                            throw new TravelFixLost(current, speed, "后退抬升期间已中断，需要重新定位", releaseRadius: JumpRadius);
                        }
                        // 抬升后重新定位再继续，避免拿过期帧下一拍就判「前进定位帧已过期」松 W。
                        current = await LocateAsync("受阻抬升后重新定位", moveToken);
                        if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
                        TrackObstacle(current, target);
                        // 标记脱离起点：流程 B（落地重置高度）在确认离开受阻点+朝目标净前进后判定。
                        obstacle.MarkFlightEscape(blockedAt);
                        _obstacleMemo?.RecordEscape(blockedAt, blockedAt.DistanceTo(target));
                        inputAt = Stopwatch.GetElapsedTime(0);
                        progress = new(current.Frame.SystemTimestamp, current.Position!.DistanceTo(target), _measuredFlightSpeed);
                        checkpoint = previous = current;
                        pendingTurn = null;
                        continue;
                    }
                    var doubleJump = obstacle.NextIsDouble(current.Position, target, flying: false);
                    await RenewAsync(current.Frame, moveToken);
                    try
                    {
                        await session.JumpAsync(hold, current.Frame, moveToken, doubleJump);
                        obstacle.Record(blockedAt);
                        if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
                        context.Log($"朝目标前进持续受阻，在 ({blockedAt.X:F1}, {blockedAt.Y:F1}) 保持 W 进行{(doubleJump ? "二段跳" : "一段跳")}");
                    }
                    catch (ObservationInvalidatedException) when (generation != context.Execution.Generation)
                    {
                        throw new TravelFixLost(current, speed, "越障期间已中断，需要重新定位", releaseRadius: JumpRadius);
                    }
                    // 步行跳跃期间只给按键续了期，手里的定位帧已经过期：先重新定位再继续，
                    // 否则下一拍立刻判「上一张前进定位帧已过期」→ 松开 W → 大图复核空转 10 秒（真机每次抬升后都这样）。
                    try { current = await LocateHeldAsync(hold, current.Frame, "受阻处理后重新定位", moveToken, 120); }
                    catch (MinimapUnavailableException ex) { throw new TravelFixLost(current, speed, ex.Message); }
                    if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
                    inputAt = Stopwatch.GetElapsedTime(0);
                    progress = new(current.Frame.SystemTimestamp, current.Position!.DistanceTo(target), session.Flying ? _measuredFlightSpeed : null);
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
                // 脱困只负责清理本次重试及记录成功步骤，落地里程独立跨点保存。
                if (session.Flying && obstacle.EscapeFrom is { } escaped && obstacle.EscapeDistance is { } escapeDistance
                    && current.Position is { } nowPos && nowPos.SameMap(escaped))
                {
                    var fromBlocked = nowPos.DistanceTo(escaped);
                    var netGain = escapeDistance - nowPos.DistanceTo(target);
                    if (fromBlocked >= EscapeConfirmPixels && netGain >= EscapeProgressPixels)
                    {
                        // 本次卡墙事件结束：连续抬升计数清零，下次再受阻重新有 3 次机会（不累加历史）。
                        var step = obstacle.LastStep;
                        obstacle.ResetFlightLift();
                        obstacle.ClearFlightEscape();
                        _obstacleMemo?.ClearEscape();
                        _obstacleMemo?.ResetStep(0);
                        // 自动修正：脱离成功就用这一步替换掉之前的失败步骤，下次到该点直接从这里开始。
                        onFlightEscape?.Invoke(target, step);
                        context.Log($"已确认脱离卡墙：({escaped.X:F1}, {escaped.Y:F1}) → 离受阻点 {fromBlocked:0.#}px、朝目标净前进 {netGain:0.#}px（成功步骤 {step + 1}），继续前进 {ObstacleAdvanceMeters:0} 米后落地重置高度");
                    }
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
                    if (NeedsCourseCorrection(adjusted, distance, 12, session.ArrivalRadius))
                    {
                        var dx = calibration?.Plan(adjusted, scale, false) ??
                            (scale is { } g ? CameraSteering.MouseDelta(adjusted, g) : Math.Sign(adjusted) * 160);
                        var packet = Math.Clamp(dx, -192, 192);
                        if (packet != 0)
                        {
                            await context.Input.MovePointerRelativeAsync(current.Frame, packet, 0, moveToken);
                            session.CheckMovementGeneration();
                            steering.Sent(packet * (scale ?? .125), heading, Stopwatch.GetElapsedTime(0));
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
            if (session.Flying && heldSince is { } start)
            {
                var longHold = context.Execution.Elapsed - start >= TimeSpan.FromSeconds(3);
                if (normalRelease || longHold)
                {
                    var sent = false;
                    try { sent = await BrakeNearTargetAsync(context, session, current, target, generation, longHold, speed, token); }
                    finally { _checkFlightDrift = longHold && !sent && generation != context.Execution.Generation; }
                }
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
