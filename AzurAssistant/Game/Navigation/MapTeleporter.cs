using AzurAssistant.Contracts;
using AzurAssistant.Game.Ui;
using AzurAssistant.Vision;

namespace AzurAssistant.Game.Navigation;

// An uncertain response to a projected click must not restart the step or the route.
internal sealed class CoveredTeleportException(string message) : NavigationException(message);
internal sealed class TeleportRecoveryException(string message) : NavigationException(message);

internal enum TeleportPhase { NotSent, Uncertain, Sent, Landed }

// One step owns this state across retries, including a replacement navigation session.
internal sealed class TeleportAttempt(bool previouslyIssued = false, Action? issued = null)
{
    internal TeleportPhase Phase { get; private set; } = previouslyIssued ? TeleportPhase.Sent : TeleportPhase.NotSent;

    internal LoadingScreenWait? LandingWait { get; set; }

    internal async Task DispatchAsync(Func<Task> click)
    {
        if (Phase != TeleportPhase.NotSent) throw new TeleportRecoveryException("传送可能已生效，禁止重复点击。");
        Phase = TeleportPhase.Uncertain;
        try { await click(); }
        catch (ObservationInvalidatedException)
        {
            // The input lease rejected the observation before dispatch. ActAsync may retry from a fresh frame.
            Phase = TeleportPhase.NotSent;
            throw;
        }
        Issued();
    }

    internal void Issued()
    {
        Phase = TeleportPhase.Sent;
        issued?.Invoke();
    }

    internal void Landed()
    {
        if (Phase == TeleportPhase.Uncertain) Issued();
        Phase = TeleportPhase.Landed;
    }
}

/// <summary>Selects a map, moves its viewport, verifies the named detail and validates the destination.</summary>
public sealed class MapTeleporter(TaskContext context, INavigationRecognizer recognizer, NavigationSession session)
{
    private Task<NavigationObservation> WaitAsync(Func<NavigationObservation, bool> accept, string step,
        CancellationToken token, double timeoutSeconds = 12, double stableMilliseconds = 500,
        NavigationStability stability = NavigationStability.Target) =>
        session.WaitAsync(accept, step, token, timeoutSeconds, stableMilliseconds, stability, teleportOnly: true, observationOnly: true);

    private Task ActAsync(NavigationObservation source, Func<NavigationObservation, bool> accept,
        Func<NavigationObservation, CancellationToken, Task> action, string step, CancellationToken token,
        NavigationStability stability = NavigationStability.Target) =>
        session.ActAsync(source, accept, action, step, token, stability, teleportOnly: true, stableMilliseconds: 500);

    public Task RunAsync(string mapId, string teleportId, CancellationToken token, bool previouslyIssued = false, Action? issued = null)
        => RunAsync(mapId, teleportId, token, new TeleportAttempt(previouslyIssued, issued));

