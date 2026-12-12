using System.Diagnostics;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;
using AzurAssistant.Vision;
using OpenCvSharp;

namespace AzurAssistant.Features.BossFarm;

/// <summary>
/// 黄色 Boss 的「打开地图 → 点这只 Boss 的图标 → 读面板次数 → 追踪/传送 → 确认」这一段。
/// 只管这一段：不负责走位，也不负责战斗，调用方拿到返回的剩余次数后自己决定还要打几次。
/// 地图切换那部分照着 <see cref="MapTeleporter"/> 的写法来（同样的 WaitAsync/ActAsync 调用形状），
/// 因为地区地图的换图路径已经在那里验证过了。任何一步确认不了都抛 <see cref="NavigationException"/>，
/// 让调用方回退到老的「直接传送到传统节点」路径。
/// </summary>
public sealed class BossPanelStep(TaskContext context, INavigationRecognizer recognizer, BossFarmAssets assets, PpOcrReader ocr)
{
    /// <summary>目标图标必须在识别器也认可的可点击范围内（与 <c>NavigationRecognizer</c> 里的判断一致）。</summary>
    // 右侧从 x≈1420 起是详情面板，点上去会落到 UI 上而不是地图，所以可点击区右界收到 1400。
    private const double ClickLeft = 95, ClickRight = 1400, ClickTop = 160, ClickBottom = 915;
    /// <summary>图标在视口外时最多拖动几次地图。</summary>
    private const int MaxDrags = 8;
    /// <summary>点完图标后最多等多久读面板次数。</summary>
    private static readonly TimeSpan PanelReadWindow = TimeSpan.FromSeconds(16);
    /// <summary>读次数的重试间隔。</summary>
    private static readonly TimeSpan PanelPollInterval = TimeSpan.FromMilliseconds(300);

