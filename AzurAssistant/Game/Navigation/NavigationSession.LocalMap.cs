using AzurAssistant.Contracts;

namespace AzurAssistant.Game.Navigation;

public sealed record LocalMapAnchor(MapPosition Position, FrameSnapshot MapFrame, NavigationObservation World, double? FacingDegrees = null, int Generation = 0);

public sealed partial class NavigationSession
{
    public async Task<NavigationObservation> LocateNearAnchorAsync(LocalMapAnchor anchor, CancellationToken token)
    {
        var generation = context.Execution.Generation;
        CheckMapEpoch(anchor.MapFrame, generation, anchor.World.Frame);
        if (!Fresh(anchor.MapFrame, 30000) || !context.Execution.IsObservationCurrent(anchor.World.Frame))
            throw new NavigationException("大图锚点已失效，请重新定位。");
        var sawUsableFrame = false;
        recognizer.BeginLocalization(anchor.Position);
        try
        {
            return await WaitAsync(o =>
            {
                CheckMapEpoch(anchor.MapFrame, generation, o.Frame);
                sawUsableFrame = true;
                if (o.Page != NavigationPage.World || o.Position is not { } p) return false;
                if (!p.SameMap(anchor.Position) || p.DistanceTo(anchor.Position) > 8)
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
        double maximumDistance, CancellationToken token, Action<FrameSnapshot>? onMapShown = null)
        => ReadLocalAnchorAsync(origin, referenceFrame, maximumDistance, false, token, onMapShown: onMapShown);

    internal async Task<LocalMapAnchor> RecoverLocalAnchorAsync(MapPosition origin, FrameSnapshot referenceFrame,
        double maximumDistance, int referenceGeneration, CancellationToken token)
    {
        while (true)
        {
            await context.Execution.WaitAsync(token);
            var generation = context.Execution.Generation;
            try
            {
                return await ReadLocalAnchorAsync(origin, referenceFrame, maximumDistance, generation != referenceGeneration, token);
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
        double maximumDistance, bool resumed, CancellationToken token, string? expectedMapId = null, Action<FrameSnapshot>? onMapShown = null)
    {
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
        bool Player(NavigationObservation o)
        {
            var registered = Registered(o);
            if (onMapShown is { } notify && o.Page is (NavigationPage.LocalMap or NavigationPage.TeleportDetail) && o.DisplayedMapId == map.Id)
            {
                onMapShown = null;
                notify(o.Frame);
            }
            if (!registered || o.Position is not { } p)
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
        Task Press(NavigationObservation o, GameKey key, CancellationToken actionToken)
        {
            CheckMapEpoch(referenceFrame, generation, o.Frame);
            return context.Input.PressKeyAsync(o.Frame, key, actionToken);
        }
        try
        {
            var mapAlreadyOpen = false;
            if (resumed)
            {
                // Previously dispatched M/Escape may have taken effect. Bind a fresh observation before any further input.
                var currentPage = await WaitAsync(o => o.Page is NavigationPage.World or NavigationPage.LocalMap or NavigationPage.TeleportDetail,
                    "重新确认大世界或已打开的地区地图", ct, 4, 350, NavigationStability.Page,
                    observationOnly: true, observe: recognizer.ObserveMapAnchorAsync);
                if (!referenceFrame.SameViewport(currentPage.Frame))
                    throw new InputUnavailableException("重新定位时窗口或视口已变化。");
                referenceFrame = currentPage.Frame;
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
            var anchor = await WaitAsync(Player, "确认同图地形与唯一角色箭头", ct, 7, 450,
                NavigationStability.MapPlayer, observationOnly: true, observe: recognizer.ObserveMapAnchorAsync);

            var current = anchor;
            // Escape can close a retained detail panel first. Each press requires its own fresh, registered page.
            for (var i = 0; i < 2; i++)
            {
                var page = current.Page;
                bool Source(NavigationObservation o) => o.Page == page && Registered(o) && SameViewport(current, o);
                await ActAsync(current, Source, (o, t) => Press(o, GameKey.Escape, t), "退出已定位的地区地图", ct,
                    NavigationStability.Registration, observeForInput: recognizer.ObserveTeleportAsync);
                current = await WaitAsync(o => World(o) || page == NavigationPage.TeleportDetail && o.Page == NavigationPage.LocalMap && Registered(o),
                    "确认关闭地图后的页面", ct, 4, 300, NavigationStability.Page, observationOnly: true,
                    observe: page == NavigationPage.LocalMap ? recognizer.ObserveWorldPageAsync : recognizer.ObserveMapAnchorAsync);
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
        { throw new NavigationException("地区地图重定位超过 18 秒，已停止导航。"); }
    }

    private void CheckMapEpoch(FrameSnapshot reference, int generation, FrameSnapshot? frame = null)
    {
        if (generation != context.Execution.Generation || !context.Execution.IsObservationCurrent(reference))
            throw new ObservationInvalidatedException();
        if (frame is not null && !frame.SameViewport(reference))
            throw new InputUnavailableException("地区地图重定位期间窗口或视口已变化。");
    }
}