    internal async Task RunAsync(string mapId, string teleportId, CancellationToken token, TeleportAttempt attempt)
    {
        var map = recognizer.Maps.Single(m => m.Id == mapId);
        var target = map.Teleports.Single(t => t.Id == teleportId);
        if (target.UsesHomePortal)
        {
            await EnterHomeAsync(token, attempt.Phase != TeleportPhase.NotSent, attempt.Issued);
            attempt.Landed();
            recognizer.BeginLocalization();
            return;
        }
        var destination = recognizer.Maps.Single(m => m.Id == target.ArrivalMapId);
        recognizer.SelectTeleport(mapId, teleportId);
        if (attempt.Phase != TeleportPhase.NotSent)
        {
            // The same detail may remain visible during a delayed transfer. It is never permission to send again.
            context.Log($"传送{(attempt.Phase == TeleportPhase.Uncertain ? "可能已发出" : "已发出")}，仅复核{target.Name}落点");
            session.RestartMovementTracking();
            await ConfirmLandingAsync(target, destination, map, attempt, token);
            attempt.Landed();
            return;
        }
        var current = await WaitAsync(o => o.Page != NavigationPage.Unknown, "确认传送起点", token,
            recognizer.StartConfirmTimeout?.TotalSeconds ?? 12, stability: NavigationStability.Target);
        if (current.Page == NavigationPage.MainMenu) current = await session.EnsureWorldAsync(token);
        for (var transition = 0; transition < 6; transition++)
        {
            if (Displayed(current) == mapId && current.Page is NavigationPage.LocalMap or NavigationPage.TeleportDetail or NavigationPage.OverlapChoices) break;
            var openingFromWorld = current.Page == NavigationPage.World;
            var previousMap = Displayed(current);
            var expectWorldMap = false;
            var expectedLocalMap = previousMap;
            if (openingFromWorld)
            {
                await session.ActAsync(current, o => o.Page == NavigationPage.World,
                    (o, ct) => context.Input.PressKeyAsync(o.Frame, GameKey.Map, ct), "打开当前地图", token,
                    stability: NavigationStability.Page, stableMilliseconds: 500, observeForInput: recognizer.ObserveWorldPageAsync);
            }
            else if (current.Page == NavigationPage.WorldMap)
            {
                expectedLocalMap = mapId;
                if (current.WorldRegion is null)
                    current = await WaitAsync(o => o.Page == NavigationPage.WorldMap && o.WorldRegion is not null,
                        $"等待世界地图上的{map.Name}入口", token);
                await ActAsync(current, o => o.Page == NavigationPage.WorldMap && o.WorldRegion is not null,
                    (o, ct) => context.Input.ClickAsync(o.Frame, o.WorldRegion!.Value, ct), "切换至" + map.Name, token);
            }
            else if (current.WorldMapButton is not null)
            {
                expectWorldMap = true;
                await ActAsync(current, o => o.WorldMapButton is not null,
                    (o, ct) => context.Input.ClickAsync(o.Frame, o.WorldMapButton!.Value, ct), "打开世界地图", token);
            }
            else if (current.Page is NavigationPage.TeleportDetail or NavigationPage.OverlapChoices)
            {
                await ActAsync(current, o => o.Page is NavigationPage.TeleportDetail or NavigationPage.OverlapChoices,
                    (o, ct) => context.Input.PressKeyAsync(o.Frame, GameKey.Escape, ct), "关闭原目标详情", token);
            }
            else throw new NavigationException("当前页面没有可确认的地图切换入口。");
            // A changed page alone can be an unfinished transition. Require the requested destination state.
            current = await WaitAsync(o => expectWorldMap
                    ? o.Page == NavigationPage.WorldMap && o.WorldRegion is not null
                    : current.Page == NavigationPage.World && o.Page == NavigationPage.OtherMap && o.WorldMapButton is not null
                      || (o.Page is NavigationPage.LocalMap or NavigationPage.TeleportDetail or NavigationPage.OverlapChoices)
                        && Displayed(o) is { } shown && (expectedLocalMap is null || shown == expectedLocalMap),
                expectWorldMap ? $"等待世界地图上的{map.Name}入口" : "确认地图切换结果", token, stability: NavigationStability.Target);
            // Only this stable frame precedes both the region switch and the first pan.
            if (openingFromWorld) session.ObserveDepartureMap?.Invoke(current.Frame);
        }
        if (Displayed(current) != mapId) throw new NavigationException("未进入指定地图，已停止。");
        if (current.Page is NavigationPage.TeleportDetail or NavigationPage.OverlapChoices && current.SelectedName != target.Name)
        {
            await ActAsync(current, o => Displayed(o) == mapId && o.Page is NavigationPage.TeleportDetail or NavigationPage.OverlapChoices,
                (o, ct) => context.Input.PressKeyAsync(o.Frame, GameKey.Escape, ct), "关闭其他目标详情", token);
            current = await WaitAsync(o => o.Page == NavigationPage.LocalMap && Displayed(o) == mapId,
                "返回指定地图", token, stability: NavigationStability.Target);
        }
        current = await FindTargetAsync(current, target, o => Displayed(o) == mapId, token);
        if (current.Page == NavigationPage.LocalMap && current.TeleportIcon is null)
            current = await ConfirmCoveredAsync(current, map, target, token);
        if (current.Page == NavigationPage.LocalMap && current.TeleportIcon is null && current.CoveredNode is not null)
        {
            var node = current.Registration!.Unproject(target.X, target.Y);
            var point = current.CoveredNode.ExposedTip ?? new ClientPoint((int)Math.Round(node.X), (int)Math.Round(node.Y));
            try
            {
                await session.ActAsync(current, o => ReferenceEquals(o, current) && !o.Frame.DeferIfObscured(point.X - 40, point.Y - 48, 80, 96),
                    (o, ct) =>
                    {
                        context.Log($"已连续确认玩家箭头遮挡{target.Name}，按节点投影 ({node.X:F2},{node.Y:F2}) 在 ({point.X},{point.Y}) 尝试打开一次详情");
                        return context.Input.ClickAsync(o.Frame, point, ct);
                    }, "选择被遮挡的节点", token,
                    observeForInput: (_, _) => throw new NavigationException("遮挡节点复核帧已失效。"));
                current = await WaitAsync(o => o.Page is NavigationPage.TeleportDetail or NavigationPage.OverlapChoices,
                    "等待遮挡节点详情或重叠列表", token);
                await CompleteAsync(current, map, destination, target, token, attempt);
            }
            catch (NavigationViewportChangedException) when (attempt.Phase != TeleportPhase.NotSent) { throw; }
            catch (Exception ex) when (!token.IsCancellationRequested &&
                ex is NavigationException or InputUnavailableException or OperationCanceledException)
            {
                throw new CoveredTeleportException($"遮挡节点未确认传送完成，停止重试。{ex.Message}");
            }
            return;
        }
        if (current.Page == NavigationPage.LocalMap)
        {
            await ActAsync(current, o => o.Page == NavigationPage.LocalMap && Displayed(o) == mapId && o.TeleportIcon is not null,
                (o, ct) => context.Input.ClickAsync(o.Frame, o.TeleportIcon!.Value, ct), "选择" + target.Name, token);
            current = await WaitAsync(o => o.Page is NavigationPage.TeleportDetail or NavigationPage.OverlapChoices,
                "等待目标详情或重叠列表", token, stability: NavigationStability.Target);
        }
        await CompleteAsync(current, map, destination, target, token, attempt);
    }

