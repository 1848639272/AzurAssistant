using AzurAssistant.Contracts;

namespace AzurAssistant.Game.Navigation;

public sealed record LocalMapAnchor(MapPosition Position, FrameSnapshot MapFrame, NavigationObservation World, double? FacingDegrees = null, int Generation = 0)
{
    internal bool HasConfirmedHeading => FacingDegrees is { } map && World.FacingDegrees is { } hud
        && Math.Abs(CameraSteering.Difference(map, hud)) <= 12;
}

public sealed partial class NavigationSession
{
    public async Task<NavigationObservation> LocateNearAnchorAsync(LocalMapAnchor anchor, CancellationToken token)
    {
        var generation = context.Execution.Generation;
        CheckMapEpoch(anchor.MapFrame, generation, anchor.World.Frame);
        if (!Fresh(anchor.MapFrame, 30000) || !context.Execution.IsObservationCurrent(anchor.World.Frame))
            throw new NavigationException("大图锚点已失效，请重新定位。");
        var sawUsableFrame = false;
        BeginLocalization(anchor.Position);
        try
        {
            return await WaitAsync(o =>
            {
                CheckMapEpoch(anchor.MapFrame, generation, o.Frame);
                sawUsableFrame = true;
                if (o.Page != NavigationPage.World || o.Position is not { } p) return false;
                if (!p.SameMap(anchor.Position) || p.DistanceTo(anchor.Position) > (Flying ? FlightArrivalRadius : 8))
                    throw new NavigationException("新小地图位置与大图角色位置不符，停止移动。");
                // An anchor-relative reading can verify the current location but cannot reacquire independent tracking.
                return !o.IsAnchorRelative && Fresh(o.Frame);
            }, "大图定位后复核附近的小地图", token, 3, 350, NavigationStability.Position,
                minimapOnly: true, observationOnly: true);
        }
        catch (NavigationWaitTimeoutException ex) when (sawUsableFrame) { throw new MinimapUnavailableException(ex.Message); }
        finally { recognizer.FinishLanding(); }
    }

    internal async Task<FrameSnapshot> ShortStepFrameAsync(NavigationObservation pose, CancellationToken token)
    {
        if (!context.Execution.IsObservationCurrent(pose.Frame)) throw new ObservationInvalidatedException();
        if (Fresh(pose.Frame, 350)) return pose.Frame;
        // No input is in flight. Compare the minimap on a fresh world frame before using a stationary fix.
        var world = await WorldForInputAsync(pose.Frame, token);
        if (!Fresh(pose.Frame, 1800) || !Fresh(world.Frame, 350) || !context.Execution.IsObservationCurrent(pose.Frame)
            || (pose.FacingDegrees is double heading && (world.FacingDegrees is not double nextHeading ||
                Math.Abs(CameraSteering.Difference(heading, nextHeading)) > 5))
            || !SameStationaryMinimap(pose.Frame, world.Frame))
            throw new ObservationInvalidatedException();
        return world.Frame;
    }

    internal static bool SameStationaryMinimap(FrameSnapshot a, FrameSnapshot b)
    {
        if (a.Width != 1920 || b.Width != 1920 || a.Height != 1080 || b.Height != 1080) return false;
        var first = a.Pixels.Span;
        var next = b.Pixels.Span;
        int changed = 0, count = 0;
        for (var dy = -54; dy <= 54; dy += 3)
        for (var dx = -54; dx <= 54; dx += 3)
        {
            if (dx * dx + dy * dy > 54 * 54) continue;
            var i = (123 + dy) * a.Stride + (145 + dx) * 4;
            var j = (123 + dy) * b.Stride + (145 + dx) * 4;
            var delta = Math.Abs(first[i] - next[j]) + Math.Abs(first[i + 1] - next[j + 1]) + Math.Abs(first[i + 2] - next[j + 2]);
            if (delta > 48) changed++;
            count++;
        }
        return changed * 100 <= count * 5;
    }

