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
    // 有效点击范围（实测自「地图识别时，有效点击范围.png」的红框）：
    // 只有把图标拖进这个框里再点，才不会误触右侧按钮 / 顶部标题 / 底部滑条。
    private const double ClickLeft = 182, ClickRight = 1741, ClickTop = 213, ClickBottom = 901;
    /// <summary>拖动时留的余量：让图标落在框内更靠里的位置，点起来更稳。</summary>
    private const double ClickMargin = 40;
    /// <summary>图标在视口外时最多拖动几次地图。</summary>
    private const int MaxDrags = 14;
    /// <summary>
    /// 连续拖动地图都没反应时，拖动起点的随机偏移半径 = **1/10 个屏幕宽度**（1920/10 = 192 像素）。
    /// 用户 12-14："随机偏移一点点距离"就是指 1/10 屏宽。
    /// </summary>
    private const int DragJitter = 192;
    /// <summary>地区地图右下角「世界地图」按钮的固定坐标（1920×1080，实测自「世界地图.png」）。</summary>
    private static readonly ClientPoint WorldMapButton = new(1775, 1025);
    /// <summary>世界地图上各地区入口的固定坐标（实测自「世界地图.png」）。</summary>
    private static readonly Dictionary<string, ClientPoint> WorldRegionEntry = new()
    {
        ["100000"] = new(910, 360),    // 新芽山谷
        ["101000"] = new(1099, 639),   // 弗利斯城邦
        ["200000"] = new(792, 666),    // 夏露露村
    };
    /// <summary>点完图标后最多等多久读面板次数。</summary>
    private static readonly TimeSpan PanelReadWindow = TimeSpan.FromSeconds(16);
    /// <summary>读次数的重试间隔。</summary>
    private static readonly TimeSpan PanelPollInterval = TimeSpan.FromMilliseconds(300);
    /// <summary>「是否传送至目标附近？」白色底板上的取样区域（1920×1080 客户端像素，实测自截图）。</summary>
    private static readonly BossFarmRect DialogProbe = new(560, 440, 200, 70);
    /// <summary>等二次确认窗口出现/消失的单次窗口。</summary>
    private static readonly TimeSpan DialogWait = TimeSpan.FromSeconds(1.6);

    /// <summary>走完「打开地图 → 点这只 Boss 的图标 → 读面板 → 点追踪/传送 → 确认」，返回面板读到的当日剩余次数（读不到为 null）。</summary>
    /// <summary>
    /// 打开地图 → 点图标 → （读次数）→ 追踪/传送 → 确认。
    /// **瞬时失效（"观察帧已过期 / 输入不可用"）就地重来**（用户 12-14：不要为此放宽全局限帧龄，
    /// 在面板这一步加容错即可）。以前这类瞬时异常直接让整步失败，外部"重试一次 → 改用直接传送"，
    /// 红/蓝 Boss 没有可回退的传统传送点 → 整个点位重来，看着就是卡住不动（22:57 柯瑞夏）。
    /// </summary>
    public async Task<int?> OpenAndTravelAsync(BossFarmPoint point, CancellationToken token, bool readCount = true)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { return await OpenAndTravelCoreAsync(point, token, readCount); }
            catch (Exception ex) when (ex is InputUnavailableException or ObservationInvalidatedException
                && !token.IsCancellationRequested && attempt < 4)
            {
                context.Log($"面板这一步遇到瞬时失效（第 {attempt}/3 次，{ex.Message}）→ 2 秒后重新来一遍");
                await context.Execution.DelayAsync(TimeSpan.FromSeconds(2), token);
            }
        }
    }

    private async Task<int?> OpenAndTravelCoreAsync(BossFarmPoint point, CancellationToken token, bool readCount = true)
    {
        ArgumentNullException.ThrowIfNull(point);
        token.ThrowIfCancellationRequested();
        var map = recognizer.Maps.SingleOrDefault(m => m.Id == point.MapId)
            ?? throw new NavigationException($"点位 {point.Id} 的地图 {point.MapId} 不在导航目录里。");
        var session = new NavigationSession(context, recognizer);
        // 关键：先告诉识别器"要切到哪张地图"。世界地图上的地区入口是按【目标地图】匹配模板的，
        // 不设的话识别器会沿用默认目标（夏露露村 200000），于是点到那个没有 Boss 的村子上去。
        var teleportForTarget = map.Teleports.FirstOrDefault(t => t.Id == point.TeleportId)
            ?? map.Teleports.FirstOrDefault(t => !t.UsesHomePortal)
            ?? map.Teleports.FirstOrDefault();
        if (teleportForTarget is not null)
        {
            recognizer.SelectTeleport(map.Id, teleportForTarget.Id);
            context.Log($"地图切换目标设为「{map.Name}」（{map.Id}）");
        }
        else context.Log($"「{map.Name}」没有可用传送点，切图目标无法设置");
        context.Log($"准备在「{map.Name}」的地图上找「{point.Name}」的图标（地图坐标 {point.X:0}, {point.Y:0}）");

        string? Displayed(NavigationObservation o) => o.DisplayedMapId ?? o.Position?.MapId
            ?? (recognizer.Maps.Count == 1 && o.Page != NavigationPage.WorldMap ? recognizer.Layout.MapId : null);

        // 只确认「页面不是未知」——稳定窗口会把一次地图配准（600ms+）拖成两次，白等一秒多。
        var current = await WaitAsync(session, o => o.Page != NavigationPage.Unknown, "确认当前页面", token,
            recognizer.StartConfirmTimeout?.TotalSeconds ?? 12, stableMilliseconds: 0);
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
                // **按固定坐标点「世界地图」和「目标地区」，不做地形配准**：
                // 弗利斯城邦那张图配准一次要 2 秒以上，配准完画面就过期了，
                // 用识别去点按钮会永远 12 秒确认失败（连切图动作都发不出去）。
                context.Log("先打开世界地图，准备切到目标地区（固定坐标点击）");
                var frame = await context.Frames.ReadForInputCheckAsync(
                    Stopwatch.GetElapsedTime(0) - TimeSpan.FromMilliseconds(300), token)
                    ?? throw new NavigationException("点世界地图前没拿到新画面。");
                await context.Input.ClickAsync(frame, BossUiScale.Of(WorldMapButton, frame), token);
                await context.Execution.DelayAsync(TimeSpan.FromSeconds(1.5), token);
                current = await WaitAsync(session, o => o.Page == NavigationPage.WorldMap, "等世界地图出现", token,
                    stableMilliseconds: 0, stability: NavigationStability.Page);
                if (WorldRegionEntry.TryGetValue(map.Id, out var entry))
                {
                    context.Log($"在世界地图上点「{map.Name}」入口（固定坐标 {entry.X}, {entry.Y}）");
                    var mapFrame = await context.Frames.ReadForInputCheckAsync(
                        Stopwatch.GetElapsedTime(0) - TimeSpan.FromMilliseconds(300), token)
                        ?? throw new NavigationException("点地区入口前没拿到新画面。");
                    await context.Input.ClickAsync(mapFrame, BossUiScale.Of(entry, mapFrame), token);
                    await context.Execution.DelayAsync(TimeSpan.FromSeconds(2), token);
                }
                else context.Log($"没有「{map.Name}」的固定入口坐标，沿用识别方式");
            }
            else if (current.Page is NavigationPage.TeleportDetail or NavigationPage.OverlapChoices)
            {
                context.Log("按 ESC 关掉上一次留下的目标详情");
                // **关掉上一个详情面板也只是收尾**：这一步以前会因为"识别后画面过期（帧龄 1.5 秒）"抛异常 →
                // 整个点位被判"地图面板那条路没走通" → 红/蓝没有可回退传送点 → 整点重来（23:03 柯瑞夏）。
                // 关不掉就继续往下走（后面还会再等目标状态/重试），别把它当失败。
                try
                {
                    await session.ActAsync(current, o => o.Page is NavigationPage.TeleportDetail or NavigationPage.OverlapChoices,
                        (o, ct) => context.Input.PressKeyAsync(o.Frame, GameKey.Escape, ct), "关闭原目标详情", token,
                        stability: NavigationStability.Target);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    context.Log("关上一次的目标详情没成功（忽略，继续）：" + ex.Message);
                }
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
        // 点完图标等 1.5 秒：面板/详情页在慢一点的机器上要一会儿才出来，紧接着点按钮容易点空。
        context.Log("等待 1.5 秒让 Boss 面板出现");
        await context.Execution.DelayAsync(TimeSpan.FromSeconds(1.5), token);
        var remaining = readCount ? await ReadCountAsync(session, token) : null;
        if (!readCount) context.Log("纯跑图模式：跳过读「本日剩余挑战次数」");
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
        var noMoveDrags = 0;
        for (var drag = 0; ; drag++)
        {
            if (current.Registration is not { } transform) throw new NavigationException("缺少当前地图坐标变换，找不到 Boss 图标位置。");
            var projected = transform.Unproject(point.X, point.Y);
            if (Clickable(projected))
                return current;
            if (drag >= MaxDrags)
                throw new NavigationException($"连续拖动 {MaxDrags} 次，推算点仍在可点击范围外（{projected.X:0}, {projected.Y:0})，已停止。");
            var origin = drag % MapDragPlanner.OriginCount;
            context.Log($"「{point.Name}」当前推算屏幕点 ({projected.X:0}, {projected.Y:0}) 不在可点击范围，" +
                        $"第 {drag + 1}/{MaxDrags} 次拖动画布");
            try
            {
                // 不再走 ActAsync 重新识别：地图配准本身要 600 毫秒以上，而 ActAsync 要求
                // 「识别完帧龄 ≤600ms」（FrameSnapshot.NavigationInputMaxAge），于是它会把配准结果
                // 一次次丢掉重试——实测点个图标要等十几秒。改成「用已有配准算轨迹 + 现取一帧新画面拖」。
                if (MapDragPlanner.Plan(transform, point.X, point.Y, origin) is not { } fresh)
                    context.Log("推算目标已经靠近视口中心，不再拖动，重新取一次对齐结果");
                else
                {
                    var plan = fresh;
                    // **连续 3 次拖动地图纹丝不动** → 多半是拖动起点正好压在某个图标/按钮上被挡住了
                    // （用户 12-14 要求的设计）：把起点和终点一起随机偏移一点再拖，绕开那个图标。
                    if (noMoveDrags >= 3)
                    {
                        // 偏移量 = **1/10 个屏幕宽度**（用户 12-14 明确："随机偏移一点点距离"指 1/10 屏宽）：
                        // 1920/10 = 192 像素，横向纵向各取 ±192 内的随机值。
                        var dx = Random.Shared.Next(-DragJitter, DragJitter + 1);
                        var dy = Random.Shared.Next(-DragJitter, DragJitter + 1);
                        if (Math.Abs(dx) < DragJitter / 3) dx = dx < 0 ? -DragJitter / 3 : DragJitter / 3;
                        if (Math.Abs(dy) < DragJitter / 3) dy = dy < 0 ? -DragJitter / 3 : DragJitter / 3;
                        plan = (Offset(plan.From, dx, dy), Offset(plan.To, dx, dy));
                        context.Log($"连续 {noMoveDrags} 次拖动地图都没反应（起点大概被图标挡住了）→ 起点偏移 ({dx}, {dy}) 再拖："
                            + $"({plan.From.X}, {plan.From.Y}) → ({plan.To.X}, {plan.To.Y})");
                        noMoveDrags = 0;
                    }
                    else
                        context.Log($"拖动地图：({plan.From.X}, {plan.From.Y}) → ({plan.To.X}, {plan.To.Y})");
                    await DragOnMapAsync(plan, token);
                }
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
                "拖动后重新定位地图", token, stableMilliseconds: 0, stability: NavigationStability.Registration);
            // 这次拖动到底有没有让画布动：把同一个地图坐标重新投影，屏幕点几乎没变 = 没动（被挡住了）。
            var moved = current.Registration is { } after
                ? after.Unproject(point.X, point.Y)
                : projected;
            noMoveDrags = Math.Abs(moved.X - projected.X) < 8 && Math.Abs(moved.Y - projected.Y) < 8
                ? noMoveDrags + 1
                : 0;
        }
    }

    /// <summary>把地图上的点按像素偏移，并夹在画布安全区内（拖动起点不能跑到屏幕外）。</summary>
    private static ClientPoint Offset(ClientPoint point, int dx, int dy) =>
        new(Math.Clamp(point.X + dx, 60, 1860), Math.Clamp(point.Y + dy, 60, 1020));

    /// <summary>点击图标。点击前用现有对齐结果重新推算一次，再取一帧新鲜画面去点。</summary>
    private async Task ClickIconAsync(NavigationSession session, NavigationObservation current,
        BossFarmPoint point, CancellationToken token)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            if (current.Registration is not { } transform) throw new NavigationException("缺少地图坐标变换，找不到 Boss 图标位置。");
            var fresh = transform.Unproject(point.X, point.Y);
            if (!Clickable(fresh))
                throw new NavigationException($"点击前推算点又跑出可点击范围（{fresh.X:0}, {fresh.Y:0}）。");
            var target = new ClientPoint((int)Math.Round(fresh.X), (int)Math.Round(fresh.Y));
            var frame = await context.Frames.ReadForInputCheckAsync(
                Stopwatch.GetElapsedTime(0) - TimeSpan.FromMilliseconds(400), token);
            if (frame is not null)
            {
                try
                {
                    context.Log($"点击「{point.Name}」的地图图标：屏幕坐标 ({target.X}, {target.Y})");
                    await context.Input.ClickAsync(frame, target, token);
                    return;
                }
                catch (ObservationInvalidatedException) { context.Log("点击用的画面刚好过期，重新取一帧再点"); }
            }
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(80), token);
            current = await WaitAsync(session, o => o.Page == NavigationPage.LocalMap && o.Registration is not null,
                "点击前重新对齐地图", token, stableMilliseconds: 0, stability: NavigationStability.Registration);
        }
        throw new NavigationException("连续几次都拿不到可用于点击的新画面，没能点 Boss 图标。");
    }

    /// <summary>用现取的新鲜画面拖动画布（地图页点击/拖动都不能用配准帧，帧龄会超过 600ms）。</summary>
    private async Task DragOnMapAsync((ClientPoint From, ClientPoint To) plan, CancellationToken token)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var frame = await context.Frames.ReadForInputCheckAsync(
                Stopwatch.GetElapsedTime(0) - TimeSpan.FromMilliseconds(400), token);
            if (frame is not null)
            {
                try
                {
                    await context.Input.DragAsync(frame, plan.From, plan.To, token);
                    return;
                }
                catch (ObservationInvalidatedException) { context.Log("拖动用的画面刚好过期，重新取一帧再拖"); }
            }
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(80), token);
        }
        throw new NavigationException("连续几次都拿不到可用于拖动的新画面，没能拖动画布。");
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
                // **读次数不需要页面识别**：Boss 面板盖在地图上时页面就是 Unknown，
                // 以前要求"页面能认出来"才读，结果每次白等 12 秒、两次就吃掉 16 秒窗口（实测晶晶萤点完图标卡 16 秒）。
                var shotFrame = await context.Frames.ReadForInputCheckAsync(
                    Stopwatch.GetElapsedTime(0) - TimeSpan.FromMilliseconds(300), token);
                if (shotFrame is not null
                    && await BossCountReader.ReadRemainingAsync(ocr, shotFrame, region, token, context.Log) is { } counted)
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
        // **"次数够了就别传"的判断必须在点传送之前**（用户 12-14：柯瑞夏已是 3/5，命中"剩余到 3/5 就换点位"
        // 的规则，本该直接跳过）。以前这里只判断 <c>remaining == 0</c>，而 `剩余 &lt;= 3 → 跳过` 的规则在外层、
        // 要等这一步返回后才判 —— 于是先把人传送过去、再判定"该跳过"，白传一次（23:24 柯瑞夏）。
        if (remaining is { } leftNow && leftNow <= BossPointProgress.StopRemaining)
        {
            context.Log(leftNow == 0
                ? "面板显示今日次数已用完，按 ESC 关掉面板，跳过这个点位（不传送）"
                : $"面板显示今日剩余 {leftNow}/5（已到 {BossPointProgress.StopRemaining}/5 的换点位线）→ 不传送，直接换下一个点位");
            // **关面板只是收尾，绝不能把点位判死**：这一步以前会因"画面过期/帧龄大"抛异常 →
            // 上层当成"地图面板那条路没走通"→ 红/蓝没有可回退的传统传送点 → 整点重来 → 又读成 0/5 →
            // 又关面板失败 → 死循环（23:03 柯瑞夏）。关不掉就算了：下一个点位的面板步骤开头本来就会
            // "按 ESC 关掉上一次留下的目标详情"。
            try
            {
                var world = await WaitAsync(session, o => o.Page != NavigationPage.Unknown, "准备关闭面板", token,
                    stableMilliseconds: 0, observationOnly: true);
                await session.ActAsync(world, o => o.Page != NavigationPage.Unknown,
                    (o, ct) => context.Input.PressKeyAsync(o.Frame, GameKey.Escape, ct), "关闭地图面板", token,
                    stability: NavigationStability.Page, stableMilliseconds: 0);
                await context.Execution.DelayAsync(TimeSpan.FromSeconds(1.5), token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                context.Log("关面板没成功（忽略，接着跳过这个点位）：" + ex.Message);
            }
            return;
        }
        if (point.Color == "yellow")
        {
            var track = assets.TrackButton ?? throw new NavigationException("layout.json 缺少黄色 Boss 的「追踪」按钮坐标。");
            var confirm = assets.TrackConfirm ?? throw new NavigationException("layout.json 缺少「是否传送至目标附近？」的确认按钮坐标。");
            await ClickPanelAsync(session, track, "追踪", token);
            // 二次确认窗口什么时候弹出来不定；而且如果这只 Boss 已经在追踪中，按钮这时是「取消追踪」，
            // 点它只会取消、不弹窗。所以：点一次等一等，没等到窗口就再点一次（这时按钮已变回「追踪」）。
            var dialog = false;
            for (var attempt = 1; attempt <= 3 && !dialog; attempt++)
            {
                if (attempt > 1) await ClickPanelAsync(session, track, "追踪（再点一次）", token);
                dialog = await WaitForDialogAsync(token);
                if (!dialog && attempt < 3)
                    context.Log("没等到二次确认窗口（可能这一下点成了「取消追踪」），再点一次「追踪」");
            }
            if (!dialog)
            {
                context.Log("三次点「追踪」都没等到二次确认窗口，直接按确认坐标盲点一次收尾");
                await ClickPanelAsync(session, confirm, "确认传送", token);
                await context.Execution.DelayAsync(TimeSpan.FromSeconds(2), token);
                return;
            }
            context.Log("二次确认窗口已出现，点「确认」");
            for (var attempt = 1; attempt <= 3; attempt++)
            {
                await ClickPanelAsync(session, confirm, "确认传送", token);
                if (await WaitForDialogAsync(token, gone: true))
                {
                    context.Log("确认框已关闭，传送开始");
                    break;
                }
                context.Log($"确认框还在（第 {attempt} 次点击没生效），再点一次");
            }
        }
        else
        {
            var teleport = assets.TeleportButton ?? throw new NavigationException("layout.json 缺少红/蓝 Boss 的「传送」按钮坐标。");
            await ClickPanelAsync(session, teleport, "传送", token);
        }
        await context.Execution.DelayAsync(TimeSpan.FromSeconds(2), token);
    }

    /// <summary>点面板上的固定坐标按钮：先取一帧新画面再点。</summary>
    private async Task ClickPanelAsync(NavigationSession session, BossFarmPoint2 button, string step, CancellationToken token)
    {
        _ = session;
        context.Log($"点「{step}」：屏幕坐标 ({button.X}, {button.Y})");
        // 面板按钮是固定坐标，不需要重新识别地图，只要一帧"够新"的画面。
        // 之前拿通过地图配准得到的帧去点：配准本身要 600ms 左右，帧一过期就被输入层拒掉，
        // 表现就是"点了追踪/确认没反应"（得手动点）。
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var frame = await context.Frames.ReadForInputCheckAsync(
                Stopwatch.GetElapsedTime(0) - TimeSpan.FromMilliseconds(400), token);
            if (frame is not null)
            {
                try
                {
                    await context.Input.ClickAsync(frame, new ClientPoint(button.X, button.Y), token);
                    return;
                }
                catch (ObservationInvalidatedException) { /* 帧又过期了，下一轮重取 */ }
            }
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(80), token);
        }
        throw new NavigationException($"连续几次都拿不到可用于点击的新画面，没能点「{step}」。");
    }

    /// <summary>等二次确认窗口出现（<paramref name="gone"/> 为真时改成等它消失）。</summary>
    private async Task<bool> WaitForDialogAsync(CancellationToken token, bool gone = false)
    {
        var until = Stopwatch.GetElapsedTime(0) + DialogWait;
        while (Stopwatch.GetElapsedTime(0) < until)
        {
            var frame = await context.Frames.ReadForInputCheckAsync(
                Stopwatch.GetElapsedTime(0) - TimeSpan.FromMilliseconds(400), token);
            if (frame is not null && DialogVisible(frame) != gone) return true;
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(150), token);
        }
        return false;
    }

    /// <summary>对话框是不是在：白色底板区域的平均亮度足够高就算在（地图和世界画面都不会这么白）。</summary>
    private static bool DialogVisible(FrameSnapshot frame)
    {
        if (DialogProbe.X + DialogProbe.Width >= frame.Width || DialogProbe.Y + DialogProbe.Height >= frame.Height) return false;
        var pixels = frame.Pixels.Span;
        var stride = frame.Stride;
        long total = 0;
        var count = 0;
        for (var y = DialogProbe.Y; y < DialogProbe.Y + DialogProbe.Height; y += 4)
        {
            var row = y * stride;
            for (var x = DialogProbe.X; x < DialogProbe.X + DialogProbe.Width; x += 4)
            {
                var i = row + 4 * x;
                total += (pixels[i] + pixels[i + 1] + pixels[i + 2]) / 3;
                count++;
            }
        }
        return count > 0 && total / count >= 195;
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

    /// <summary>图标是否已经在"可以安全点击"的范围内（红框再往里缩 ClickMargin）。</summary>
    private static bool Clickable(Point2d point) =>
        point.X is > ClickLeft + ClickMargin and < ClickRight - ClickMargin
        && point.Y is > ClickTop + ClickMargin and < ClickBottom - ClickMargin;

    private static bool Displayed(NavigationObservation observation, NavigationMap map) =>
        observation.DisplayedMapId == map.Id || (observation.DisplayedMapId is null && observation.Position?.MapId == map.Id);
}
