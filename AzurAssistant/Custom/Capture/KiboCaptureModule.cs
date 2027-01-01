using AzurAssistant.Contracts;
using AzurAssistant.Features.WorldMap;
using AzurAssistant.Game.Navigation;
using static AzurAssistant.Features.Routes.KiboDetour;

namespace AzurAssistant.Features.Routes;

// 每次捕获独立持有导航、飞行估计和追踪位移。只有调用者更新任务进度。
internal sealed partial class KiboCaptureModule
{
    internal sealed class ReturnLeg(RouteDefinition route, int index)
    {
        internal bool AllowCaptureNearBoss { get; init; }
        internal RouteAction? ActiveMount { get; init; }
        internal Action? DisableCapture { get; init; }
        internal RouteDefinition Route { get; } = route;
        internal int Index { get; set; } = index;
        internal MapPosition? Position { get; set; }
        internal bool InFlight { get; set; }
        internal CruiseAltitude.AirborneFix? Height { get; set; }
        internal FrameSnapshot? FlightFrame { get; set; }
    }

    private bool _allowCaptureNearBoss;
    private readonly TaskContext context;
    private readonly MapPosition origin, target;
    private readonly bool flying, atNameplate;
    private readonly NavigationSession session;
    private readonly CaptureRouteMount mount;
    private readonly KiboTravel travel;
    private readonly KiboTravel.AirLeg air;
    private readonly Action<FrameSnapshot?> save;
    private double chaseTravel;

    private KiboCaptureModule(TaskContext context, INavigationRecognizer recognizer, MapPosition origin,
        MapPosition target, bool flying, bool atNameplate, CruiseAltitude.AirborneFix? departureHeight,
        Action<FrameSnapshot?> save, RouteAction? routeMount)
    {
        this.context = context;
        this.origin = origin;
        this.target = target;
        this.flying = flying;
        this.atNameplate = atNameplate;
        this.save = save;
        session = new NavigationSession(context, recognizer) { PreciseFlightLanding = true, RecoveryMapId = origin.MapId };
        mount = new CaptureRouteMount(context, session, () => routeMount);
        travel = KiboTravel.For(context);
        air = new KiboTravel.AirLeg(departureHeight) { Target = target };
    }

    internal static async Task<bool> RunAsync(TaskContext context, INavigationRecognizer recognizer,
        MapPosition origin, MapPosition target, bool flying, CancellationToken token,
        CruiseAltitude.AirborneFix? departureHeight = null, CaptureRouteMarkers? markers = null,
        CaptureRouteMarkerFound? found = null, string? logDirectory = null, ReturnLeg? rejoin = null, bool atNameplate = false)
    {
        token.ThrowIfCancellationRequested();
        if (atNameplate && !KiboCapture.Near(origin, target))
            throw new NavigationException("近景捕捉前定位发生变化，保持停火");
        if (atNameplate ? flying : !Valid(origin, target)) return false;
        if (markers is not null) await markers.PendingMatches.WaitAsync(token);
        token.ThrowIfCancellationRequested();
        var markerId = found?.CatchMarkerId(target);
        // 近景原地按 G，结算仍关联实际刷新点。确认时立即保存，不等待关闭界面或返航。
        var recorded = false;
        var detected = found?.Detected.SystemTimestamp ?? System.Diagnostics.Stopwatch.GetElapsedTime(0);
        void Timing(string stage)
        {
            var seconds=(System.Diagnostics.Stopwatch.GetElapsedTime(0)-detected).TotalSeconds;
            context.Log($"捕捉计时 发现至{stage} {seconds:F3} 秒，目标 5 秒");
        }
        void Save(FrameSnapshot? frame)
        {
            if (recorded) return;
            if (rejoin is not null) Timing("确认结算");
            CaptureRouteMarkers.SaveCapture(target, markerId, context.Log, settlement: frame, logDirectory: logDirectory);
            recorded = true;
        }
        var trip = new KiboCaptureModule(context, recognizer, origin, target, flying, atNameplate, departureHeight, Save, rejoin?.ActiveMount)
        { _departureFrame = rejoin is not null ? found?.World.Frame : null, _timing = Timing, _allowCaptureNearBoss = rejoin?.AllowCaptureNearBoss == true };
        context.Log($"星结暂离 {origin.MapId} ({origin.X:F1},{origin.Y:F1})，" +
            (atNameplate ? "近景名牌，原地追踪" :
            $"目标 ({target.X:F1},{target.Y:F1})，水平距离 {Meters(origin,target):F1} 米，方向 {Bearing(origin,target):F0}°"));
        if (rejoin is null) return await RoundTripAsync(context, trip.CaptureAsync, null, token);
        if (trip._departureFrame is null) throw new NavigationException("缺少离航画面");
        var outcome = await RouteCaptureFlow.RunAsync(context, trip.CaptureAsync, () => recorded,
            trip.ConfirmWorldAsync, ct => trip.ReturnAsync(rejoin, ct), token, trip.ReacquireAsync, () => trip._entered, rejoin.DisableCapture);
        context.Log($"捕捉分支已接回路线，结果 {outcome}");
        return true; // The route caller consumes the rejoin result, not a capture count.
    }

