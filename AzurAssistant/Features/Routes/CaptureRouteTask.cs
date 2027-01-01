using System.IO;
using AzurAssistant.Contracts;
using AzurAssistant.Features.WorldMap;
using AzurAssistant.Game.Navigation;
using AzurAssistant.Game.Interaction;
using AzurAssistant.Runtime;

namespace AzurAssistant.Features.Routes;

public sealed class CaptureRouteTask(INavigationRecognizer recognizer, RouteDefinition route,
    Action<NavigationStatus> report, IPickupRecognizer? pickup = null, bool autoPickup = false, int retryCount = 0, string? logDirectory = null, CombatTemplate? combat = null) : IGameTask
{
    // 手动升高路线返航后只保留当前平飞段的估计海拔。连续的新定位只更新位置和时间。
    internal readonly record struct ReturnFlight(CruiseAltitude.AirborneFix Fix, FrameSnapshot Frame)
    {
        internal ReturnFlight? Advance(NavigationObservation observation, int generation, TimeSpan now)
        {
            var next = observation.Frame;
            if (observation is not { Page: NavigationPage.World, Position: { } here, IsAnchorRelative: false, HasPendingPosition: false }
                || (observation.DisplayedMapId is { } id && id != here.MapId)
                || !Fix.CanContinueAt(here, generation, now) || !next.SameViewport(Frame)
                || next.Id <= Frame.Id || next.SystemTimestamp <= Frame.SystemTimestamp
                || next.SystemTimestamp - Frame.SystemTimestamp > TimeSpan.FromSeconds(3)) return null;
            return new(Fix with { Position = here, Stamp = now }, next);
        }
    }

    internal const string SpecialKiboStopMessage = "已发现特殊奇波，任务已停止";

    // 已记住脱困步骤的点和精准落脚点都要逐点移动，包括从第 0 步开始脱困的点。
    internal static (bool CanCruise, int PreferredFlightStep) FlightPointPlan(RoutePoint point) =>
        (point is { Action: null, TeleportId: null, X: not null, Y: not null, EscapeStep: null, PreciseLanding: false },
            point.EscapeStep ?? -1);

    internal static readonly TimeSpan SpecialKiboMapSettle = TimeSpan.FromMilliseconds(300);
    internal RouteMountSpeeds MountSpeeds { get; set; } = new();
    internal FlightTurnCalibration? FlightCalibration { get; init; }
    internal bool RecordRouteEggs { get; init; } = true;
    internal bool ScanEggs => RecordRouteEggs && route.MarkEggs == true;
    internal static CaptureRouteMarkerFound? FilterScene(CaptureRouteMarkerFound found, bool eggs, bool kibo)
    {
        eggs &= found.Egg;
        kibo &= found.Kibo;
        if (!eggs && !kibo) return null;
        if (eggs == found.Egg && kibo == found.Kibo) return found;
        return new(found.World, found.Detected, eggs, kibo, found.DetectedPosition,
            eggSceneMeters: eggs ? found.EggSceneMeters : null, kiboSceneMeters: kibo ? found.KiboSceneMeters : null,
            eggMatches: eggs ? found.EggMatches : [], kiboMatches: kibo ? found.KiboMatches : []);
    }
    internal bool ScreenshotOnSpecialKibo { get; init; } = true;
    internal bool StopOnSpecialKibo { get; init; }
    internal bool AutoCatchSpecialKibo { get; init; }
    internal bool AllowCaptureNearBoss { get; init; }
    internal RouteTraceRecording? Trace { get; init; }
    internal int TracePointOffset { get; init; }
    internal RouteDefinition? CheckpointRoute { get; init; }
    /// <summary>断点继续：非空时跳过前面的点位，先自动飞往断点记录的失败坐标，再从断点点位往下跑。</summary>
    internal CaptureRouteResumeState? Resume { get; set; }
    /// <summary>卡墙脱离自动修正的持久化回调：点位 escapeStep 写入内存后由它写回路线源文件（随路线保存/分享）。</summary>
    internal Action<RouteDefinition>? PersistEscape { get; init; }
    public string Id => "route-run";
    public string Name => "运行路线 · " + route.Name;
    private bool _noGold;
    public async Task<TaskResult> ExecuteAsync(TaskContext context, CancellationToken token)
    {
        _noGold = false;
        var whole = CheckpointRoute ?? (Resume is null ? null : route);
        if (Resume is not null && (TracePointOffset != 0 || !Resume.Matches(route, recognizer.Maps)))
            return new(false, "路线内容已变化或断点无效，请重新运行路线。");
        if (whole is not null && (TracePointOffset < 0 || whole.Points.Count - route.Points.Count != TracePointOffset ||
            !ReferenceEquals(whole, route) && !whole.Points.Skip(TracePointOffset).SequenceEqual(route.Points)))
            return new(false, "路线进度与原路线不一致，已停止。");

        var store = whole is null ? null : CaptureRouteResumeStore.ForCurrentUser();
        var progress = new CaptureRouteRunProgress();
        if (whole is not null)
            progress.Escapes = new CaptureRouteEscapePreferences(whole, CaptureRouteAutoFixStore.ForCurrentUser(whole), progress);
        var completed = false;
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                token.ThrowIfCancellationRequested();
                await context.Execution.WaitAsync(token);
                try
                {
                    var result = await RunOnceAsync(context, token, progress);
                    completed = result.Success;
                    return result;
                }
                catch (RouteCombatException ex) { return new(false, ex.Message); }
                catch (NavigationException ex) when (attempt < retryCount && !progress.UnconfirmedInput &&
                    Resume is null && ex is not CaptureCruiseStopUnconfirmedException and not CaptureResourceException &&
                    ex is not CoveredTeleportException and not TeleportRecoveryException and not CaptureWallStuckException and not CaptureLandingAlignmentException)
                {
                    context.Log($"路线“{route.Name}”失败，将重新确认起点后重试（{attempt + 1}/{retryCount}）：{ex.Message}");
                }
                catch (NavigationException ex) { return new(false, ex.Message); }
            }
        }
        finally
        {
            // Wait until all internal retries finish. A failed approach to a saved position keeps the old checkpoint.
            if (store is not null && whole is not null && (completed || progress.Index >= 0))
            {
                if (!completed && progress.Checkpoint(whole, recognizer.Maps) is { } next)
                    context.Log(store.Save(next)
                        ? $"已保存路线断点：{whole.Name}，下一步 {next.PointIndex + 1}/{whole.Points.Count}，位置 ({next.X:F1}, {next.Y:F1})"
                        : "路线断点写入失败，请检查数据目录权限或文件占用。");
                else
                {
                    if (progress.UnconfirmedInput) context.Log("当前步骤操作结果未确认，为避免重复执行，不保留本次路线断点。");
                    if (!store.ClearMatching(whole)) context.Log("旧路线断点未能清除，请勿继续该断点。");
                }
            }
            progress.Escapes?.Flush(context.Log);
        }
    }

    internal static TimeSpan DeadlineAfterMapFix(double distance, TimeSpan elapsed, TimeSpan expires, ref double bestDistance)
    {
        if (!double.IsFinite(distance) || distance < 0 || distance > bestDistance - 6 || elapsed >= expires) return expires;
        var first = double.IsPositiveInfinity(bestDistance);
        bestDistance = distance;
        if (first) return expires;
        return TimeSpan.FromSeconds(Math.Max(expires.TotalSeconds, Math.Min(300, elapsed.TotalSeconds + 45)));
    }

    private async Task<TaskResult> RunOnceAsync(TaskContext context, CancellationToken token, CaptureRouteRunProgress progress)
    {
        var firstMap = route.Validate(recognizer.Maps);
        try { route.RequireRunnable(); }
        catch (System.IO.InvalidDataException ex) { return new(false, ex.Message); }
        var flightPath = route;
        using var altitude = route.TerrainFlight is not null
            ? new CruiseAltitude(flightPath, context, MountSpeeds, token) : null;
        progress.EstimatedHeightMeters = null;
        Trace?.Break();
        var navigationContext = context;
        var switchGate = route.CharacterSwitchEnabled == true ? new RouteSwitchGate(context.Execution) : null;
        var watch = route.AutoCombat == true ? new RouteCombat(context, combat ?? CombatTemplates.Default, recognizer.HasTravelHud) : null;
        if (watch is not null) context = context with { Frames = watch };
        var tracingTeleport = false;
        var calibration = FlightCalibration;
        var activeMapId = firstMap.Id;
        NavigationSession CreateSession() => new(context, recognizer, ObserveStatus)
        {
            RecoveryMapId = activeMapId,
            FlightCalibration = calibration,
            CruiseSpeed = MountSpeeds.CruiseSpeedForSteering,
            Altitude = altitude,
            SuspendAmbientInput = switchGate is null ? null : switchGate.SuspendAsync,
            ObserveConfirmedPosition = ObservePosition,
            LocalizationInterrupted = Trace is { } recording ? recording.Break : null
        };
        NavigationObservation? resumeFix = null;
        void ObserveStatus(NavigationObservation status)
        {
            if (status is { Page: NavigationPage.World, Position: { } seen, HasPendingPosition: false, IsAnchorRelative: false })
            {
                progress.Position = seen;
                resumeFix = status;
            }
            report(new(status.Position, status.Frame.CapturedAt, status.Diagnostic, status.FacingDegrees));
        }
        void ObservePosition(MapPosition position)
        {
            if (tracingTeleport) Trace?.Break();
            Trace?.Observe(position);
        }
        async ValueTask<IDisposable?> SuspendSwitchAsync(CancellationToken cancellation)
            => switchGate is null ? null : await switchGate.SuspendAsync(cancellation);
        var session = CreateSession();
        // 自动巡航进行中标记：定时切换角色只在巡航期间生效。
        var cruiseActive = new CruiseActive();
        using var pulseStop = switchGate is null ? null : CancellationTokenSource.CreateLinkedTokenSource(token);
        var pulse = switchGate is null ? null : new CaptureRouteSwitchPulse(navigationContext,
            TimeSpan.FromSeconds(route.CharacterSwitchSeconds!.Value), switchGate, recognizer.HasTravelHud,
            () => cruiseActive.Value, () => altitude?.RecordScan()).RunAsync(pulseStop!.Token);
        // 遇到蛋/特殊奇波不再停下：现场截图立即保存，小地图方向推算、匹配刷新点并加入追踪队列都在后台继续，
        // 路线保持按住 W 前进、不开地图、不松键，用最短时间跑完全程。
        void SaveMarkerScene(CaptureRouteMarkerFound found)
        {
            if (found.Kibo) Trace?.FoundSpecialKibo(found.DetectedPosition);
            var scene = FilterScene(found, ScanEggs, ScreenshotOnSpecialKibo);
            if (scene is null) return;
            found = scene;
            try
            {
                var saved = CaptureRouteMarkers.SaveWorld(logDirectory, found, out var duplicateOf);
                if (saved is null)
                {
                    var at = found.DetectedPosition is { } p ? $"坐标 ({p.X:F1}, {p.Y:F1}) " : "";
                    navigationContext.Log($"识别到{(found.Egg ? "奇波蛋" : "特殊奇波")}，但{at}与已记录「{duplicateOf}」重复，不重复记录");
                    return;
                }
                navigationContext.Log($"已保存标记截图：{string.Join("、", saved.Stems)}（现场）");
            }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
            { navigationContext.Log("特殊标记的现场截图保存失败：" + ex.Message); }
        }
        // 声明在 try 外：卡墙停（CaptureWallStuckException）的 catch 要清零高度预算与卡墙记忆。
        // 飞行高度预算：整条线路累计上升时长，供「脱离成功后落地重置高度」独立流程使用。
        var flightHeight = new CaptureFlightHeightBudget();
        if (altitude is not null) altitude.ObstacleBudget = flightHeight;
        // 卡墙进度记忆：跨 mover 重建（重试 / 3 分钟超时 / 落地重置 / 遇敌）沿用同一处点位的连续抬升计数与受阻点，
        // 换点位 / 确认脱离 / 落地重置时清零，避免「重建一次就回第 1 次抬升」导致永远判不了卡墙。
        var obstacleMemo = new CaptureFlightObstacleMemo();
        try
        {
            if (autoPickup && pickup is null) throw new NavigationException("自动拾取能力未装配，路线未启动。");
            var collector = autoPickup ? new NavigationPickup(context, pickup!) : null;
            var detour = new KiboDetour();
            MapPosition? catchTarget = null;
            RouteAction? activeMount = null;
            var pending = new KiboDetour.Pending();
            bool saveAfterStop = false;
            // 手动升高路线只在传送落点确认后，按本次实际按键时长累计相对高度。
            MapPosition? launch = null;
            int launchGeneration = -1;
            double liftSeconds = 0;
            CruiseAltitude.AirborneFix? manualFix = null;
            ReturnFlight? returned = null;
            var autoCapture = route.MarkKibo == true && AutoCatchSpecialKibo && !_noGold;
            CaptureRouteMarkerFound? TryDepart(NavigationObservation current)
            {
                if (!autoCapture || !pending.Active) return null;
                var available = !flightHeight.PendingReset && session.MovementTarget is not null
                    && activeMount is not { MountType: not "flying" } && switchGate?.CanSwitch != false
                    && context.Execution.IsObservationCurrent(current.Frame) && NavigationSession.Fresh(current.Frame);
                var candidate = pending.Take(current, context.Execution.Generation, available);
                if (candidate is null)
                {
                    if (!pending.Active) context.Log("特殊奇波候选已过期或视口变化，等待重新识别");
                    return null;
                }
                catchTarget = detour.Select(candidate,context.Execution.Elapsed,
                    p => BossCaptureZone.Exclude(p, AllowCaptureNearBoss, context.Log));
                if (catchTarget is { } destination && destination.MapId != "200000")
                {
                    try
                    {
                        if (destination.MapId is not ("100000" or "101000") || !TerrainPacks.Installed(destination.MapId))
                            throw new System.IO.InvalidDataException("当前区域没有可用的内置地形数据。");
                        var travel = KiboTravel.For(navigationContext);
                        var surface = travel.Map(destination.MapId);
                        manualFix = null;
                        if (session.Flying && altitude is null)
                        {
                            MountSpeeds.UseForResume();
                            var speed = MountSpeeds.Speed;
                            if (launch is not null && surface is not null && launchGeneration == context.Execution.Generation
                                && current.Position is { } nowAt && launch.SameMap(nowAt) && liftSeconds is > 0 and <= 30
                                && KiboSightline.Ground(surface,launch) is { } ground)
                            {
                                var height = ground + new TerrainFlightSettings().TakeoffHeightMeters + liftSeconds * speed.VerticalMetersPerSecond;
                                if (travel.CanLower(nowAt, height, 1))
                                    manualFix = new(nowAt, height, launchGeneration, context.Execution.Elapsed, speed);
                            }
                            if (manualFix is { } initial)
                                context.Log($"手动升高 {liftSeconds:F2} 秒，离航估计海拔 {initial.Height:F1} 米");
                            else if (returned is { } rejoined && ReferenceEquals(current.Frame, rejoined.Frame)
                                && current.Position is { } position && position == rejoined.Fix.Position
                                && rejoined.Fix.CanContinueAt(position, context.Execution.Generation, context.Execution.Elapsed)
                                && travel.CanLower(position, rejoined.Fix.Height, 1))
                            {
                                manualFix = rejoined.Fix;
                                context.Log($"返航后连续飞行已复核，再次离航估计海拔 {rejoined.Fix.Height:F1} 米");
                            }
                            else throw new System.IO.InvalidDataException("本次飞行没有可复核的离航高度。");
                        }
                    }
                    catch (Exception ex) when (ex is System.IO.IOException or System.IO.InvalidDataException
                        or UnauthorizedAccessException or System.Text.Json.JsonException or CaptureResourceException)
                    {
                        context.Log($"本区域仅记录特殊奇波，跳过接近和投卡。{ex.Message}");
                        catchTarget = null;
                        return null;
                    }
                }
                if (catchTarget is not null)
                {
                    cruiseActive.Value = false;
                    return candidate;
                }
                context.Log($"特殊奇波候选未通过距离、区域或冷却检查，候选数 {candidate.CatchTargets.Count}");
                return null;
            }
            CaptureRouteMarkerFound? OnMarker(CaptureRouteMarkerFound found)
            {
                if (found.Kibo && StopOnSpecialKibo && !AutoCatchSpecialKibo)
                {
                    SaveMarkerScene(found);
                    return ReactToMarker(found, context, false, true, logDirectory, null, token);
                }
                if (autoCapture && found.Kibo && found.CatchTargets.Count > 0)
                {
                    pending.Set(found,context.Execution.Generation);
                    if (TryDepart(found.World) is { } ready)
                    {
                        saveAfterStop = true;
                        return ready;
                    }
                    if (pending.Active) context.Log("特殊奇波已确认，等待有效定位和可中断航段");
                }
                else if (found.Kibo) context.Log(_noGold ? "本航线已停捕，仅记录特殊奇波" : AutoCatchSpecialKibo ? "特殊奇波缺少有效目标坐标" : "本次路线未开启自动捕捉");
                SaveMarkerScene(found);
                return null;
            }
            var scanKibo = route.MarkKibo == true;
            using var markers = ScanEggs || scanKibo
                ? new CaptureRouteMarkers(ScanEggs, scanKibo, logDirectory,
                    OnMarker, new CaptureRouteMarkers.Counter(TimeSpan.FromSeconds(10), firstKiboFrame: true), context.Log, recognizer.Layout) : null;
            var riding = new CaptureRouteMount(context, session, () => activeMount);
            var lossMonitor = new FlightLossMonitor();
            void ObserveTravel(NavigationObservation observation)
            {
                if (altitude is not null)
                {
                    altitude.AllowGroundRecovery = !flightHeight.PendingReset && activeMount is { MountType: "flying" };
                    if (flightHeight.PendingReset) altitude.AllowValleyLanding = false;
                }
                if (returned is { } prior)
                {
                    var frame = observation.Frame;
                    var state = MountHud.CanRead(frame) ? riding.FlightState(frame) : MountHud.State.Unknown;
                    if (!session.Flying || flightHeight.PendingReset || flightHeight.ClimbSeconds > 0 || flightHeight.ShouldReset
                        || state is MountHud.State.OnFoot or MountHud.State.Ground or MountHud.State.Conflict or MountHud.State.Wheel)
                        returned = null;
                    else if (context.Execution.IsObservationCurrent(frame) && NavigationSession.Fresh(frame)
                        && state == MountHud.State.Flying && session.HasTravelHud(frame))
                        returned = prior.Advance(observation, context.Execution.Generation, context.Execution.Elapsed);
                    if (returned is null) context.Log("平飞已中断或定位不连续，清除返航高度依据");
                }
                if (TryDepart(observation) is { } deferred) throw deferred;
                markers?.Observe(observation, session.Flying && session.MovementTarget is not null ? altitude : null);
                if (session.Flying && session.MovementTarget is not null)
                    riding.CheckFlightLoss(lossMonitor, observation);
            }
            if (altitude is not null && Resume is not null) MountSpeeds.UseForResume();
            else if (altitude is not null && route.Points[0].TeleportId is not null)
            {
                var testMount = new CaptureRouteMount(navigationContext, new NavigationSession(navigationContext, recognizer));
                await MountSpeeds.PrepareAsync(testMount.TestMountAsync, context.Log, token);
            }
            // 自动修正：脱离成功时把脱离步骤写进对应路线点位（随路线保存与分享，不再用独立记忆文件）。
            void RecordFlightEscape(MapPosition target, int step)
            {
                returned = null;
                launch = null;
                progress.Escapes?.Record(target, step);
                if (!route.TryMarkEscapeStep(target, step))
                {
                    context.Log($"自动修正：未能匹配路线点 ({target.X:0.#},{target.Y:0.#})，未保存脱困步骤");
                    return;
                }
                try
                {
                    PersistEscape?.Invoke(route);
                    var saved = PersistEscape is not null ? "已保存到路线，复跑沿用" : "仅在本次路线内记忆";
                    context.Log($"自动修正：点位 ({target.X:0.#},{target.Y:0.#}) 成功脱困步骤 {step+1}，{saved}");
                }
                catch (Exception ex) { context.Log("自动修正写入路线文件失败（本次运行仍生效）：" + ex.Message); }
            }
            var checkInitialRiding = true;
            CaptureCoordinateMover? mover = null;
            MapPosition? finalArrival = null;
            TimeSpan liftApplied = TimeSpan.Zero;
            var stepRetries = 0;
            TeleportAttempt? teleport = null;
            var verifyTeleportMount = false;
            var singleInputStarted = false;
            var checkLastBoundary = watch is not null;
            // 满足巡航点位条件但未处于飞行状态时，只提示一次已改为逐点移动。
            var cruiseSkipLogged = false;
            var rejoinAfterBrake = false;
            int? pendingValleyLaunch = null;
            // 断点继续（可选）：跳过已完成点位，先自动飞往上次失败坐标，再从断点点位继续。
            var resume = Resume;
            var index = 0;
            var resumeTransfer = new TeleportAttempt();
            if (resume is not null)
            {
                try
                {
                    index = await RouteRecovery.RunStageAsync(context, () => ResumeFromBreakAsync(resume),
                        InvalidateAfterPause, () => "核对断点和当前地图后继续", token);
                }
                catch (CaptureLandingAlignmentException ex)
                {
                    context.Input.ReleaseAll();
                    context.Log(ex.Message);
                    return new(false, ex.Message);
                }
            }
            progress.Advance(TracePointOffset + index);
            return await RouteRecovery.RunStageAsync(context, RunPointsAsync, InvalidateAfterPause,
                () => singleInputStarted ? $"请确认第 {index+1} 点的单次动作已完成，继续时不再发送" :
                    $"请核对第 {Math.Min(index+1,route.Points.Count)} 点的游戏状态后继续", token, () => singleInputStarted);

            void InvalidateAfterPause()
            {
                returned = null;
                session.ObserveRouteWorld = null;
                mover = null;
                finalArrival = null;
                resumeFix = null;
                lossMonitor.Reset();
                Trace?.Break();
                if (singleInputStarted)
                {
                    singleInputStarted = false;
                    index++;
                    progress.Advance(TracePointOffset + index);
                }
                stepRetries = 0;
            }

            async Task<TaskResult> RunPointsAsync()
            {
            while (index < route.Points.Count || checkLastBoundary)
            {
                using var teleportScope = index < route.Points.Count && route.Points[index].TeleportId is not null
                    ? await SuspendSwitchAsync(token) : null;
                try
                {
                    if (watch is not null)
                    {
                        if (teleport is null && (index == route.Points.Count || route.Points[index].Action?.Kind != RouteDefinition.SweepAction))
                            await watch.CheckBoundaryAsync(token);
                        if (index == route.Points.Count) { checkLastBoundary = false; continue; }
                        var point = route.Points[index];
                        // Finish an already-issued teleport or mount transition before handing over.
                        watch.Watching = point.TeleportId is null && (point.Action is null || point.Action.Kind is "ascend" or "descend");
                    }
                    if (pendingValleyLaunch == index && altitude is not null)
                    {
                        using var suspended = await SuspendSwitchAsync(token);
                        context.Input.ReleaseAll();
                        session.ObserveRouteWorld = null;
                        mover = null;
                        finalArrival = null;
                        context.Log($"第 {index + 1} 点低谷复飞尚未完成，重新确认坐骑并续飞");
                        var restored = await RouteFlightRecovery.RestoreAsync(context, session, riding, recognizer,
                            altitude, activeMapId, index, token);
                        if (!session.Flying || altitude.EstimatedHeightMeters is null)
                            throw new TerrainObservationException("等待低谷复飞和高度确认");
                        altitude.ValleyRecovered(restored);
                        pendingValleyLaunch = null;
                        stepRetries = 0;
                        flightHeight.Reset();
                        lossMonitor.Reset();
                        context.Log($"低谷复飞已恢复，继续第 {index + 1} 点");
                    }
                    // 飞行自动巡航：同地图连续的纯坐标点位逐个飞过（不跳点）。长按 W 4 秒松开进入游戏自动巡航，
                    // 到点不刹车不重定位直接飞下一个点，偏差只用鼠标边飞边转；受阻/动作/传送/换图/遇敌才退出走原有流程。
                    // 自动拾取需要逐点停下采集，开启时不合并（保留原有逐点行为）。
                    if (stepRetries == 0 && collector is null && index < route.Points.Count && IsCruisePoint(index))
                    {
                        if (!session.Flying)
                        {
                            if (!cruiseSkipLogged)
                            {
                                cruiseSkipLogged = true;
                                context.Log("当前点位可巡航但未处于飞行状态，本段先逐点移动（恢复飞行后自动进入巡航）");
                            }
                        }
                        else
                        {
                            var cruiseEnd = index;
                            while (cruiseEnd + 1 < route.Points.Count && IsCruisePoint(cruiseEnd + 1)) cruiseEnd++;
                            if (cruiseEnd > index && await RunCruiseAsync(index, cruiseEnd))
                            {
                                if (cruiseEnd == route.Points.Count - 1 && finalArrival is not null)
                                    await mover!.ConfirmArrivalAsync(finalArrival, token);
                                index = cruiseEnd + 1;
                                progress.Advance(TracePointOffset + index);
                                liftApplied = TimeSpan.Zero;
                                stepRetries = 0;
                                teleport = null; verifyTeleportMount = singleInputStarted = false;
                                if (watch is not null) watch.Watching = false;
                                continue;
                            }
                        }
                    }
                    await RunPointAsync(index);
                    index++;
                    progress.Advance(index + TracePointOffset);
                    liftApplied = TimeSpan.Zero;
                    stepRetries = 0;
                    teleport = null;
                    verifyTeleportMount = singleInputStarted = false;
                    if (watch is not null) watch.Watching = false;
                }
                catch (CaptureRouteMarkerFound found) when (AutoCatchSpecialKibo && found.Kibo && catchTarget is not null
                    && found.World.Position is not null && !token.IsCancellationRequested)
                {
                    var target = catchTarget;
                    catchTarget = null;
                    var origin = found.World.Position;
                    var fly = session.Flying;
                    using var suspended = await SuspendSwitchAsync(token);
                    context.Input.ReleaseAll();
                    if (watch is not null) watch.Watching = false;
                    session.ObserveRouteWorld = null;
                    if (saveAfterStop)
                    {
                        saveAfterStop = false;
                        SaveMarkerScene(found);
                    }
                    progress.Advance(TracePointOffset + index);
                    progress.Position = origin;
                    progress.EstimatedHeightMeters = null;
                    var departureHeight = fly ? altitude?.CaptureFlight(origin) ?? manualFix : null;
                    manualFix = null;
                    returned = null;
                    launch = null;
                    altitude?.Invalidate();
                    Trace?.Break();
                    mover = null;
                    finalArrival = null;
                    lossMonitor.Reset();
                    context.Log($"第 {index + 1} 点暂离航线，前往特殊奇波 ({target.X:F1}, {target.Y:F1})");
                    var resumeLeg = new KiboCaptureModule.ReturnLeg(flightPath, index) { ActiveMount = activeMount, AllowCaptureNearBoss = AllowCaptureNearBoss, DisableCapture = () => { _noGold = true; autoCapture = false; } };
                    var joined = await KiboCaptureModule.RunAsync(navigationContext, recognizer, origin, target, fly, token, departureHeight,
                        markers: markers!, found: found, logDirectory: logDirectory, rejoin: resumeLeg);
                    session = CreateSession();
                    riding = new CaptureRouteMount(context, session, () => activeMount);
                    if (fly && joined && resumeLeg.InFlight && autoCapture && altitude is null
                        && resumeLeg is { Height: { } latest, FlightFrame: { } frame, Position: { } at }
                        && latest.CanContinueAt(at, context.Execution.Generation, context.Execution.Elapsed)
                        && context.Execution.IsObservationCurrent(frame) && NavigationSession.Fresh(frame))
                    {
                        returned = new(latest, frame);
                        context.Log($"手动升高路线接收返航海拔 {latest.Height:F1} 米，等待下一帧确认连续飞行");
                    }
                    index = resumeLeg.Index;
                    progress.Advance(TracePointOffset + index);
                    progress.Position = resumeLeg.Position ?? origin;
                    altitude?.Select(index);
                    session.SetMount(resumeLeg.InFlight, resumeLeg.InFlight);
                    if (fly && (!joined || !resumeLeg.InFlight || altitude is not null &&
                        (resumeLeg.Height is not { } h || !altitude.ContinueFlight(h, progress.Position))))
                        await RecoverFlightAsync(index);
                    stepRetries = 0;
                    flightHeight.Reset();
                    obstacleMemo.Clear();
                    context.Log($"捕捉分支结束，接续原路线第 {index + 1} 点");
                }
                catch (FlightInterrupted loss) when (index < route.Points.Count && !token.IsCancellationRequested)
                {
                    returned = null;
                    launch = null;
                    using var suspended = await SuspendSwitchAsync(token);
                    context.Input.ReleaseAll();
                    session.ObserveRouteWorld = null;
                    lossMonitor.Reset();
                    Trace?.Break();
                    mover = null;
                    finalArrival = null;
                    context.Log($"第 {index + 1} 点{(loss.State == MountHud.State.Unknown ? "疑似落水" : "意外落地")}，复核后续飞");
                    var restored = false;
                    for (var attempt = 1; attempt <= 2 && !restored; attempt++)
                    {
                        token.ThrowIfCancellationRequested();
                        restored = await riding.RecoverUnexpectedLandingAsync(loss, activeMapId, token);
                        if (!restored && attempt == 1)
                        {
                            context.Input.ReleaseAll();
                            context.Log("飞行状态未恢复，重新获取画面后再试一次");
                            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(600), token);
                        }
                    }
                    if (!restored) await RecoverFlightAsync(index);
                    flightHeight.Reset();
                    stepRetries = 0;
                    context.Log($"第 {index + 1} 点已恢复飞行，重新接入巡航");
                }
                catch (RouteEncounter encounter) when (watch is not null)
                {
                    returned = null;
                    launch = null;
                    altitude?.Invalidate();
                    Trace?.Break();
                    using var suspended = await SuspendSwitchAsync(token);
                    watch.Watching = false;
                    context.Input.ReleaseAll();
                    session.ObserveRouteWorld = null;
                    context.Log($"路线遇敌，停止移动并接管战斗：{route.Points[Math.Min(index, route.Points.Count - 1)].Name}");
                    try
                    {
                        if (activeMount is not null || riding.Riding(encounter.Frame))
                            await riding.DismountAsync(new(encounter.Frame, NavigationPage.World), token);
                        await watch.FightAsync(encounter.Frame, token);
                        session = CreateSession();
                        riding = new CaptureRouteMount(context, session, () => activeMount);
                        // 遇敌下坐骑打完后重新落地/上坐骑：高度预算清零。
                        flightHeight.Reset();
                        finalArrival = null;
                        var location = await session.PrepareRouteAsync(token, activeMapId);
                        if (activeMount is not null && index < route.Points.Count)
                        {
                            await riding.ExecuteAsync(activeMount, activeMapId, token, location);
                            location = await session.PrepareRouteAsync(token, activeMapId);
                            if (session.Flying && location.Position is { } fix && altitude?.EstimatedHeightMeters is null)
                                altitude?.RebaseAfterFlight(index, fix);
                        }
                        mover = new CaptureCoordinateMover(context, session, location, riding.OnFoot, autoPickup, flightHeight, RecordFlightEscape);
                        context.Log($"已确认脱战并重新定位于 {location.Position}，继续路线");
                    }
                    catch (NavigationException ex)
                    { throw new RouteCombatException("路线战斗交接未能确认角色位置或骑乘状态：" + ex.Message); }
                }
                catch (CruiseAltitude.ValleyLanding landing) when (altitude is not null && activeMount is not null)
                {
                    token.ThrowIfCancellationRequested();
                    using var suspended = await SuspendSwitchAsync(token);
                    context.Input.ReleaseAll();
                    session.ObserveRouteWorld = null;
                    lossMonitor.Reset();
                    Trace?.Break();
                    rejoinAfterBrake = true;
                    var stopped = await session.PrepareRouteAsync(token, landing.Position.MapId);
                    if (stopped is not { Position: { } fix, IsAnchorRelative:false, HasPendingPosition:false }
                        || !fix.SameMap(landing.Position) || !altitude.CanRebase(fix))
                    {
                        context.Log("制动后落点未确认、地面过陡或靠近建筑，保持飞行");
                        mover = null;
                        finalArrival = null;
                        continue;
                    }
                    altitude.Invalidate();
                    context.Log($"第 {index + 1} 点预计还需下降 {landing.Seconds:0.##} 秒，低谷落地后重新起飞");
                    pendingValleyLaunch = index;
                    MapPosition relaunched;
                    try
                    {
                        var landed = await riding.LandForResumeAsync(fix, token);
                        relaunched = await riding.RelaunchRouteAsync(landed,index,token);
                    }
                    catch (Exception ex) when (RouteRecovery.Decide(RoutePhase.Flight,ex,token)==RouteDecision.Retry)
                    {
                        await RouteRecovery.BackoffAsync(context,RoutePhase.Flight,1,ex,token);
                        continue;
                    }
                    if (!session.Flying || altitude.EstimatedHeightMeters is null)
                        throw new NavigationException("低谷落地后未确认复飞，保留当前点位。");
                    altitude.ValleyRecovered(relaunched);
                    pendingValleyLaunch = null;
                    stepRetries = 0;
                    flightHeight.Reset();
                    mover = null;
                    finalArrival = null;
                    context.Log($"低谷复飞完成，继续第 {index + 1} 点");
                }
                catch (CaptureFlightHeightResetRequested reset)
                {
                    returned = null;
                    launch = null;
                    // 独立流程：卡墙已确认脱离 + 整线累计上升达到阈值 → 下坐骑落地重置高度、重新起飞，继续本点位。
                    Trace?.Break();
                    using var suspended = await SuspendSwitchAsync(token);
                    context.Input.ReleaseAll();
                    session.ObserveRouteWorld = null;
                    context.Log($"{reset.Message}，确认落地后重新起飞");
                    if (reset.Target is { } escapedTarget && reset.Step >= 0)
                        RecordFlightEscape(escapedTarget, reset.Step);
                    altitude?.Invalidate();
                    if (!await riding.ResetFlightHeightAsync(activeMapId, token, routeRecovery: true))
                        await RecoverFlightAsync(index);
                    stepRetries = 0;
                    flightHeight.Reset();
                    mover = null;
                    finalArrival = null;
                    if (altitude is not null && altitude.EstimatedHeightMeters is null)
                    {
                        var restored = await session.PrepareRouteAsync(token, activeMapId);
                        if (restored.Position is { } at) altitude.RebaseAfterFlight(index, at);
                    }
                    context.Log("高度已重置并重新起飞，继续本点位");
                }
                catch (CaptureCoordinateMover.CruiseFixExhaustedException ex) { context.Input.ReleaseAll(); context.Log(ex.Message); return new(false, ex.Message); }
                catch (CaptureLandingAlignmentException ex) { return new(false, ex.Message); }
                catch (Exception ex) when (index < route.Points.Count && !singleInputStarted &&
                    RouteRecovery.CanRecoverStep(ex, teleport is { Phase: not TeleportPhase.NotSent },
                        route.Points[index] is { Action:null, TeleportId:null }, stepRetries, token))
                {
                    Trace?.Break();
                    using var suspended = await SuspendSwitchAsync(token);
                    session.ObserveRouteWorld = null;
                    mover = null;
                    finalArrival = null;
                    var phase = teleport is not null ? RoutePhase.Teleport :
                        route.Points[index].Action is null ? RoutePhase.Movement : RoutePhase.Action;
                    var previousLaunch = launch;
                    returned = null;
                    launch = null;
                    await RouteRecovery.BackoffAsync(context, phase, ++stepRetries, ex, token);
                    if (phase == RoutePhase.Movement && session.Flying && ex is not NavigationViewportChangedException)
                    {
                        // 只有纯转向且前后均确认飞行才沿用传送起飞基准。实际复飞、状态冲突或切窗一律作废。
                        await riding.TryRestoreFlightAsync(activeMapId, token, onStillFlying: current =>
                        {
                            if (previousLaunch?.MapId == activeMapId && ex is CapturePreTurnException turn
                                && launchGeneration == context.Execution.Generation && riding.ContinuedFlight(turn, current))
                            {
                                launch = previousLaunch;
                                context.Log("预转重试前后已确认连续飞行，保留起飞高度依据");
                            }
                        });
                    }
                    if (teleport is not null && ex is NavigationViewportChangedException changed)
                    {
                        calibration = null;
                        session = CreateSession();
                        riding = new CaptureRouteMount(context, session, () => activeMount);
                        verifyTeleportMount = true;
                        await session.BindTeleportViewportAsync(changed, token);
                    }
                }
                finally { if (watch is not null) watch.Watching = false; }
            }
            return new(true, $"路线“{route.Name}”的 {route.Points.Count} 个点位已完成");
            }

            async Task RecoverFlightAsync(int point)
            {
                returned = null;
                session.ObserveRouteWorld = null;
                altitude?.Invalidate();
                mover = null;
                finalArrival = null;
                await RouteFlightRecovery.RestoreAsync(context,session,riding,recognizer,altitude,activeMapId,point,token);
            }

            bool IsCruisePoint(int i)
            {
                var point = route.Points[i];
                return FlightPointPlan(point).CanCruise && (point.Map?.Id ?? firstMap.Id) == activeMapId;
            }

            // 飞行自动巡航一段连续纯坐标点位：逐个点更新进度、写轨迹、清卡墙进度，每个点都真正飞到（不跳点）。
            async Task<bool> RunCruiseAsync(int first, int last)
            {
                var firstPoint = route.Points[first];
                var map = firstPoint.Map is { } owner ? recognizer.Maps.Single(m => m.Id == owner.Id) : firstMap;
                session.ObserveRouteWorld = null;
                if (mover is null)
                {
                    LocalMapAnchor? departure = null;
                    var start = await session.PrepareRouteAsync(token, map.Id, checkInitialRiding ? null : anchor => departure = anchor,
                        recoveringStep: stepRetries > 0);
                    if (checkInitialRiding)
                    {
                        using var suspended = await SuspendSwitchAsync(token);
                        start = await riding.EnsureOnFootAsync(start, token);
                        checkInitialRiding = false;
                    }
                    if (session.Flying && !riding.Flying(start.Frame))
                    {
                        // 上一步下降时落地了：移动前先恢复飞行（落地双击空格），免得巡航在地面失效。
                        using var suspended = await SuspendSwitchAsync(token);
                        returned = null;
                        launch = null;
                        context.Log("移动前未处于飞行状态，恢复飞行");
                        await riding.TryRestoreFlightAsync(map.Id, token);
                        start = await session.PrepareRouteAsync(token, map.Id);
                        departure = null;
                    }
                    if (rejoinAfterBrake && session.Flying && start is { Page: NavigationPage.World, Position: { } here,
                        HasPendingPosition: false, IsAnchorRelative: false } && context.Execution.IsObservationCurrent(start.Frame)
                        && NavigationSession.Fresh(start.Frame,600))
                    {
                        var slice = flightPath.Points.Skip(first).Take(last-first+1).Select(p=>map.Position(p.X!.Value,p.Y!.Value)).ToArray();
                        var join = CruiseRejoin.Nearest(slice,0,here);
                        if (join.Index > 0 && here.DistanceTo(slice[0]) > CaptureCoordinateMover.FlightCruiseArrivalRadius
                            && AirWallZones.IsClearPath([(here.X,here.Y),(join.Projection.X,join.Projection.Y)],here.MapId))
                        {
                            context.Log($"制动后接回第 {first+join.Index+1} 点前最近航段，距航线 {join.Distance*CaptureCoordinateMover.MetersPerPixel(here):F1} 米");
                            first += join.Index;
                        }
                        rejoinAfterBrake = false;
                    }
                    mover = new CaptureCoordinateMover(context, session, start, riding.OnFoot, autoPickup, flightHeight, RecordFlightEscape);
                    if (departure is not null) mover.ResumeFromMap(departure);
                }
                if (!session.Flying)
                {
                    context.Log("飞行自动巡航：当前未处于飞行状态，改回逐点移动");
                    return false;
                }
                context.Log($"飞行自动巡航：{first + 1}–{last + 1}/{route.Points.Count} 共 {last - first + 1} 个点位逐个飞过"
                    + $"（长按 W {CaptureCoordinateMover.FlightCruiseHoldSeconds:0.#} 秒进入自动巡航，不刹车不重定位，遇阻/动作/传送/遇敌才退出）");
                // 巡航段置位：定时切换角色只在这段时间生效（进入即切一次，之后按间隔切）。
                cruiseActive.Value = true;
                try
                {
                    var attemptFrom = first;
                    while (true)
                    {
                        // targets 从当前点位开始取：巡航中途超时重试不会回头飞已过的点；回调把 index 写回当前点位。
                        var targets = new List<MapPosition>();
                        var keys = new List<string>();
                        for (var j = attemptFrom; j <= last; j++)
                        {
                            var p = flightPath.Points[j];
                            var target = map.Position(p.X!.Value, p.Y!.Value);
                            targets.Add(target);
                            keys.Add($"{target.MapId}:{target.Floor}:{target.X:F1},{target.Y:F1}");
                        }
                        void OnStarted(int local)
                        {
                            var j = attemptFrom + local;
                            var point = route.Points[j];
                            altitude?.Select(j);
                            index = j;
                            progress.Advance(TracePointOffset + j);
                            session.RouteStep = $"{route.Name} {j + 1 + TracePointOffset}/{route.Points.Count + TracePointOffset}";
                            Trace?.BeginPoint(j + 1 + TracePointOffset, false);
                            context.Log($"路线 {route.Name}：{j + 1}/{route.Points.Count}，{point.Name}");
                            liftApplied = TimeSpan.Zero;
                            stepRetries = 0;
                            teleport = null; verifyTeleportMount = singleInputStarted = false;
                        }
                        using var deadline = context.Execution.CreateDeadline(token);
                        deadline.CancelAfter(TimeSpan.FromMinutes(3));
                        try
                        {
                            session.ObserveRouteWorld = ObserveTravel;
                            altitude?.Select(attemptFrom);
                            if (altitude is not null) altitude.AllowValleyLanding = !flightHeight.PendingReset && activeMount is { MountType: "flying" };
                            finalArrival = await mover.CruiseAsync(targets, OnStarted, deadline.Token, obstacleMemo, k => keys[k]);
                            break;
                        }
                        catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.Token.IsCancellationRequested)
                        {
                            context.Input.ReleaseAll();
                            context.Log($"第 {index + 1} 步飞行巡航超过 3 分钟，重新计时继续");
                            attemptFrom = Math.Clamp(index, first, last);
                        }
                        finally { session.ObserveRouteWorld = null; if (altitude is not null) altitude.AllowValleyLanding = false; }
                    }
                }
                finally { cruiseActive.Value = false; }
                return true;
            }

            void BeginPoint(int i)
            {
                var point = route.Points[i];
                altitude?.Select(i);
                session.PreciseFlightLanding = point.PreciseLanding && point.X.HasValue && point.Y.HasValue
                    && i + 1 < route.Points.Count && route.Points[i + 1].Action?.Kind == "dismount";
                session.RouteStep = $"{route.Name} {i + 1 + TracePointOffset}/{route.Points.Count + TracePointOffset}";
                Trace?.BeginPoint(i + 1 + TracePointOffset, point.TeleportId is not null);
                context.Log($"路线 {route.Name}：{i + 1}/{route.Points.Count}，{point.Name}");
            }

            async Task RunPointAsync(int i)
            {
                var point = route.Points[i];
                BeginPoint(i);
                if (point.Action is not null || point.TeleportId is not null) returned = null;
                var map = point.Map is { } owner ? recognizer.Maps.Single(m => m.Id == owner.Id) : firstMap;
                session.ObserveRouteWorld = null;
                if (point.Action?.Kind == RouteDefinition.SweepAction)
                {
                    using var suspended = await SuspendSwitchAsync(token);
                    var world = await session.WaitAsync(o => o.Page == NavigationPage.World, "索敌清怪前确认大世界",
                        token, stableMilliseconds: 0, requestFreshFrame: true, observe: session.WorldPageReader);
                    if (session.Mounted || riding.Riding(world.Frame)) await riding.DismountAsync(world, token);
                    Trace?.Break();
                    singleInputStarted = progress.UnconfirmedInput = true;
                    await new RouteEnemySweep(context, recognizer, watch!).RunAsync(token);
                    progress.Advance(i + TracePointOffset + 1);
                    context.Log("已完成一圈索敌，继续路线");
                    mover = null;
                    finalArrival = null;
                    return;
                }
                if (point.Action?.Kind is "attack" or RouteDefinition.HeavyAttackAction or "switch" or "skill")
                {
                    using var suspended = await SuspendSwitchAsync(token);
                    var settle = TimeSpan.FromMilliseconds(500);
                    await context.Execution.DelayAsync(settle, token);
                    var world = await session.WaitAsync(o => o.Page == NavigationPage.World, "角色操作前确认大世界",
                        token, stableMilliseconds: 0, requestFreshFrame: true, observe: session.WorldPageReader);
                    if (point.Action.Kind == "switch")
                    {
                        var key = point.Action.Slot switch { 1 => GameKey.Slot1, 2 => GameKey.Slot2, 3 => GameKey.Slot3,
                            _ => throw new NavigationException("无效的队伍位置。") };
                        singleInputStarted = progress.UnconfirmedInput = true;
                        await context.Input.PressKeyAsync(world.Frame, key, token);
                    }
                    else if (point.Action.Kind == "skill")
                    {
                        // Route validation already rejected an unknown key; keep the guard so a hand-edited file fails loudly.
                        var key = point.Action.SkillKey switch
                        {
                            "Q" => GameKey.Q, "E" => GameKey.E, "R" => GameKey.R,
                            _ => throw new NavigationException($"无效的技能按键：{point.Action.Key}。")
                        };
                        singleInputStarted = progress.UnconfirmedInput = true;
                        await context.Input.PressKeyAsync(world.Frame, key, token);
                    }
                    else
                    {
                        var heavy = point.Action.Kind == RouteDefinition.HeavyAttackAction;
                        if (session.Mounted || riding.Riding(world.Frame))
                            throw new NavigationException(heavy ? "当前正在骑乘，无法执行重击。" : "当前正在骑乘，无法执行普攻。");
                        singleInputStarted = progress.UnconfirmedInput = true;
                        var duration = heavy ? TimeSpan.FromSeconds(1) : TimeSpan.FromMilliseconds(60);
                        await context.Input.HoldCurrentMouseAsync(world.Frame, duration, token);
                    }
                    progress.Advance(i + TracePointOffset + 1);
                    await context.Execution.DelayAsync(settle, token);
                    mover = null;
                    finalArrival = null;
                    return;
                }
                if (point.Action is { Kind: "wait" } wait)
                {
                    // A wait only burns time; the next point's boundary check is what notices a fight.
                    var seconds = wait.Seconds ?? throw new NavigationException("等待步骤缺少时长。");
                    context.Log($"路线 {route.Name}：原地等待 {seconds:g} 秒");
                    await context.Execution.DelayAsync(TimeSpan.FromSeconds(seconds), token);
                    mover = null;
                    finalArrival = null;
                    return;
                }
                if (point.Action is { } action)
                {
                    using var suspended = await SuspendSwitchAsync(token);
                    NavigationObservation? prepared = null;
                    if (checkInitialRiding && action.Kind == "mount")
                        prepared = await riding.EnsureOnFootAsync(await session.PrepareRouteAsync(token, activeMapId), token);
                    checkInitialRiding = false;
                    if (action.Kind is "ascend" or "descend")
                    {
                        var remaining = TimeSpan.FromSeconds(action.Seconds!.Value) - liftApplied;
                        if (remaining > TimeSpan.Zero)
                        {
                            await riding.ExecuteAsync(action with { Seconds = remaining.TotalSeconds }, activeMapId, token, prepared,
                                elapsed =>
                                {
                                    liftApplied += elapsed;
                                    liftSeconds += (action.Kind == "ascend" ? 1 : -1) * elapsed.TotalSeconds;
                                    if (elapsed > TimeSpan.Zero) progress.UnconfirmedInput = true;
                                    if (action.Kind == "ascend") flightHeight.AddClimb(elapsed);
                                });
                            liftApplied = TimeSpan.FromSeconds(action.Seconds.Value);
                        }
                        else if (stepRetries > 0)
                        {
                            // Recovery may start on the map after the lift has already finished.
                            await session.PrepareRouteAsync(token, activeMapId, recoveringStep: true);
                        }
                    }
                    else
                    {
                        var previous = action.Kind == "dismount" && i > 0 ? route.Points[i - 1] : null;
                        await riding.ExecuteAsync(action, activeMapId, token, prepared,
                            landing: previous is { LandingRadius: { } radius, X: { } x, Y: { } y }
                                ? (map.Position(x, y), radius,
                                    i + 1 < route.Points.Count &&
                                    route.Points[i + 1] is { X: { } gx, Y: { } gy, Action: null, TeleportId: null } nextPoint &&
                                    (nextPoint.Map ?? route.Map).Id == map.Id ? map.Position(gx, gy) : null)
                                : null);
                    }
                    if (action.Kind is "mount" or "dismount") flightHeight.Reset();
                    if (action.Kind == "mount")
                    {
                        if (action.MountType != "flying" || i == 0 || route.Points[i - 1].TeleportId is null) launch = null;
                        activeMount = action;
                    }
                    if (action.Kind == "dismount") launch = null;
                    if (action.Kind == "dismount") activeMount = null;
                    mover = null;
                    finalArrival = null;
                    return;
                }
                if (point.TeleportId is { } id)
                {
                    var node = map.Teleports.Single(n => n.Id == id);
                    tracingTeleport = true;
                    try
                    {
                        teleport ??= new TeleportAttempt(issued: () => progress.UnconfirmedInput = true);
                        await session.TeleportAsync(map.Id, id, token, teleport);
                        if (verifyTeleportMount && !node.UsesHomePortal && node.ArrivalMapId != "200000")
                            await riding.ConfirmAfterTeleportAsync(activeMount, token);
                        flightHeight.Reset();
                        obstacleMemo.Clear();
                        altitude?.AfterTeleport(i);
                        launch = progress.Position is { } arrived && arrived.MapId == node.ArrivalMapId && resumeFix is { } fixedPose
                            && fixedPose.Position == arrived && context.Execution.IsObservationCurrent(fixedPose.Frame)
                            && NavigationSession.Fresh(fixedPose.Frame) ? arrived : null;
                        launchGeneration = context.Execution.Generation;
                        liftSeconds = 0;
                    }
                    finally { session.ObserveDepartureMap = null; tracingTeleport = false; Trace?.Break(); }
                    activeMapId = node.ArrivalMapId;
                    session.RecoveryMapId = activeMapId;
                    if (activeMapId == "200000") { session.SetMount(false); activeMount = null; }
                    mover = null;
                    finalArrival = null;
                    return;
                }
                if (mover is null)
                {
                    LocalMapAnchor? departure = null;
                    var start = await session.PrepareRouteAsync(token, map.Id, checkInitialRiding ? null : anchor => departure = anchor,
                        recoveringStep: stepRetries > 0);
                    if (checkInitialRiding)
                    {
                        using var suspended = await SuspendSwitchAsync(token);
                        start = await riding.EnsureOnFootAsync(start, token);
                        checkInitialRiding = false;
                    }
                    if (session.Flying && !riding.Flying(start.Frame))
                    {
                        // 上一步下降时落地了：移动前先恢复飞行（落地双击空格），免得飞行动作在地面失效。
                        using var suspended = await SuspendSwitchAsync(token);
                        returned = null;
                        launch = null;
                        context.Log("移动前未处于飞行状态，恢复飞行");
                        await riding.TryRestoreFlightAsync(map.Id, token);
                        start = await session.PrepareRouteAsync(token, map.Id);
                        departure = null;
                    }
                    mover = new CaptureCoordinateMover(context, session, start, riding.OnFoot, autoPickup, flightHeight, RecordFlightEscape);
                    if (departure is not null) mover.ResumeFromMap(departure);
                }
                var target = map.Position(point.X!.Value, point.Y!.Value);
                MapPosition? NextFlightPoint()
                {
                    if (!session.Flying || collector is not null || stepRetries != 0 ||
                        flightHeight.PendingReset || i + 1 >= route.Points.Count || !IsCruisePoint(i) || !IsCruisePoint(i + 1))
                        return null;
                    var next = route.Points[i + 1];
                    if (next.X is not { } x || next.Y is not { } y || (next.Map?.Id ?? firstMap.Id) != map.Id) return null;
                    return map.Position(x, y);
                }
                while (true)
                {
                    // 3 分钟计时放在循环内、每轮重建：到点只重开计时继续，不抛到外层「尝试恢复」重建 mover。
                    using var deadline = context.Execution.CreateDeadline(token);
                    var started = context.Execution.Elapsed;
                    var expires = TimeSpan.FromMinutes(3);
                    var bestMapDistance = double.PositiveInfinity;
                    deadline.CancelAfter(expires);
                    void VerifiedMapProgress(double distance)
                    {
                        var elapsed = context.Execution.Elapsed - started;
                        var extension = DeadlineAfterMapFix(distance, elapsed, expires, ref bestMapDistance);
                        if (extension == expires) return;
                        expires = extension;
                        deadline.CancelAfter(expires - elapsed);
                    }
                    void AdvanceFlight(MapPosition next)
                    {
                        deadline.Token.ThrowIfCancellationRequested();
                        index = ++i;
                        progress.Advance(TracePointOffset + i);
                        point = route.Points[i];
                        target = next;
                        started = context.Execution.Elapsed;
                        expires = TimeSpan.FromMinutes(3);
                        bestMapDistance = double.PositiveInfinity;
                        deadline.CancelAfter(expires);
                        BeginPoint(i);
                    }
                    var generation = context.Execution.Generation;
                    try
                    {
                        session.ObserveRouteWorld = ObserveTravel;
                        // 自动修正：该点位上次脱离成功用的步骤（写进点位的 escapeStep），本次直接从它开始，跳过之前失败步骤。
                        var preferred = FlightPointPlan(point).PreferredFlightStep;
                        if (preferred < 0) preferred = progress.Escapes?.Preferred(target) ?? -1;
                        if (preferred >= 0) context.Log($"自动修正：第 {i + 1} 点上次脱离成功用的是第 {preferred + 1} 步，本次从这一步开始");
                        var flight = NextFlightPoint() is not null
                            ? new CaptureCoordinateMover.FlightPath(NextFlightPoint, AdvanceFlight) : null;
                        finalArrival = await mover.MoveRouteAsync(target, deadline.Token, double.PositiveInfinity,
                            VerifiedMapProgress, flight, preferredFlightStep: preferred, allowFlightHeightReset: true,
                            obstacleMemo: obstacleMemo, obstacleKey: $"{target.MapId}:{target.Floor}:{target.X:F1},{target.Y:F1}");
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.Token.IsCancellationRequested)
                    {
                        context.Input.ReleaseAll();
                        context.Log($"第 {i + 1} 步执行超过 3 分钟，重新计时继续");
                        continue;
                    }
                    finally { session.ObserveRouteWorld = null; }
                    if (collector is null) break;
                    try
                    {
                        if (context.Execution.Generation != generation) continue;
                        using var suspended = await SuspendSwitchAsync(deadline.Token);
                        singleInputStarted = progress.UnconfirmedInput = true;
                        var toolUsed = await collector.CollectAsync(deadline.Token);
                        singleInputStarted = false;
                        progress.Advance(i + TracePointOffset + 1);
                        if (toolUsed) finalArrival = await mover.ConfirmAfterToolAsync(target, deadline.Token);
                        break;
                    }
                    catch (ObservationInvalidatedException) when (!progress.UnconfirmedInput)
                    {
                        context.Input.ReleaseAll();
                        context.Log("重新确认坐标点后继续采集");
                    }
                }
                if (i == route.Points.Count - 1 && finalArrival is not null) await mover!.ConfirmArrivalAsync(finalArrival, token);
            }

            // 断点继续：跳过前面的点位，先自动飞往断点记录的失败坐标，再在断点点位继续往下跑。
            async Task<int> ResumeFromBreakAsync(CaptureRouteResumeState resume)
            {
                var pointIndex = resume.PointIndex;
                var resumeMap = recognizer.Maps.Single(m => m.Id == resume.MapId && m.Floor == resume.Floor);
                var resumeTarget = resumeMap.Position(resume.X, resume.Y);
                context.Log($"断点继续：从第 {pointIndex + 1}/{route.Points.Count} 个点位继续，先返回 ({resume.X:F1}, {resume.Y:F1})");
                LocalMapAnchor? resumeAnchor = null;
                async Task<NavigationObservation> ReadResumeMapAsync(CancellationToken t)
                {
                    var anchor = await session.RelocateAfterInterruptionAsync(resume.MapId,t);
                    var pose = KiboCaptureModule.AcceptMapPose(anchor,resumeTarget,context.Execution.Generation);
                    if (!context.Execution.IsObservationCurrent(pose.Frame) || !session.HasTravelHud(pose.Frame))
                        throw new ObservationInvalidatedException();
                    resumeAnchor = anchor;
                    return pose;
                }
                var start = await RouteRecovery.ReobserveAsync(context, RoutePhase.Resume, async ct =>
                {
                    NavigationObservation initial;
                    try { initial = await session.PrepareRouteAsync(ct); }
                    catch (NavigationWaitTimeoutException) { return await ReadResumeMapAsync(ct); }
                    return initial.IsAnchorRelative || initial.HasPendingPosition || initial.Position is null
                        ? await ReadResumeMapAsync(ct) : initial;
                }, token);
                var transfer = resume.ReturnTeleport(route, recognizer.Maps, start, resumeTarget);
                if (transfer is { } tp)
                {
                    using var suspended = await SuspendSwitchAsync(token);
                    if (!context.Execution.IsObservationCurrent(start.Frame) || !NavigationSession.Fresh(start.Frame, 2000))
                        throw new NavigationException("断点继续：地图定位已过期，保留原断点。");
                    context.Log($"断点继续：先传送到「{tp.Node.Name}」回到断点地图");
                    await session.TeleportAsync(tp.Source, tp.Node.Id, token, resumeTransfer);
                    start = await session.PrepareRouteAsync(token, resume.MapId);
                }
                var current = CaptureRouteResumeState.ReliablePosition(start, recognizer.Maps);
                if (!current.SameMap(resumeTarget)) throw new NavigationException("断点继续：传送后未确认断点地图。");
                activeMapId = resume.MapId;
                session.RecoveryMapId = activeMapId;
                // 当前步骤尚未执行，传送前的骑乘状态也不能带入新地图。
                var lastMount = route.Points.Take(pointIndex).LastOrDefault(p => p.TeleportId is not null
                    || p.Action?.Kind is "mount" or "dismount")?.Action;
                activeMount = lastMount?.Kind == "mount" && activeMapId != "200000" ? lastMount : null;
                var fly = activeMount?.MountType == "flying";
                var travel = KiboTravel.For(context);
                using var resumeDeadline = context.Execution.CreateDeadline(token);
                resumeDeadline.CancelAfter(TimeSpan.FromMinutes(3));
                var ct = resumeDeadline.Token;
                checkInitialRiding = false;
                if (riding.Riding(start.Frame)) session.SetMount(true, riding.Flying(start.Frame));
                else if (!riding.OnFoot(start.Frame)) throw new NavigationException("断点继续：未确认当前骑乘状态。");
                if (fly)
                {
                    MountSpeeds.UseForResume();
                    altitude?.Select(pointIndex);
                    bool ResumeFromAnchor(LocalMapAnchor anchor)
                    {
                        if (!session.Flying || !riding.Flying(anchor.World.Frame) || collector is not null
                            || pointIndex+1 >= route.Points.Count || !IsCruisePoint(pointIndex) || !IsCruisePoint(pointIndex+1)
                            || !anchor.Position.SameMap(resumeTarget) || anchor.Generation!=context.Execution.Generation
                            || !context.Execution.IsObservationCurrent(anchor.World.Frame) || !NavigationSession.Fresh(anchor.World.Frame)
                            || anchor.World.FacingDegrees is null && anchor.FacingDegrees is null) return false;
                        var point = flightPath.Points[pointIndex];
                        var next = resumeMap.Position(point.X!.Value,point.Y!.Value);
                        var segment = CruiseRejoin.Nearest([resumeTarget,next],0,anchor.Position,straightOnly:true);
                        if (!CaptureRouteResumeState.AtBreak(anchor.Position,resumeTarget)
                            && !(segment.Index==1 && segment.Distance<=NavigationSession.FlightArrivalRadius)
                            && !CaptureRouteResumeState.AtBreak(anchor.Position,next)) return false;
                        altitude?.Invalidate();
                        mover = new CaptureCoordinateMover(context,session,anchor.World,riding.OnFoot,autoPickup,flightHeight,RecordFlightEscape);
                        mover.ResumeFromMap(anchor);
                        progress.Position=anchor.Position;
                        stepRetries=0;
                        context.Log($"断点继续：第 {pointIndex+1} 点小地图失锁，沿用大图定向直进，恢复定位后定高");
                        return true;
                    }
                    if (resumeAnchor is {} initialAnchor && ResumeFromAnchor(initialAnchor)) return pointIndex;
                    for (var retry = 0; ; retry++)
                    {
                        try
                        {
                            await ReturnFlightAsync(retry == 0 && transfer is null);
                            break;
                        }
                        catch (Exception ex) when (session.Flying && resumeAnchor is null && !ct.IsCancellationRequested
                            && ex is NavigationWaitTimeoutException or MinimapUnavailableException)
                        {
                            context.Input.ReleaseAll();
                            start = await ReadResumeMapAsync(ct);
                            if (resumeAnchor is {} recovered && ResumeFromAnchor(recovered)) return pointIndex;
                            current = CaptureRouteResumeState.ReliablePosition(start,recognizer.Maps);
                            if (!current.SameMap(resumeTarget)) throw;
                            session.SetMount(riding.Riding(start.Frame),riding.Flying(start.Frame));
                            await ReturnFlightAsync(false);
                            break;
                        }
                        catch (Exception ex) when (RouteRecovery.Decide(RoutePhase.Resume,ex,ct) == RouteDecision.Retry)
                        {
                            altitude?.Invalidate();
                            if (retry >= 2)
                                throw new CaptureLandingAlignmentException($"续跑返程连续三次复核失败，保留原断点。{ex.Message}");
                            if (ex is ObservationInvalidatedException)
                                context.Log("断点返程：窗口变化，重新定位并确认骑乘状态");
                            await RouteRecovery.BackoffAsync(context, RoutePhase.Resume, retry+1, ex, ct);
                        }
                    }
                    flightHeight.Reset();
                }
                else
                {
                    if (session.Flying) start = await travel.LandAsync(session, riding, start, current, ct);
                    if (activeMount is null) start = await riding.EnsureOnFootAsync(start, ct);
                    else if (!session.Mounted)
                    {
                        await riding.ExecuteAsync(activeMount, activeMapId, ct, start);
                        start = await session.PrepareRouteAsync(ct, activeMapId);
                    }
                    if (session.Flying) throw new NavigationException("断点继续：地面返程时检测到飞行，保留原断点。");
                    mover = new CaptureCoordinateMover(context, session, start, riding.OnFoot, autoPickup, flightHeight);
                    finalArrival = await mover.MoveAsync(resumeTarget, ct, maximumDistance: double.PositiveInfinity);
                }
                context.Log($"断点继续：已返回断点附近，开始第 {pointIndex + 1} 个点位");
                return pointIndex;

                async Task ReturnFlightAsync(bool useSavedHeight)
                {
                    if (!useSavedHeight)
                    {
                        start = await session.PrepareRouteAsync(ct, resume.MapId);
                        current = CaptureRouteResumeState.ReliablePosition(start, recognizer.Maps);
                        if (!current.SameMap(resumeTarget) || !context.Execution.IsObservationCurrent(start.Frame))
                            throw new NavigationException("断点返程：当前定位无效，保留原断点。");
                        if (riding.Riding(start.Frame)) session.SetMount(true, riding.Flying(start.Frame));
                        else if (riding.OnFoot(start.Frame)) session.SetMount(false, false);
                        else throw new NavigationException("断点返程：骑乘状态不明，保留原断点。");
                    }
                    var height = session.Flying && useSavedHeight
                        ? resume.SavedFlight(current, DateTimeOffset.Now, context.Execution.Generation, context.Execution.Elapsed, MountSpeeds.Speed)
                        : null;
                    if (height is { } saved && !travel.CanLower(current, saved.Height, 1)) height = null;
                    if (session.Flying && height is null)
                    {
                        var near = CaptureRouteResumeState.AtBreak(current,resumeTarget);
                        using (await SuspendSwitchAsync(ct))
                            start = await travel.PrepareResumePadAsync(session,riding,start,resumeTarget,ct);
                        current = KiboTravel.Fix(start,resumeTarget);
                        if (near && altitude is not null && !CaptureRouteResumeState.AtBreak(current,resumeTarget)
                            && current.DistanceTo(resumeTarget)*CaptureCoordinateMover.MetersPerPixel(current)<=14
                            && route.Points[pointIndex] is {Action:null,TeleportId:null,PreciseLanding:false, X:not null,Y:not null})
                        {
                            var safe=travel.Map(current.MapId)!;
                            using var suspended=await SuspendSwitchAsync(ct);
                            var landed=await riding.LandForResumeAsync(current,ct,p=>p.SameMap(current) && CaptureRouteResumeState.AtBreak(p,current) && safe.SafeStationaryLanding(p));
                            var actual=KiboTravel.Fix(landed,resumeTarget);
                            if (!safe.SafeStationaryLanding(actual) || !CaptureRouteResumeState.AtBreak(actual,current))
                                throw new CaptureLandingAlignmentException("安全落点已漂移，保留原断点。");
                            current=await riding.RelaunchRouteAsync(landed,pointIndex,ct,recheckLandingOnFocus:true);
                            if(!session.Flying || altitude.EstimatedHeightMeters is null || !CaptureRouteResumeState.AtBreak(current,actual))
                                throw new CaptureLandingAlignmentException("换点复飞未确认，保留原断点。");
                            altitude.ValleyRecovered(current);
                            context.Log($"断点附近换点定高完成，从安全位置接回第 {pointIndex+1} 点");
                            return;
                        }
                    }
                    var plan = CaptureRouteResumeState.FlightReturnPlan(current, resumeTarget, session.Flying, height);
                    if (plan.TemporaryFlight)
                    {
                        if (plan.LandFirst)
                        {
                            context.Log("断点继续：缺少可信高度，先确认当前位置可安全落地再定高");
                            start = await travel.LandAsync(session, riding, start, current, ct, stationaryResume:true);
                        }
                        var air = new KiboTravel.AirLeg(height) { Returning = true, ResumeRoute = true };
                        try
                        {
                            start = await travel.MoveAsync(session, riding, start, resumeTarget, true, ct, hunt: true, air: air);
                        }
                        finally { session.Altitude = altitude; }
                        current = KiboTravel.Fix(start, resumeTarget);
                        if (!CaptureRouteResumeState.AtBreak(current, resumeTarget))
                            throw new NavigationException("断点继续：临时返程未到达原坐标，保留原断点。");
                        height = air.Height;
                    }
                    if (height is { } fix && altitude is not null)
                    {
                        // 为原路线装入当前地形，再交接临时航段的实测飞行状态。
                        altitude.ResumeGround(pointIndex, current);
                        if (!altitude.ContinueFlight(fix, current)) height = null;
                    }
                    if (height is null && altitude is not null)
                        await RebaseAtBreakAsync();
                    else if (!session.Flying && !await riding.TryRestoreFlightAsync(activeMapId, ct, recheckOnFocus: true))
                        throw new NavigationException("断点继续：未确认恢复飞行，保留原断点。");
                }

                async Task RebaseAtBreakAsync()
                {
                    using var suspended = await SuspendSwitchAsync(token);
                    for (var attempt = 0; ; attempt++)
                    {
                        try
                        {
                            start = await session.PrepareRouteAsync(ct, resume.MapId);
                            var here = KiboTravel.Fix(start, resumeTarget);
                            if (!CaptureRouteResumeState.AtBreak(here, resumeTarget) || travel.Map(here.MapId)?.SafeStationaryLanding(here) != true)
                                throw new CaptureLandingAlignmentException("断点继续：未确认断点附近安全落点，保留原断点。");
                            session.SetMount(riding.Riding(start.Frame), riding.Flying(start.Frame));
                            if (!session.Mounted && !riding.OnFoot(start.Frame)) throw new NavigationException("断点继续：骑乘状态不明。");
                            var landed = await riding.LandForResumeAsync(here, ct, p => CaptureRouteResumeState.AtBreak(p,resumeTarget)
                                && travel.Map(p.MapId)?.SafeStationaryLanding(p)==true);
                            var landedFix = KiboTravel.Fix(landed, resumeTarget);
                            if (!CaptureRouteResumeState.AtBreak(landedFix, resumeTarget) || travel.Map(landedFix.MapId)?.SafeStationaryLanding(landedFix) != true)
                                throw new CaptureLandingAlignmentException("断点继续：落点漂移或头顶净空不足，保留原断点。");
                            LocalMapAnchor? launchAnchor = null;
                            current = await riding.RelaunchRouteAsync(landed, pointIndex, ct, recheckLandingOnFocus: true,
                                onFlightAnchor: a => launchAnchor = a);
                            altitude!.ValleyRecovered(current);
                            if (launchAnchor is not null && CaptureRouteResumeState.AtBreak(current,resumeTarget)
                                && route.Points[pointIndex] is { X:not null, Y:not null, Action:null, TeleportId:null })
                            {
                                mover = new CaptureCoordinateMover(context,session,launchAnchor.World,riding.OnFoot,autoPickup,flightHeight,RecordFlightEscape);
                                mover.ResumeFromMap(launchAnchor);
                                stepRetries = collector is null && IsCruisePoint(pointIndex) && pointIndex+1<route.Points.Count && IsCruisePoint(pointIndex+1) ? 0 : 1;
                                context.Log("复飞后小地图仍失锁，按大图方向前进，等待独立定位恢复");
                            }
                            if (!session.Flying || altitude.EstimatedHeightMeters is null)
                                throw new NavigationException("断点继续：未确认落地后的重新起飞，保留原断点。");
                            break;
                        }
                        catch (ObservationInvalidatedException) when (attempt < 2 && !token.IsCancellationRequested)
                        {
                            context.Input.ReleaseAll();
                            altitude!.Invalidate();
                            context.Log($"断点继续：窗口已重新置前，重新确认落点和起飞状态（{attempt + 1}/2）");
                            await context.Execution.WaitAsync(token);
                        }
                    }
                    if (!CaptureRouteResumeState.AtBreak(current, resumeTarget))
                        throw new NavigationException("断点继续：复飞后位置已偏离，保留原断点。");
                }
            }

        }
        catch (CaptureWallStuckException)
        {
            // 卡墙停：整线累计上升预算清零，避免下次继续时刚脱离就落地重置高度；卡墙记忆也结束本事件。
            flightHeight.Reset();
            obstacleMemo.Clear();
            throw;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new NavigationException("路线点位执行超时。");
        }
        finally
        {
            try
            {
                altitude?.Release();
                progress.EstimatedHeightMeters = resumeFix is { Position: { } at } && at == progress.Position && session.Flying
                    && context.Execution.IsObservationCurrent(resumeFix.Frame) && NavigationSession.Fresh(resumeFix.Frame, 2000)
                    && MountHud.CanRead(resumeFix.Frame) && new MountHud().IsFlying(resumeFix.Frame)
                    ? altitude?.CaptureFlight(at)?.Height : null;
                if (pulse is not null)
                {
                    pulseStop!.Cancel();
                    try { await pulse; }
                    catch (OperationCanceledException) when (pulseStop.IsCancellationRequested) { }
                    catch (Exception ex) { context.Log("定时切换角色停止：" + ex.Message); }
                }
            }
            finally { context.Input.ReleaseAll(); }
        }
    }

    /// <summary>路线在本点的曲折方向：上一路径点→本点→下一路径点两段航向的转向（+1 / -1 与侧向偏离 Side 同一符号；
    /// 直线、首尾点、或相邻点是动作/传送/别的地图时返回 0，侧偏固定往右、不交替）。</summary>
    internal static int RouteBendSide(RouteDefinition route, int index, NavigationMap map)
    {
        if (index < 0 || index >= route.Points.Count) return 0;
        // 本点是拐角就用本点的转向；本点在直线段上则沿路线往后找下一个明显拐角，用那个拐角的方向
        // 侧偏方向由下一个转角决定。
        for (var j = index; j < route.Points.Count; j++)
        {
            if (j > index)
            {
                var p = route.Points[j];
                // 动作点、传送点、换图点断开连续直线段：不再往后找。
                if (p.Action is not null || p.TeleportId is not null) break;
                if (p.Map is { } pj && pj.Id != map.Id) break;
                if (p.X is null || p.Y is null) break;
            }
            var turn = RouteTurnAt(route, j, map);
            if (turn != 0) return turn;
        }
        return 0;
    }

    private static int RouteTurnAt(RouteDefinition route, int index, NavigationMap map)
    {
        if (index <= 0 || index + 1 >= route.Points.Count) return 0;
        var cur = route.Points[index];
        var prev = route.Points[index - 1];
        var next = route.Points[index + 1];
        if (cur.X is not { } cx || cur.Y is not { } cy) return 0;
        if (prev.X is not { } px || prev.Y is not { } py || next.X is not { } nx || next.Y is not { } ny) return 0;
        if (cur.Map is { } cm && cm.Id != map.Id) return 0;
        if (prev.Map is { } pm && pm.Id != map.Id || next.Map is { } nm && nm.Id != map.Id) return 0;
        var here = map.Position(cx, cy);
        var prevAt = map.Position(px, py);
        var nextAt = map.Position(nx, ny);
        // 相邻点与当前点重合（重复坐标）时方位角没有意义（会算成 0° 得到随机左右），直接当作非拐角。
        if (here.DistanceTo(prevAt) < 1 || here.DistanceTo(nextAt) < 1) return 0;
        var incoming = CaptureCameraSteering.Bearing(prevAt, here);
        var outgoing = CaptureCameraSteering.Bearing(here, nextAt);
        var turn = CaptureCameraSteering.Difference(outgoing, incoming);
        return Math.Abs(turn) < 15 ? 0 : Math.Sign(turn);
    }

    internal static CaptureRouteMarkerFound? ReactToMarker(CaptureRouteMarkerFound found, TaskContext context,
        bool screenshot, bool stop, string? logDirectory, RouteTraceRecording? trace, CancellationToken token)
    {
        if (!found.Kibo) return found;
        trace?.FoundSpecialKibo(found.DetectedPosition);
        if (!stop)
            return screenshot ? found : found.Egg ? new CaptureRouteMarkerFound(found.World, found.Detected, true, false, null, found.EggMatch) : null;

        context.RequestStop(SpecialKiboStopMessage, screenshot ? SaveScene : null);
        token.ThrowIfCancellationRequested();
        throw new InvalidOperationException("当前路线未连接全局停止流程。");

        void SaveScene()
        {
            var scene = new CaptureRouteMarkerFound(found.World, found.Detected, false, true, found.DetectedPosition, null, found.KiboMatch);
            var saved = CaptureRouteMarkers.SaveWorld(logDirectory, scene, out var duplicateOf);
            if (saved is null)
            {
                context.Log($"特殊奇波的坐标与已记录「{duplicateOf}」重复，不重复记录");
                return;
            }
            context.Log($"已保存标记截图：{string.Join("、", saved.Stems)}（现场）");
        }
    }

    /// <summary>自动巡航进行中标记（volatile 布尔）：定时切换角色只在巡航段生效。
    /// 巡航段进入前置位、退出（完成/异常/取消）后 finally 复位。</summary>
    private sealed class CruiseActive
    {
        public volatile bool Value;
    }
}