    private string? Displayed(NavigationObservation o) => o.DisplayedMapId ?? o.Position?.MapId
        ?? (recognizer.Maps.Count == 1 && o.Page != NavigationPage.WorldMap ? recognizer.Layout.MapId : null);

    private async Task CompleteAsync(NavigationObservation current, NavigationMap map, NavigationMap destination,
        NavigationTeleport target, CancellationToken token, TeleportAttempt attempt)
    {
        var mapId = map.Id;
        if (current.Page == NavigationPage.OverlapChoices)
        {
            if (Displayed(current) != mapId || current.SelectedName != target.Name || current.OverlapChoice is null)
                throw new NavigationException("重叠列表中未确认指定传送点名称。");
            await ActAsync(current, o => o.Page == NavigationPage.OverlapChoices && Displayed(o) == mapId && o.SelectedName == target.Name && o.OverlapChoice is not null,
                (o, ct) => context.Input.ClickAsync(o.Frame, o.OverlapChoice!.Value, ct), "选择重叠目标", token);
            current = await WaitAsync(o => o.Page == NavigationPage.TeleportDetail, "确认传送详情", token,
                stability: NavigationStability.Target);
        }
        if (current.Page != NavigationPage.TeleportDetail || Displayed(current) != mapId || current.SelectedName != target.Name || current.TeleportButton is null)
            throw new NavigationException("详情页未确认指定传送点，未点击传送。");
        context.Log("已确认" + target.Name + "，执行一次传送");
        await ActAsync(current, o => o.Page == NavigationPage.TeleportDetail && Displayed(o) == mapId && o.SelectedName == target.Name && o.TeleportButton is not null,
            (o, ct) => attempt.DispatchAsync(() => context.Input.ClickAsync(o.Frame, o.TeleportButton!.Value, ct)), "传送", token);
        await context.Execution.DelayAsync(TimeSpan.FromSeconds(1), token);
        await ConfirmLandingAsync(target, destination, map, attempt, token);
        attempt.Landed();
    }