    private async Task ConfirmWorldAsync(CancellationToken token)
    {
        await session.WaitAsync(o => o.Page == NavigationPage.World && NavigationSession.Fresh(o.Frame)
            && KiboCapture.ReturnedHud(o.Frame,session.HasTravelHud(o.Frame),false),
            "退出捕捉后等待大世界，若仍在结算请关闭界面", token, 4, 300, NavigationStability.Page,
            observationOnly:true, requestFreshFrame:true, observe:session.WorldPageReader);
    }

    internal static NavigationObservation AcceptMapPose(LocalMapAnchor anchor, MapPosition target, int generation)
    {
        var pose = anchor.ConfirmWorldPose(target, generation);
        KiboTravel.Fix(pose,target);
        return pose;
    }

    private async Task<NavigationObservation> CaptureMapPoseAsync(FrameSnapshot reference,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        context.Input.ReleaseAll();
        var anchor=await session.LocateOnLocalMapAsync(origin.MapId,reference,token,confirmCurrentPage:true);
        token.ThrowIfCancellationRequested();
        var pose=AcceptMapPose(anchor,target,context.Execution.Generation);
        if(!context.Execution.IsObservationCurrent(pose.Frame) || !MountHud.CanRead(pose.Frame) || !session.HasTravelHud(pose.Frame))
            throw new ObservationInvalidatedException();
        session.SetMount(mount.Riding(pose.Frame),mount.Flying(pose.Frame));
        context.Log($"捕捉已接收地区地图定位 ({anchor.Position.X:F1},{anchor.Position.Y:F1})，距目标 {Meters(anchor.Position,target):F1} 米，飞行={session.Flying}");
        return pose;
    }

    private async Task<NavigationObservation> LocateAsync(CancellationToken ct)
    {
        if (_departureFrame is not null) return await ObservePositionAsync(ct);
        var at = await session.PrepareRouteAsync(ct, origin.MapId);
        KiboTravel.Fix(at, origin);
        session.SetMount(mount.Riding(at.Frame), mount.Flying(at.Frame));
        return at;
    }

    internal static bool DepartureStopped(MapPosition origin, MapPosition prior, MapPosition here, TimeSpan interval) =>
        origin.SameMap(prior) && origin.SameMap(here) && interval.TotalMilliseconds is >= 300 and <= 900
        && Meters(prior,here) <= 1.2 && Meters(origin,here) <= 25;

    internal static bool PassedTarget(MapPosition start, MapPosition goal, MapPosition here) =>
        start.SameMap(goal) && here.SameMap(goal) &&
        (goal.X-start.X)*(here.X-goal.X)+(goal.Y-start.Y)*(here.Y-goal.Y)>0;

