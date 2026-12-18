using AzurAssistant.Contracts;
using AzurAssistant.Game.Ui;
using AzurAssistant.Vision;

namespace AzurAssistant.Game.Navigation;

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

    public async Task RunAsync(string mapId, string teleportId, CancellationToken token, bool previouslyIssued = false, Action? issued = null)
    {
        var map = recognizer.Maps.Single(m => m.Id == mapId);
        var target = map.Teleports.Single(t => t.Id == teleportId);
        if (target.UsesHomePortal)
        {
            await EnterHomeAsync(token, previouslyIssued, issued);
            recognizer.BeginLocalization();
            return;
        }
        var destination = recognizer.Maps.Single(m => m.Id == target.ArrivalMapId);
        recognizer.SelectTeleport(mapId, teleportId);
        string? Displayed(NavigationObservation o) => o.DisplayedMapId ?? o.Position?.MapId
            ?? (recognizer.Maps.Count == 1 && o.Page != NavigationPage.WorldMap ? recognizer.Layout.MapId : null);
        var current = await WaitAsync(o => o.Page != NavigationPage.Unknown, "确认传送起点", token,
            recognizer.StartConfirmTimeout?.TotalSeconds ?? 12, stability: NavigationStability.Target);
        if (previouslyIssued && !(current.Page == NavigationPage.TeleportDetail &&
            Displayed(current) == mapId && current.SelectedName == target.Name && current.TeleportButton is not null))
        {
            await ConfirmLandingAsync(target, destination, map, token);
            return;
        }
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
        if (current.Page == NavigationPage.LocalMap)
        {
            await ActAsync(current, o => o.Page == NavigationPage.LocalMap && Displayed(o) == mapId && o.TeleportIcon is not null,
                (o, ct) => context.Input.ClickAsync(o.Frame, o.TeleportIcon!.Value, ct), "选择" + target.Name, token);
            current = await WaitAsync(o => o.Page is NavigationPage.TeleportDetail or NavigationPage.OverlapChoices,
                "等待目标详情或重叠列表", token, stability: NavigationStability.Target);
        }
        if (current.Page == NavigationPage.OverlapChoices)
        {
            if (current.SelectedName != target.Name || current.OverlapChoice is null)
                throw new NavigationException("重叠列表中未确认指定传送点名称。");
            await ActAsync(current, o => o.Page == NavigationPage.OverlapChoices && o.SelectedName == target.Name && o.OverlapChoice is not null,
                (o, ct) => context.Input.ClickAsync(o.Frame, o.OverlapChoice!.Value, ct), "选择重叠目标", token);
            current = await WaitAsync(o => o.Page == NavigationPage.TeleportDetail, "确认传送详情", token,
                stability: NavigationStability.Target);
        }
        if (current.Page != NavigationPage.TeleportDetail || Displayed(current) != mapId || current.SelectedName != target.Name || current.TeleportButton is null)
            throw new NavigationException("详情页未确认指定传送点，未点击传送。");
        context.Log("已确认" + target.Name + "，执行一次传送");
        await ActAsync(current, o => o.Page == NavigationPage.TeleportDetail && Displayed(o) == mapId && o.SelectedName == target.Name && o.TeleportButton is not null,
            (o, ct) => context.Input.ClickAsync(o.Frame, o.TeleportButton!.Value, ct), "传送", token);
        issued?.Invoke();
        await context.Execution.DelayAsync(TimeSpan.FromSeconds(1), token);
        await ConfirmLandingAsync(target, destination, map, token);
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
            await session.ActAsync(current, Prompt, (o, ct) => context.Input.ClickAsync(o.Frame, o.TeleportButton!.Value, ct),
                "确认进入家园", token, observeForInput: recognizer.ObserveHomePortalAsync);
            issued?.Invoke();
            await context.Execution.DelayAsync(timing.ActionSettle, token);
        }
        await Read(Inside, "确认已进入家园", recognizer.TeleportArrivalTimeout?.TotalSeconds ?? 60);
        context.Log("已传送到家园");
    }

    private async Task ConfirmLandingAsync(NavigationTeleport target, NavigationMap destination, NavigationMap map, CancellationToken token)
    {
        var landing = target.LandingX is { } lx && target.LandingY is { } ly ? destination.Position(lx, ly)
            : target.ArrivalMapId == map.Id ? map.Position(target.X, target.Y) : null;
        recognizer.BeginLocalization(landing);
        try
        {
            var arrived = await WaitAsync(o => o.Page == NavigationPage.World && o.Position is { } p && destination.Contains(p)
                && (landing is null || p.DistanceTo(landing) <= target.ArrivalRadius), "验证传送后地图与落点", token,
                recognizer.TeleportArrivalTimeout?.TotalSeconds ?? 60, 700,
                NavigationStability.Stationary);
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
        var originsTried = 1;
        var unmoved = 0;
        var noProgress = 0;
        for (var drag = 0; current.Page == NavigationPage.LocalMap && current.TeleportIcon is null; drag++)
        {
            if (current.Registration is not { } transform) throw new NavigationException("缺少当前地图坐标变换，不能拖动。");
            var gesture = MapDragPlanner.Plan(transform, target.X, target.Y, origin);
            if (gesture is null) throw new NavigationException("目标区域已居中，但未识别到目标传送图标；未按推算坐标盲点。" + current.Diagnostic);
            MapImageMatch? beforeDrag = null;
            var generation = context.Execution.Generation;
            await ActAsync(current, o => o.Page == NavigationPage.LocalMap && correctMap(o) && o.Registration is not null,
                async (o, ct) =>
                {
                    var fresh = MapDragPlanner.Plan(o.Registration!, target.X, target.Y, origin)
                        ?? throw new NavigationException("拖动前目标位置已变化，请重新确认。");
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
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(300), token);
            current = await WaitAsync(o => o.Page == NavigationPage.LocalMap && correctMap(o) && o.Registration is not null,
                "拖动后重新定位地图", token, stability: NavigationStability.Registration);
            if (current.TeleportIcon is not null) break;
            if (generation != context.Execution.Generation)
            { unmoved = noProgress = 0; originsTried = 1; continue; }
            var displacement = MapDragPlanner.Displacement(beforeDrag!, current.Registration!);
            var remaining = MapDragPlanner.TargetDistance(current.Registration!, target.X, target.Y);
            var progress = MapDragPlanner.TargetDistance(beforeDrag!, target.X, target.Y) - remaining;
            context.Log($"拖动反馈：底图移动 {displacement:F1} 像素，接近目标 {progress:F1} 像素，目标距视口中心 {remaining:F1} 像素");
            if (displacement < 4)
            {
                noProgress = 0;
                if (++unmoved < 2) continue;
                if (originsTried == MapDragPlanner.OriginCount)
                    throw new NavigationException("已尝试3个拖动起点（每处连续2次），地图仍未移动；可能已到边界或交互遮挡。");
                origin = (origin + 1) % MapDragPlanner.OriginCount;
                originsTried++;
                unmoved = 0;
                context.Log($"连续两次拖动后底图未移动，更换为起点 {origin + 1}，保持朝目标的拖动方向");
            }
            else
            {
                unmoved = 0;
                originsTried = 1;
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

    /// <summary>可拖区域（地图画布）：避开左侧浮窗、右上角详情面板和底部缩放条。</summary>
    private const int DragLeft = 130, DragRight = 1620, DragTop = 180, DragBottom = 930;
    /// <summary>单次手势最大位移：横向 1000→1300（+30%），纵向受画布高度限制只能到 750。</summary>
    private const double MaxShiftX = 1300, MaxShiftY = DragBottom - DragTop;

    public static (ClientPoint From, ClientPoint To)? Plan(MapImageMatch transform, double x, double y, int origin = 0)
    {
        if (origin < 0 || origin >= OriginCount) throw new ArgumentOutOfRangeException(nameof(origin));
        var target = transform.Unproject(x, y);
        var dx = 760 - target.X; var dy = 520 - target.Y;
        if (Math.Abs(dx) < 55 && Math.Abs(dy) < 55) return null;
        // 单次拖动距离上限再放宽（1000→1300、700→750）。上限不能超过可拖区域本身，
        // 否则手势放不下（原来是硬 Math.Clamp，下限会大于上限直接抛异常）。
        var factor = Math.Min(1, Math.Min(MaxShiftX / Math.Max(1, Math.Abs(dx)), MaxShiftY / Math.Max(1, Math.Abs(dy))));
        var shiftX = (int)Math.Round(dx * factor); var shiftY = (int)Math.Round(dy * factor);
        // 手势要塞进可拖区域：先按方向把落点收进 [Left, Right]×[Top, Bottom]，缩不动就等比缩短。
        var fromX = Math.Clamp(Origins[origin].X, DragLeft, DragRight);
        var fromY = Math.Clamp(Origins[origin].Y, DragTop, DragBottom);
        if (shiftX > 0) fromX = Math.Min(fromX, DragRight - shiftX); else fromX = Math.Max(fromX, DragLeft - shiftX);
        if (shiftY > 0) fromY = Math.Min(fromY, DragBottom - shiftY); else fromY = Math.Max(fromY, DragTop - shiftY);
        var from = new ClientPoint(fromX, fromY);
        var to = new ClientPoint(from.X + shiftX, from.Y + shiftY);
        return (from, to);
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