    private async Task<NavigationObservation> ConfirmCoveredAsync(NavigationObservation initial, NavigationMap map,
        NavigationTeleport target, CancellationToken token)
    {
        static bool Reliable(NavigationMap map, MapImageMatch match) =>
            map.AcceptsLocalMapScale(match.Scale) && match.Inliers >= 40 && match.Inliers <= match.Matches &&
            match.Inliers >= .6 * match.Matches && match.Coverage >= .35 && match.MedianError is >= 0 and <= 1.5;
        if (initial.DisplayedMapId != map.Id || target.IconTemplate != "map-node-icon" ||
            initial.Registration is not { } baseline || !Reliable(map, baseline))
            throw new NavigationException("目标区域已居中，但未识别到目标传送图标，无法确认遮挡。" + initial.Diagnostic);

        var generation = context.Execution.Generation;
        var previous = initial;
        NavigationObservation? first = null;
        // Two independent observations, followed by a fresh input check. Never reuse a
        // frozen stream, or a candidate from before a pause or a viewport change.
        for (var i = 0; i < 3; i++)
        {
            var next = await session.WaitAsync(_ => true, "复核箭头遮挡与节点投影", token, 3, 0,
                requestFreshFrame: true, observe: recognizer.ObserveCoveredTeleportAsync);
            if (generation != context.Execution.Generation || next.Page != NavigationPage.LocalMap ||
                next.DisplayedMapId != map.Id || !next.Frame.SameViewport(previous.Frame))
                throw new NavigationException("复核遮挡时地图、视口或运行状态改变，未点击节点。");
            if (next.TeleportIcon is not null)
                return await WaitAsync(o => o.Page == NavigationPage.LocalMap && o.DisplayedMapId == map.Id &&
                    o.TeleportIcon is not null, "重新确认可见节点", token);
            if (next.CoveredNode is not { } candidate || candidate.MapId != map.Id || candidate.TeleportId != target.Id ||
                next.Registration is not { } match || !Reliable(map, match) || MapDragPlanner.Plan(match, target.X, target.Y) is not null ||
                !(MapDragPlanner.Displacement(baseline, match) <= 2) || !(MapDragPlanner.Displacement(previous.Registration!, match) <= 2))
                throw new NavigationException("目标区域已居中，但未确认箭头覆盖目标或地形投影不稳定，未点击节点。" + next.Diagnostic);
            if (next.Frame.Pixels.Span.SequenceEqual(previous.Frame.Pixels.Span) ||
                first is not null && (next.Frame.SystemTimestamp - previous.Frame.SystemTimestamp > TimeSpan.FromSeconds(1.5) ||
                    !(MapDragPlanner.Displacement(first.Registration!, match) <= 2) ||
                    Math.Abs(first.CoveredNode!.Marker.X - candidate.Marker.X) > 3 ||
                    Math.Abs(first.CoveredNode.Marker.Y - candidate.Marker.Y) > 3 ||
                    next.Frame.Pixels.Span.SequenceEqual(first.Frame.Pixels.Span)))
                throw new NavigationException("遮挡候选画面重复、不连续或箭头移动，未点击节点。");
            first ??= next;
            previous = next;
        }
        return previous;
    }