    internal static MapPosition? RecoveryAim(MapPosition here, MapPosition goal, bool returningToTarget)
    {
        if (!here.SameMap(goal)) throw new NavigationException("补正位置与原目标不同图");
        var distance = Meters(here,goal);
        if (!double.IsFinite(distance)) throw new MinimapUnavailableException("补正距离无效");
        if (distance <= 50 || (!returningToTarget && distance <= 115)) return null;
        // 留在近景范围外交还视觉接近，给移动器的到达半径留余量。
        return Approach(here,goal,Math.Max(45,distance-60));
    }

    private int _recoveryStalls;
    private async Task<NavigationObservation> RecoverDistanceAsync(NavigationObservation pose, CancellationToken token)
    {
        var surface = travel.Map(target.MapId);
        var here = KiboTravel.Fix(pose,target);
        while (RecoveryAim(here,target,true) is { } aim)
        {
            token.ThrowIfCancellationRequested();
            if (!context.Execution.IsObservationCurrent(pose.Frame) || !NavigationSession.Fresh(pose.Frame)
                || !session.HasTravelHud(pose.Frame) || !(flying ? mount.Flying(pose.Frame) : mount.OnFoot(pose.Frame)))
                throw new ObservationInvalidatedException();
            if (!AirWallZones.IsClearPath([(here.X,here.Y),(aim.X,aim.Y)],here.MapId))
                throw new CaptureResourceException("原目标补正路径穿过空气墙，保留断点");
            if (flying)
            {
                if (surface is null) throw new CaptureResourceException("补正缺少飞行地形数据");
                if (air.Height is not { } flight || flight.Generation != context.Execution.Generation
                    || !double.IsFinite(flight.Height) || Meters(flight.Position,here)>25)
                    throw new CaptureInterruptedException("补正前重新确认飞行高度");
                var level = CaptureTerrain.FlightLevel(surface,here,aim,flight.Height,Meters(here,aim))
                    ?? throw new CaptureResourceException("原目标补正航段未确认净空，保留断点");
                if (level > flight.Height)
                {
                    await LiftForCliffAsync(pose,level,token);
                    pose = await LocateAsync(token);
                    here = KiboTravel.Fix(pose,target);
                    continue;
                }
            }
            else if (surface?.CrossesBuilding(here,aim)==true)
                throw new CaptureResourceException("步行补正路径受阻，保留断点");
            var before = Meters(here,target);
            context.Log($"复核距原目标 {before:F1} 米，分段返近 ({aim.X:F1},{aim.Y:F1})");
            pose = await travel.MoveAsync(session,mount,pose,aim,flying,token,air:air);
            here = KiboTravel.Fix(pose,target);
            if (Meters(here,target) > before-1)
            {
                _recoveryStalls++;
                throw new CaptureInterruptedException($"补正未接近原目标（{_recoveryStalls} 次），重新定位");
            }
            _recoveryStalls = 0;
        }
        return pose;
    }

    internal static bool CanRefreshDeparture(MapPosition origin, MapPosition target,
        CruiseAltitude.AirborneFix? height, int generation, TimeSpan now) =>
        Valid(origin,target) && height is { } h && double.IsFinite(h.Height)
        && h.Generation == generation && h.Position.SameMap(origin)
        && now >= h.Stamp && now-h.Stamp <= TimeSpan.FromSeconds(10);

    private async Task<NavigationObservation?> TryRefreshDepartureAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var generation = context.Execution.Generation;
        if (!flying || _departureFrame is null || air.Height is not { } flight
            || !CanRefreshDeparture(origin,target,flight,generation,context.Execution.Elapsed)) return null;