    public async Task<NavigationObservation> WorldForInputAsync(FrameSnapshot referenceFrame, CancellationToken token)
    {
        var generation = context.Execution.Generation;
        CheckMapEpoch(referenceFrame, generation);
        return await WaitAsync(o =>
        {
            CheckMapEpoch(referenceFrame, generation, o.Frame);
            return o.Page == NavigationPage.World;
        }, "行动前确认新的大世界画面", token, 3, 0, NavigationStability.Page, requestFreshFrame: true,
            observe: recognizer.ObserveWorldPageAsync);
    }

    /// <summary>Reads the player's marker on the local map, without selecting a destination or moving the character.</summary>
    public Task<LocalMapAnchor> RelocateOnLocalMapAsync(MapPosition origin, FrameSnapshot referenceFrame,
        double maximumDistance, CancellationToken token, Action<FrameSnapshot>? onMapShown = null,
        TimeSpan mapShownSettle = default)
        => ReadLocalAnchorAsync(origin, referenceFrame, maximumDistance, false, token, onMapShown: onMapShown,
            mapShownSettle: mapShownSettle);

    internal async Task<LocalMapAnchor> LocateOnLocalMapAsync(string mapId, FrameSnapshot referenceFrame, CancellationToken token,
        bool requireHeading = false, bool confirmCurrentPage = false)
    {
        const int recoveryLimit = 3;
        var reobserve = confirmCurrentPage || requireHeading || !context.Execution.IsObservationCurrent(referenceFrame);
        for (var recoveries = 0; ; recoveries++)
        {
            await context.Execution.WaitAsync(token);
            try
            {
                return await ReadLocalAnchorAsync(null, referenceFrame, 0, reobserve, token, expectedMapId: mapId,
                    requireHeading: requireHeading);
            }
            catch (ObservationInvalidatedException) when (recoveries < recoveryLimit)
            {
                context.Input.ReleaseAll();
                reobserve = true;
                context.Log($"地区地图定位中断，重新确认当前页面后继续（{recoveries + 1}/{recoveryLimit}）");
            }
        }
    }

    internal async Task<LocalMapAnchor?> ResumeMarkerMapAsync(MapPosition origin, FrameSnapshot referenceFrame,
        double maximumDistance, CancellationToken token, Action<FrameSnapshot> onMapShown, TimeSpan settle)
    {
        context.Input.ReleaseAll();
        var generation = context.Execution.Generation;
        var page = await WaitAsync(o => o.Page is NavigationPage.World or NavigationPage.LocalMap or
            NavigationPage.TeleportDetail or NavigationPage.MapFilter, "重新确认标记截图页面", token,
            5, 350, NavigationStability.Page, requestFreshFrame: true, observe: recognizer.ObserveMarkerPageAsync);
        CheckMapEpoch(page.Frame, generation);
        if (!referenceFrame.SameViewport(page.Frame))
            throw new InputUnavailableException("标记补图期间游戏视口已改变。");
        // The caller will get an independent world fix before resuming the interrupted point.
        if (page.Page == NavigationPage.World) return null;
        return await ReadLocalAnchorAsync(origin, page.Frame, maximumDistance, true, token, onMapShown: onMapShown,
            mapShownSettle: settle, resumedMarkerPage: page);
    }

    internal async Task<LocalMapAnchor> RecoverLocalAnchorAsync(MapPosition origin, FrameSnapshot referenceFrame,
        double maximumDistance, int referenceGeneration, CancellationToken token, bool independentMapFix = false)
    {
        while (true)
        {
            await context.Execution.WaitAsync(token);
            var generation = context.Execution.Generation;
            try
            {
                // A gliding mount can travel past the release estimate while the minimap is blank.
                // Use the registered map and its stable player arrow to establish the new position.
                return await ReadLocalAnchorAsync(independentMapFix || Flying ? null : origin, referenceFrame, maximumDistance,
                    generation != referenceGeneration, token, expectedMapId: origin.MapId);
            }
            catch (ObservationInvalidatedException)
            {
                await context.Execution.WaitAsync(token);
                if (generation == context.Execution.Generation) throw;
                context.Input.ReleaseAll();
            }
        }
    }