    /// <summary>走完「打开地图 → 点这只 Boss 的图标 → 读面板 → 点追踪/传送 → 确认」，返回面板读到的当日剩余次数（读不到为 null）。</summary>
    public async Task<int?> OpenAndTravelAsync(BossFarmPoint point, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(point);
        token.ThrowIfCancellationRequested();
        var map = recognizer.Maps.SingleOrDefault(m => m.Id == point.MapId)
            ?? throw new NavigationException($"点位 {point.Id} 的地图 {point.MapId} 不在导航目录里。");
        var session = new NavigationSession(context, recognizer);
        context.Log($"准备在「{map.Name}」的地图上找「{point.Name}」的图标（地图坐标 {point.X:0}, {point.Y:0}）");

        string? Displayed(NavigationObservation o) => o.DisplayedMapId ?? o.Position?.MapId
            ?? (recognizer.Maps.Count == 1 && o.Page != NavigationPage.WorldMap ? recognizer.Layout.MapId : null);

        var current = await WaitAsync(session, o => o.Page != NavigationPage.Unknown, "确认当前页面", token,
            recognizer.StartConfirmTimeout?.TotalSeconds ?? 12);
        if (current.Page == NavigationPage.MainMenu) current = await session.EnsureWorldAsync(token);
        for (var transition = 0; transition < 6; transition++)
        {
            if (Displayed(current) == map.Id && current.Page == NavigationPage.LocalMap && current.Registration is not null) break;
            var expectWorldMap = false;
            var expectedLocalMap = Displayed(current);
            if (current.Page == NavigationPage.World)
            {
                context.Log("按 M 打开当前地区的地图");
                await session.ActAsync(current, o => o.Page == NavigationPage.World,
                    (o, ct) => context.Input.PressKeyAsync(o.Frame, GameKey.Map, ct), "打开当前地图", token,
                    stability: NavigationStability.Page, stableMilliseconds: 500, observeForInput: recognizer.ObserveWorldPageAsync);
            }
            else if (current.Page == NavigationPage.WorldMap)
            {
                expectedLocalMap = map.Id;
                if (current.WorldRegion is null)
                    current = await WaitAsync(session, o => o.Page == NavigationPage.WorldMap && o.WorldRegion is not null,
                        $"等待世界地图上的{map.Name}入口", token);
                context.Log($"在世界地图上点「{map.Name}」进入该地区");
                await session.ActAsync(current, o => o.Page == NavigationPage.WorldMap && o.WorldRegion is not null,
                    (o, ct) => context.Input.ClickAsync(o.Frame, o.WorldRegion!.Value, ct), "切换至" + map.Name, token,
                    stability: NavigationStability.Target);
            }
            else if (current.WorldMapButton is not null)
            {
                expectWorldMap = true;
                context.Log("先打开世界地图，准备切到目标地区");
                await session.ActAsync(current, o => o.WorldMapButton is not null,
                    (o, ct) => context.Input.ClickAsync(o.Frame, o.WorldMapButton!.Value, ct), "打开世界地图", token,
                    stability: NavigationStability.Target);
            }
            else if (current.Page is NavigationPage.TeleportDetail or NavigationPage.OverlapChoices)
            {
                context.Log("按 ESC 关掉上一次留下的目标详情");
                await session.ActAsync(current, o => o.Page is NavigationPage.TeleportDetail or NavigationPage.OverlapChoices,
                    (o, ct) => context.Input.PressKeyAsync(o.Frame, GameKey.Escape, ct), "关闭原目标详情", token,
                    stability: NavigationStability.Target);
            }
            else throw new NavigationException("当前页面没有可确认的地图切换入口。");
            // 页面变了不代表切换完成，必须等到目标状态。
            current = await WaitAsync(session, o => expectWorldMap
                    ? o.Page == NavigationPage.WorldMap && o.WorldRegion is not null
                    : current.Page == NavigationPage.World && o.Page == NavigationPage.OtherMap && o.WorldMapButton is not null
                      || (o.Page is NavigationPage.LocalMap or NavigationPage.TeleportDetail or NavigationPage.OverlapChoices)
                        && Displayed(o) is { } shown && (expectedLocalMap is null || shown == expectedLocalMap),
                expectWorldMap ? $"等待世界地图上的{map.Name}入口" : "确认地图切换结果", token);
        }
        if (Displayed(current) != map.Id) throw new NavigationException($"没有进入「{map.Name}」的地图，已停止。");
        if (current.Page is NavigationPage.TeleportDetail or NavigationPage.OverlapChoices)
        {
            await session.ActAsync(current, o => Displayed(o) == map.Id && o.Page is NavigationPage.TeleportDetail or NavigationPage.OverlapChoices,
                (o, ct) => context.Input.PressKeyAsync(o.Frame, GameKey.Escape, ct), "关闭其他目标详情", token);
            current = await WaitAsync(session, o => o.Page == NavigationPage.LocalMap && Displayed(o) == map.Id && o.Registration is not null,
                "返回指定地图", token);
        }
        if (current.Page != NavigationPage.LocalMap || current.Registration is null)
            throw new NavigationException("地区地图没能完成地形对齐，找不到这只 Boss 的图标位置。");

        current = await BringIconIntoViewAsync(session, current, point, map, token);
        await ClickIconAsync(session, current, point, token);
        var remaining = await ReadCountAsync(session, token);
        await TrackOrTeleportAsync(session, point, remaining, token);
        return remaining;
    }

