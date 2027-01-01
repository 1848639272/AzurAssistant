using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;

namespace AzurAssistant.Features.Routes;

internal sealed class LandingAlignmentException(string message) : NavigationException(message);

internal sealed class RouteMount(TaskContext context, NavigationSession session)
{
    private static readonly TimeSpan TransitionDelay = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan WheelTimeout = TimeSpan.FromSeconds(5);
    private enum WheelRecovery { None, Check, Closing }
    private WheelRecovery _wheelRecovery;
    /// <summary>长按跳跃启动坐骑的最长按住时间，期间轮询画面直到读到骑乘状态。</summary>
    private static readonly TimeSpan JumpHoldTimeout = TimeSpan.FromSeconds(5);
    /// <summary>无法起飞（被树冠/障碍遮挡）时步行离开遮挡处的时长。</summary>
    private static readonly TimeSpan WalkBeforeRetry = TimeSpan.FromSeconds(5);
    /// <summary>步行卡墙探测：每走这么久核对一次小地图坐标，挪动不足 <see cref="WalkMovedMeters"/> 判卡墙，改斜走另一侧。</summary>
    private static readonly TimeSpan WalkProbe = TimeSpan.FromMilliseconds(1500);
    /// <summary>一次探测时段内位移不足这么多米视为卡墙（正面顶着墙走不动；米用地图 MetersPerPixel 换算，不用画布 px）。</summary>
    private const double WalkMovedMeters = 2;
    /// <summary>两侧斜走都不动时按 S 后退离开墙角的时长。</summary>
    private static readonly TimeSpan WalkBackoff = TimeSpan.FromSeconds(2);
    /// <summary>无法起飞时最多尝试几次召唤（首试 + 2 次步行 5 秒后重试）。</summary>
    private const int TakeOffAttempts = 3;
    /// <summary>落地后双击空格的两次按键间隔（与游戏内提示「双击空格 起飞」一致，同 BossFlyMover.SpaceGap）。</summary>
    private static readonly TimeSpan SpaceDoubleTapGap = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan LandingStep = TimeSpan.FromMilliseconds(750);
    // 路线层也会拿同一个落地事件重试，已经按过 W 就只重新观察。
    private FlightInterrupted? _steppedLoss;
    private readonly MountHud _hud = new();

    internal bool Riding(FrameSnapshot frame) => _hud.IsRiding(frame);
    internal bool OnFoot(FrameSnapshot frame) => _hud.IsOnFoot(frame);
    internal bool Flying(FrameSnapshot frame) => _hud.IsFlying(frame);

    internal void CheckFlightLoss(FlightLossMonitor monitor, NavigationObservation observation)
    {
        var frame = observation.Frame;
        if (!monitor.Due(frame.SystemTimestamp) || !MountHud.CanRead(frame)
            || !NavigationSession.Fresh(frame) || !session.HasTravelHud(frame)) return;
        var state = _hud.TravelState(frame);
        if (monitor.Observe(state, frame.SystemTimestamp, observation.Position))
        {
            session.Altitude?.NoteFlightLoss(observation);
            throw new FlightInterrupted(state, observation.Position);
        }
    }