    private async Task<LocalMapAnchor> ReadLocalAnchorAsync(MapPosition? origin, FrameSnapshot referenceFrame,
        double maximumDistance, bool resumed, CancellationToken token, string? expectedMapId = null,
        Action<FrameSnapshot>? onMapShown = null, bool requireHeading = false, TimeSpan mapShownSettle = default,
        NavigationObservation? resumedMarkerPage = null)
    {
        using var suspended = SuspendAmbientInput is { } suspend ? await suspend(token) : null;
        LocalizationInterrupted?.Invoke();
        var generation = context.Execution.Generation;
        token.ThrowIfCancellationRequested();
        if (!resumed) CheckMapEpoch(referenceFrame, generation);
        var map = recognizer.Maps.SingleOrDefault(m => origin is null ? m.Id == expectedMapId : m.Contains(origin));
        if (map is null || !resumed && !Fresh(referenceFrame, 30000)
            || origin is not null && (!double.IsFinite(maximumDistance) || maximumDistance is <= 0 or > 90
                || !double.IsFinite(origin.X) || !double.IsFinite(origin.Y) || origin.X < 0 || origin.Y < 0
                || origin.X >= map.Width || origin.Y >= map.Height))
            throw new NavigationException("地区地图重定位缺少有效的近期位置或可达范围。");

        context.Input.ReleaseAll();
        _after = Now;
        var markerMapId = onMapShown is not null ? map.Id : null;
        using var budget = context.Execution.CreateDeadline(token);
        budget.CancelAfter(TimeSpan.FromSeconds(18));
        var ct = budget.Token;
        NavigationObservation? headingStart = null;
        double? stableHeading = null;

        bool World(NavigationObservation o)
        {
            CheckMapEpoch(referenceFrame, generation, o.Frame);
            if (o.Page != NavigationPage.World) return false;
            if (o.Position is { } p && (!map.Contains(p) || origin is not null && p.DistanceTo(origin) > maximumDistance))
                throw new NavigationException("大世界当前坐标与最近位置不一致，停止地区地图重定位。");
            return true;
        }
        bool Registered(NavigationObservation o)
        {
            CheckMapEpoch(referenceFrame, generation, o.Frame);
            if (o.Page is not (NavigationPage.LocalMap or NavigationPage.TeleportDetail)) return false;
            if (o.DisplayedMapId is { } shown && shown != map.Id)
                throw new NavigationException("打开的地区地图与当前位置不同，停止地区地图重定位。");
            return o.DisplayedMapId == map.Id && o.Registration is { Inliers: >= 40, Coverage: >= .35 } match
                && match.Inliers >= match.Matches * .6;
        }
        TimeSpan? mapShownAt = null;
        void CaptureShownMap(NavigationObservation o)
        {
            if (onMapShown is not { } notify) return;
            if (!Registered(o))
            {
                mapShownAt = null;
                return;
            }
            mapShownAt ??= o.Frame.SystemTimestamp;
            if (o.Frame.SystemTimestamp - mapShownAt.Value < mapShownSettle) return;
            onMapShown = null;
            notify(o.Frame);
        }
        bool Player(NavigationObservation o)
        {
            if (!Registered(o) || o.Position is not { } p)
            { headingStart = null; stableHeading = null; return false; }
            if (!map.Contains(p) || !double.IsFinite(p.X) || !double.IsFinite(p.Y) || p.X < 0 || p.Y < 0
                || p.X >= map.Width || p.Y >= map.Height || origin is not null && p.DistanceTo(origin) > maximumDistance)
                throw new NavigationException("大图角色箭头超出本段可达范围，停止地区地图重定位。");
            stableHeading = null;
            if (o.FacingDegrees is not { } facing || !double.IsFinite(facing))
                headingStart = null;
            else if (headingStart?.FacingDegrees is not { } before || !Same(headingStart, o, NavigationStability.MapPlayer)
                || Math.Abs(CameraSteering.Difference(facing, before)) > 6)
                headingStart = o;
            else if (o.Frame.SystemTimestamp - headingStart.Frame.SystemTimestamp >= TimeSpan.FromMilliseconds(450))
                stableHeading = facing;
            return true;
        }
        // Screenshot settling and player stability share the first observation.
        bool AnchorReady(NavigationObservation o) => Player(o) && (!requireHeading || stableHeading is not null);
        Task Press(NavigationObservation o, GameKey key, CancellationToken actionToken)
        {
            CheckMapEpoch(referenceFrame, generation, o.Frame);
            return context.Input.PressKeyAsync(o.Frame, key, actionToken);
        }
        NavigationObservation? lastArrow = null;
        bool gapAfterArrow = false;
        bool ConfirmedAcrossGap(NavigationObservation o)
        {
            if (o.Page != NavigationPage.LocalMap || !Registered(o) ||
                lastArrow is not null && !SameViewport(lastArrow, o))
            {
                lastArrow = null;
                gapAfterArrow = false;
                return false;
            }
            if (o.Position is null || o.FacingDegrees is not double facing || !double.IsFinite(facing))
            {
                gapAfterArrow = lastArrow is not null;
                return false;
            }
            var previous = lastArrow;
            var hadGap = gapAfterArrow;
            lastArrow = o;
            gapAfterArrow = false;
            if (!hadGap || previous?.FacingDegrees is not double before || o.Frame.Id <= previous.Frame.Id)
                return false;
            var elapsed = (o.Frame.SystemTimestamp - previous.Frame.SystemTimestamp).TotalMilliseconds;
            if (elapsed is < 200 or > 1200 || !Same(previous, o, NavigationStability.MapPlayer)
                || Math.Abs(CameraSteering.Difference(facing, before)) > 6 || !Player(o))
                return false;
            stableHeading = facing;
            return true;
        }
        NavigationObservation? firstMissing = null;
        bool Obscured(NavigationObservation o)
        {
            if (o.Page != NavigationPage.LocalMap || !Registered(o) || firstMissing is not null && !SameViewport(firstMissing, o))
            {
                firstMissing = null;
                return false;
            }
            // An animated overlay can reveal the arrow intermittently. Normal stable readings still win in WaitAsync.
            if (o.Position is not null || o.FilterButton is null) return false;
            firstMissing ??= o;
            return o.Frame.SystemTimestamp - firstMissing.Frame.SystemTimestamp >= TimeSpan.FromSeconds(1.2);
        }
        async Task ClearMapMarkersAsync(NavigationObservation source)
        {
            bool CanOpen(NavigationObservation o) => o.Page == NavigationPage.LocalMap && Registered(o)
                && (o.Position is not null || o.FilterButton is not null);
            bool Panel(NavigationObservation o)
            {
                CheckMapEpoch(referenceFrame, generation, o.Frame);
                return o.Page == NavigationPage.MapFilter && o.FilterSelection != MapFilterSelection.Unknown;
            }
            var fresh = await WaitAsync(Player, "重新确认角色箭头及地图筛选入口", ct, 3, 450,
                NavigationStability.MapPlayer, requestFreshFrame: true, observe: recognizer.ObserveMapAnchorAsync,
                acceptImmediately: o => CanOpen(o) && (o.Position is null || !SameViewport(source, o)));
            if (fresh.Position is not null || !SameViewport(source, fresh)) return;
            var opened = false;
            await ActAsync(fresh, CanOpen, async (o, t) =>
            {
                if (o.Position is not null || !SameViewport(source, o)) return;
                await context.Input.ClickAsync(o.Frame, o.FilterButton!.Value, t);
                opened = true;
            }, "打开地图筛选", ct, observeForInput: recognizer.ObserveMapAnchorAsync);
            if (!opened) return;
            context.Log("地区地图上的角色箭头持续无法辨认，打开筛选以隐藏标记");
            var panel = await WaitAsync(Panel, "确认筛选面板与全选状态", ct, 4, 200,
                NavigationStability.Page, observe: recognizer.ObserveMapAnchorAsync);
            bool Cleared(NavigationObservation o) => Panel(o) && o.FilterSelection == MapFilterSelection.Cleared;
            if (!Cleared(panel))
            {
                await ActAsync(panel, Panel, (o, t) => Cleared(o) ? Task.CompletedTask
                    : context.Input.ClickAsync(o.Frame, o.FilterButton!.Value, t),
                    "取消全部地图标记", ct, observeForInput: recognizer.ObserveMapAnchorAsync);
                panel = await WaitAsync(Cleared, "确认已取消全部标记", ct, 4, 200,
                    NavigationStability.Page, observe: recognizer.ObserveMapAnchorAsync);
            }
            // Clicking outside the drawer closes only the filter; the current map and zoom are retained.
            await ActAsync(panel, Cleared, (o, t) => context.Input.ClickAsync(o.Frame, new ClientPoint(550, 480), t),
                "点击左侧空白处收起筛选", ct, observeForInput: recognizer.ObserveMapAnchorAsync);
            context.Log("已收起筛选，重新读取角色位置");
        }
        try
        {
            var mapAlreadyOpen = false;
            if (resumed)
            {
                // Previously dispatched M/Escape may have taken effect. Bind a fresh observation before any further input.
                var currentPage = resumedMarkerPage ?? await WaitAsync(o => o.Page is NavigationPage.World or NavigationPage.LocalMap or NavigationPage.TeleportDetail or NavigationPage.MapFilter,
                    "重新确认大世界或已打开的地区地图", ct, 4, 350, NavigationStability.Page,
                    observationOnly: true, observe: recognizer.ObserveMapAnchorAsync);
                if (!referenceFrame.SameViewport(currentPage.Frame))
                    throw new InputUnavailableException("重新定位时窗口或视口已变化。");
                referenceFrame = currentPage.Frame;
                if (resumedMarkerPage is not null) CheckMapEpoch(referenceFrame, generation);
                if (currentPage.Page == NavigationPage.MapFilter)
                    await ActAsync(currentPage, o => o.Page == NavigationPage.MapFilter, (o, t) =>
                    {
                        CheckMapEpoch(referenceFrame, generation, o.Frame);
                        return context.Input.ClickAsync(o.Frame, new ClientPoint(550, 480), t);
                    }, "恢复时收起地图筛选", ct, NavigationStability.Page,
                        observeForInput: resumedMarkerPage is null ? recognizer.ObserveMapAnchorAsync : recognizer.ObserveMarkerPageAsync);
                mapAlreadyOpen = currentPage.Page != NavigationPage.World;
            }
            if (!mapAlreadyOpen)
            {
                var world = await WaitAsync(World, "松开移动键后确认大世界", ct, 4, 350, NavigationStability.Page,
                    observationOnly: true, observe: recognizer.ObserveMapAnchorAsync);
                await ActAsync(world, World, (o, t) => Press(o, GameKey.Map, t), "打开地区地图重新定位", ct,
                    NavigationStability.Page, observeForInput: recognizer.ObserveWorldPageAsync);
            }
            context.Log("已松开移动键，等待地区地图地形与角色箭头同时稳定");
            var stableMs = requireHeading ? 0 : markerMapId is null ? 450 : Math.Max(450, mapShownSettle.TotalMilliseconds);
            var anchor = await WaitAsync(AnchorReady, "确认同图地形与唯一角色箭头", ct, 7, stableMs,
                NavigationStability.MapPlayer, observationOnly: true, observe: recognizer.ObserveMapAnchorAsync,
                acceptImmediately: o =>
                {
                    CaptureShownMap(o);
                    var recovered = ConfirmedAcrossGap(o) || Obscured(o);
                    return recovered && onMapShown is null;
                }, markerMapId: markerMapId);
            if (anchor.Position is null)
            {
                budget.CancelAfter(TimeSpan.FromSeconds(22));
                await ClearMapMarkersAsync(anchor);
                headingStart = null;
                stableHeading = null;
                lastArrow = null;
                gapAfterArrow = false;
                anchor = await WaitAsync(AnchorReady, "筛选后确认同图地形与唯一角色箭头", ct, 7, requireHeading ? 0 : 450,
                    NavigationStability.MapPlayer, observationOnly: true, observe: recognizer.ObserveMapAnchorAsync,
                    acceptImmediately: ConfirmedAcrossGap, markerMapId: markerMapId);
            }

            var current = anchor;
            // Escape can close a retained detail panel first. Each press requires its own fresh, registered page.
            for (var i = 0; i < 2; i++)
            {
                var page = current.Page;
                bool Source(NavigationObservation o) => o.Page == page && Registered(o) && SameViewport(current, o)
                    && (markerMapId is null || SameViewport(anchor, o));
                async Task<NavigationObservation> CheckExit(FrameSnapshot f, CancellationToken t)
                {
                    CheckMapEpoch(referenceFrame, generation, f);
                    var freshPage = await recognizer.ObserveMarkerPageAsync(f, t);
                    if (freshPage.Page != page) throw new NavigationException("退出标记地图前页面已变化，需重新确认。");
                    var fresh = await recognizer.ObserveTeleportAsync(f, t);
                    if (!Source(fresh)) throw new NavigationException("退出标记地图前地图或视图已变化，需重新定位。");
                    return fresh;
                }
                var source = markerMapId is null ? current : await WaitAsync(Source, "退出标记地图前复核视图", ct,
                    stableMilliseconds: 0, stability: NavigationStability.Registration, requestFreshFrame: true, observe: CheckExit);
                await ActAsync(source, Source, (o, t) => Press(o, GameKey.Escape, t), "退出已定位的地区地图", ct,
                    NavigationStability.Registration, observeForInput: markerMapId is null ? recognizer.ObserveTeleportAsync : CheckExit);
                current = await WaitAsync(o => World(o) || page == NavigationPage.TeleportDetail && o.Page == NavigationPage.LocalMap && Registered(o),
                    "确认关闭地图后的页面", ct, 4, 300, NavigationStability.Page, observationOnly: true,
                    observe: page == NavigationPage.LocalMap ? recognizer.ObserveWorldPageAsync :
                        markerMapId is null ? recognizer.ObserveMapAnchorAsync : recognizer.ObserveTeleportAsync);
                if (current.Page == NavigationPage.World)
                {
                    var hud = await WorldForInputAsync(referenceFrame, ct);
                    CheckMapEpoch(referenceFrame, generation, hud.Frame);
                    context.Log($"地区地图复核位置 ({anchor.Position!.X:F1}, {anchor.Position.Y:F1})，已确认返回大世界");
                    return new(anchor.Position, anchor.Frame, hud, stableHeading, generation);
                }
            }
            throw new NavigationException("未确认地区地图已关闭，停止导航。");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && ct.IsCancellationRequested)
        { throw new NavigationException("地区地图重定位超时，已停止导航。"); }
    }

    private void CheckMapEpoch(FrameSnapshot reference, int generation, FrameSnapshot? frame = null)
    {
        if (generation != context.Execution.Generation || !context.Execution.IsObservationCurrent(reference))
            throw new ObservationInvalidatedException();
        if (frame is not null && !frame.SameViewport(reference))
            throw new InputUnavailableException("地区地图重定位期间窗口或视口已变化。");
    }
}