    /// <summary>
    /// 把图标挪进可点击范围：先按当前坐标变换推算屏幕点，出界就拖动画布，
    /// 拖完重新取对齐结果再重新推算，最多 <see cref="MaxDrags"/> 次。
    /// </summary>
    private async Task<NavigationObservation> BringIconIntoViewAsync(NavigationSession session,
        NavigationObservation current, BossFarmPoint point, NavigationMap map, CancellationToken token)
    {
        for (var drag = 0; ; drag++)
        {
            if (current.Registration is not { } transform) throw new NavigationException("缺少当前地图坐标变换，找不到 Boss 图标位置。");
            var projected = transform.Unproject(point.X, point.Y);
            if (Clickable(projected))
                return current;
            if (drag >= MaxDrags)
                throw new NavigationException($"连续拖动 {MaxDrags} 次，推算点仍在可点击范围外（{projected.X:0}, {projected.Y:0}），已停止。");
            var origin = drag % MapDragPlanner.OriginCount;
            context.Log($"「{point.Name}」当前推算屏幕点 ({projected.X:0}, {projected.Y:0}) 不在可点击范围，" +
                        $"第 {drag + 1}/{MaxDrags} 次拖动画布");
            try
            {
                await session.ActAsync(current,
                    o => o.Page == NavigationPage.LocalMap && Displayed(o, map) && o.Registration is not null,
                    async (o, ct) =>
                    {
                        // 用这一帧的对齐结果重新规划，避免拿旧变换拖动。
                        if (MapDragPlanner.Plan(o.Registration!, point.X, point.Y, origin) is not { } fresh)
                        {
                            context.Log("推算目标已经靠近视口中心，不再拖动，重新取一次对齐结果");
                            return;
                        }
                        context.Log($"拖动地图：({fresh.From.X}, {fresh.From.Y}) → ({fresh.To.X}, {fresh.To.Y})");
                        await context.Input.DragAsync(o.Frame, fresh.From, fresh.To, ct);
                    }, "向目标移动地图视口", token, stability: NavigationStability.Registration);
            }
            catch (InterruptedDragException ex)
            {
                // 拖动可能已经移动了地图，所以照样重新对齐一次再决定下一步。
                token.ThrowIfCancellationRequested();
                context.Log("拖动期间画面失效，鼠标已松开，重新确认实际视口：" + ex.Message);
            }
            await context.Execution.DelayAsync(PanelPollInterval, token);
            current = await WaitAsync(session,
                o => o.Page == NavigationPage.LocalMap && Displayed(o, map) && o.Registration is not null,
                "拖动后重新定位地图", token, stability: NavigationStability.Registration);
        }
    }

    /// <summary>点击图标。点击前用最新一帧的对齐结果重新推算一次，避免拖动/动画把位置带偏。</summary>
    private async Task ClickIconAsync(NavigationSession session, NavigationObservation current,
        BossFarmPoint point, CancellationToken token)
    {
        await session.ActAsync(current, o => o.Page == NavigationPage.LocalMap && o.Registration is not null,
            (o, ct) =>
            {
                var fresh = o.Registration!.Unproject(point.X, point.Y);
                if (!Clickable(fresh))
                    throw new NavigationException($"点击前推算点又跑出可点击范围（{fresh.X:0}, {fresh.Y:0}）。");
                var target = new ClientPoint((int)Math.Round(fresh.X), (int)Math.Round(fresh.Y));
                context.Log($"点击「{point.Name}」的地图图标：屏幕坐标 ({target.X}, {target.Y})");
                return context.Input.ClickAsync(o.Frame, target, ct);
            }, "点击 Boss 图标", token, stability: NavigationStability.Registration);
    }

    /// <summary>读「本日剩余挑战次数 N/5」；读不到只记日志，不抛异常（调用方退回兜底规则）。</summary>
    private async Task<int?> ReadCountAsync(NavigationSession session, CancellationToken token)
    {
        if (assets.CountRegion is not { } region)
        {
            context.Log("layout.json 里没有配置读次数的区域，这次不读面板次数。");
            return null;
        }
        var clock = Stopwatch.StartNew();
        for (var attempt = 1; clock.Elapsed < PanelReadWindow; attempt++)
        {
            try
            {
                var observation = await WaitAsync(session, o => o.Page != NavigationPage.Unknown, "读取 Boss 面板",
                    token, stableMilliseconds: 0, observationOnly: true);
                if (await BossCountReader.ReadRemainingAsync(ocr, observation.Frame, region, token) is { } counted)
                {
                    context.Log($"面板读到「本日剩余挑战次数 {counted}/5」");
                    return counted;
                }
                context.Log($"第 {attempt} 次没读到「本日剩余挑战次数」，{PanelPollInterval.TotalMilliseconds:0} 毫秒后重试");
            }
            catch (NavigationException ex)
            {
                context.Log("读取面板次数时没取到稳定画面：" + ex.Message);
            }
            await context.Execution.DelayAsync(PanelPollInterval, token);
        }
        context.Log($"面板次数没读到（{PanelReadWindow.TotalSeconds:0} 秒内），这次按每天 5 次的兜底规则走。");
        return null;
    }