    private async Task EnterHomeAsync(CancellationToken token, bool previouslyIssued, Action? issued)
    {
        var timing = DailyUiTiming.Default;
        bool Outside(NavigationObservation o) => o.Page == NavigationPage.World && !o.IsInHome;
        bool Inside(NavigationObservation o) => o.Page == NavigationPage.World && o.IsInHome;
        bool Prompt(NavigationObservation o) => o.Page == NavigationPage.HomeConfirmation && o.TeleportButton is not null;
        Task<NavigationObservation> Read(Func<NavigationObservation, bool> accept, string step, double seconds = 12) =>
            session.WaitAsync(accept, step, token, seconds, timing.StableDuration.TotalMilliseconds,
                observationOnly: true, observe: recognizer.ObserveHomePortalAsync);
        Task SendKey(NavigationObservation source, Func<NavigationObservation, bool> accept, GameKey key, string step) =>
            session.ActAsync(source, accept, (o, ct) => context.Input.PressKeyAsync(o.Frame, key, ct), step, token,
                NavigationStability.Page, observeForInput: recognizer.ObserveHomePortalAsync);

        if (!previouslyIssued)
        {
            var current = await Read(o => o.Page != NavigationPage.Unknown, "确认家园传送起点");
            for (var i = 0; i < 3 && current.Page is NavigationPage.MainMenu or NavigationPage.LocalMap or NavigationPage.WorldMap; i++)
            {
                var previous = current.Page;
                await SendKey(current, o => o.Page == previous, GameKey.Escape, "返回游戏场景");
                await context.Execution.DelayAsync(timing.ActionSettle, token);
                current = await Read(o => o.Page != NavigationPage.Unknown && o.Page != previous, "确认游戏场景已恢复");
            }
            if (Inside(current))
            {
                context.Log("角色已在家园");
                return;
            }
            if (Outside(current))
            {
                await SendKey(current, Outside, GameKey.HomePortal, "按 H 进入家园");
                await context.Execution.DelayAsync(timing.ActionSettle, token);
                current = await Read(Prompt, "确认进入家园弹窗");
            }
            if (!Prompt(current)) throw new NavigationException("未确认进入家园提示，停止家园传送。");
            await session.ActAsync(current, Prompt, (o, ct) => context.Input.ClickMenuAsync(o.Frame, o.TeleportButton!.Value, ct, FrameSnapshot.NavigationInputMaxAge),
                "确认进入家园", token, observeForInput: recognizer.ObserveHomePortalAsync);
            issued?.Invoke();
            await context.Execution.DelayAsync(timing.ActionSettle, token);
        }
        await Read(Inside, "确认已进入家园", recognizer.TeleportArrivalTimeout?.TotalSeconds ?? 60);
        context.Log("已传送到家园");
    }

    private async Task ConfirmLandingAsync(NavigationTeleport target, NavigationMap destination, NavigationMap map,
        TeleportAttempt attempt, CancellationToken token)
    {
        var landing = target.LandingX is { } lx && target.LandingY is { } ly ? destination.Position(lx, ly)
            : target.ArrivalMapId == map.Id ? map.Position(target.X, target.Y) : null;
        recognizer.BeginLocalization(landing);
        try
        {
            // A replacement session resumes the same local attempt, including any time already spent.
            var timeout = recognizer.TeleportArrivalTimeout;
            if (timeout is null) attempt.LandingWait ??= new(context.Execution, TimeSpan.FromSeconds(60));
            var arrived = await session.WaitForLandingAsync(o => o.Page == NavigationPage.World && o.Position is { } p
                && destination.Contains(p) && (landing is null || p.DistanceTo(landing) <= target.ArrivalRadius),
                timeout, attempt.LandingWait, token);
            if (attempt.LandingWait is { } wait) context.Log($"传送落点确认完成，{wait.Timing}");
            context.Log($"传送到达 {destination.Name} ({arrived.Position!.X:F1}, {arrived.Position.Y:F1})");
        }
        finally { recognizer.FinishLanding(); }
    }

