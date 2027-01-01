using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;
using AzurAssistant.Game.Interaction;
using AzurAssistant.Runtime;

namespace AzurAssistant.Features.Routes;

internal enum SpecialKiboAction { Continue, Pause, Stop, Capture }

public sealed class RouteTask(INavigationRecognizer recognizer, RouteDefinition route,
    Action<NavigationStatus> report, IPickupRecognizer? pickup = null, bool autoPickup = false, int retryCount = 0, string? logDirectory = null, CombatTemplate? combat = null) : IGameTask
{
    private sealed class TravelInterrupted : Exception { }
    internal const string SpecialKiboPauseMessage = "发现特殊奇波，路线已暂停";
    internal const string SpecialKiboStopMessage = "已发现特殊奇波，任务已停止";
    internal static readonly TimeSpan SpecialKiboMapSettle = TimeSpan.FromMilliseconds(300);
    internal bool AutoCatchSpecialKibo { get; init; }
    internal bool AllowCaptureNearBoss { get; init; }
    internal bool RecordRouteEggs { get; init; } = true;
    internal FlightTurnCalibration? FlightCalibration { get; init; }
    internal bool ScreenshotOnSpecialKibo { get; init; } = true;
    internal bool StopOnSpecialKibo { get; init; }
    internal bool PauseOnSpecialKibo { get; init; }
    internal static SpecialKiboAction ResolveAction(bool scan, bool stop, bool pause, bool capture)
        => !scan ? SpecialKiboAction.Continue : stop ? SpecialKiboAction.Stop : pause ? SpecialKiboAction.Pause :
            capture ? SpecialKiboAction.Capture : SpecialKiboAction.Continue;

    // 补骑只重建当前航段明确要求的初始爬升，不重放整段升降或旧的空中高度。
    internal static double ResumeLiftSeconds(IReadOnlyList<RoutePoint> points, int index)
    {
        if (index <= 0 || index >= points.Count || points[index] is not { Action: null, TeleportId: null, PreciseLanding: false })
            return 0;
        for (var j = index - 1; j >= 0; j--)
        {
            if (points[j].TeleportId is not null || points[j].PreciseLanding) break;
            if (points[j].Action is not { } action) continue;
            if (action.Kind == "ascend") return Math.Clamp(action.Seconds ?? 0, 0, FlightObstacleMemo.Lift.TotalSeconds);
            break;
        }
        return 0;
    }
    private SpecialKiboAction MarkerAction => ResolveAction(route.MarkKibo == true, StopOnSpecialKibo, PauseOnSpecialKibo, AutoCatchSpecialKibo);
    internal RouteTraceRecording? Trace { get; init; }
    internal int TracePointOffset { get; init; }
    internal RouteResumeState? Resume { get; init; }
    internal RouteDefinition? CheckpointRoute { get; init; }
    public string Id => "route-run";
    public string Name => "运行路线 · " + route.Name;
    public async Task<TaskResult> ExecuteAsync(TaskContext context, CancellationToken token)
    {
        if (MarkerAction == SpecialKiboAction.Capture)
        {
            // 单独的捕捉路线沿用当前任务、输入、进度和暂停生命周期。
            if (route.TerrainFlight is not null)
                return new(false, "含专用高度数据的路线请先关闭自动捕捉。");
            var capture = new CaptureRouteTask(recognizer, route with { Points = route.Points.ToArray() },
                report, pickup, autoPickup, retryCount, logDirectory, combat)
            {
                FlightCalibration = FlightCalibration,
                AutoCatchSpecialKibo = true, AllowCaptureNearBoss = AllowCaptureNearBoss,
                RecordRouteEggs = RecordRouteEggs, ScreenshotOnSpecialKibo = ScreenshotOnSpecialKibo,
                Trace = Trace, TracePointOffset = TracePointOffset, CheckpointRoute = CheckpointRoute,
                Resume = Resume is null ? null : new CaptureRouteResumeState(Resume.Route, Resume.Fingerprint,
                    Resume.PointIndex, Resume.MapId, Resume.Floor, Resume.CoordinateVersion, Resume.X, Resume.Y, Resume.SavedAt)
            };
            return await capture.ExecuteAsync(context, token);
        }
        var whole = CheckpointRoute ?? (Resume is null ? null : route);
        if (Resume is not null && (TracePointOffset != 0 || !Resume.Matches(route, recognizer.Maps)))
            return new(false, "路线内容已变化或断点无效，请重新运行路线。");
        if (whole is not null && (TracePointOffset < 0 || whole.Points.Count - route.Points.Count != TracePointOffset ||
            !ReferenceEquals(whole, route) && !whole.Points.Skip(TracePointOffset).SequenceEqual(route.Points)))
            return new(false, "路线进度与原路线不一致，已停止。");

        var store = whole is null ? null : RouteResumeStore.ForCurrentUser();
        var progress = new RouteRunProgress();
        if (whole is not null)
            progress.Escapes = new RouteEscapePreferences(whole, RouteAutoFixStore.ForCurrentUser(whole), progress);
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
                    (Resume is null || progress.Index <= Resume.PointIndex) &&
                    ex is not CoveredTeleportException and not TeleportRecoveryException and not WallStuckException and not LandingAlignmentException)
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

    private async Task<TaskResult> RunOnceAsync(TaskContext context, CancellationToken token, RouteRunProgress progress)
    {
        var firstMap = route.Validate(recognizer.Maps);
        try { route.RequireRunnable(); }
        catch (System.IO.InvalidDataException ex) { return new(false, ex.Message); }
        Trace?.Break();
        var pauseOnMarker = MarkerAction == SpecialKiboAction.Pause;
        var pause = context.Execution as TaskPauseController;
        if (pauseOnMarker && pause is null) return new(false, "当前运行环境不支持暂停，未启动路线。");
        var navigationContext = context;
        var switchGate = route.CharacterSwitchEnabled == true ? new RouteSwitchGate(context.Execution) : null;
        var watch = route.AutoCombat == true ? new RouteCombat(context, combat ?? CombatTemplates.Default, recognizer.HasTravelHud) : null;
        if (watch is not null) context = context with { Frames = watch };
        var tracingTeleport = false;
        NavigationObservation? latestWorldFix = null;
        var calibration = FlightCalibration;
        MapPosition? observedFix = null;
        NavigationSession CreateSession() => new(context, recognizer, ObserveStatus)
        {
            FlightCalibration = calibration,
            SuspendAmbientInput = switchGate is null ? null : switchGate.SuspendAsync,
            ObserveConfirmedPosition = ObservePosition,
            LocalizationInterrupted = Trace is { } recording ? recording.Break : null
        };
        void ObserveStatus(NavigationObservation status)
        {
            observedFix = status is { Page: NavigationPage.World, IsAnchorRelative: false, HasPendingPosition: false }
                ? status.Position : null;
            if (StopOnSpecialKibo && route.MarkKibo == true && status is { Page: NavigationPage.World, Position: not null })
                Volatile.Write(ref latestWorldFix, status);
            report(new(status.Position, status.Frame.CapturedAt, status.Diagnostic, status.FacingDegrees));
        }
        void ObservePosition(MapPosition position)
        {
            if (ReferenceEquals(observedFix, position)) progress.Position = position;
            if (tracingTeleport) Trace?.Break();
            Trace?.Observe(position);
        }
        async ValueTask<IDisposable?> SuspendSwitchAsync(CancellationToken cancellation)
            => switchGate is null ? null : await switchGate.SuspendAsync(cancellation);
        var session = CreateSession();
        using var pulseStop = switchGate is null ? null : CancellationTokenSource.CreateLinkedTokenSource(token);
        var pulse = switchGate is null ? null : new RouteSwitchPulse(navigationContext,
            TimeSpan.FromSeconds(route.CharacterSwitchSeconds!.Value), switchGate, recognizer.HasTravelHud).RunAsync(pulseStop!.Token);
        var kiboStopped = false;
        int pausePending = 0;
        var pendingScreenshots = route.MarkKibo == true && ScreenshotOnSpecialKibo && !StopOnSpecialKibo && !pauseOnMarker
            ? new RouteMarkers.PendingScreenshots() : null;
        MapPosition? kiboStopPosition = null;
        var kiboMonitor = route.MarkKibo == true && (StopOnSpecialKibo || ScreenshotOnSpecialKibo || pauseOnMarker)
            ? new RouteKiboMonitor(navigationContext, recognizer.HasTravelHud, OnAmbientKibo) : null;
        using var markerStop = kiboMonitor is null ? null : CancellationTokenSource.CreateLinkedTokenSource(token);
        var markerWorker = kiboMonitor is null ? null : Task.Run(async () =>
        {
            try { await kiboMonitor.RunAsync(markerStop!.Token); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if ((StopOnSpecialKibo || pauseOnMarker) && !markerStop!.IsCancellationRequested)
                    navigationContext.RequestStop("特殊奇波检测失败，已停止路线：" + ex.Message);
                else navigationContext.Log("特殊奇波检测失败：" + ex.Message);
            }
        });
        try
        {
            if (autoPickup && pickup is null) throw new NavigationException("自动拾取能力未装配，路线未启动。");
            var collector = autoPickup ? new NavigationPickup(context, pickup!) : null;
            var pairedKibo = route.MarkKibo == true && !StopOnSpecialKibo && !pauseOnMarker;
            using var markers = RecordRouteEggs && route.MarkEggs == true || pairedKibo
                ? new RouteMarkers(RecordRouteEggs && route.MarkEggs == true, pairedKibo, logDirectory,
                    found => ReactToMarker(found, context, ScreenshotOnSpecialKibo, false, logDirectory, Trace, token),
                    kiboMonitor?.Counter, context.Execution, token) : null;
            var flightHeight = new FlightHeightBudget();
            var obstacleMemo = progress.Escapes is { } choices
                ? new FlightObstacleMemo { Preferred = choices.Preferred, Escaped = choices.Record }
                : new FlightObstacleMemo();
            var riding = new RouteMount(context, session);
            var activeMapId = firstMap.Id;
            var checkInitialRiding = true;
            CoordinateMover? mover = null;
            MapPosition? finalArrival = null;
            RouteAction? activeMount = null;
            TimeSpan liftApplied = TimeSpan.Zero;
            var stepRetries = 0;
            TeleportAttempt? teleport = null;
            var verifyTeleportMount = false;
            var mountSelected = false;
            var singleInputStarted = false;
            NavigationObservation? markerOrigin = null;
            RouteMarkers.Pictures? missingMaps = null;
            var markerSettle = TimeSpan.Zero;
            var resumed = pause?.ResumeGeneration;
            bool NeedsRecheck() => pause is not null && pause.ResumeGeneration != resumed;
            // The observer only signals. Let navigation stop the current hold and brake before handing over input.
            void CheckTravel()
            {
                if (Volatile.Read(ref pausePending) != 0 || NeedsRecheck()) throw new TravelInterrupted();
            }
            async Task PauseAtBoundaryAsync()
            {
                if (Interlocked.Exchange(ref pausePending, 0) == 0) return;
                using var suspended = await SuspendSwitchAsync(token);
                Trace?.FoundSpecialKibo(progress.Position);
                Trace?.Break();
                if (await pause!.PauseOnlyAsync(context.Input.ReleaseAll, token, SpecialKiboPauseMessage) == PauseToggleResult.None)
                    throw new NavigationException("无法暂停，已停止路线。");
                context.Log(SpecialKiboPauseMessage + "。手动处理后请回到大世界，再按暂停快捷键继续。");
                await pause.WaitAsync(token);
                token.ThrowIfCancellationRequested();
            }
            var checkLastBoundary = watch is not null;
            var index = Resume is null ? 0 : await ResumeFromBreakAsync(Resume);
            progress.Advance(TracePointOffset + index);
            while (index < route.Points.Count || checkLastBoundary)
            {
                await context.Execution.WaitAsync(token);
                if (Volatile.Read(ref pausePending) != 0 && teleport is null) await PauseAtBoundaryAsync();
                using var teleportScope = index < route.Points.Count && route.Points[index].TeleportId is not null
                    ? await SuspendSwitchAsync(token) : null;
                try
                {
                    if (NeedsRecheck() && teleport is null && index < route.Points.Count)
                    {
                        var currentResume = pause!.ResumeGeneration;
                        Trace?.Break();
                        session.BeforeTravel = null;
                        session.ObserveRouteWorld = null;
                        session.RestartMovementTracking();
                        mover = null;
                        finalArrival = null;
                        markerOrigin = null;
                        missingMaps = null;
                        var next = route.Points[index];
                        if (next.TeleportId is null && !checkInitialRiding && next.Action?.Kind is not ("mount" or "dismount"))
                        {
                            using var suspended = await SuspendSwitchAsync(token);
                            if (await riding.RestoreAfterPauseAsync(activeMount, activeMapId, token))
                            {
                                flightHeight.Reset();
                                var lift = session.Flying ? ResumeLiftSeconds(route.Points, index) : 0;
                                if (lift > 0)
                                {
                                    context.Log($"补骑后按路线重新升高 {lift:g} 秒，再复核位置");
                                    await riding.ExecuteAsync(new RouteAction("ascend", Seconds: lift), activeMapId,
                                        token, liftProgress: flightHeight.AddClimb);
                                }
                            }
                        }
                        resumed = currentResume;
                        context.Log($"路线恢复，重新定位后继续第 {index + 1} 步");
                        if (NeedsRecheck()) continue;
                    }
                    if (watch is not null)
                    {
                        if (teleport is null && (index == route.Points.Count || route.Points[index].Action?.Kind != RouteDefinition.SweepAction))
                            await watch.CheckBoundaryAsync(token);
                        if (index == route.Points.Count) { checkLastBoundary = false; continue; }
                        var point = route.Points[index];
                        // Finish an already-issued teleport or mount transition before handing over.
                        watch.Watching = point.TeleportId is null && (point.Action is null || point.Action.Kind is "ascend" or "descend");
                    }
                    await RunPointAsync(index);
                    markerOrigin = null;
                    missingMaps = null;
                    index++;
                    progress.Advance(index + TracePointOffset);
                    liftApplied = TimeSpan.Zero;
                    stepRetries = 0;
                    teleport = null;
                    verifyTeleportMount = mountSelected = singleInputStarted = false;
                    if (watch is not null) watch.Watching = false;
                    // Commit the step before using the map. A failed screenshot must not replay an action.
                    await CompleteScreenshotsAsync();
                }
                catch (TravelInterrupted)
                {
                    context.Input.ReleaseAll();
                    session.BeforeTravel = null;
                    session.ObserveRouteWorld = null;
                    mover = null;
                }
                catch (RouteEncounter encounter) when (watch is not null)
                {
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
                        finalArrival = null;
                        var location = await session.PrepareRouteAsync(token, activeMapId);
                        if (activeMount is not null && index < route.Points.Count)
                        {
                            await riding.ExecuteAsync(activeMount, activeMapId, token, location);
                            location = await session.PrepareRouteAsync(token, activeMapId);
                        }
                        mover = new CoordinateMover(context, session, location, riding.OnFoot, autoPickup, flightHeight, obstacleMemo);
                        context.Log($"已确认脱战并重新定位于 {location.Position}，继续路线");
                    }
                    catch (NavigationException ex)
                    { throw new RouteCombatException("路线战斗交接未能确认角色位置或骑乘状态：" + ex.Message); }
                }
                catch (FlightHeightResetRequested reset)
                {
                    Trace?.Break();
                    using var suspended = await SuspendSwitchAsync(token);
                    context.Input.ReleaseAll();
                    session.ObserveRouteWorld = null;
                    context.Log($"第 {index + 1} 步脱困后复核飞行高度：{reset.Message}");
                    if (!await riding.ResetFlightHeightAsync(activeMapId, token, activeMount))
                        throw new WallStuckException($"第 {index + 1} 步重置飞行高度失败，停止路线。");
                    flightHeight.Reset();
                    obstacleMemo.Clear();
                    mover = null;
                    finalArrival = null;
                    context.Log($"已重置飞行高度，继续第 {index + 1} 步");
                }
                catch (Exception ex) when (index < route.Points.Count && !singleInputStarted && !token.IsCancellationRequested
                    && ex is not HomeTurnRecoveryException and not CoveredTeleportException and not TeleportRecoveryException and not WallStuckException and not LandingAlignmentException
                    && ex is NavigationException or InputUnavailableException or InterruptedDragException or OperationCanceledException)
                {
                    Trace?.Break();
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
            if (pauseOnMarker)
            {
                markerStop!.Cancel();
                await markerWorker!;
                if (Volatile.Read(ref pausePending) != 0) await PauseAtBoundaryAsync();
            }
            if (pendingScreenshots is not null)
            {
                // Drain a scene still being written at the final action or combat boundary.
                markerStop!.Cancel();
                await markerWorker!;
                await CompleteScreenshotsAsync();
            }
            return new(true, $"路线“{route.Name}”的 {route.Points.Count} 个点位已完成");

            async Task<int> ResumeFromBreakAsync(RouteResumeState resume)
            {
                var pointIndex = resume.PointIndex;
                activeMapId = resume.MapId;
                var resumeTarget = new MapPosition(resume.MapId, resume.Floor, resume.CoordinateVersion, resume.X, resume.Y);
                context.Log($"断点继续：{route.Name} 第 {pointIndex + 1}/{route.Points.Count} 步，复核中断位置 ({resume.X:F1}, {resume.Y:F1})");
                using var suspended = await SuspendSwitchAsync(token);
                // An unrecognized viewport cannot authorize a fallback teleport.
                var start = await session.PrepareRouteAsync(token, activeMapId, recoveringStep: true);
                if (start.Position is not { } current || !current.SameMap(resumeTarget))
                    throw new NavigationException("无法确认断点所在地图和楼层，请回到对应地图后再继续。");
                var lastMount = route.Points.Take(pointIndex).LastOrDefault(p =>
                    p.Action?.Kind is "mount" or "dismount" || p.Landing?.Map.Id == "200000")?.Action;
                if (lastMount?.Kind == "mount" && activeMapId != "200000")
                {
                    // Reuse the mount after rechecking its HUD. Never dismount a character in midair to resume.
                    await riding.ExecuteAsync(lastMount, activeMapId, token, start, mountSelected: true);
                    activeMount = lastMount;
                    start = await session.PrepareRouteAsync(token, activeMapId);
                }
                else start = await riding.EnsureOnFootAsync(start, token);
                checkInitialRiding = false;
                if (start.Position is not { } fix || !fix.SameMap(resumeTarget))
                    throw new NavigationException("断点地图与当前位置不一致，已停止。");
                progress.Position = fix;
                if (fix.DistanceTo(resumeTarget) > session.ArrivalRadius)
                {
                    context.Log("当前位置与中断点有偏差，先返回断点。");
                    obstacleMemo.Bind("resume", resumeTarget);
                    mover = new CoordinateMover(context, session, start, riding.OnFoot, autoPickup, flightHeight, obstacleMemo);
                    using var deadline = context.Execution.CreateDeadline(token);
                    deadline.CancelAfter(TimeSpan.FromMinutes(3));
                    try
                    {
                        finalArrival = await mover.MoveAsync(resumeTarget, deadline.Token, maximumDistance: double.PositiveInfinity);
                    }
                    catch (FlightHeightResetRequested)
                    {
                        throw new WallStuckException("返回断点途中已达到累计上升上限，已保留原断点。请先安全落地再继续。");
                    }
                }
                context.Log($"断点位置已复核，从第 {pointIndex + 1} 步继续");
                return pointIndex;
            }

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
                            mover = new CoordinateMover(context, session, current, riding.OnFoot, autoPickup, flightHeight, obstacleMemo);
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
                    mover ??= new CoordinateMover(context, session, anchor.World with { Position = anchor.Position }, riding.OnFoot, autoPickup, flightHeight, obstacleMemo);
                    mover.ResumeFromMap(anchor);
                }
                else
                {
                    try { mover = new CoordinateMover(context, session, await session.LocateNearAnchorAsync(anchor, ct), riding.OnFoot, autoPickup, flightHeight, obstacleMemo); }
                    catch (MinimapUnavailableException) { mover = new CoordinateMover(context, session, anchor.World with { Position = anchor.Position }, riding.OnFoot, autoPickup, flightHeight, obstacleMemo); }
                }
                markerOrigin = null;
                missingMaps = null;
            }

            void BeginPoint(int i)
            {
                var point = route.Points[i];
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
                    singleInputStarted = progress.UnconfirmedInput = true;
                    await new RouteEnemySweep(context, recognizer, watch!).RunAsync(token);
                    progress.Advance(i + TracePointOffset + 1);
                    context.Log("已完成四个方向索敌，继续路线");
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
                    using var slowWait = seconds >= 3 && !session.Flying && pulse is null && markers is null &&
                        collector is null && watch is null && context.Execution.LowPerformance
                        ? context.Execution.ObserveAtInterval?.Invoke(500) : null;
                    if (!pauseOnMarker)
                        await context.Execution.DelayAsync(TimeSpan.FromSeconds(seconds), token);
                    else
                    {
                        var end = context.Execution.Elapsed + TimeSpan.FromSeconds(seconds);
                        while (end - context.Execution.Elapsed is var left && left > TimeSpan.Zero)
                        {
                            if (Volatile.Read(ref pausePending) != 0) await PauseAtBoundaryAsync();
                            else await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(Math.Min(200, left.TotalMilliseconds)), token);
                        }
                    }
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
                            mountSelected: mountSelected, selected: () => mountSelected = true,
                            landing: previous is { LandingRadius: { } radius, X: { } x, Y: { } y }
                                ? (map.Position(x, y), radius,
                                    i + 1 < route.Points.Count &&
                                    route.Points[i + 1] is { X: { } gx, Y: { } gy, Action: null, TeleportId: null } nextPoint &&
                                    (nextPoint.Map ?? route.Map).Id == map.Id ? map.Position(gx, gy) : null)
                                : null);
                    }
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
                            progress.UnconfirmedInput = true;
                            if (pendingScreenshots?.Depart() > 0)
                                context.Log("传送前未取得对应的地图，仅保留特殊奇波现场截图");
                        });
                        await session.TeleportAsync(map.Id, id, token, teleport);
                        if (verifyTeleportMount && !node.UsesHomePortal && node.ArrivalMapId != "200000")
                            await riding.ConfirmAfterTeleportAsync(activeMount, token);
                    }
                    finally { session.ObserveDepartureMap = null; tracingTeleport = false; Trace?.Break(); }
                    activeMapId = node.ArrivalMapId;
                    if (activeMapId == "200000") { session.SetMount(false); activeMount = null; }
                    mover = null;
                    finalArrival = null;
                    return;
                }
                if (markerOrigin is not null)
                {
                    if (kiboMonitor is not null && pairedKibo) kiboMonitor.NavigationCapturesMap = true;
                    try { await FinishMarkerMapAsync(true, token); }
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
                    mover = new CoordinateMover(context, session, start, riding.OnFoot, autoPickup, flightHeight, obstacleMemo);
                    if (departure is not null) mover.ResumeFromMap(departure);
                }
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
                var target = map.Position(point.X!.Value, point.Y!.Value);
                MapPosition? NextFlightPoint()
                {
                    if (!session.Flying || collector is not null || stepRetries != 0 ||
                        pendingScreenshots?.HasPending == true || route.Points[i].PreciseLanding || i + 1 >= route.Points.Count)
                        return null;
                    var next = route.Points[i + 1];
                    if (next.Action is not null || next.TeleportId is not null || next.PreciseLanding ||
                        next.X is not { } x || next.Y is not { } y || (next.Map?.Id ?? firstMap.Id) != map.Id) return null;
                    return map.Position(x, y);
                }
                void AdvanceFlight(MapPosition next)
                {
                    deadline.Token.ThrowIfCancellationRequested();
                    index = ++i;
                    progress.Advance(i + TracePointOffset);
                    obstacleMemo.Bind(i.ToString(System.Globalization.CultureInfo.InvariantCulture), next);
                    target = next;
                    started = context.Execution.Elapsed;
                    expires = TimeSpan.FromMinutes(3);
                    bestMapDistance = double.PositiveInfinity;
                    deadline.CancelAfter(expires);
                    BeginPoint(i);
                }
                while (true)
                {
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
                                mover = new CoordinateMover(context, session, start, riding.OnFoot, autoPickup, flightHeight, obstacleMemo);
                            }
                        }
                        session.BeforeTravel = CheckTravel;
                        session.ObserveRouteWorld = observation =>
                        {
                            CheckTravel();
                            markers?.Observe(observation);
                        };
                        var flight = NextFlightPoint() is not null
                            ? new CoordinateMover.FlightPath(NextFlightPoint, AdvanceFlight) : null;
                        obstacleMemo.Bind(i.ToString(System.Globalization.CultureInfo.InvariantCulture), target);
                        finalArrival = await mover.MoveRouteAsync(target, deadline.Token, double.PositiveInfinity,
                            VerifiedMapProgress, flight);
                    }
                    catch (RouteMarkerFound found)
                    {
                        context.Input.ReleaseAll();
                        session.ObserveRouteWorld = null;
                        markerOrigin = found.World;
                        missingMaps = null;
                        try { missingMaps = markers!.SaveWorld(found); }
                        catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException)
                        { context.Log("特殊标记的大世界截图保存失败：" + e.Message); }
                        markerSettle = found.Kibo && missingMaps is not null ? SpecialKiboMapSettle : TimeSpan.Zero;
                        await FinishMarkerMapAsync(false, deadline.Token);
                        continue;
                    }
                    finally
                    {
                        session.BeforeTravel = null;
                        session.ObserveRouteWorld = null;
                        if (kiboMonitor is not null) kiboMonitor.NavigationCapturesMap = false;
                    }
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

        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new NavigationException("路线点位执行超时。");
        }
        finally
        {
            try
            {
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
            if (pauseOnMarker)
            {
                Interlocked.Exchange(ref pausePending, 1);
                if (!ScreenshotOnSpecialKibo) return;
            }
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
}