    /// <summary>黄色点「追踪」再确认；红/蓝直接点「传送」。</summary>
    private async Task TrackOrTeleportAsync(NavigationSession session, BossFarmPoint point, int? remaining, CancellationToken token)
    {
        if (point.Color == "yellow")
        {
            var track = assets.TrackButton ?? throw new NavigationException("layout.json 缺少黄色 Boss 的「追踪」按钮坐标。");
            var confirm = assets.TrackConfirm ?? throw new NavigationException("layout.json 缺少「是否传送至目标附近？」的确认按钮坐标。");
            if (remaining == 0)
                context.Log("面板显示今日次数已用完，仍然点一次「追踪」把角色送到附近（调用方会跳过这个点位）");
            await ClickPanelAsync(session, track, "追踪", token);
            // 确认框什么时候弹出来是不定的，所以不硬等一个固定时长：
            // 每次先看一眼是否已经离开地图页（说明已经在传送），没离开就补点一次「确认」，最多 3 次。
            for (var attempt = 1; attempt <= 3; attempt++)
            {
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(attempt == 1 ? 700 : 1200), token);
                if (await LeftMapAsync(session, token))
                {
                    context.Log("确认框已处理，传送已开始");
                    break;
                }
                context.Log($"点「确认」({confirm.X}, {confirm.Y})：确认传送至目标附近（第 {attempt} 次）");
                await ClickPanelAsync(session, confirm, "确认传送", token);
            }
        }
        else
        {
            var teleport = assets.TeleportButton ?? throw new NavigationException("layout.json 缺少红/蓝 Boss 的「传送」按钮坐标。");
            await ClickPanelAsync(session, teleport, "传送", token);
        }
        await context.Execution.DelayAsync(TimeSpan.FromSeconds(2), token);
    }

    /// <summary>点面板上的固定坐标按钮：先取一帧最新画面，再点。</summary>
    private async Task ClickPanelAsync(NavigationSession session, BossFarmPoint2 button, string step, CancellationToken token)
    {
        var observation = await WaitAsync(session, o => o.Page != NavigationPage.Unknown, "准备点击" + step, token);
        context.Log($"点「{step}」：屏幕坐标 ({button.X}, {button.Y})");
        await session.ActAsync(observation, o => o.Page != NavigationPage.Unknown,
            (o, ct) => context.Input.ClickAsync(o.Frame, new ClientPoint(button.X, button.Y), ct), "点「" + step + "」", token,
            stability: NavigationStability.Page, stableMilliseconds: 0);
    }

    /// <summary>看一眼是否已经离开地图页（说明确认框被点掉、传送已经开始）。读不到就当"还没走"。</summary>
    private async Task<bool> LeftMapAsync(NavigationSession session, CancellationToken token)
    {
        try
        {
            await session.WaitAsync(o => o.Page is not (NavigationPage.LocalMap or NavigationPage.TeleportDetail or NavigationPage.OtherMap),
                "等待传送开始", token, 0.9, 0, observationOnly: true);
            return true;
        }
        catch (NavigationWaitTimeoutException) { return false; }
    }

    /// <summary>观察封装：这一路只读画面，不点传送点，所以允许画面稍旧（地图配准本身要几百毫秒）。</summary>
    private Task<NavigationObservation> WaitAsync(NavigationSession session, Func<NavigationObservation, bool> accept, string step,
        CancellationToken token, double timeoutSeconds = 12, double stableMilliseconds = 500,
        NavigationStability stability = NavigationStability.Target, bool observationOnly = true) =>
        session.WaitAsync(accept, step, token, timeoutSeconds, stableMilliseconds, stability, observationOnly: observationOnly);

    private static bool Clickable(Point2d point) =>
        point.X is > ClickLeft and < ClickRight && point.Y is > ClickTop and < ClickBottom;

    private static bool Displayed(NavigationObservation observation, NavigationMap map) =>
        observation.DisplayedMapId == map.Id || (observation.DisplayedMapId is null && observation.Position?.MapId == map.Id);
}