    private async Task<NavigationObservation> FindTargetAsync(NavigationObservation current, NavigationTeleport target,
        Func<NavigationObservation, bool> correctMap, CancellationToken token)
    {
        // Count only active time, across all successful drags and alternate starts. Progress never renews the deadline.
        using var deadline = context.Execution.CreateDeadline(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        try { return await DragToTargetAsync(current, target, correctMap, deadline.Token); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.Token.IsCancellationRequested)
        { throw new NavigationException($"寻找{target.Name}已用满3分钟，尚未确认目标图标；已停止拖动。"); }
    }

    private async Task<NavigationObservation> DragToTargetAsync(NavigationObservation current, NavigationTeleport target,
        Func<NavigationObservation, bool> correctMap, CancellationToken token)
    {
        var origin = 0;
        var failedStarts = new List<ClientPoint>(2 * MapDragPlanner.OriginCount);
        var noProgress = 0;
        for (var drag = 0; current.Page == NavigationPage.LocalMap && current.TeleportIcon is null; drag++)
        {
            if (current.Registration is not { } transform) throw new NavigationException("缺少当前地图坐标变换，不能拖动。");
            var gesture = MapDragPlanner.Plan(transform, target.X, target.Y, origin);
            if (gesture is null) break;
            MapImageMatch? beforeDrag = null;
            ClientPoint actualStart = default;
            NavigationObservation? found = null;
            var generation = context.Execution.Generation;
            await ActAsync(current, o => o.Page == NavigationPage.LocalMap && correctMap(o) && o.Registration is not null,
                async (o, ct) =>
                {
                    if (o.TeleportIcon is not null) { found = o; return; }
                    var fresh = MapDragPlanner.PlanOrdinary(o.Registration!, target.X, target.Y, origin, failedStarts)
                        ?? throw new NavigationException("目标位置已变化或没有安全的拖动起点，停止拖动。");
                    actualStart = fresh.From;
                    beforeDrag = o.Registration;
                    context.Log($"寻找{target.Name}：第 {drag + 1} 次拖动，起点 {origin + 1} ({fresh.From.X},{fresh.From.Y}) → ({fresh.To.X},{fresh.To.Y})");
                    try { await context.Input.DragAsync(o.Frame, fresh.From, fresh.To, ct); }
                    catch (InterruptedDragException ex) when (ex.InnerException is InputUnavailableException
                        and not ForegroundLostException && !NavigationSession.Fresh(o.Frame, 1000))
                    {
                        // Some of the drag may already have moved the map. Re-register before planning another gesture.
                        ct.ThrowIfCancellationRequested();
                        context.Log("地图拖动期间观察帧到期，鼠标已松开，重新确认实际视口");
                    }
                }, "向目标移动地图视口", token, NavigationStability.Registration);
            if (found is not null) return found;
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(300), token);
            current = await WaitAsync(o => o.Page == NavigationPage.LocalMap && correctMap(o) && o.Registration is not null,
                "拖动后重新定位地图", token, stability: NavigationStability.Registration);
            if (current.TeleportIcon is not null) break;
            if (generation != context.Execution.Generation)
            { failedStarts.Clear(); noProgress = origin = 0; continue; }
            var displacement = MapDragPlanner.Displacement(beforeDrag!, current.Registration!);
            var remaining = MapDragPlanner.TargetDistance(current.Registration!, target.X, target.Y);
            var progress = MapDragPlanner.TargetDistance(beforeDrag!, target.X, target.Y) - remaining;
            context.Log($"拖动反馈：底图移动 {displacement:F1} 像素，接近目标 {progress:F1} 像素，目标距视口中心 {remaining:F1} 像素");
            if (displacement < 4)
            {
                noProgress = 0;
                failedStarts.Add(actualStart);
                if (failedStarts.Count >= 2 * MapDragPlanner.OriginCount)
                    throw new NavigationException("连续6次拖动地图仍未移动，可能已到边界或交互遮挡。");
                // 底图移动时沿用成功的基础起点，避免长距离拖图反复返回受阻的屏幕位置。
                origin = (origin + 1) % MapDragPlanner.OriginCount;
                context.Log($"连续 {failedStarts.Count} 次底图未移动，改用起点 {origin + 1}");
            }
            else
            {
                failedStarts.Clear();
                noProgress = progress < 8 ? noProgress + 1 : 0;
                if (noProgress >= 2)
                    throw new NavigationException("底图已移动，但连续两次未接近目标；请检查地图边界或缩放状态。");
            }
        }
        return current;
    }
}