    internal async Task<bool> RecoverUnexpectedLandingAsync(FlightInterrupted loss, string mapId, CancellationToken token)
    {
        using var budget = context.Execution.CreateDeadline(token);
        budget.CancelAfter(TimeSpan.FromSeconds(55));
        var ct = budget.Token;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                var generation = context.Execution.Generation;
                var world = await session.WaitAsync(o => o.Page == NavigationPage.World,
                    "意外落地后复核飞行界面", ct, 4, 0, requestFreshFrame: true, observe: session.WorldPageReader);
                if (!MountHud.CanRead(world.Frame)) throw new ObservationInvalidatedException();
                var state = _hud.TravelState(world.Frame);
                if (_steppedLoss != loss && loss.State is (MountHud.State.OnFoot or MountHud.State.Ground)
                    && state is (MountHud.State.OnFoot or MountHud.State.Ground) && _hud.Read(world.Frame) == state)
                    await StepOffLandingAsync(loss, world.Frame, state, generation, ct);
                var stepped = _steppedLoss == loss;
                MapPosition? landing = null;
                if (stepped)
                {
                    landing = await LocateAfterStepAsync(loss, mapId, ct);
                    world = await session.WorldForInputAsync(world.Frame, ct);
                    if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
                    state = _hud.TravelState(world.Frame);
                }
                if (state == MountHud.State.Flying || state == MountHud.State.Unknown
                    && loss.State != MountHud.State.Unknown && !_hud.IsWheelOpen(world.Frame) && _hud.IsFlying(world.Frame))
                {
                    session.SetMount(true, true);
                    if (stepped && session.Altitude is { EstimatedHeightMeters: null } altitude && landing is { } at)
                        altitude.RebaseAfterFlight(at);
                    return true;
                }
                if (state is MountHud.State.Wheel or MountHud.State.Conflict or MountHud.State.Riding || _hud.IsWheelOpen(world.Frame))
                    return await TryRestoreFlightAsync(mapId, ct);
                if (state == MountHud.State.Unknown)
                {
                    landing = null;
                    context.Log("疑似入水，尝试跳出水面并重新召唤飞行坐骑");
                    await context.Input.PressKeyAsync(world.Frame, GameKey.Jump, ct);
                    await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(400), ct);
                    world = await session.WorldForInputAsync(world.Frame, ct);
                }
                if (!_hud.IsFlying(world.Frame))
                {
                    var airborne = await TakeOffAsync(world.Frame, ct);
                    if (stepped)
                    {
                        if (generation != context.Execution.Generation || !context.Execution.IsObservationCurrent(airborne.Frame))
                            throw new ObservationInvalidatedException();
                        if (airborne.Position is null || airborne.IsAnchorRelative)
                            airborne = airborne with { Position = landing };
                    }
                    session.SetMount(true, true);
                    var keepHeight = !stepped && state is (MountHud.State.Ground or MountHud.State.OnFoot);
                    await RebaseAndLiftAsync(airborne, mapId, keepHeight, ct, afterLoss: true);
                }
                else session.SetMount(true, true);
                return true;
            }
            catch (ObservationInvalidatedException) when (!ct.IsCancellationRequested)
            {
                context.Input.ReleaseAll();
                await context.Execution.WaitAsync(ct);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { return false; }
            catch (NavigationException ex) { context.Log("续飞复核失败：" + ex.Message); return false; }
        }
        return false;
    }

    private async Task<MapPosition?> LocateAfterStepAsync(FlightInterrupted loss, string mapId, CancellationToken token)
    {
        // 松键后等落点稳定，避免把屋顶或树枝上的旧坐标当作地面基准。
        try
        {
            var settled = await session.WaitAsync(o => o.Page == NavigationPage.World && !o.IsAnchorRelative && !o.HasPendingPosition
                && o.Position is { } p && p.MapId == mapId && (loss.Position is null || p.SameMap(loss.Position)),
                "意外落地前移后重新定位", token, 5, 250, NavigationStability.Stationary,
                minimapOnly: true, observationOnly: true, requestFreshFrame: true);
            if (_hud.TravelState(settled.Frame) is MountHud.State.Ground or MountHud.State.OnFoot)
                session.Altitude?.RecordLanded(settled.Position!);
            return settled.Position;
        }
        catch (NavigationWaitTimeoutException) { return null; } // 复飞后再定位，高度保持无效。
    }

    private async Task StepOffLandingAsync(FlightInterrupted loss, FrameSnapshot frame, MountHud.State state,
        int generation, CancellationToken token)
    {
        void CheckFrame(FrameSnapshot current)
        {
            token.ThrowIfCancellationRequested();
            if (generation != context.Execution.Generation || !context.Execution.IsObservationCurrent(current)
                || !NavigationSession.Fresh(current) || !MountHud.CanRead(current) || !session.HasTravelHud(current))
                throw new ObservationInvalidatedException();
        }

        CheckFrame(frame);
        session.SetMount(state == MountHud.State.Ground);
        session.Altitude?.Invalidate();
        context.Log("意外落地，向前走两三步离开屋顶或树枝后复核落点");
        using var hold = await context.Input.BeginKeyHoldAsync(frame, GameKey.Forward, token);
        _steppedLoss = loss;
        using var step = context.Execution.CreateDeadline(token);
        step.CancelAfter(LandingStep);
        try
        {
            while (true)
            {
                frame = await NextHoldFrameAsync(frame, step.Token);
                CheckFrame(frame);
                if (_hud.TravelState(frame) != state || _hud.Read(frame) != state) break;
                await hold.RefreshAsync(frame, step.Token);
            }
        }
        catch (OperationCanceledException) when (step.Token.IsCancellationRequested && !token.IsCancellationRequested) { }
    }

    private async Task RebaseAndLiftAsync(NavigationObservation airborne, string mapId, bool unexpected, CancellationToken token, bool afterLoss = false)
    {
        if (session.Altitude is not { } altitude) return;
        if (airborne.Position is null)
        {
            try { airborne = await session.LocateMinimapAsync("复飞后确认实际落点", token, observationOnly: true, requestFreshFrame: true); }
            catch (MinimapUnavailableException) { /* The next independent fix can restore the estimate. */ }
        }
        if (airborne.Position is not { } fix || fix.MapId != mapId)
        {
            altitude.Invalidate();
            return;
        }
        if (unexpected) altitude.RebaseUnexpected(fix);
        else altitude.RebaseAfterFlight(fix);
        await LiftAfterTakeoffAsync(airborne.Frame, fix, token, afterLoss);
    }

    private async Task LiftAfterTakeoffAsync(FrameSnapshot frame, MapPosition? fix, CancellationToken token, bool afterLoss = false)
    {
        if (session.Altitude is not { } altitude) return;
        var duration = afterLoss ? altitude.RecoveryLift(fix) : altitude.LaunchDuration(fix);
        if (duration <= TimeSpan.Zero)
        {
            context.Log("普通起飞：无需额外预升，按航段净空继续");
            return;
        }
        var initialHeight = altitude.EstimatedHeightMeters;
        var current = await session.WorldForInputAsync(frame, token);
        if (!Flying(current.Frame)) return;
        frame = current.Frame;
        var hold = await context.Input.BeginKeyHoldAsync(frame, GameKey.Jump, token);
        var start = context.Execution.Elapsed;
        try
        {
            while (context.Execution.Elapsed - start < duration)
            {
                frame = await RenewAsync(hold, frame, token);
                if (_hud.Read(frame) is MountHud.State.OnFoot or MountHud.State.Ground or MountHud.State.Wheel or MountHud.State.Conflict)
                    throw new NavigationException("起飞预升期间骑乘状态改变，已松键。");
            }
        }
        finally { hold.Dispose(); }
        var elapsed = context.Execution.Elapsed - start;
        altitude.ObstacleClimb(elapsed);
        context.Log($"按地形预升 {elapsed.TotalSeconds:0.##} 秒，估计上升 {altitude.EstimatedHeightMeters - initialHeight:0.#}m，估计海拔 {altitude.EstimatedHeightMeters:0.#}m");
    }

    internal async Task<MapPosition> RelaunchRouteAsync(NavigationObservation landed, int index, CancellationToken token,
        bool recheckLandingOnFocus = false, Action<LocalMapAnchor>? onFlightAnchor = null)
    {
        if (session.Altitude is not { } altitude || landed.Position is not { } origin
            || landed.Page != NavigationPage.World || landed.HasPendingPosition || landed.IsAnchorRelative)
            throw new NavigationException("复飞缺少可信落点");
        using var budget = context.Execution.CreateDeadline(token);
        budget.CancelAfter(TimeSpan.FromSeconds(70));
        var ct = budget.Token;
        var generation = context.Execution.Generation;
        try
        {
            altitude.Select(index);
            var airborne = await TakeOffAsync(landed.Frame,ct,recheckLandingOnFocus);
            var at = await session.ConfirmMountPoseAsync(origin,Flying,"复飞后复核坐标和飞行状态",ct,
                airborne:true,onAnchor:onFlightAnchor);
            if (context.Execution.Generation != generation || !airborne.Frame.SameViewport(at.Frame)
                || !context.Execution.IsObservationCurrent(at.Frame)) throw new ObservationInvalidatedException();
            session.SetMount(true,true);
            var fix = at.Position!;
            var ground = altitude.ResumeGround(index,fix);
            altitude.ResumeAfterTakeoff(index,ground,generation);
            await LiftAfterTakeoffAsync(at.Frame,fix,ct);
            return fix;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new NavigationException("落地后复飞超时，保留断点"); }
    }

    internal async Task<NavigationObservation> LandForResumeAsync(MapPosition target, CancellationToken token, Func<MapPosition,bool>? resumeCheck = null)
    {
        context.Input.ReleaseAll();
        var world = await session.PrepareRouteAsync(token, target.MapId);
        if (world.Position is not { } fix || !fix.SameMap(target))
            throw new NavigationException("断点继续：尚未确认落点地图和楼层。");
        if (resumeCheck is not null && !resumeCheck(fix))
            throw new LandingAlignmentException("续跑落点偏移，保留原断点。");
        if (!OnFoot(world.Frame))
        {
            context.Log("断点继续：退出骑乘，等待落地后重新定位");
            await DismountAsync(world, token, resumeCheck:resumeCheck);
        }
        session.SetMount(false);
        return await session.ConfirmMountPoseAsync(fix, OnFoot, "断点继续：确认落地及稳定坐标", token);
    }

    internal async Task ConfirmAfterTeleportAsync(RouteAction? expected, CancellationToken token)
    {
        MountHud.State? first = null;
        var start = TimeSpan.Zero;
        var generation = context.Execution.Generation;
        await session.WaitAsync(o =>
        {
            if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
            var state = o.Page == NavigationPage.World && MountHud.CanRead(o.Frame)
                ? _hud.Read(o.Frame) : MountHud.State.Unknown;
            if (state is not (MountHud.State.OnFoot or MountHud.State.Ground or MountHud.State.Flying))
            { first = null; return false; }
            if (first != state) { first = state; start = o.Frame.SystemTimestamp; return false; }
            return o.Frame.SystemTimestamp - start >= TimeSpan.FromMilliseconds(200);
        }, "视口恢复后复核骑乘状态", token, 5, 0, requestFreshFrame: true, observe: session.WorldPageReader);
        if (expected is not null && first != (expected.MountType == "flying" ? MountHud.State.Flying : MountHud.State.Ground))
            throw new TeleportRecoveryException("传送后骑乘类型与当前路线不一致，已停止移动。");
        session.SetMount(first != MountHud.State.OnFoot, first == MountHud.State.Flying);
        context.Log("已复核传送后的骑乘状态：" + (session.Flying ? "飞行坐骑" : session.Mounted ? "地面坐骑" : "步行"));
    }

    internal async Task<NavigationObservation> EnsureOnFootAsync(NavigationObservation start, CancellationToken token)
    {
        start = await ResolveHudAsync(start, token, start.Position);
        if (!Riding(start.Frame)) return start;
        context.Log("路线开始时角色已骑乘，先下坐骑再定位");
        await DismountAsync(start, token);
        return await session.PrepareRouteAsync(token, start.Position!.MapId);
    }

    public async Task ExecuteAsync(RouteAction action, string map, CancellationToken token, NavigationObservation? prepared = null,
        Action<TimeSpan>? liftProgress = null, bool mountSelected = false, Action? selected = null,
        (MapPosition Target, double Radius, MapPosition? Ground)? landing = null, Action? onNewTakeoff = null)
    {
        token.ThrowIfCancellationRequested();
        var recovering = action.Kind == "mount" && _wheelRecovery != WheelRecovery.None;
        if (recovering)
        {
            await RecoverWheelAsync(token);
            prepared = null;
        }
        var world = prepared ?? await session.PrepareRouteAsync(token, map);
        using var budget = context.Execution.CreateDeadline(token);
        budget.CancelAfter(TimeSpan.FromSeconds(18 + (action.Seconds ?? 0)) + (action.Kind is "mount" or "dismount" ? 2 * TransitionDelay : TimeSpan.Zero));
        var ct = budget.Token;
        if (action.Kind == "dismount")
        {
            await DismountAsync(world, ct, landing);
            return;
        }
        if (action.Kind == "mount") await context.Execution.DelayAsync(TransitionDelay, ct);
        var fresh = await session.WorldForInputAsync(world.Frame, ct);
        var frame = (await ResolveHudAsync(fresh, ct)).Frame;
        if (action.Kind == "mount" && action.Slot.HasValue && session.Altitude is null)
        {
            var flying = action.MountType == "flying";
            bool IsExpectedMount(FrameSnapshot sample) => _hud.Read(sample) ==
                (flying ? MountHud.State.Flying : MountHud.State.Ground);
            if ((mountSelected || recovering) && IsExpectedMount(frame))
            {
                _wheelRecovery = WheelRecovery.None;
                session.SetMount(true, flying);
                return;
            }
            if ((mountSelected || recovering) && !OnFoot(frame)) throw new NavigationException("未确认上次选定的坐骑或步行状态。");
            if (Riding(frame)) throw new NavigationException("角色已处于骑乘状态，请从步行状态执行骑乘步骤。");
            using (var hold = await context.Input.BeginKeyHoldAsync(frame, GameKey.Mount, ct))
            {
                _wheelRecovery = WheelRecovery.Check;
                var (wheelFrame, point) = await WaitForSlotAsync(hold, frame, action.Slot!.Value, ct);
                await context.Input.ClickAsync(wheelFrame, point, ct);
                selected?.Invoke();
            }
            await context.Execution.DelayAsync(TransitionDelay, ct);
            await session.WaitAsync(o => o.Page == NavigationPage.World && IsExpectedMount(o.Frame),
                "确认骑乘及坐骑类型", ct, 7, 200, NavigationStability.Page, observationOnly: true);
            _wheelRecovery = WheelRecovery.None;
            session.SetMount(true, flying);
        }
        else if (action.Kind == "mount")
        {
            var flying = action.MountType == "flying";
            if (Riding(frame))
            {
                if (flying && !Flying(frame))
                {
                    var airborne = await TakeOffAsync(frame, ct);
                    session.SetMount(true, true);
                    await RebaseAndLiftAsync(airborne, map, false, ct);
                }
                else session.SetMount(true, Flying(frame));
                return;
            }
            context.Log($"长按跳跃启动{(flying ? "飞行" : "路行")}坐骑");
            for (var attempt = 0; ; attempt++)
            {
                var mounted = false;
                using (var hold = await context.Input.BeginKeyHoldAsync(frame, GameKey.Jump, ct))
                {
                    var started = context.Execution.Elapsed;
                    while (context.Execution.Elapsed - started < JumpHoldTimeout)
                    {
                        frame = await RenewAsync(hold, frame, ct);
                        if (_hud.Read(frame) is MountHud.State.Flying or MountHud.State.Ground or MountHud.State.Riding)
                        {
                            mounted = true;
                            break;
                        }
                    }
                }
                if (mounted) break;
                if (!flying || attempt > 0 || !OnFoot(frame))
                    throw new NavigationException($"长按跳跃 {JumpHoldTimeout.TotalSeconds:g} 秒未启动坐骑（未读到骑乘状态），已松开按键。");
                context.Log("首次召唤未成功，按 S 后退约 0.9 秒后重试");
                frame = await BackOffForSummonAsync(frame,ct);
                if (Riding(frame)) break;
            }
            var confirmed = await session.WaitAsync(o => o.Page == NavigationPage.World
                    && (flying ? _hud.IsFlying(o.Frame)
                        : _hud.Read(o.Frame) is MountHud.State.Flying or MountHud.State.Ground),
                "确认骑乘及坐骑类型", ct, 7, 200, NavigationStability.Page, observationOnly: true);
            var actualFlying = _hud.IsFlying(confirmed.Frame);
            if (actualFlying != flying)
                context.Log($"长按跳跃启动的是{(actualFlying ? "飞行" : "路行")}坐骑，与路线标注的{(flying ? "飞行" : "路行")}坐骑不一致，按画面实际类型继续");
            session.SetMount(true, actualFlying);
            if (actualFlying)
            {
                if (onNewTakeoff is not null) onNewTakeoff();
                else if (session.Altitude is { } altitude && world is { Position: { } launch, IsAnchorRelative: false, HasPendingPosition: false }
                    && launch.MapId == map && OnFoot(world.Frame))
                    altitude.EstablishLaunch(launch);
                await LiftAfterTakeoffAsync(confirmed.Frame, confirmed.Position ?? world.Position, ct);
            }
        }
        else
        {
            if (!session.Mounted || !_hud.IsFlying(frame))
            {
                // 落地 / 下坐骑后（非战斗）恢复飞行：地面状态双击空格，步行状态长按跳跃召唤坐骑。
                context.Log($"升降前未确认飞行坐骑（{_hud.Read(frame)}），恢复飞行");
                frame = (await TakeOffAsync(frame, ct)).Frame;
                session.SetMount(true, true);
            }
            var duration = TimeSpan.FromSeconds(action.Seconds!.Value);
            var hold = await context.Input.BeginKeyHoldAsync(frame, action.Kind == "ascend" ? GameKey.Jump : GameKey.MovementMode, ct);
            var start = context.Execution.Elapsed;
            var stop = start + duration;
            try
            {
                while (context.Execution.Elapsed < stop)
                {
                    var left = stop - context.Execution.Elapsed;
                    if (left <= TimeSpan.FromMilliseconds(120)) { await context.Execution.DelayAsync(left, ct); break; }
                    frame = await RenewAsync(hold, frame, ct);
                    var state = _hud.Read(frame);
                    if (action.Kind == "descend" && state == MountHud.State.Ground)
                    {
                        // 下降途中落地：坐骑已接触地面，这次下降自然结束，不再按住下降键。
                        context.Log("下降途中已落地，本次下降结束");
                        break;
                    }
                    if (state is MountHud.State.Conflict or MountHud.State.Wheel or MountHud.State.Ground or MountHud.State.OnFoot)
                        throw new NavigationException("升降期间骑乘状态发生变化，已松键。");
                }
            }
            finally
            {
                try { hold.Dispose(); }
                finally { liftProgress?.Invoke(context.Execution.Elapsed - start); }
            }
        }
    }

    internal async Task<FlightVelocity> TestMountAsync(CancellationToken token)
    {
        using var deadline = context.Execution.CreateDeadline(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(35));
        var ct = deadline.Token;
        context.Input.ReleaseAll();
        var world = await session.EnsureWorldAsync(ct);
        if (!Flying(world.Frame))
        {
            if (Riding(world.Frame)) await TakeOffAsync(world.Frame, ct);
            else await ExecuteAsync(new RouteAction("mount", "flying"), world.Position?.MapId ?? string.Empty, ct, world);
        }
        session.SetMount(true, true);
        using var reader = new AzurAssistant.Vision.FlightSpeedReader();
        async Task<double> Measure(bool ascend)
        {
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(800), ct);
            var current = await session.WaitAsync(o => o.Page == NavigationPage.World && Flying(o.Frame),
                "试飞确认飞行坐骑", ct, 3, 0, requestFreshFrame: true, observe: session.WorldPageReader);
            var frame = current.Frame;
            var samples = new AzurAssistant.Vision.FlightSpeedReader.VerticalSamples();
            var generation = context.Execution.Generation;
            using (var hold = await context.Input.BeginKeyHoldAsync(frame, ascend ? GameKey.Jump : GameKey.Forward, ct))
            {
                var start = context.Execution.Elapsed;
                var next = TimeSpan.Zero;
                while (context.Execution.Elapsed - start < TimeSpan.FromSeconds(2.4))
                {
                    frame = await RenewAsync(hold, frame, ct);
                    if (context.Execution.Generation != generation) throw new ObservationInvalidatedException();
                    if (_hud.Read(frame) is MountHud.State.OnFoot or MountHud.State.Wheel) return 0;
                    if (frame.SystemTimestamp >= next)
                    {
                        samples.Add(frame);
                        next = frame.SystemTimestamp + TimeSpan.FromMilliseconds(115);
                    }
                }
            }
            var mode = ascend ? AzurAssistant.Vision.FlightSpeedMode.Ascending : AzurAssistant.Vision.FlightSpeedMode.Horizontal;
            double measured;
            try { measured = (await samples.VerifyAsync(reader, mode, frame, ct)).Speed; }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                context.Log($"坐骑速度识别未完成：{ex.Message}");
                return 0;
            }
            context.Log($"坐骑试飞{(ascend ? "上升" : "水平")} {(measured > 0 ? $"{measured:0.##}m/s" : "未取得一秒匀速")}");
            return measured;
        }
        var vertical = await Measure(true);
        var horizontal = await Measure(false);
        return new(horizontal, vertical);
    }

    /// <summary>恢复飞行坐骑（非战斗通用）：读当前画面，不是飞行就起飞（落在地面双击空格 / 步行长按跳跃）直到 HUD 读回 Flying。</summary>
    internal async Task<bool> TryRestoreFlightAsync(string mapId, CancellationToken token, bool recheckOnFocus = false)
    {
        try
        {
            using var budget = context.Execution.CreateDeadline(token);
            // 3 次尝试（每次长按最多 5 秒 + 确认最多 7 秒）外加两次步行 5 秒，给足 55 秒。
            budget.CancelAfter(TimeSpan.FromSeconds(55));
            var ct = budget.Token;
            var world = await session.PrepareRouteAsync(ct, mapId, recoveringStep: true);
            var fresh = await session.WorldForInputAsync(world.Frame, ct);
            var state = _hud.Read(fresh.Frame);
            if (state is MountHud.State.Wheel or MountHud.State.Conflict)
            {
                fresh = await ResolveHudAsync(fresh, ct);
                state = _hud.Read(fresh.Frame);
            }
            if (state == MountHud.State.Flying)
            {
                session.SetMount(true, true);
                return true;
            }
            context.Log($"当前未处于飞行状态（{state}），恢复飞行");
            var airborne = await TakeOffAsync(fresh.Frame, ct, recheckLandingOnFocus: recheckOnFocus);
            session.SetMount(true, true);
            await RebaseAndLiftAsync(airborne, mapId, false, ct);
            context.Log("已恢复飞行坐骑");
            return true;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            context.Log("恢复飞行超时，已松开按键");
            return false;
        }
        catch (ObservationInvalidatedException) when (recheckOnFocus) { throw; }
        catch (Exception ex) when (ex is NavigationException or InputUnavailableException or ObservationInvalidatedException)
        {
            context.Log("未能恢复飞行：" + ex.Message);
            return false;
        }
        catch (OperationCanceledException) { throw; }
    }

    internal async Task<bool> ResetFlightHeightAsync(string mapId, CancellationToken token, RouteAction? activeMount)
    {
        token.ThrowIfCancellationRequested();
        if (activeMount is not { Kind: "mount", MountType: "flying", Slot: >= 1 and <= 8 }) return false;
        using var suspended = session.SuspendAmbientInput is { } suspend ? await suspend(token) : null;
        using var budget = context.Execution.CreateDeadline(token);
        budget.CancelAfter(TimeSpan.FromSeconds(45));
        var ct = budget.Token;
        try
        {
            var world = await session.PrepareRouteAsync(ct, mapId, recoveringStep: true);
            var now = await ResolveHudAsync(await session.WorldForInputAsync(world.Frame, ct), ct);
            switch (_hud.Read(now.Frame))
            {
                case MountHud.State.Flying:
                case MountHud.State.Ground:
                    context.Log("已确认离开障碍，切换为步行以重置飞行高度");
                    await DismountAsync(now, ct);
                    break;
                case MountHud.State.OnFoot:
                    session.SetMount(false);
                    break;
                default:
                    context.Log("未确认骑乘状态，跳过高度重置。");
                    return false;
            }
            await ExecuteAsync(activeMount, mapId, ct);
            return session.Flying;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            context.Log("飞行高度重置超时，已释放按键。");
            return false;
        }
        catch (Exception e) when (e is NavigationException or InputUnavailableException or ObservationInvalidatedException)
        {
            context.Log("未能确认飞行高度重置：" + e.Message);
            return false;
        }
        finally { context.Input.ReleaseAll(); }
    }

    /// <summary>
    /// 卡墙脱离后且累计上升超过阈值（~3 次 5 秒抬升）时的高度重置（坐骑三态分开处理，不能混）：
    /// · 空中（Flying）：按坐骑键下坐骑，角色落地变步行（OnFoot），高度归零；
    /// · 陆地（Ground）：坐骑已在地面，高度已是地面，不按坐骑键（避免多余下坐骑），直接双击空格起飞；
    /// · 下坐骑（OnFoot）：人已在地面，不做下坐骑，直接长按跳跃召唤坐骑。
    /// 处理后统一走 TryRestoreFlightAsync 回到 Flying；被树冠/障碍遮挡召唤不起来时按 W 步行 5 秒再重试。
    /// </summary>
    internal async Task<bool> ResetFlightHeightAsync(string mapId, CancellationToken token, bool routeRecovery = false)
    {
        using var budget = context.Execution.CreateDeadline(token);
        budget.CancelAfter(TimeSpan.FromSeconds(75));
        var ct = budget.Token;
        var landed = false;
        try
        {
            var limit = routeRecovery ? 3 : 1;
            for (var attempt = 1; attempt <= limit; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                await context.Execution.WaitAsync(ct);
                try
                {
                    if (!landed)
                    {
                        await PrepareHeightResetAsync(mapId, ct);
                        landed = true;
                    }
                    if (await TryRestoreFlightAsync(mapId, ct) && session.Flying) return true;
                }
                catch (Exception ex) when (ex is NavigationException or InputUnavailableException)
                {
                    context.Log("重置飞行高度失败：" + ex.Message);
                }
                context.Input.ReleaseAll();
                ct.ThrowIfCancellationRequested();
                if (attempt == limit) break;
                context.Log($"高度重置未确认复飞，保留当前航点，重新定位并重试（第 {attempt+1}/{limit} 次）");
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(600), ct);
            }
            return false;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            context.Log("重置飞行高度超时，已松开按键");
            return false;
        }
        finally { context.Input.ReleaseAll(); }
    }

    private async Task PrepareHeightResetAsync(string mapId, CancellationToken ct)
    {
        var world = await session.PrepareRouteAsync(ct, mapId, recoveringStep: true);
        var fresh = await session.WorldForInputAsync(world.Frame, ct);
        var state = _hud.Read(fresh.Frame);
        if (state is MountHud.State.Wheel or MountHud.State.Conflict)
        {
            fresh = await ResolveHudAsync(fresh, ct);
            state = _hud.Read(fresh.Frame);
        }
        switch (state)
        {
            case MountHud.State.Flying:
                context.Log("坐骑在空中（Flying）：按坐骑键下坐骑，落地重置高度");
                await DismountAsync(fresh, ct);
                break;
            case MountHud.State.Ground:
                context.Log("坐骑在陆地（Ground）：高度已在地面，不下坐骑，直接双击空格起飞");
                session.SetMount(true, false);
                break;
            case MountHud.State.OnFoot:
                context.Log("当前已下坐骑（OnFoot）：高度已在地面，直接长按跳跃召唤坐骑");
                session.SetMount(false);
                break;
            default:
                context.Log($"骑乘状态未确认（{state}）：按骑乘先退出坐骑");
                await DismountAsync(fresh, ct);
                break;
        }
    }

    /// <summary>
    /// 起飞 / 落地后恢复飞行：
    /// ① 已在飞行坐骑上但落在地面（HUD=Ground）：游戏右下角提示「双击空格 起飞」，必须短按空格两次——
    ///    长按空格只会一直压在地上（真机 15:57:48 长按 5 秒两次均未起飞，第三次才侥幸成功）；
    /// ② 步行（OnFoot）：长按空格召唤坐骑（真机多轮验证可用）。
    /// 成功后确认一帧飞行画面。
    /// </summary>
    private async Task<NavigationObservation> TakeOffAsync(FrameSnapshot frame, CancellationToken ct, bool recheckLandingOnFocus = false)
    {
        if (_hud.Read(frame) == MountHud.State.Ground)
        {
            context.Log("坐骑已落地（Ground）：双击空格起飞");
            for (var attempt = 0; attempt < 2; attempt++)
            {
                frame = (await session.WaitAsync(o => o.Page == NavigationPage.World, "双击空格起飞前确认画面",
                    ct, 2.5, 0, minimapOnly: true, requestFreshFrame: true, observe: session.WorldPageReader)).Frame;
                await context.Input.PressKeyAsync(frame, GameKey.Jump, ct);
                await context.Execution.DelayAsync(SpaceDoubleTapGap, ct);
                frame = (await session.WaitAsync(o => o.Page == NavigationPage.World, "双击空格第二次按键前确认画面",
                    ct, 2.5, 0, minimapOnly: true, requestFreshFrame: true, observe: session.WorldPageReader)).Frame;
                await context.Input.PressKeyAsync(frame, GameKey.Jump, ct);
                try
                {
                    return await session.WaitAsync(o => o.Page == NavigationPage.World && _hud.Read(o.Frame) == MountHud.State.Flying,
                        "确认恢复飞行坐骑", ct, 3, 200, NavigationStability.Page, observationOnly: true);
                }
                catch (NavigationWaitTimeoutException) when (attempt == 0)
                {
                    context.Log("双击空格后未读到飞行状态，再双击一次");
                }
            }
            throw new NavigationException("双击空格两次后仍未恢复飞行坐骑（未读到飞行状态）。");
        }
        // 步行（OnFoot）：长按跳跃召唤飞行坐骑；被树冠/障碍遮挡时 5 秒召唤不起来，
        // 就按 W 步行 5 秒离开遮挡处再试，最多 TakeOffAttempts 次（用户口径：无法起飞步行 5 秒重试）。
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                // 长按开始前必须拿一帧新画面：上一次长按/步行结束时的帧早已超过 600ms 帧龄上限
                // （FrameSnapshot.NavigationInputMaxAge），直接拿它 BeginKeyHoldAsync 会抛「行动前画面过期」。
                var current = await session.WorldForInputAsync(frame, ct);
                if (Flying(current.Frame)) return current;
                frame = current.Frame;
                using (var hold = await context.Input.BeginKeyHoldAsync(frame, GameKey.Jump, ct))
                {
                    var started = context.Execution.Elapsed;
                    context.Log($"复飞第 {attempt} 次已按住空格，起始帧 {frame.Id}");
                    var flying = false;
                    while (context.Execution.Elapsed - started < JumpHoldTimeout)
                    {
                        frame = await RenewAsync(hold, frame, ct);
                        if (_hud.Read(frame) == MountHud.State.Flying)
                        {
                            flying = true;
                            break;
                        }
                    }
                    context.Log($"复飞第 {attempt} 次长按 {(context.Execution.Elapsed-started).TotalSeconds:F2} 秒，读到飞行={flying}");
                    if (!flying)
                        throw new NavigationException($"长按跳跃 {JumpHoldTimeout.TotalSeconds:g} 秒未恢复飞行坐骑（未读到飞行状态），已松开按键。");
                }
                return await session.WaitAsync(o => o.Page == NavigationPage.World && _hud.Read(o.Frame) == MountHud.State.Flying,
                    "确认恢复飞行坐骑", ct, 7, 200, NavigationStability.Page, observationOnly: true);
            }
            catch (ObservationInvalidatedException) when (!recheckLandingOnFocus && attempt < TakeOffAttempts && !ct.IsCancellationRequested)
            {
                context.Input.ReleaseAll();
                var fresh = await session.WorldForInputAsync(frame, ct);
                if (_hud.IsFlying(fresh.Frame)) return fresh;
                frame = fresh.Frame;
                context.Log("恢复飞行：窗口已变化，重新观察后重试起飞");
            }
            catch (NavigationException ex) when (attempt < TakeOffAttempts)
            {
                var retry = await session.WorldForInputAsync(frame,ct);
                if (Flying(retry.Frame)) return retry;
                if (attempt == 1 && OnFoot(retry.Frame))
                {
                    context.Log("召唤未成功，按 S 后退约 0.9 秒离开墙面，再次召唤");
                    frame = await BackOffForSummonAsync(retry.Frame,ct);
                    continue;
                }
                context.Log($"无法起飞（{ex.Message}）：斜走（W+A/W+D）{WalkBeforeRetry.TotalSeconds:g} 秒离开遮挡处后重试（第 {attempt + 1}/{TakeOffAttempts} 次）");
                frame = await WalkAsync(retry.Frame, ct, WalkBeforeRetry, attempt);
            }
        }
    }

    private async Task<FrameSnapshot> BackOffForSummonAsync(FrameSnapshot frame,CancellationToken token)
    {
        var generation = context.Execution.Generation;
        for (var i=0; i<2; i++)
        {
            token.ThrowIfCancellationRequested();
            if (generation != context.Execution.Generation || !context.Execution.IsObservationCurrent(frame)
                || !NavigationSession.Fresh(frame,350) || !session.HasTravelHud(frame)) throw new ObservationInvalidatedException();
            if (Flying(frame)) return frame;
            if (!OnFoot(frame)) throw new NavigationException("后退时步行状态已改变，停止移动");
            await context.Input.HoldKeyAsync(frame, GameKey.Backward, TimeSpan.FromMilliseconds(450), token);
            frame = await NextHoldFrameAsync(frame,token);
        }
        await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(200),token);
        var fresh = await session.WorldForInputAsync(frame,token);
        if (generation != context.Execution.Generation || !frame.SameViewport(fresh.Frame)) throw new ObservationInvalidatedException();
        return fresh.Frame;
    }

    /// <summary>
    /// 无法起飞时步行一会儿（离开树冠/障碍遮挡处），返回步行后的新画面。
    /// 正面按 W 撞墙是走不动的：卡墙时只要斜走（W+A / W+D）就能沿墙滑动，所以这里直接斜走；
    /// 每走 <see cref="WalkProbe"/> 核对一次小地图坐标，一个时段内没挪动就换另一侧斜走，
    /// 两侧都走不动（<see cref="WalkBackoff"/>）再按 S 后退脱离墙角。
    /// 时长只按「按键斜走的累计时间」算，探测定位的耗时不计入；返回前刷新帧，
    /// 否则返回的帧早已过期，TakeOffAsync 下一轮 BeginKeyHoldAsync 必抛「行动前画面过期」。
    /// </summary>
    private async Task<FrameSnapshot> WalkAsync(FrameSnapshot frame, CancellationToken ct, TimeSpan duration, int attempt = 1)
    {
        var fresh = await session.WorldForInputAsync(frame, ct);
        var current = fresh.Frame;
        // 第 1/3 次往左斜走、第 2 次往右斜走，别一直撞同一侧。
        var side = attempt % 2 == 0 ? GameKey.Right : GameKey.Left;
        var walked = TimeSpan.Zero;
        var stuck = 0;
        context.Log($"无法起飞后步行离开遮挡处：斜走 W+{(side == GameKey.Left ? "A" : "D")} {duration.TotalSeconds:g} 秒");
        while (walked < duration)
        {
            var slice = duration - walked;
            if (slice > WalkProbe) slice = WalkProbe;
            if (slice <= TimeSpan.Zero) break;
            var before = await TryReadWalkPositionAsync(ct);
            current = (await session.WorldForInputAsync(current, ct)).Frame;
            // 注意：长按期间 renew 只读新帧，不能在这里调 hold.RefreshAsync ——
            // ContinuousLease.LongPressAsync 整个执行期都占着输入协调器的 action 信号量，再经包装的 hold 走一遍 ActAsync
            // 会自锁（真机 21:33:51 起 WalkAsync 卡 49 秒直到 55 秒预算超时、角色完全不动）。后端每次 renew 后会自己 RefreshAsync。
            using (var hold = await context.Input.BeginKeyHoldAsync(current, GameKey.Forward, ct))
            {
                await hold.LongPressAsync(current, side, slice,
                    (previous, token) => NextHoldFrameAsync(previous, token), ct);
            }
            walked += slice;
            if (before is not { } origin) continue;
            if (await TryReadWalkPositionAsync(ct) is not { } now || !now.SameMap(origin)) continue;
            var movedMeters = now.DistanceTo(origin) * CoordinateMover.MetersPerPixel(origin);
            if (movedMeters >= WalkMovedMeters)
            {
                stuck = 0;
                continue;
            }
            stuck++;
            if (stuck >= 2)
            {
                // 两侧斜走都走不动 → 按 S 后退离开墙角（同样用只读帧的 renew，避免重入输入锁）。
                context.Log($"步行两侧斜走（W+A/W+D）都没走动：按 S 后退 {WalkBackoff.TotalSeconds:g} 秒离开墙角");
                current = (await session.WorldForInputAsync(current, ct)).Frame;
                using (var back = await context.Input.BeginKeyHoldAsync(current, GameKey.Forward, ct))
                {
                    await back.BackpedalAsync(current, WalkBackoff,
                        (previous, token) => NextHoldFrameAsync(previous, token), ct);
                }
                walked += WalkBackoff;
                stuck = 0;
            }
            var other = side == GameKey.Left ? GameKey.Right : GameKey.Left;
            context.Log($"步行卡墙：斜走 W+{(side == GameKey.Left ? "A" : "D")} {slice.TotalSeconds:0.#} 秒位置只挪了 {movedMeters:0.#} 米（< {WalkMovedMeters:0.#} 米），改 W+{(other == GameKey.Left ? "A" : "D")} 再走");
            side = other;
        }
        context.Log($"步行离开遮挡处结束（斜走累计 {walked.TotalSeconds:0.#} 秒）");
        return (await session.WorldForInputAsync(current, ct)).Frame;
    }

    /// <summary>长按期间续期用的新帧：只等 60 ms 取一帧新画面并核对同视口，不调用包装的 hold.RefreshAsync（会重入输入锁自锁）。</summary>
    private async Task<FrameSnapshot> NextHoldFrameAsync(FrameSnapshot previous, CancellationToken token)
    {
        await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(60), token);
        var next = await context.Frames.ReadForInputCheckAsync(previous.SystemTimestamp, token);
        if (next is null || next.Id <= previous.Id || !previous.SameViewport(next)) throw new ObservationInvalidatedException();
        return next;
    }

    /// <summary>读一次当前小地图坐标（步行卡墙检测用）；1 秒内读不到返回 null，不打断步行，也不计入 5 秒斜走预算。</summary>
    private async Task<MapPosition?> TryReadWalkPositionAsync(CancellationToken ct)
    {
        using var budget = context.Execution.CreateDeadline(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(1));
        try { return (await session.LocateMinimapAsync("步行时核对位置", budget.Token, observationOnly: true)).Position; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (NavigationException) { return null; }
    }

    private async Task RecoverWheelAsync(CancellationToken token)
    {
        // 只有本次上骑曾按住 T 且未完成，才允许处理遗留轮盘。
        if (_wheelRecovery == WheelRecovery.Check)
        {
            var first = await session.WaitAsync(o => o.Page == NavigationPage.World, "恢复时检查骑乘轮盘", token,
                3, 0, NavigationStability.Page, requestFreshFrame: true, observe: session.WorldPageReader);
            var wheel = _hud.ReadWheel(first.Frame);
            if (!wheel.Open) return;

            var current = await session.WorldForInputAsync(first.Frame, token);
            var next = _hud.ReadWheel(current.Frame);
            if (!next.Open) return;
            if (wheel.Tab == MountHud.WheelTab.Unknown || next.Tab != wheel.Tab
                || wheel.Center is not { } center || next.Center is not { } latest
                || Math.Abs(center.X - latest.X) > 3 || Math.Abs(center.Y - latest.Y) > 3)
                throw new NavigationException($"骑乘轮盘状态不稳定，未发送退出操作。{wheel.Diagnostic} → {next.Diagnostic}");

            // 退出结果不明时只复核画面，避免重复 Esc 打开菜单。
            _wheelRecovery = WheelRecovery.Closing;
            await context.Input.PressKeyAsync(current.Frame, GameKey.Escape, token);
            context.Log("恢复上骑前已尝试收起轮盘，重新确认骑乘状态");
        }

        await session.WaitAsync(o => o.Page == NavigationPage.World && !_hud.IsWheelOpen(o.Frame)
            && (OnFoot(o.Frame) || Riding(o.Frame)), "确认轮盘已收起", token, 3, 180,
            NavigationStability.Page, requestFreshFrame: true, observe: session.WorldPageReader);
    }

    private async Task<(FrameSnapshot Frame, ClientPoint Point)> WaitForSlotAsync(
        IContinuousKeyHold hold, FrameSnapshot frame, int slot, CancellationToken token)
    {
        using var deadline = context.Execution.CreateDeadline(token);
        deadline.CancelAfter(WheelTimeout);
        var start = context.Execution.Elapsed;
        var generation = context.Execution.Generation;
        ClientPoint? previous = null;
        var reason = "未取得新的轮盘画面";
        try
        {
            while (true)
            {
                var next = await RenewAsync(hold, frame, deadline.Token);
                if (generation != context.Execution.Generation || next.SystemTimestamp <= frame.SystemTimestamp
                    || !context.Execution.IsObservationCurrent(next) || !NavigationSession.Fresh(next))
                    throw new ObservationInvalidatedException();
                frame = next;
                if (context.Execution.Elapsed - start < TimeSpan.FromSeconds(2)) continue;
                var wheel = _hud.ReadWheel(frame);
                if (wheel.Tab == MountHud.WheelTab.Vehicle)
                    throw new NavigationException("骑乘轮盘当前为载具页，未点击栏位。请切换到坐骑页。");
                var point = wheel.MountSlot(slot);
                if (point is { } current && previous is { } last
                    && Math.Abs(last.X - current.X) <= 3 && Math.Abs(last.Y - current.Y) <= 3)
                {
                    deadline.Token.ThrowIfCancellationRequested();
                    return (frame, current);
                }
                previous = point;
                reason = wheel.Center is null ? $"未识别到编辑轮盘提示，匹配分数 {wheel.Score:F3}"
                    : point is null ? $"未确认坐骑页选中（{wheel.Diagnostic}）" : "轮盘位置尚未稳定";
            }
        }
        catch (OperationCanceledException) when (deadline.Token.IsCancellationRequested && !token.IsCancellationRequested)
        {
            throw new NavigationException($"骑乘轮盘识别超时（{WheelTimeout.TotalSeconds:g} 秒，栏位 {slot}）：{reason}，未点击。");
        }
    }

    private async Task<NavigationObservation> ResolveHudAsync(NavigationObservation initial, CancellationToken token,
        MapPosition? routeStart = null)
    {
        var state = _hud.Read(initial.Frame);
        if (state is not (MountHud.State.Wheel or MountHud.State.Conflict or MountHud.State.Riding)) return initial;
        var reason = state switch
        {
            MountHud.State.Wheel => "骑乘轮盘仍处于打开状态",
            MountHud.State.Conflict => "坐骑类型标识冲突",
            _ => "未确认坐骑类型"
        };
        // A world-page check alone does not carry the coordinates needed by the route start.
        return await session.WaitAsync(o => o.Page == NavigationPage.World &&
            (routeStart is null || o.Position is { } fix && fix.SameMap(routeStart)) &&
            _hud.Read(o.Frame) is MountHud.State.OnFoot or MountHud.State.Flying or MountHud.State.Ground,
            reason + "，等待新画面", token, 3, 180, NavigationStability.Page,
            requestFreshFrame: true, observe: routeStart is null ? session.WorldPageReader : session.MinimapReader);
    }

    // A flight waypoint can be reached on the near edge of its cruise radius. Before releasing
    // the mount over a narrow platform, measure the remaining displacement while hovering.
    internal async Task<FrameSnapshot> CenterLandingAsync(MapPosition target, double radius, MapPosition? ground,
        FrameSnapshot reference, CancellationToken token, Func<MapPosition,bool>? resumePath = null)
    {
        var generation = context.Execution.Generation;
        var after = reference.SystemTimestamp;
        // WASD follows the camera. A pulse turns the mount independently of the camera.
        double? camera = null;
        double? lastHeading = null;
        double? lastCommand = null;
        int turningSamples = 0;
        var best = double.PositiveInfinity;
        var stalls = 0;
        for (var step = 0; ; step++)
        {
            var pose = await session.WaitAsync(o => o.Page == NavigationPage.World &&
                !o.IsAnchorRelative && !o.HasPendingPosition && o.Position is { } p && p.SameMap(target) &&
                (o.FacingDegrees.HasValue || p.DistanceTo(target) <= radius) && _hud.IsFlying(o.Frame), "下骑前复核悬停落点", token,
                3, 350, NavigationStability.Stationary, minimapOnly: true, requestFreshFrame: true, capturedAfter: after);
            var fix = pose.Position!;
            var distance = fix.DistanceTo(target);
            var frame = await session.ShortStepFrameAsync(pose, token);
            if (context.Execution.Generation != generation || !frame.SameViewport(reference) ||
                !_hud.IsFlying(frame) || !context.Execution.IsObservationCurrent(frame))
                throw new ObservationInvalidatedException();
            // Missing heading may not authorize movement. A centered, stationary mount needs no pulse.
            if (pose.FacingDegrees is not { } arrow)
            {
                if (distance > radius) throw new ObservationInvalidatedException();
                context.Log($"悬停落点已停稳，距目标 {distance:F1} 像素，未读取到朝向，不再微调");
                return frame;
            }
            var heading = arrow - 90;
            var origin = fix;
            var aim = target;
            if (distance <= radius && ground is not null && target.DistanceTo(ground) <= radius)
            {
                // Dismounting carries the rider forward. Only use this estimate to decide whether
                // another hover adjustment is needed. The ground waypoint still requires a fresh fix.
                const double forward = 1.8;
                var radians = heading * Math.PI / 180;
                origin = fix with { X = fix.X + forward * Math.Cos(radians), Y = fix.Y + forward * Math.Sin(radians) };
                aim = ground;
                distance = origin.DistanceTo(aim);
            }
            context.Log($"悬停落点复核 ({fix.X:F1}, {fix.Y:F1})，悬停偏差 {fix.DistanceTo(target):F1}，复核偏差 {distance:F1} 像素，朝向 {heading:F0}°");
            if (distance <= radius) return frame;
            camera ??= heading;
            var turnImproved = lastCommand is { } command && lastHeading is { } prior &&
                Math.Abs(CameraSteering.Difference(command, heading)) + 15 < Math.Abs(CameraSteering.Difference(command, prior));
            // The first pulses can rotate a mount through the opposite heading before it translates.
            // Give only measurable turns a bounded allowance. Keep the absolute platform limit.
            var approaching = distance < best - .4;
            if (approaching) turningSamples = 0;
            var turning = turnImproved && distance < best + 2.5 && turningSamples < 4;
            if (turning) turningSamples++;
            stalls = approaching || turning ? 0 : stalls + 1;
            if ((resumePath is null ? distance > 12 : !resumePath(fix)) || step >= 10 || stalls >= 2)
                throw new LandingAlignmentException(resumePath is null ? "未能在平台落点范围内停稳，已停止下骑。" : "续跑换点无进展或通道受阻，保持骑乘，保留原断点。");
            best = Math.Min(best, distance);
            var bearing = CameraSteering.Bearing(origin, aim);
            var angle = CameraSteering.Difference(bearing, camera.Value);
            var (key, offset) = Math.Abs(angle) <= 45 ? (GameKey.Forward, 0) : Math.Abs(angle) >= 135
                ? (GameKey.Backward, 180) : angle > 0 ? (GameKey.Right, 90) : (GameKey.Left, -90);
            // At a near reversal the mount can swing through either side. Start the
            // turn on the target side before committing to a backward pulse.
            var reverse = step == 0 && key == GameKey.Backward && Math.Abs(angle) >= 135;
            if (reverse)
            {
                key = angle > 0 ? GameKey.Right : GameKey.Left;
                offset = angle > 0 ? 90 : -90;
            }
            lastCommand = camera.Value + offset;
            lastHeading = heading;
            var turn = Math.Abs(CameraSteering.Difference(lastCommand.Value, heading));
            var along = distance * Math.Cos((angle - offset) * Math.PI / 180);
            var ms = (int)Math.Clamp(110 + along * 15 + turn * 1.1, 125, 315);
            if (reverse) ms = 200;
            else if (turn >= 55) ms = Math.Min(ms, 215);
            context.Log($"悬停微调 {step + 1}，{key} {ms}ms，待转 {turn:F0}°");
            await context.Input.HoldKeyAsync(frame, key, TimeSpan.FromMilliseconds(ms), token);
            after = System.Diagnostics.Stopwatch.GetElapsedTime(0);
        }
    }

    internal async Task DismountAsync(NavigationObservation world, CancellationToken token,
        (MapPosition Target, double Radius, MapPosition? Ground)? landing = null, Func<MapPosition,bool>? resumeCheck = null)
    {
        await context.Execution.DelayAsync(TransitionDelay, token);
        var fresh = await session.WorldForInputAsync(world.Frame, token);
        var frame = (await ResolveHudAsync(fresh, token)).Frame;
        if (!Riding(frame))
        {
            if (!OnFoot(frame)) throw new NavigationException("未确认当前骑乘状态，已停步。");
            session.SetMount(false);
            await RecordGroundAsync(world.Position, token);
            return;
        }
        if (landing is { } site)
            frame = await CenterLandingAsync(site.Target, site.Radius, site.Ground, frame, token);
        if (resumeCheck is not null)
        {
            var pose = await session.WaitAsync(o => o is {Page:NavigationPage.World, Position:not null, HasPendingPosition:false, IsAnchorRelative:false}
                && o.Frame.SameViewport(frame) && Flying(o.Frame), "续跑下骑前复核",token,3,180,NavigationStability.Stationary,
                minimapOnly:true,requestFreshFrame:true);
            if (!resumeCheck(pose.Position!)) throw new LandingAlignmentException("续跑下骑前落点已偏移，保持骑乘并保留断点。");
            frame=pose.Frame;
        }
        await context.Input.PressKeyAsync(frame, GameKey.Mount, token);
        session.Altitude?.Invalidate();
        await context.Execution.DelayAsync(TransitionDelay, token);
        await session.WaitAsync(o => o.Page == NavigationPage.World && _hud.ConfirmDismount(o.Frame),
            "确认结束骑乘", token, 7, 200, NavigationStability.Page, observationOnly: true, requestFreshFrame: true);
        session.SetMount(false);
        await RecordGroundAsync(world.Position, token);
    }

    private async Task RecordGroundAsync(MapPosition? previous, CancellationToken token)
    {
        if (session.Altitude is not { } altitude) return;
        altitude.Invalidate();
        try
        {
            var landed = await session.WaitAsync(o => o.Page == NavigationPage.World && o.Position is { } p
                    && !o.IsAnchorRelative && !o.HasPendingPosition && (previous is null || p.SameMap(previous)) && OnFoot(o.Frame),
                "下骑后确认当前地面", token, 2.5, 250, NavigationStability.Stationary,
                minimapOnly:true, observationOnly:true, requestFreshFrame:true);
            altitude.RecordLanded(landed.Position!);
        }
        catch (NavigationWaitTimeoutException) { context.Log("下骑后定位尚未稳定，旧高度已清除"); }
    }

    private async Task<FrameSnapshot> RenewAsync(IContinuousKeyHold hold, FrameSnapshot previous, CancellationToken token)
    {
        await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(60), token);
        var next = await context.Frames.ReadForInputCheckAsync(previous.SystemTimestamp, token);
        if (next is null || next.Id <= previous.Id || !previous.SameViewport(next)) throw new ObservationInvalidatedException();
        await hold.RefreshAsync(next, token);
        return next;
    }
}
