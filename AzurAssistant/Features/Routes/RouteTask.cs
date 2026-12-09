using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;
using AzurAssistant.Game.Interaction;
using AzurAssistant.Runtime;

namespace AzurAssistant.Features.Routes;

public sealed class RouteTask(INavigationRecognizer recognizer, RouteDefinition route,
    Action<NavigationStatus> report, IPickupRecognizer? pickup = null, bool autoPickup = false, int retryCount = 0, string? logDirectory = null, CombatTemplate? combat = null) : IGameTask
{
    public string Id => "route-run";
    public string Name => "运行路线 · " + route.Name;
    public async Task<TaskResult> ExecuteAsync(TaskContext context, CancellationToken token)
    {
        for (var attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            await context.Execution.WaitAsync(token);
            try { return await RunOnceAsync(context, token); }
            catch (RouteCombatException ex) { return new(false, ex.Message); }
            catch (NavigationException ex) when (attempt < retryCount)
            {
                context.Log($"路线“{route.Name}”失败，将重新确认起点后重试（{attempt + 1}/{retryCount}）：{ex.Message}");
            }
            catch (NavigationException ex) { return new(false, ex.Message); }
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

    private async Task<TaskResult> RunOnceAsync(TaskContext context, CancellationToken token)
    {
        var firstMap = route.Validate(recognizer.Maps);
        try { route.RequireRunnable(); }
        catch (System.IO.InvalidDataException ex) { return new(false, ex.Message); }
        var switchFrames = context.Frames;
        var watch = route.AutoCombat == true ? new RouteCombat(context, combat ?? CombatTemplates.Default, recognizer.HasTravelHud) : null;
        if (watch is not null) context = context with { Frames = watch };
        NavigationSession CreateSession() => new(context, recognizer, o => report(new(o.Position, o.Frame.CapturedAt, o.Diagnostic, o.FacingDegrees)));
        var session = CreateSession();
        var switchGate = new RouteSwitchGate();
        using var switchCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var switchPulse = route.CharacterSwitchEnabled == true && route.CharacterSwitchSeconds is { } switchSeconds
            ? new RouteSwitchPulse(context, TimeSpan.FromSeconds(switchSeconds), switchGate, async ct =>
            {
                var frame = await switchFrames.ReadForInputCheckAsync(System.Diagnostics.Stopwatch.GetElapsedTime(0), ct);
                return frame is null ? null : (NavigationObservation?)await session.WorldPageReader(frame, ct);
            })
            : null;
        var switchTask = switchPulse?.RunAsync(switchCancellation.Token) ?? Task.CompletedTask;
        try
        {
            if (autoPickup && pickup is null) throw new NavigationException("自动拾取能力未装配，路线未启动。");
            var collector = autoPickup ? new NavigationPickup(context, pickup!) : null;
            using var markers = route.MarkEggs == true || route.MarkKibo == true
                ? new RouteMarkers(route.MarkEggs == true, route.MarkKibo == true, logDirectory) : null;
            var riding = new RouteMount(context, session);
            var activeMapId = firstMap.Id;
            var checkInitialRiding = true;
            CoordinateMover? mover = null;
            MapPosition? finalArrival = null;
            RouteAction? activeMount = null;
            TimeSpan liftApplied = TimeSpan.Zero;
            var stepRetries = 0;
            var teleportIssued = false;
            var mountSelected = false;
            var singleInputStarted = false;
            var checkLastBoundary = watch is not null;
            for (var index = 0; index < route.Points.Count || checkLastBoundary;)
            {
                try
                {
                    if (watch is not null)
                    {
                        await watch.CheckBoundaryAsync(token);
                        if (index == route.Points.Count) { checkLastBoundary = false; continue; }
                        var point = route.Points[index];
                        // Finish an already-issued teleport or mount transition before handing over.
                        watch.Watching = point.TeleportId is null && (point.Action is null || point.Action.Kind is "ascend" or "descend");
                    }
                    await RunPointAsync(index);
                    index++;
                    liftApplied = TimeSpan.Zero;
                    stepRetries = 0;
                    teleportIssued = mountSelected = singleInputStarted = false;
                }
                catch (RouteEncounter encounter) when (watch is not null)
                {
                    watch.Watching = false;
                    context.Input.ReleaseAll();
                    session.ObserveRouteWorld = null;
                    context.Log($"路线遇敌，停止移动并接管战斗：{route.Points[Math.Min(index, route.Points.Count - 1)].Name}");
                    try
                    {
                        if (activeMount is not null || riding.Riding(encounter.Frame))
                        {
                            using (switchGate.Suspend())
                                await riding.DismountAsync(new(encounter.Frame, NavigationPage.World), token);
                        }
                        await watch.FightAsync(encounter.Frame, token);
                        session = CreateSession();
                        riding = new RouteMount(context, session);
                        finalArrival = null;
                        NavigationObservation location;
                        using (switchGate.Suspend())
                            location = await session.PrepareRouteAsync(token, activeMapId);
                        if (activeMount is not null && index < route.Points.Count)
                        {
                            using (switchGate.Suspend())
                            {
                                await riding.ExecuteAsync(activeMount, activeMapId, token, location);
                                location = await session.PrepareRouteAsync(token, activeMapId);
                            }
                        }
                        mover = new CoordinateMover(context, session, location, riding.OnFoot, autoPickup);
                        context.Log($"已确认脱战并重新定位于 {location.Position}，继续路线");
                    }
                    catch (NavigationException ex)
                    { throw new RouteCombatException("路线战斗交接未能确认角色位置或骑乘状态：" + ex.Message); }
                }
                catch (Exception ex) when (index < route.Points.Count && !singleInputStarted && !token.IsCancellationRequested
                    && ex is not HomeTurnRecoveryException
                    && ex is NavigationException or InputUnavailableException or InterruptedDragException or OperationCanceledException)
                {
                    context.Input.ReleaseAll();
                    session.ObserveRouteWorld = null;
                    if (stepRetries >= 3)
                        throw new NavigationException($"第 {index + 1} 步恢复 3 次仍未完成：{ex.Message}");
                    stepRetries++;
                    mover = null;
                    finalArrival = null;
                    context.Log($"第 {index + 1} 步尝试恢复（{stepRetries}/3）：{ex.Message}");
                    await context.Execution.WaitAsync(token);
                }
                finally { if (watch is not null) watch.Watching = false; }
            }
            return new(true, $"路线“{route.Name}”的 {route.Points.Count} 个点位已完成");

            async Task RunPointAsync(int i)
            {
                var point = route.Points[i];
                context.Log($"路线 {route.Name}：{i + 1}/{route.Points.Count}，{point.Name}");
                var map = point.Map is { } owner ? recognizer.Maps.Single(m => m.Id == owner.Id) : firstMap;
                session.ObserveRouteWorld = null;
                if (point.Action?.Kind is "attack" or "switch")
                {
                    var settle = TimeSpan.FromMilliseconds(500);
                    await context.Execution.DelayAsync(settle, token);
                    NavigationObservation world;
                    using (switchGate.Suspend())
                        world = await session.WaitAsync(o => o.Page == NavigationPage.World, "角色操作前确认大世界",
                            token, stableMilliseconds: 0, requestFreshFrame: true, observe: session.WorldPageReader);
                    // Use the combat input path for a single tap at the current cursor position.
                    if (point.Action.Kind == "switch")
                    {
                        var key = point.Action.Slot switch { 1 => GameKey.Slot1, 2 => GameKey.Slot2, 3 => GameKey.Slot3,
                            _ => throw new NavigationException("无效的队伍位置。") };
                        using (switchGate.Suspend())
                        {
                            singleInputStarted = true;
                            await context.Input.PressKeyAsync(world.Frame, key, token);
                        }
                    }
                    else
                    {
                        if (session.Mounted || riding.Riding(world.Frame))
                            throw new NavigationException("当前正在骑乘，无法执行普攻。");
                        using (switchGate.Suspend())
                        {
                            singleInputStarted = true;
                            await context.Input.HoldCurrentMouseAsync(world.Frame, TimeSpan.FromMilliseconds(60), token);
                        }
                    }
                    await context.Execution.DelayAsync(settle, token);
                    mover = null;
                    finalArrival = null;
                    return;
                }
                if (point.Action is { } action)
                {
                    NavigationObservation? prepared = null;
                    using (switchGate.Suspend())
                    {
                        if (checkInitialRiding && action.Kind == "mount")
                            prepared = await riding.EnsureOnFootAsync(await session.PrepareRouteAsync(token, activeMapId), token);
                        checkInitialRiding = false;
                        if (action.Kind is "ascend" or "descend")
                        {
                            var remaining = TimeSpan.FromSeconds(action.Seconds!.Value) - liftApplied;
                            if (remaining > TimeSpan.Zero)
                                await riding.ExecuteAsync(action with { Seconds = remaining.TotalSeconds }, activeMapId, token, prepared,
                                    elapsed => liftApplied += elapsed);
                        }
                        else await riding.ExecuteAsync(action, activeMapId, token, prepared,
                            mountSelected: mountSelected, selected: () => mountSelected = true);
                    }
                    if (action.Kind == "mount") activeMount = action;
                    if (action.Kind == "dismount") activeMount = null;
                    mover = null;
                    finalArrival = null;
                    return;
                }
                if (point.TeleportId is { } id)
                {
                    using (switchGate.Suspend())
                        await session.TeleportAsync(map.Id, id, token, teleportIssued, () => teleportIssued = true);
                    activeMapId = map.Teleports.Single(n => n.Id == id).ArrivalMapId;
                    if (activeMapId == "200000") { session.SetMount(false); activeMount = null; }
                    mover = null;
                    finalArrival = null;
                    return;
                }
                if (mover is null)
                {
                    LocalMapAnchor? departure = null;
                    NavigationObservation start;
                    using (switchGate.Suspend())
                    {
                        start = await session.PrepareRouteAsync(token, map.Id, checkInitialRiding ? null : anchor => departure = anchor,
                            recoveringStep: stepRetries > 0);
                        if (checkInitialRiding)
                        {
                            start = await riding.EnsureOnFootAsync(start, token);
                            checkInitialRiding = false;
                        }
                    }
                    mover = new CoordinateMover(context, session, start, riding.OnFoot, autoPickup);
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
                while (true)
                {
                    var generation = context.Execution.Generation;
                    if (markers is not null) session.ObserveRouteWorld = markers.Observe;
                    try { finalArrival = await mover.MoveAsync(target, deadline.Token, maximumDistance: double.PositiveInfinity, verifiedMapDistance: VerifiedMapProgress); }
                    catch (RouteMarkerFound found)
                    {
                        context.Input.ReleaseAll();
                        session.ObserveRouteWorld = null;
                        RouteMarkers.Pictures? pictures = null;
                        try { pictures = markers!.SaveWorld(found); }
                        catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException)
                        { context.Log("特殊标记的大世界截图保存失败：" + e.Message); }
                        LocalMapAnchor anchor;
                        using (switchGate.Suspend())
                            anchor = await session.RelocateOnLocalMapAsync(found.World.Position!, found.World.Frame, 60, deadline.Token,
                            mapFrame =>
                            {
                                if (pictures is null) return;
                                try
                                {
                                    markers!.SaveMap(pictures, mapFrame);
                                    context.Log($"已保存标记截图：{string.Join("、", pictures.Stems)}（大世界、地区地图）");
                                }
                                catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException)
                                { context.Log("特殊标记的地区地图截图保存失败：" + e.Message); }
                            });
                        if (session.Flying && anchor.HasConfirmedHeading) mover.ResumeFromMap(anchor);
                        else
                        {
                            try
                            {
                                NavigationObservation near;
                                using (switchGate.Suspend())
                                    near = await session.LocateNearAnchorAsync(anchor, deadline.Token);
                                mover = new CoordinateMover(context, session, near, riding.OnFoot, autoPickup);
                            }
                            catch (MinimapUnavailableException) { mover = new CoordinateMover(context, session, anchor.World with { Position = anchor.Position }, riding.OnFoot, autoPickup); }
                        }
                        continue;
                    }
                    finally { session.ObserveRouteWorld = null; }
                    if (collector is null) break;
                    try
                    {
                        if (context.Execution.Generation != generation) continue;
                        bool collected;
                        using (switchGate.Suspend())
                            collected = await collector.CollectAsync(deadline.Token);
                        if (collected)
                        {
                            using (switchGate.Suspend())
                                finalArrival = await mover.ConfirmAfterToolAsync(target, deadline.Token);
                        }
                        break;
                    }
                    catch (ObservationInvalidatedException)
                    {
                        context.Input.ReleaseAll();
                        context.Log("重新确认坐标点后继续采集");
                    }
                }
                if (i == route.Points.Count - 1 && finalArrival is not null)
                {
                    using (switchGate.Suspend())
                        await mover!.ConfirmArrivalAsync(finalArrival, token);
                }
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new NavigationException("路线点位执行超时。");
        }
        finally
        {
            switchCancellation.Cancel();
            try { await switchTask; }
            catch (OperationCanceledException) { }
            catch (Exception ex) { context.Log("定时切换角色已停止：" + ex.Message); }
            context.Input.ReleaseAll();
        }
    }
}
