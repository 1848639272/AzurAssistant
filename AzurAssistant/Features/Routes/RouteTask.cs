using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation.Terrain;
using AzurAssistant.Game.Navigation;
using AzurAssistant.Game.Interaction;
using AzurAssistant.Runtime;

namespace AzurAssistant.Features.Routes;

public sealed class RouteTask(INavigationRecognizer recognizer, RouteDefinition route,
    Action<NavigationStatus> report, IPickupRecognizer? pickup = null, bool autoPickup = false, int retryCount = 0, string? logDirectory = null, CombatTemplate? combat = null) : IGameTask
{
    internal const string SpecialKiboStopMessage = "已发现特殊奇波，任务已停止";
    internal static readonly TimeSpan SpecialKiboMapSettle = TimeSpan.FromMilliseconds(300);
    internal RouteMountSpeeds MountSpeeds { get; set; } = new();
    internal FlightTurnCalibration? FlightCalibration { get; init; }
    internal bool ScreenshotOnSpecialKibo { get; init; } = true;
    internal bool StopOnSpecialKibo { get; init; }
    internal RouteTraceRecording? Trace { get; init; }
    internal int TracePointOffset { get; init; }
    internal RouteResumeState? Resume { get; set; }
    public string Id => "route-run";
    public string Name => "运行路线 · " + route.Name;
    public async Task<TaskResult> ExecuteAsync(TaskContext context, CancellationToken token)
    {
        if (Resume is not null && !Resume.Matches(route, recognizer.Maps)) return new(false, "断点已过期或坐标无效，请重新运行路线。");
        var store = RouteResumeStore.ForCurrentUser();
        var progress = new RouteRunProgress();
        void SaveResume()
        {
            if (progress.Index < 0 || progress.Position is not { } fix) return;
            var state = new RouteResumeState(route.Name, RouteRecoveryIdentity.Fingerprint(route), progress.Index,
                fix.MapId, fix.Floor, fix.CoordinateVersion, fix.X, fix.Y, DateTimeOffset.Now);
            if (state.Matches(route, recognizer.Maps) && store.Save(state)) context.Log("已保存路线中断点。");
        }
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                token.ThrowIfCancellationRequested();
                await context.Execution.WaitAsync(token);
                try
                {
                    var result = await RunOnceAsync(context, token, progress);
                    if (result.Success)
                    {
                        Resume = null;
                        store.ClearMatching(route);
                    }
                    else SaveResume();
                    return result;
                }
                catch (RouteCombatException ex) { SaveResume(); return new(false, ex.Message); }
                catch (NavigationException ex) when (attempt < retryCount && ex is not CoveredTeleportException and not WallStuckException and not CruiseStopUnconfirmedException and not TeleportRecoveryException)
                {
                    context.Log($"路线“{route.Name}”失败，将重新确认起点后重试（{attempt + 1}/{retryCount}）：{ex.Message}");
                }
                catch (NavigationException ex) { SaveResume(); return new(false, ex.Message); }
            }
        }
        catch { SaveResume(); throw; }
    }

    internal static TimeSpan DeadlineAfterMapFix(double distance, TimeSpan elapsed, TimeSpan expires, ref double bestDistance)
    {
        if (!double.IsFinite(distance) || distance < 0 || distance > bestDistance - 6 || elapsed >= expires) return expires;
        var first = double.IsPositiveInfinity(bestDistance);
        bestDistance = distance;
        if (first) return expires;
        return TimeSpan.FromSeconds(Math.Max(expires.TotalSeconds, Math.Min(300, elapsed.TotalSeconds + 45)));
    }

    private async Task<TaskResult> RunOnceAsync(TaskContext context, CancellationToken token, RouteRunProgress progress)
    {
        var firstMap = route.Validate(recognizer.Maps);
        try { route.RequireRunnable(); }
        catch (System.IO.InvalidDataException ex) { return new(false, ex.Message); }
        using var altitude = route.TerrainFlight is not null
            ? new CruiseAltitude(route, context, MountSpeeds, token) : null;
        Trace?.Break();
        var navigationContext = context;
        var switchGate = route.CharacterSwitchEnabled == true ? new RouteSwitchGate(context.Execution) : null;
        var watch = route.AutoCombat == true ? new RouteCombat(context, combat ?? CombatTemplates.Default, recognizer.HasTravelHud) : null;
        if (watch is not null) context = context with { Frames = watch };
        var tracingTeleport = false;
        NavigationObservation? latestWorldFix = null;
        var calibration = FlightCalibration;
        NavigationSession CreateSession() => new(context, recognizer, ObserveStatus)
        {
            FlightCalibration = calibration,
            CruiseSpeed = MountSpeeds.CruiseSpeedForSteering,
            Altitude = altitude,
            SuspendAmbientInput = switchGate is null ? null : switchGate.SuspendAsync,
            ObserveConfirmedPosition = Trace is null ? null : ObservePosition,
            LocalizationInterrupted = Trace is null && altitude is null ? null : () =>
            {
                altitude?.ClearCoverage();
                Trace?.Break();
            }
        };
        void ObserveStatus(NavigationObservation status)
        {
            if (status is { Page: NavigationPage.World, Position: not null } && !status.IsAnchorRelative && !status.HasPendingPosition) progress.Position = status.Position;
            if (StopOnSpecialKibo && route.MarkKibo == true && status is { Page: NavigationPage.World, Position: not null })
                Volatile.Write(ref latestWorldFix, status);
            report(new(status.Position, status.Frame.CapturedAt, status.Diagnostic, status.FacingDegrees));
        }
        void ObservePosition(MapPosition position)
        {
            if (tracingTeleport) Trace!.Break();
            Trace!.Observe(position);
        }
        async ValueTask<IDisposable?> SuspendSwitchAsync(CancellationToken cancellation)
            => switchGate is null ? null : await switchGate.SuspendAsync(cancellation);
        var session = CreateSession();
        var cruiseActive = new CruiseActive();
        using var pulseStop = switchGate is null ? null : CancellationTokenSource.CreateLinkedTokenSource(token);
        var pulse = switchGate is null ? null : new RouteSwitchPulse(navigationContext,
            TimeSpan.FromSeconds(route.CharacterSwitchSeconds!.Value), switchGate, recognizer.HasTravelHud,
            altitude is null ? null : () => cruiseActive.Value, () => altitude?.RecordScan()).RunAsync(pulseStop!.Token);
        var kiboStopped = false;
        var pendingScreenshots = route.MarkKibo == true && ScreenshotOnSpecialKibo && !StopOnSpecialKibo
            ? new RouteMarkers.PendingScreenshots() : null;
        MapPosition? kiboStopPosition = null;
        var kiboMonitor = route.MarkKibo == true && (StopOnSpecialKibo || ScreenshotOnSpecialKibo)
            ? new RouteKiboMonitor(navigationContext, recognizer.HasTravelHud, OnAmbientKibo) : null;
        using var markerStop = kiboMonitor is null ? null : CancellationTokenSource.CreateLinkedTokenSource(token);
        var markerWorker = kiboMonitor is null ? null : Task.Run(async () =>
        {
            try { await kiboMonitor.RunAsync(markerStop!.Token); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (StopOnSpecialKibo && !markerStop!.IsCancellationRequested)
                    navigationContext.RequestStop("特殊奇波检测失败，已停止路线：" + ex.Message);
                else navigationContext.Log("特殊奇波检测失败：" + ex.Message);
            }
        });
        // Keep obstacle progress across mover reconstruction and per-point retries.
        var flightHeight = new FlightHeightBudget();
        var obstacleMemo = new FlightObstacleMemo();
        try
        {
            if (autoPickup && pickup is null) throw new NavigationException("自动拾取能力未装配，路线未启动。");
            var collector = autoPickup ? new NavigationPickup(context, pickup!) : null;
            var pairedKibo = route.MarkKibo == true && !StopOnSpecialKibo;
            using var markers = route.MarkEggs == true || pairedKibo
                ? new RouteMarkers(route.MarkEggs == true, pairedKibo, logDirectory,
                    found => ReactToMarker(found, context, ScreenshotOnSpecialKibo, false, logDirectory, Trace, token),
                    kiboMonitor?.Counter, context.Execution, token) : null;
            RouteAction? activeMount = null;
            var riding = new RouteMount(context, session);
            var lossMonitor = new FlightLossMonitor();
            void ObserveTravel(NavigationObservation observation)
            {
                if (altitude is not null)
                {
                    altitude.AllowGroundRecovery = !flightHeight.PendingReset && activeMount is { MountType: "flying" };
                    if (flightHeight.PendingReset) altitude.AllowValleyLanding = false;
                }
                markers?.Observe(observation);
                if (session.Flying && session.MovementTarget is not null)
                    riding.CheckFlightLoss(lossMonitor, observation);
            }
            if (altitude is not null && Resume is not null) MountSpeeds.UseForResume();
            else if (altitude is not null && route.Points[0].TeleportId is not null)
            {
                var testMount = new RouteMount(navigationContext, new NavigationSession(navigationContext, recognizer));
                await MountSpeeds.PrepareAsync(testMount.TestMountAsync, context.Log, token);
            }
            var autoFix = RouteAutoFixStore.ForCurrentUser(route);
            var preferredSteps = new Dictionary<int, int>();
            int PreferredStep(int i) => preferredSteps.TryGetValue(i, out var step) ? step : preferredSteps[i] = autoFix.PreferredStep(i);
            void RecordFlightEscape(MapPosition target, int step)
            {
                var i = progress.Index;
                if ((uint)i >= route.Points.Count || step is < 0 or > 2) return;
                var point = route.Points[i];
                var owner = point.Map ?? route.Map;
                if (point.Action is not null || point.TeleportId is not null || point.X != target.X || point.Y != target.Y ||
                    (owner.Id, owner.Floor, owner.CoordinateVersion) != (target.MapId, target.Floor, target.CoordinateVersion)) return;
                preferredSteps[i] = step;
                if (!autoFix.Remember(i, step)) context.Log($"第 {i + 1} 点脱困步骤未保存，仅本次运行有效");
            }
            var activeMapId = firstMap.Id;
            var checkInitialRiding = true;
            CoordinateMover? mover = null;
            MapPosition? finalArrival = null;
            TimeSpan liftApplied = TimeSpan.Zero;
            var stepRetries = 0;
            TeleportAttempt? teleport = null;
            var verifyTeleportMount = false;
            var mountSelected = false;
            var singleInputStarted = false;
            NavigationObservation? markerOrigin = null;
            RouteMarkers.Pictures? missingMaps = null;
            var markerSettle = TimeSpan.Zero;
            var retryMarkerMap = false;
            var checkLastBoundary = watch is not null;
            var rejoinAfterBrake = false;
            var index = Resume is null ? 0 : await ResumeFromBreakAsync(Resume);
            while (index < route.Points.Count || checkLastBoundary)
            {
                using var teleportScope = index < route.Points.Count && route.Points[index].TeleportId is not null
                    ? await SuspendSwitchAsync(token) : null;
                progress.Index = Math.Min(index, route.Points.Count - 1);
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
                    var cruiseEnd = index;
                    if (stepRetries == 0 && collector is null && session.Flying && markerOrigin is null &&
                        pendingScreenshots?.HasPending != true && IsCruisePoint(index))
                        while (cruiseEnd + 1 < route.Points.Count && IsCruisePoint(cruiseEnd + 1)) cruiseEnd++;
                    if (cruiseEnd > index && await RunCruiseAsync(index, cruiseEnd))
                    {
                        index = cruiseEnd;
                        if (index == route.Points.Count - 1 && finalArrival is not null)
                            await mover!.ConfirmArrivalAsync(finalArrival, token);
                    }
                    else await RunPointAsync(index);
                    markerOrigin = null;
                    missingMaps = null;
                    index++;
                    if (index < route.Points.Count) progress.Index = index;
                    liftApplied = TimeSpan.Zero;
                    stepRetries = 0;
                    teleport = null;
                    verifyTeleportMount = mountSelected = singleInputStarted = false;
                    if (watch is not null) watch.Watching = false;
                    // Commit the step before using the map. A failed screenshot must not replay an action.
                    await CompleteScreenshotsAsync();
                }
                catch (RouteMarkerFound found)
                {
                    context.Input.ReleaseAll();
                    session.ObserveRouteWorld = null;
                    markerOrigin = found.World;
                    retryMarkerMap = false;
                    missingMaps = null;
                    try { missingMaps = markers!.SaveWorld(found); }
                    catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException)
                    { context.Log("特殊标记的大世界截图保存失败：" + e.Message); }
                    markerSettle = found.Kibo && missingMaps is not null ? SpecialKiboMapSettle : TimeSpan.Zero;
                }
                catch (FlightInterrupted loss) when (index < route.Points.Count && !token.IsCancellationRequested)
                {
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
                    if (!restored) throw new NavigationException($"第 {index + 1} 点重新起飞未成功，保留当前位置。");
                    flightHeight.Reset();
                    stepRetries = 0;
                    context.Log($"第 {index + 1} 点已恢复飞行，重新接入巡航");
                }
                catch (RouteEncounter encounter) when (watch is not null)
                {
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
                        riding = new RouteMount(context, session);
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
                        mover = new CoordinateMover(context, session, location, riding.OnFoot, autoPickup, flightHeight, RecordFlightEscape);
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
                    var landed = await riding.LandForResumeAsync(fix, token);
                    var relaunched = await riding.RelaunchRouteAsync(landed,index,token);
                    if (!session.Flying || altitude.EstimatedHeightMeters is null)
                        throw new NavigationException("低谷落地后未确认复飞，保留当前点位。");
                    altitude.ValleyRecovered(relaunched);
                    stepRetries = 0;
                    flightHeight.Reset();
                    mover = null;
                    finalArrival = null;
                    context.Log($"低谷复飞完成，继续第 {index + 1} 点");
                }
                catch (FlightHeightResetRequested reset)
                {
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
                    {
                        token.ThrowIfCancellationRequested();
                        throw new NavigationException($"第 {index + 1} 点重置高度后未确认复飞，停止路线并保留当前点位。");
                    }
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
                catch (Exception ex) when (index < route.Points.Count && !singleInputStarted && !token.IsCancellationRequested
                    && ex is not HomeTurnRecoveryException and not CoveredTeleportException and not WallStuckException and not CruiseStopUnconfirmedException and not TeleportRecoveryException
                    && ex is NavigationException or InputUnavailableException or InterruptedDragException or OperationCanceledException)
                {
                    Trace?.Break();
                    using var suspended = await SuspendSwitchAsync(token);
                    context.Input.ReleaseAll();
                    session.ObserveRouteWorld = null;
                    var dispatched = teleport is { Phase: not TeleportPhase.NotSent };
                    var viewportRecovery = verifyTeleportMount || teleport is not null && ex is NavigationViewportChangedException;
                    if (dispatched && ex is NavigationWaitTimeoutException || stepRetries >= 3 && (dispatched || viewportRecovery))
                        throw new TeleportRecoveryException($"第 {index + 1} 步传送未能安全确认，已停止路线：{ex.Message}");
                    if (stepRetries >= 3)
                        throw new NavigationException($"第 {index + 1} 步恢复 3 次仍未完成：{ex.Message}");
                    stepRetries++;
                    mover = null;
                    finalArrival = null;
                    context.Log($"第 {index + 1} 步尝试恢复（{stepRetries}/3）：{ex.Message}");
                    await context.Execution.WaitAsync(token);
                    // 非战斗状态（战斗走上面的 RouteEncounter 分支）：飞行路线掉到地面/下坐骑后，长按跳跃即可恢复飞行。
                    if (teleport is null && session.Flying && index < route.Points.Count)
                        await riding.TryRestoreFlightAsync(activeMapId, token);
                    if (teleport is not null && ex is NavigationViewportChangedException changed)
                    {
                        Volatile.Write(ref latestWorldFix, null);
                        calibration = null;
                        session = CreateSession();
                        riding = new RouteMount(context, session);
                        verifyTeleportMount = true;
                        await session.BindTeleportViewportAsync(changed, token);
                    }
                }
                finally { if (watch is not null) watch.Watching = false; }
            }
            if (pendingScreenshots is not null)
            {
                // Drain a scene still being written at the final action or combat boundary.
                markerStop!.Cancel();
                await markerWorker!;
                await CompleteScreenshotsAsync();
            }
            return new(true, $"路线“{route.Name}”的 {route.Points.Count} 个点位已完成");

            async Task CompleteScreenshotsAsync()
            {
                if (pendingScreenshots?.Take() is not { } saved) return;
                token.ThrowIfCancellationRequested();
                using var suspended = await SuspendSwitchAsync(token);
                context.Input.ReleaseAll();
                mover = null;
                finalArrival = null;
                await markers!.CapturePendingMapAsync(context, session, recognizer, activeMapId, saved, token);
            }

            void SaveMarkerMap(FrameSnapshot frame)
            {
                token.ThrowIfCancellationRequested();
                if (missingMaps is not { } pending) return;
                try
                {
                    markers!.SaveMap(pending, frame, stem =>
                    {
                        var remaining = missingMaps!.Stems.Where(s => s != stem).ToArray();
                        missingMaps = remaining.Length == 0 ? null : pending with { Stems = remaining };
                    });
                    context.Log($"已保存标记截图：{string.Join("、", pending.Stems)}（大世界、地区地图）");
                }
                catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException)
                { context.Log("特殊标记的地区地图截图保存失败：" + e.Message); }
            }

            async Task FinishMarkerMapAsync(bool retry, CancellationToken ct)
            {
                var origin = markerOrigin!;
                var position = origin.Position!;
                LocalMapAnchor? anchor = null;
                if (retry)
                {
                    anchor = await session.ResumeMarkerMapAsync(position, origin.Frame, 60, ct, SaveMarkerMap, markerSettle);
                    if (anchor is null)
                    {
                        var current = await session.WaitAsync(o => o.Page == NavigationPage.World && o.Position is { } fix &&
                            fix.SameMap(position) && !o.IsAnchorRelative && !o.HasPendingPosition, "补图恢复后重新确认当前坐标",
                            ct, 5, 350, NavigationStability.Position, minimapOnly: true, requestFreshFrame: true);
                        if (missingMaps is null)
                        {
                            mover = new CoordinateMover(context, session, current, riding.OnFoot, autoPickup, flightHeight, RecordFlightEscape);
                            markerOrigin = null;
                            return;
                        }
                        if (current.Position!.DistanceTo(position) > 60)
                            throw new NavigationException("补图前已离开标记附近，未使用旧位置开图。");
                        origin = current;
                    }
                }
                anchor ??= await session.RelocateOnLocalMapAsync(position, origin.Frame, 60, ct, SaveMarkerMap, markerSettle);
                if (session.Flying && anchor.HasConfirmedHeading)
                {
                    mover ??= new CoordinateMover(context, session, anchor.World with { Position = anchor.Position }, riding.OnFoot, autoPickup, flightHeight, RecordFlightEscape);
                    mover.ResumeFromMap(anchor);
                }
                else
                {
                    try { mover = new CoordinateMover(context, session, await session.LocateNearAnchorAsync(anchor, ct), riding.OnFoot, autoPickup, flightHeight, RecordFlightEscape); }
                    catch (MinimapUnavailableException) { mover = new CoordinateMover(context, session, anchor.World with { Position = anchor.Position }, riding.OnFoot, autoPickup, flightHeight, RecordFlightEscape); }
                }
                markerOrigin = null;
                missingMaps = null;
            }

            bool IsCruisePoint(int i)
            {
                var point = route.Points[i];
                return point is { Action: null, TeleportId: null, X: not null, Y: not null, PreciseLanding: false }
                    && (point.Map?.Id ?? firstMap.Id) == activeMapId && PreferredStep(i) < 0;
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
                        context.Log("移动前未处于飞行状态，恢复飞行");
                        if (!await riding.TryRestoreFlightAsync(map.Id, token))
                            throw new NavigationException("移动前未确认恢复飞行。");
                        start = await session.PrepareRouteAsync(token, map.Id);
                        departure = null;
                    }
                    if (rejoinAfterBrake && session.Flying && start is { Page: NavigationPage.World, Position: { } here,
                        HasPendingPosition: false, IsAnchorRelative: false } && context.Execution.IsObservationCurrent(start.Frame)
                        && NavigationSession.Fresh(start.Frame,600))
                    {
                        var slice = route.Points.Skip(first).Take(last-first+1).Select(p=>map.Position(p.X!.Value,p.Y!.Value)).ToArray();
                        var join = CruiseRejoin.Nearest(slice,0,here);
                        if (join.Index > 0 && here.DistanceTo(slice[0]) > CoordinateMover.FlightCruiseArrivalRadius
                            && altitude is not null && FlightCorridor.CanJoin(here,join.Projection,altitude.CanFlyLevel)
                            && FlightBypass.IsPathClear([(here.X, here.Y), (join.Projection.X, join.Projection.Y)], here.MapId))
                        {
                            context.Log($"制动后接回第 {first+join.Index+1} 点前最近航段，距航线 {join.Distance*CoordinateMover.MetersPerPixel(here):F1} 米");
                            first += join.Index;
                        }
                        rejoinAfterBrake = false;
                    }
                    mover = new CoordinateMover(context, session, start, riding.OnFoot, autoPickup, flightHeight, RecordFlightEscape);
                    if (departure is not null) mover.ResumeFromMap(departure);
                }
                if (!session.Flying)
                {
                    context.Log("飞行自动巡航：当前未处于飞行状态，改回逐点移动");
                    return false;
                }
                context.Log($"飞行自动巡航：{first + 1}–{last + 1}/{route.Points.Count} 共 {last - first + 1} 个点位逐个飞过"
                    + $"（长按 W {CoordinateMover.FlightCruiseHoldSeconds:0.#} 秒进入自动巡航）");
                if (kiboMonitor is not null && pairedKibo) kiboMonitor.NavigationCapturesMap = true;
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
                            var p = route.Points[j];
                            var target = map.Position(p.X!.Value, p.Y!.Value);
                            targets.Add(target);
                            keys.Add($"{target.MapId}:{target.Floor}:{target.X:F1},{target.Y:F1}");
                        }
                        void OnStarted(int local)
                        {
                            var j = attemptFrom + local;
                            index = progress.Index = j;
                            BeginPoint(j);
                            liftApplied = TimeSpan.Zero;
                            stepRetries = 0;
                            teleport = null; verifyTeleportMount = mountSelected = singleInputStarted = false;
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
                finally
                {
                    cruiseActive.Value = false;
                    if (kiboMonitor is not null) kiboMonitor.NavigationCapturesMap = false;
                }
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
                var map = point.Map is { } owner ? recognizer.Maps.Single(m => m.Id == owner.Id) : firstMap;
                session.ObserveRouteWorld = null;
                if (point.Action?.Kind == RouteDefinition.SweepAction)
                {
                    using var suspended = await SuspendSwitchAsync(token);
                    var world = await session.WaitAsync(o => o.Page == NavigationPage.World, "索敌清怪前确认大世界",
                        token, stableMilliseconds: 0, requestFreshFrame: true, observe: session.WorldPageReader);
                    if (session.Mounted || riding.Riding(world.Frame)) await riding.DismountAsync(world, token);
                    Trace?.Break();
                    await new RouteEnemySweep(context, recognizer, watch!).RunAsync(token);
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
                        singleInputStarted = true;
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
                        singleInputStarted = true;
                        await context.Input.PressKeyAsync(world.Frame, key, token);
                    }
                    else
                    {
                        var heavy = point.Action.Kind == RouteDefinition.HeavyAttackAction;
                        if (session.Mounted || riding.Riding(world.Frame))
                            throw new NavigationException(heavy ? "当前正在骑乘，无法执行重击。" : "当前正在骑乘，无法执行普攻。");
                        singleInputStarted = true;
                        var duration = heavy ? TimeSpan.FromSeconds(1) : TimeSpan.FromMilliseconds(60);
                        await context.Input.HoldCurrentMouseAsync(world.Frame, duration, token);
                    }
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
                    else await riding.ExecuteAsync(action, activeMapId, token, prepared,
                        mountSelected: mountSelected, selected: () => mountSelected = true);
                    // 上下坐骑 = 已在地面，高度预算清零（mount 动作本身就在地面召唤，dismount 落地）。
                    if (action.Kind is "mount" or "dismount") flightHeight.Reset();
                    if (action.Kind == "mount") activeMount = action;
                    if (action.Kind == "dismount") activeMount = null;
                    mover = null;
                    finalArrival = null;
                    return;
                }
                if (point.TeleportId is { } id)
                {
                    var node = map.Teleports.Single(n => n.Id == id);
                    tracingTeleport = true;
                    if (pendingScreenshots is not null)
                        session.ObserveDepartureMap = frame =>
                        {
                            if (pendingScreenshots.Take() is { } saved)
                                markers!.SavePendingMaps(context, saved, frame, token);
                        };
                    try
                    {
                        teleport ??= new TeleportAttempt(issued: () =>
                        {
                            if (pendingScreenshots?.Depart() > 0)
                                context.Log("传送前未取得对应的地图，仅保留特殊奇波现场截图");
                        });
                        await session.TeleportAsync(map.Id, id, token, teleport);
                        if (verifyTeleportMount && !node.UsesHomePortal && node.ArrivalMapId != "200000")
                            await riding.ConfirmAfterTeleportAsync(activeMount, token);
                        flightHeight.Reset();
                        obstacleMemo.Clear();
                        altitude?.AfterTeleport(i);
                    }
                    finally { session.ObserveDepartureMap = null; tracingTeleport = false; Trace?.Break(); }
                    activeMapId = node.ArrivalMapId;
                    if (activeMapId == "200000" || altitude is not null)
                    {
                        session.SetMount(false);
                        activeMount = null;
                        checkInitialRiding = true;
                    }
                    mover = null;
                    finalArrival = null;
                    return;
                }
                if (markerOrigin is not null)
                {
                    if (kiboMonitor is not null && pairedKibo) kiboMonitor.NavigationCapturesMap = true;
                    var retry = retryMarkerMap;
                    retryMarkerMap = true;
                    try { await FinishMarkerMapAsync(retry, token); }
                    finally { if (kiboMonitor is not null) kiboMonitor.NavigationCapturesMap = false; }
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
                        context.Log("移动前未处于飞行状态，恢复飞行");
                        if (!await riding.TryRestoreFlightAsync(map.Id, token))
                            throw new NavigationException("移动前未确认恢复飞行。");
                        start = await session.PrepareRouteAsync(token, map.Id);
                        departure = null;
                    }
                    mover = new CoordinateMover(context, session, start, riding.OnFoot, autoPickup, flightHeight, RecordFlightEscape);
                    if (departure is not null) mover.ResumeFromMap(departure);
                }
                var target = map.Position(point.X!.Value, point.Y!.Value);
                MapPosition? NextFlightPoint()
                {
                    if (!session.Flying || collector is not null || stepRetries != 0 ||
                        pendingScreenshots?.HasPending == true ||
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
                        progress.Index = i;
                        point = route.Points[i];
                        target = next;
                        started = context.Execution.Elapsed;
                        expires = TimeSpan.FromMinutes(3);
                        bestMapDistance = double.PositiveInfinity;
                        deadline.CancelAfter(expires);
                        BeginPoint(i);
                    }
                    var generation = context.Execution.Generation;
                    if (kiboMonitor is not null && pairedKibo) kiboMonitor.NavigationCapturesMap = true;
                    try
                    {
                        // A scene may have been recorded while preparing the departure. Pair it before moving.
                        if (pendingScreenshots is not null)
                        {
                            await CompleteScreenshotsAsync();
                            if (mover is null)
                            {
                                var start = await session.PrepareRouteAsync(deadline.Token, map.Id);
                                mover = new CoordinateMover(context, session, start, riding.OnFoot, autoPickup, flightHeight, RecordFlightEscape);
                            }
                        }
                        session.ObserveRouteWorld = ObserveTravel;
                        var preferred = PreferredStep(i);
                        if (preferred >= 0) context.Log($"自动修正：第 {i + 1} 点上次脱离成功用的是第 {preferred + 1} 步，本次从这一步开始");
                        var flight = NextFlightPoint() is not null
                            ? new CoordinateMover.FlightPath(NextFlightPoint, AdvanceFlight) : null;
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
                    finally
                    {
                        session.ObserveRouteWorld = null;
                        if (kiboMonitor is not null) kiboMonitor.NavigationCapturesMap = false;
                    }
                    if (collector is null) break;
                    try
                    {
                        if (context.Execution.Generation != generation) continue;
                        using var suspended = await SuspendSwitchAsync(deadline.Token);
                        if (await collector.CollectAsync(deadline.Token))
                            finalArrival = await mover.ConfirmAfterToolAsync(target, deadline.Token);
                        break;
                    }
                    catch (ObservationInvalidatedException)
                    {
                        context.Input.ReleaseAll();
                        context.Log("重新确认坐标点后继续采集");
                    }
                }
                if (i == route.Points.Count - 1 && finalArrival is not null) await mover!.ConfirmArrivalAsync(finalArrival, token);
            }

            async Task<int> ResumeFromBreakAsync(RouteResumeState resume)
            {
                var pointIndex = resume.PointIndex;
                activeMapId = resume.MapId;
                context.Log($"断点继续：从第 {pointIndex + 1}/{route.Points.Count} 个点位继续，先飞往上次失败位置 ({resume.X:F1}, {resume.Y:F1})");
                var start = await session.PrepareRouteAsync(token);
                if (start is not { Page: NavigationPage.World, Position: { } current, IsAnchorRelative: false, HasPendingPosition: false }
                    || !NavigationSession.Fresh(start.Frame, 2000) || !context.Execution.IsObservationCurrent(start.Frame))
                    throw new NavigationException("断点续跑前未确认当前位置，保留原断点。");
                if (current.MapId == resume.MapId && (current.Floor != resume.Floor || current.CoordinateVersion != resume.CoordinateVersion))
                    throw new NavigationException("断点楼层或坐标版本不匹配，保留原断点。");
                if (current.MapId != resume.MapId)
                {
                    var teleport = -1;
                    for (var j = pointIndex; j >= 0; j--)
                    {
                        if (route.Points[j].TeleportId is not null && recognizer.Maps.Single(m => m.Id == (route.Points[j].Map?.Id ?? firstMap.Id)).Teleports.Single(t => t.Id == route.Points[j].TeleportId).ArrivalMapId == resume.MapId)
                        { teleport = j; break; }
                    }
                    if (teleport < 0)
                        throw new NavigationException("断点继续失败：角色当前不在断点地图，路线在断点之前没有通往该地图的传送点。");
                    var tp = route.Points[teleport];
                    var tpMap = recognizer.Maps.Single(m => m.Id == (tp.Map?.Id ?? firstMap.Id));
                    using (await SuspendSwitchAsync(token))
                    {
                        context.Log($"断点继续：先传送到「{tp.Name}」回到断点地图");
                        await session.TeleportAsync(tpMap.Id, tp.TeleportId!, token, new TeleportAttempt());
                    }
                    activeMapId = tpMap.Teleports.Single(t => t.Id == tp.TeleportId).ArrivalMapId;
                    start = await session.PrepareRouteAsync(token, resume.MapId);
                    mover = null;
                }
                var lastMount = MountBefore(pointIndex);
                var resumeMap = recognizer.Maps.Single(m => (m.Id, m.Floor, m.CoordinateVersion) ==
                    (resume.MapId, resume.Floor, resume.CoordinateVersion));
                var resumeTarget = resumeMap.Position(resume.X, resume.Y);
                var resetAtGround = altitude is not null && route.Points[pointIndex].Terrain is not null
                    && lastMount is { Kind: "mount", MountType: "flying" } && activeMapId != "200000";
                var alreadyThere = resetAtGround && start.Position is { } initial && initial.SameMap(resumeTarget)
                    && initial.DistanceTo(resumeTarget) <= NavigationSession.FlightArrivalRadius;
                if (!alreadyThere && lastMount is { Kind: "mount", MountType: "flying" } && activeMapId != "200000")
                {
                    using var suspended = await SuspendSwitchAsync(token);
                    // Resume creates a new navigation session even if the character stayed mounted.
                    if (riding.Riding(start.Frame))
                    {
                        session.SetMount(true, riding.Flying(start.Frame));
                        context.Log(session.Flying ? "断点继续：已接管当前飞行坐骑" : "断点继续：已确认骑乘，复核移动方式");
                    }
                    else
                    {
                        start = await riding.EnsureOnFootAsync(start, token);
                        await riding.ExecuteAsync(lastMount, activeMapId, token, start);
                        start = await session.PrepareRouteAsync(token, activeMapId);
                    }
                    if (lastMount.MountType == "flying" && !session.Flying)
                    {
                        if (!await riding.TryRestoreFlightAsync(activeMapId, token))
                            throw new NavigationException("断点继续时未确认恢复飞行，已保留原断点。");
                        start = await session.PrepareRouteAsync(token, activeMapId);
                    }
                    activeMount = lastMount;
                    flightHeight.Reset();
                }
                else if (!alreadyThere)
                {
                    using var suspended = await SuspendSwitchAsync(token);
                    start = await riding.EnsureOnFootAsync(start, token);
                    if (lastMount?.Kind == "mount" && activeMapId != "200000")
                    {
                        await riding.ExecuteAsync(lastMount, activeMapId, token, start);
                        activeMount = lastMount;
                        flightHeight.Reset();
                        start = await session.PrepareRouteAsync(token, activeMapId);
                    }
                }
                checkInitialRiding = false;
                if (!alreadyThere)
                {
                    mover = new CoordinateMover(context, session, start, riding.OnFoot, autoPickup, flightHeight, RecordFlightEscape);
                    using var resumeDeadline = context.Execution.CreateDeadline(token);
                    resumeDeadline.CancelAfter(TimeSpan.FromMinutes(3));
                    finalArrival = await mover.MoveAsync(resumeTarget, resumeDeadline.Token, maximumDistance: double.PositiveInfinity,
                        obstacleMemo: obstacleMemo, obstacleKey: $"{resumeTarget.MapId}:{resumeTarget.Floor}:{resumeTarget.X:F1},{resumeTarget.Y:F1}");
                }
                if (resetAtGround)
                {
                    using var suspended = await SuspendSwitchAsync(token);
                    for (var attempt = 0; ; attempt++)
                    {
                        try
                        {
                            var landed = await riding.LandForResumeAsync(resumeTarget, token);
                            var relaunched = await riding.RelaunchRouteAsync(landed,pointIndex,token,recheckLandingOnFocus:true);
                            altitude!.ValleyRecovered(relaunched);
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
                    activeMount = lastMount;
                    flightHeight.Reset();
                    mover = null;
                    finalArrival = null;
                }
                context.Log($"断点继续：已返回断点附近，开始第 {pointIndex + 1} 个点位");
                return pointIndex;
            }

            RouteAction? MountBefore(int pointIndex)
            {
                for (var j = pointIndex - 1; j >= 0; j--)
                {
                    var point = route.Points[j];
                    if (point.Action?.Kind == "mount") return point.Action;
                    if (point.Action?.Kind == "dismount" || point.TeleportId is not null &&
                        (route.TerrainFlight is not null || point.Landing?.Map.Id == "200000")) break;
                }
                return null;
            }
        }
        catch (WallStuckException)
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
                if (markerWorker is not null)
                {
                    markerStop!.Cancel();
                    await markerWorker;
                    if (kiboStopped) Trace?.FoundSpecialKibo(kiboStopPosition);
                }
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
        void OnAmbientKibo(RouteMarkerFound found)
        {
            if (StopOnSpecialKibo)
            {
                var fix = Volatile.Read(ref latestWorldFix);
                if (fix is not null && fix.Frame.SameViewport(found.Detected) &&
                    found.Detected.SystemTimestamp - fix.Frame.SystemTimestamp is var age &&
                    age >= TimeSpan.Zero && age < TimeSpan.FromSeconds(1))
                    kiboStopPosition = fix.Position;
                kiboStopped = true;
                ReactToMarker(found, navigationContext, ScreenshotOnSpecialKibo, true, logDirectory, null, token);
                return;
            }
            try
            {
                var saved = pendingScreenshots?.SaveScene(logDirectory, found, navigationContext.Execution.Generation)
                    ?? RouteMarkers.SaveWorld(logDirectory, found);
                navigationContext.Log($"已保存标记截图：{string.Join("、", saved.Stems)}（现场）");
            }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
            { navigationContext.Log("特殊奇波的现场截图保存失败：" + ex.Message); }
        }
    }

    internal static RouteMarkerFound? ReactToMarker(RouteMarkerFound found, TaskContext context,
        bool screenshot, bool stop, string? logDirectory, RouteTraceRecording? trace, CancellationToken token)
    {
        if (!found.Kibo) return found;
        trace?.FoundSpecialKibo(found.DetectedPosition);
        if (!stop)
            return screenshot ? found : found.Egg ? new RouteMarkerFound(found.World, found.Detected, true, false) : null;

        context.RequestStop(SpecialKiboStopMessage, screenshot ? SaveScene : null);
        token.ThrowIfCancellationRequested();
        throw new InvalidOperationException("当前路线未连接全局停止流程。");

        void SaveScene()
        {
            var scene = new RouteMarkerFound(found.World, found.Detected, false, true, found.DetectedPosition);
            var saved = RouteMarkers.SaveWorld(logDirectory, scene);
            context.Log($"已保存标记截图：{string.Join("、", saved.Stems)}（现场）");
        }
    }

    private sealed class CruiseActive
    {
        public volatile bool Value;
    }
}