        // 高度锚点只约束漂移，当前位置仍由两张新小地图确认。
        using var window = context.Execution.CreateDeadline(token);
        window.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            var pose = await ConfirmDepartureAsync(window.Token,flight.Position);
            token.ThrowIfCancellationRequested();
            if (generation != context.Execution.Generation || !context.Execution.IsObservationCurrent(pose.Frame))
                throw new ObservationInvalidatedException();
            if (!NavigationSession.Fresh(pose.Frame,350)
                || !CanRefreshDeparture(origin,target,flight,generation,context.Execution.Elapsed)) return null;
            context.Log("捕捉交接新帧已复核，保持飞行继续接近");
            return pose;
        }
        catch (OperationCanceledException) when (window.Token.IsCancellationRequested && !token.IsCancellationRequested) { return null; }
        catch (NavigationWaitTimeoutException) { return null; }
        catch (CaptureInterruptedException) { return null; }
    }

    private bool _entered;
    private NavigationObservation? _recovered;
    private async Task ReacquireAsync(CancellationToken token)
    {
        _entered = false;
        _recovered = null;
        var refreshed = await TryRefreshDepartureAsync(token);
        token.ThrowIfCancellationRequested();
        var pose = refreshed ?? (_departureFrame is {} reference
            ? await CaptureMapPoseAsync(reference,token) : await LocateAsync(token));
        var here = KiboTravel.Fix(pose,target);
        var passed = PassedTarget(origin,target,here);
        var recoverDistance = RecoveryAim(here,target,passed) is not null;
        _encounter = null;
        _landingTarget = null;
        if (passed || recoverDistance)
        {
            _approach.Reset();
            _terrainApproach = null;
            _terrainResetDone = false;
            context.Log($"复核距原目标 {Meters(here,target):F1} 米，重新确认方向");
        }
        if (flying)
        {
            var height = air.Height;
            if (session.Flying && height is { } h && double.IsFinite(h.Height)
                && h.Generation == context.Execution.Generation && h.Position.SameMap(here)
                && context.Execution.Elapsed >= h.Stamp
                && (!recoverDistance || (Meters(h.Position,here)<=25 && context.Execution.Elapsed-h.Stamp<=TimeSpan.FromSeconds(10))))
            {
                air.Height = h with {Position=here, Stamp=context.Execution.Elapsed};
            }
            else
            {
                throw new CaptureResourceException("离航高度已失效，停止接近并保留断点");
            }
        }
        if (recoverDistance)
        {
            pose = await RecoverDistanceAsync(pose,token);
            here = KiboTravel.Fix(pose,target);
        }
        var frame=await session.ShortStepFrameAsync(pose,token);
        if(!frame.SameViewport(pose.Frame) || !context.Execution.IsObservationCurrent(frame)
            || !session.HasTravelHud(frame) || !(flying ? mount.Flying(frame) : mount.OnFoot(frame)))
            throw new ObservationInvalidatedException();
        _departureFrame=frame;
        _recovered=pose with {Frame=frame};
        context.Log($"已复核位置 ({here.X:F1},{here.Y:F1})，继续接近原目标");
    }

    private async Task<NavigationObservation> ConfirmDepartureAsync(CancellationToken ct, MapPosition? checkpoint = null)
    {
        var reference = checkpoint ?? origin;
        var generation = context.Execution.Generation;
        NavigationObservation? prior = null;
        var braking = false;
        var since = context.Execution.Elapsed;
        while (context.Execution.Elapsed - since < TimeSpan.FromSeconds(4))
        {
            var at = await session.WaitAsync(o => o is { Page: NavigationPage.World, Position: not null,
                    IsAnchorRelative:false, HasPendingPosition:false } && o.Position.SameMap(origin),
                "捕捉交接定位",ct,1.5,0,minimapOnly:true,requestFreshFrame:true);
            if (context.Execution.Generation != generation || !context.Execution.IsObservationCurrent(at.Frame)
                || _departureFrame is null || !at.Frame.SameViewport(_departureFrame)
                || at.Frame.SystemTimestamp <= _departureFrame.SystemTimestamp)
                throw new ObservationInvalidatedException();
            var here = KiboTravel.Fix(at,origin);
            var drift = Meters(here,reference);
            if (drift > 25) throw new CaptureInterruptedException($"捕捉交接定位偏移 {drift:F1} 米，重新确认位置");
            if (!(flying ? mount.Flying(at.Frame) : mount.OnFoot(at.Frame)) || !session.HasTravelHud(at.Frame)) { prior = null; continue; }
            if (prior is null) { prior = at; continue; }
            var interval = at.Frame.SystemTimestamp - prior.Frame.SystemTimestamp;
            if (interval.TotalMilliseconds < 300) continue;
            if (DepartureStopped(reference,prior.Position!,here,interval))
            {
                session.SetMount(flying,flying);
                context.Log($"捕捉交接已停稳，离复核点 {drift:F1} 米");
                return at;
            }
            if (flying && !braking && interval.TotalMilliseconds <= 900 && NavigationSession.Fresh(at.Frame,350))
            {
                await context.Input.HoldKeyAsync(at.Frame,GameKey.Forward,TimeSpan.FromMilliseconds(50),ct);
                braking = true;
                prior = null;
                context.Log("捕捉交接仍在移动，短按前进取消自动巡航并复核");
            }
            else prior = at;
        }
        throw new NavigationException("捕捉交接未确认停稳，保留断点");
    }

    private FrameSnapshot? _departureFrame;
    private async Task<bool> CaptureAsync(CancellationToken ct)
    {
        var recovery = _recovered;
        _recovered = null;
        var at = recovery ?? (_departureFrame is not null ? await ConfirmDepartureAsync(ct) : await LocateAsync(ct));
        if (recovery is null && Meters(at.Position!, origin) > 25) throw new NavigationException("偏航前定位已漂移");
        if (atNameplate) return await KiboCapture.TryAsync(context, session, origin, ct, onCaptured: save);
        if (flying && !session.Flying) throw new NavigationException("偏航前未确认飞行状态");
        using var vision = new AzurAssistant.Vision.KiboHuntVision();
        if (_departureFrame is not null) at=await PrepareCaptureTerrainAsync(at,vision,ct);
        if (_departureFrame is not null) return await RouteCaptureAsync(at, vision, ct);
        var arrival = await ApproachAsync(at, vision, ct);
        if (arrival is not { } ready) return false;
        var aim = new KiboCapture.AimState(air.Height) { Arrival = ready.At };
        try { return await KiboCapture.TryAsync(context, session, ready.Focus, ct, shared: vision, aim: aim, onCaptured: save); }
        finally { chaseTravel = aim.TravelMeters; }
    }

    internal static bool StableReturn(CruiseAltitude.AirborneFix height, NavigationObservation first,
        NavigationObservation next, double chase)
    {
        if (chase is not (>=0 and <=18) || !double.IsFinite(height.Height)
            || first is not {Page:NavigationPage.World, Position:{} a, HasPendingPosition:false, IsAnchorRelative:false}
            || next is not {Page:NavigationPage.World, Position:{} b, HasPendingPosition:false, IsAnchorRelative:false}
            || !first.Frame.SameViewport(next.Frame) || next.Frame.Id<=first.Frame.Id
            || !height.Position.SameMap(a) || !height.Position.SameMap(b)
            || (first.DisplayedMapId is {} ma && ma!=a.MapId) || (next.DisplayedMapId is {} mb && mb!=b.MapId)) return false;
        var elapsed=next.Frame.SystemTimestamp-first.Frame.SystemTimestamp;
        return elapsed.TotalMilliseconds is >=300 and <=1500 && Meters(a,b)<=1.2
            && Meters(height.Position,a)<=8+chase && Meters(height.Position,b)<=8+chase;
    }

    private async Task ReturnAsync(ReturnLeg rejoin, CancellationToken ct)
    {
        air.Returning = true;
        context.Log("捕捉返航启动，重新定位并选择最近可达航段");
        var at = await LocateAsync(ct);
        if (session.Flying && air.Height is { } hovering)
        {
            var generation=context.Execution.Generation;
            bool Current(NavigationObservation pose) =>
                session.Flying && hovering.Generation==generation && generation==context.Execution.Generation &&
                pose is {Page:NavigationPage.World, Position:{ } p, IsAnchorRelative:false, HasPendingPosition:false}
                && hovering.Position.SameMap(p) && context.Execution.Elapsed>=hovering.Stamp
                && context.Execution.IsObservationCurrent(pose.Frame) && NavigationSession.Fresh(pose.Frame)
                && mount.Flying(pose.Frame) && session.HasTravelHud(pose.Frame);
            var distance=Meters(hovering.Position,at.Position!);
            var valid=Current(at);
            context.Log($"返航初检：位移 {distance:F2} 米，追近 {chaseTravel:F2} 米，海拔 {hovering.Height:F1} 米，飞行帧有效={valid}，代次 {hovering.Generation}/{generation}");
            var accepted=valid && distance<=5+chaseTravel;
            if(valid && distance>4+chaseTravel && distance<=8+chaseTravel)
            {
                // 松开前进时仍有惯性。边界附近不再用单帧决定是否保留离航海拔。
                var prior=at;
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(310),ct);
                at=await LocateAsync(ct);
                accepted=Current(at) && StableReturn(hovering,prior,at,chaseTravel)
                    && travel.CanLower(at.Position!,hovering.Height,1);
                context.Log($"返航二次定位：位移 {Meters(hovering.Position,at.Position!):F2} 米，帧间 {Meters(prior.Position!,at.Position!):F2} 米，停稳与净空通过={accepted}");
            }
            air.Height=accepted ? hovering with { Position=at.Position!, Stamp=context.Execution.Elapsed } : null;
        }
        else air.Height=null;
        var remaining = rejoin.Route;
        if (remaining.Points[rejoin.Index].EscapeStep is not null)
            remaining = remaining with { Points = remaining.Points.Take(rejoin.Index)
                .Append(remaining.Points[rejoin.Index] with { EscapeStep = null }).ToList() };
        var exit = KiboTravel.Fix(at,origin);
        if (session.Flying && air.Height is null)
        {
            throw new CaptureResourceException("返航高度无法复核，保持骑乘并保留断点");
        }
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var here = KiboTravel.Fix(at, origin);
            var join = KiboRejoin.Nearest(remaining, rejoin.Index, origin, here,
                p => Meters(here,p) <= 155 && AirWallZones.IsClearPath([(here.X,here.Y),(p.X,p.Y)], p.MapId))
                ?? throw new NavigationException("当前连续航段没有可直接接入的位置");
            var distance = Meters(here,join.Position);
            context.Log($"最近航线在第 {join.Index+1} 点前 ({join.Position.X:F1},{join.Position.Y:F1})，距航段 {distance:0.#} 米");
            if (distance <= (session.Flying ? 8 : 3))
            {
                rejoin.Position = here;
                rejoin.Index = join.Index;
                rejoin.InFlight = session.Flying;
                rejoin.Height = air.Height;
                if (session.Flying && air.Height is { } fix && fix.CanContinueAt(here, context.Execution.Generation, context.Execution.Elapsed)
                    && context.Execution.IsObservationCurrent(at.Frame) && NavigationSession.Fresh(at.Frame)
                    && session.HasTravelHud(at.Frame) && mount.Flying(at.Frame))
                    rejoin.FlightFrame = at.Frame;
                return;
            }
            if (attempt == 2) break;
            var aim=KiboRejoin.MergeAim(remaining,join,here,air.Height?.Speed.HorizontalMetersPerSecond ?? 9,
                p=>Meters(here,p)<=155 && AirWallZones.IsClearPath([(here.X,here.Y),(p.X,p.Y)],p.MapId));
            try { at = await travel.MoveAsync(session, mount, at, aim, flying, ct, air: air); }
            catch (ObservationInvalidatedException) when (attempt == 0 && !ct.IsCancellationRequested)
            {
                context.Input.ReleaseAll();
                at = await LocateAsync(ct);
            }
        }
        throw new MinimapUnavailableException("未确认接近剩余航线，重新定位");
    }

    internal static async Task<bool> RoundTripAsync(TaskContext context, Func<CancellationToken,Task<bool>> capture,
        Func<CancellationToken,Task>? returnHome, CancellationToken token)
    {
        var caught = false;
        try
        {
            token.ThrowIfCancellationRequested();
            try { caught = await capture(token); }
            catch (Exception ex) when (ex is NavigationException or ObservationInvalidatedException or MovementFrameTimeoutException or TimeoutException)
            { context.Log("捕捉中断，未收到结算：" + ex.Message); }
            context.Input.ReleaseAll();
            token.ThrowIfCancellationRequested();
            if (!caught)
            {
                context.Log("未收到捕获结算，保留当前位置，不执行返航");
                return false;
            }
            if (returnHome is null)
            {
                context.Log("确认星结成功，从当前位置继续任务");
                return true;
            }
            context.Log("确认星结成功，接回最近航段");
            using var back = context.Execution.CreateDeadline(token);
            back.CancelAfter(TimeSpan.FromSeconds(90));
            try { await returnHome(back.Token); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            { throw new NavigationException("特殊奇波返航超时，保留原航线进度"); }
            return true;
        }
        finally { context.Input.ReleaseAll(); }
    }

    internal static TimeSpan ClimbDuration(double speed) => TimeSpan.FromSeconds(10 / Math.Clamp(speed, 2, 12));

    private async Task ResetHeightForCaptureAsync(MapPosition here, KiboTravel.Surface surface, CancellationToken ct)
    {
        var estimate = air.Height;
        air.Height = null;
        context.Log($"特殊奇波外围 ({here.X:0.#},{here.Y:0.#}) 落地重置高度后复飞");
        if (!await mount.ResetFlightHeightAsync(here.MapId, ct) || !session.Flying)
            throw new ObservationInvalidatedException();
        var launch = await ObservePositionAsync(ct);
        var actual = KiboTravel.Fix(launch, target);
        if (!session.Flying || Meters(actual, here) > 4 || KiboSightline.Ground(surface, actual) is not { } ground
            || !KiboSightline.CanReset(surface, actual, target, ground + 15))
            throw new ObservationInvalidatedException();
        var speed = Math.Clamp(estimate?.Speed.VerticalMetersPerSecond ?? 5.5, 2, 12);
        var duration = ClimbDuration(speed);
        var frame = launch.Frame;
        var started = context.Execution.Elapsed;
        using (var hold = await context.Input.BeginKeyHoldAsync(frame, GameKey.Jump, ct))
        {
            while (context.Execution.Elapsed - started < duration)
            {
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(60), ct);
                var next = await context.Frames.ReadForInputCheckAsync(frame.SystemTimestamp, ct);
                if (next is null || next.Id <= frame.Id || next.SystemTimestamp <= frame.SystemTimestamp
                    || !frame.SameViewport(next) || !NavigationSession.Fresh(next) || !context.Execution.IsObservationCurrent(next)
                    || !MountHud.CanRead(next) || !mount.Flying(next)) throw new ObservationInvalidatedException();
                await hold.RefreshAsync(next, ct);
                frame = next;
            }
        }
        var climbed = Math.Min(duration.TotalSeconds, (context.Execution.Elapsed - started).TotalSeconds) * speed;
        var horizontal = estimate?.Speed.HorizontalMetersPerSecond ?? 9.47;
        air.Height = new(actual, ground + 5 + climbed, context.Execution.Generation,
            context.Execution.Elapsed, new FlightVelocity(horizontal, speed));
        context.Log($"复飞上升约 {climbed:0.#} 米，估计离地约 {5 + climbed:0.#} 米，重新观察");
    }
}