public static class MapDragPlanner
{
    private static readonly ClientPoint[] Origins = [new(760, 520), new(1040, 380), new(520, 680)];
    public static int OriginCount => Origins.Length;

    public static (ClientPoint From, ClientPoint To)? Plan(MapImageMatch transform, double x, double y, int origin = 0)
        => Plan(transform, x, y, origin, 640, 420);

    // 贴边时不同编号可能落在同一点。按实际拖过的坐标避让，平移整段手势而不裁剪向量。
    internal static (ClientPoint From, ClientPoint To)? PlanOrdinary(MapImageMatch transform, double x, double y,
        int origin, IReadOnlyList<ClientPoint> failedStarts)
    {
        if (Plan(transform, x, y, origin) is not { } plan) return null;
        bool Available(ClientPoint from) => !failedStarts.Any(p =>
            Math.Abs(p.X - from.X) < 64 && Math.Abs(p.Y - from.Y) < 64);
        if (failedStarts.Count < OriginCount && Available(plan.From)) return plan;

        static bool Inside(ClientPoint p) => p.X is >= 120 and <= 1420 && p.Y is >= 170 and <= 880;
        ReadOnlySpan<(int X, int Y)> offsets =
            [(96, 0), (-96, 0), (0, 96), (0, -96), (96, 96), (-96, -96), (96, -96), (-96, 96),
             (192, 0), (-192, 0), (192, 96), (-192, -96), (192, -96), (-192, 96)];
        foreach (var (dx, dy) in offsets)
        {
            var from = new ClientPoint(plan.From.X + dx, plan.From.Y + dy);
            var to = new ClientPoint(plan.To.X + dx, plan.To.Y + dy);
            if (Inside(from) && Inside(to) && Available(from)) return (from, to);
        }
        return null;
    }

    internal static (ClientPoint From, ClientPoint To)? PlanBoss(MapImageMatch transform, double x, double y, int origin)
        => Plan(transform, x, y, origin, 768, 504);

    private static (ClientPoint From, ClientPoint To)? Plan(MapImageMatch transform, double x, double y, int origin,
        double horizontal, double vertical)
    {
        if (origin < 0 || origin >= OriginCount) throw new ArgumentOutOfRangeException(nameof(origin));
        var target = transform.Unproject(x, y);
        var dx = 760 - target.X; var dy = 520 - target.Y;
        if (Math.Abs(dx) < 55 && Math.Abs(dy) < 55) return null;
        var factor = Math.Min(1, Math.Min(horizontal / Math.Max(1, Math.Abs(dx)), vertical / Math.Max(1, Math.Abs(dy))));
        var shiftX = (int)Math.Round(dx * factor); var shiftY = (int)Math.Round(dy * factor);
        // Translate the entire gesture inside the map interior, preserving its direction and length.
        var from = new ClientPoint(Math.Clamp(Origins[origin].X, 120 - Math.Min(0, shiftX), 1420 - Math.Max(0, shiftX)),
            Math.Clamp(Origins[origin].Y, 170 - Math.Min(0, shiftY), 880 - Math.Max(0, shiftY)));
        return (from, new(from.X + shiftX, from.Y + shiftY));
    }

    public static double TargetDistance(MapImageMatch transform, double x, double y)
    {
        var target = transform.Unproject(x, y);
        return Math.Sqrt(Math.Pow(target.X - 760, 2) + Math.Pow(target.Y - 520, 2));
    }

    public static double Displacement(MapImageMatch before, MapImageMatch after)
    {
        var distance = 0d;
        foreach (var point in new[] { new ClientPoint(160, 180), new ClientPoint(1250, 180), new ClientPoint(760, 850) })
        {
            var reference = before.Project(point.X, point.Y);
            var moved = after.Unproject(reference.X, reference.Y);
            distance = Math.Max(distance, Math.Sqrt(Math.Pow(moved.X - point.X, 2) + Math.Pow(moved.Y - point.Y, 2)));
        }
        return distance;
    }
}
