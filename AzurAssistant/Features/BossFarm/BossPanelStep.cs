using System.Diagnostics;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;
using AzurAssistant.Vision;
using AzurAssistant.Runtime;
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
    private const double ClickLeft = 182, ClickRight = 1741, ClickTop = 213, ClickBottom = 901;
    /// <summary>拖动时留的余量：让图标落在框内更靠里的位置，点起来更稳。</summary>
    private const double ClickMargin = 40;
    /// <summary>图标在视口外时最多拖动几次地图。</summary>
    internal const int MaxDrags = 24;
    internal const int MapWaitSeconds = 20;
    private const int DragJitter = 192;

    /// <summary>点完图标后最多等多久读面板次数。</summary>
    private static readonly TimeSpan PanelReadWindow = TimeSpan.FromSeconds(16);
    /// <summary>读次数的重试间隔。</summary>
    private static readonly TimeSpan PanelPollInterval = TimeSpan.FromMilliseconds(300);
    private int _generation;
    private void Guard()
    {
        if (context.Execution.Generation != _generation)
            throw new BossPanelChanged("暂停后已丢弃旧地图坐标，请重新识别");
    }

    internal static bool CanAdvance(NavigationObservation o, string mapId) =>
        o.Page == NavigationPage.WorldMap ||
        (o.Page is NavigationPage.LocalMap or NavigationPage.TeleportDetail or NavigationPage.OverlapChoices
         && (o.DisplayedMapId ?? o.Position?.MapId) == mapId);

    public async Task<int?> OpenAndTravelAsync(BossFarmPoint point, CancellationToken token, bool readCount = true,
        bool makeup = false, Action<string>? issue = null)
    {
        for (var attempt = 1; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            await context.Execution.WaitAsync(token);
            _generation=context.Execution.Generation;
            try { return await OpenAndTravelCoreAsync(point, token, readCount); }
            catch (NavigationWaitTimeoutException) when (makeup && attempt < 3 && !token.IsCancellationRequested)
            {
                issue?.Invoke("补跑开图超时");
                context.Input.ReleaseAll();
                BossDiagnostics.Save(context,"补跑开图超时");
                context.Log($"补跑地图超时，重新确认页面（{attempt}/2），不复用上次坐标");
                await context.Execution.DelayAsync(TimeSpan.FromSeconds(2), token);
                if (readCount && await BossBattleGate.ProbeAsync(context,token) != null)
                    throw new BossOnScreenException();
            }
            catch (BossPanelChanged) when (attempt < 4 && _generation!=context.Execution.Generation) { BossDiagnostics.Save(context,"暂停后面板变化"); context.Log("面板页面改变，重新定位"); }
            catch (Exception ex) when (ex is InputUnavailableException or ObservationInvalidatedException
                && !token.IsCancellationRequested && attempt < 4)
            {
                issue?.Invoke("面板瞬时失效");
                BossDiagnostics.Save(context,"面板瞬时失效-"+ex.Message);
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

        // 已打开的 Boss 详情会吞掉所有拖图。只对新帧上可验证的详情按 Esc。
        var prior=await context.Frames.ReadForInputCheckAsync(Stopwatch.GetElapsedTime(0),token);
        Guard();
        if(prior!=null && NavigationSession.Fresh(prior) && context.Execution.IsObservationCurrent(prior) &&
            BossSignals.DailyLabel(prior)!=null && BossSignals.Confirm(prior)==null &&
            (BossSignals.ActionButton(prior,true)!=null || BossSignals.ActionButton(prior,false)!=null))
        {
            context.Log("关闭上次遗留的 Boss 详情，再定位目标地图");
            await context.Input.PressKeyAsync(prior,GameKey.Escape,token);
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(700),token);
            Guard();
        }
        // 只确认「页面不是未知」——稳定窗口会把一次地图配准（600ms+）拖成两次，白等一秒多。
        var current = await WaitAsync(session, o => o.Page != NavigationPage.Unknown, "确认当前页面", token,
            stableMilliseconds: 0);
        if (current.Page == NavigationPage.MainMenu) current = await session.EnsureWorldAsync(token);
        for (var transition = 0; transition < 6; transition++)
        {
            Guard();
            if (Displayed(current) == map.Id && current.Page == NavigationPage.LocalMap)
            {
                if (current.Registration is null)
                    current=await WaitAsync(session, o=>Displayed(o)==map.Id && o.Page==NavigationPage.LocalMap && o.Registration!=null,
                        "等待目标地区地图对齐",token,stability:NavigationStability.Registration);
                break;
            }
            var expectWorldMap = false;
            var expectedLocalMap = current.Page == NavigationPage.World ? null : Displayed(current);
            if (current.Page == NavigationPage.World)
            {
                context.Log("按 M 打开当前地区的地图");
                await session.ActAsync(current, o => o.Page == NavigationPage.World,
                    (o, ct) =>
                    {
                        Guard();
                        if (readCount && EnemyHealthBars.BossFrameOnly(o.Frame)) throw new BossOnScreenException();
                        return context.Input.PressKeyAsync(o.Frame, GameKey.Map, ct);
                    }, "打开当前地图", token,
                    stability: NavigationStability.Page, stableMilliseconds: 500, observeForInput: recognizer.ObserveWorldPageAsync);
            }
            else if (current.Page == NavigationPage.WorldMap)
            {
                expectedLocalMap = map.Id;
                if (current.WorldRegion is null)
                {
                    current = await WaitAsync(session, o => CanAdvance(o,map.Id) &&
                        (o.Page!=NavigationPage.WorldMap || o.WorldRegion!=null), "确认地区入口", token);
                    if (current.Page!=NavigationPage.WorldMap) continue;
                }
                context.Log($"在世界地图上点「{map.Name}」进入该地区");
                await session.ActAsync(current, o => o.Page == NavigationPage.WorldMap && o.WorldRegion is not null,
                    (o, ct) => { Guard(); return context.Input.ClickAsync(o.Frame, o.WorldRegion!.Value, ct); }, "切换至" + map.Name, token,
                    stability: NavigationStability.Target);
            }
            else if (current.WorldMapButton is not null && current.Page is not (NavigationPage.TeleportDetail or NavigationPage.OverlapChoices))
            {
                expectWorldMap = true;
                // 地形配准耗时可能超过输入帧龄。先在新帧复核画布和按钮区域，再点击。
                var basis=current.Frame;
                var next=await context.Frames.ReadForInputCheckAsync(Stopwatch.GetElapsedTime(0),token);
                Guard();
                if(next==null || !NavigationSession.Fresh(next) || !context.Execution.IsObservationCurrent(next)
                    || !CanClickWorldMap(basis,next,current.WorldMapButton.Value))
                {
                    context.Log("地图或按钮已变化，重新观察当前地区");
                    current=await WaitAsync(session,o=>o.Page!=NavigationPage.Unknown,"复核地区地图",token,stableMilliseconds:0);
                    continue;
                }
                Guard();
                await context.Input.ClickAsync(next,current.WorldMapButton.Value,token);
                context.Log("新帧复核世界地图按钮成功，等待世界地图或目标地区");
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(650),token);
            }
            else if (current.Page is NavigationPage.TeleportDetail or NavigationPage.OverlapChoices)
            {
                context.Log("按 ESC 关掉上一次留下的目标详情");
                // 尝试收起上一个详情面板，后续仍会复核目标状态并按需重试。
                try
                {
                    await session.ActAsync(current, o => o.Page is NavigationPage.TeleportDetail or NavigationPage.OverlapChoices,
                        (o, ct) => { Guard(); return context.Input.PressKeyAsync(o.Frame, GameKey.Escape, ct); }, "关闭原目标详情", token,
                        stability: NavigationStability.Target);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    context.Log("关上一次的目标详情没成功（忽略，继续）：" + ex.Message);
                }
            }
            else throw new NavigationException("当前页面没有可确认的地图切换入口。");
            // 目标地区可能先于世界地图被采集。
            current = await WaitAsync(session, o => expectWorldMap
                ? CanAdvance(o,map.Id)
                    : current.Page == NavigationPage.World && o.Page == NavigationPage.OtherMap && o.WorldMapButton is not null
                      || (o.Page is NavigationPage.LocalMap or NavigationPage.TeleportDetail or NavigationPage.OverlapChoices)
                        && Displayed(o) is { } shown && (expectedLocalMap is null || shown == expectedLocalMap),
                expectWorldMap ? $"等待世界地图上的{map.Name}入口" : "确认地图切换结果", token);
        }
        if (Displayed(current) != map.Id) throw new NavigationException($"没有进入「{map.Name}」的地图，已停止。");
        if (current.Page is NavigationPage.TeleportDetail or NavigationPage.OverlapChoices)
        {
            await session.ActAsync(current, o => Displayed(o) == map.Id && o.Page is NavigationPage.TeleportDetail or NavigationPage.OverlapChoices,
                (o, ct) => { Guard(); return context.Input.PressKeyAsync(o.Frame, GameKey.Escape, ct); }, "关闭其他目标详情", token);
            current = await WaitAsync(session, o => o.Page == NavigationPage.LocalMap && Displayed(o) == map.Id && o.Registration is not null,
                "返回指定地图", token);
        }
        if (current.Page != NavigationPage.LocalMap || current.Registration is null)
            throw new NavigationException("地区地图没能完成地形对齐，找不到这只 Boss 的图标位置。");

        return await TravelFromLocalMapAsync(session, current, point, map, token, readCount);
    }

    // 从战后实际打开的地区地图取区号，接管别的战斗时也不使用任务目标的区号。
    internal static BossFarmPoint? RecoveryPoint(IEnumerable<BossFarmPoint> all, string? mapId) =>
        all.FirstOrDefault(p => p.MapId == mapId && p.Color == "yellow" && p.HasCoordinates);

    internal async Task RecoverTeamAsync(IReadOnlyList<BossFarmPoint> all, CancellationToken token)
    {
        _generation = context.Execution.Generation;
        var session = new NavigationSession(context, recognizer)
        {
            ObserveFrame = f =>
            {
                Guard();
                if (context.Execution.IsObservationCurrent(f) && EnemyHealthBars.BossFrameOnly(f))
                    throw new BossOnScreenException();
            }
        };
        var world = await session.WaitAsync(o => o.Page == NavigationPage.World, "回血前确认大世界",
            token, 6, 180, NavigationStability.Page, requestFreshFrame:true, observe:recognizer.ObserveWorldPageAsync);
        await session.ActAsync(world, o => o.Page == NavigationPage.World, (o, ct) =>
        {
            Guard();
            return context.Input.PressKeyAsync(o.Frame, GameKey.Map, ct);
        }, "回血前打开当前地区", token, NavigationStability.Page, stableMilliseconds:0,
            observeForInput:recognizer.ObserveWorldPageAsync);
        var local = await WaitAsync(session, o => o.Page == NavigationPage.LocalMap && o.Registration != null
            && (o.DisplayedMapId ?? o.Position?.MapId) != null, "回血前确认当前地图", token,
            stability:NavigationStability.Registration);
        Guard();
        var id = local.DisplayedMapId ?? local.Position?.MapId;
        var point = RecoveryPoint(all, id) ?? throw new NavigationException($"地区 {id} 没有可定位的黄色 Boss");
        var map = recognizer.Maps.Single(m => m.Id == point.MapId);
        context.Log($"战后回血，当前地区 {id}，只追踪「{point.Name}」一次，不挑战");
        await TravelFromLocalMapAsync(session, local, point, map, token, readCount:false);
        var arrival = new NavigationSession(context, recognizer);
        await arrival.WaitAsync(o => o.Page == NavigationPage.World, "等待回血传送结束", token, 30, 500,
            NavigationStability.Page, requestFreshFrame:true, observe:recognizer.ObserveWorldPageAsync);
        Guard();
        await context.Execution.DelayAsync(TimeSpan.FromSeconds(2), token);
        Guard();
        context.Log("回血传送后已回到大世界，继续 Boss 速刷");
    }

    private async Task<int?> TravelFromLocalMapAsync(NavigationSession session, NavigationObservation current,
        BossFarmPoint point, NavigationMap map, CancellationToken token, bool readCount)
    {
        int iconClicks = 0;
        for (int attempt = 1; ; attempt++)
        {
            current = await BringIconIntoViewAsync(session, current, point, map, token);
            try
            {
                await ClickIconAsync(session, point, token);
                iconClicks++;
                await context.Execution.DelayAsync(TimeSpan.FromSeconds(1.5), token);
                Guard();
                bool open = false;
                for (int probe = 0; probe < 5; probe++)
                {
                    var frame = await context.Frames.ReadForInputCheckAsync(Stopwatch.GetElapsedTime(0), token);
                    Guard();
                    if (frame != null && NavigationSession.Fresh(frame) && context.Execution.IsObservationCurrent(frame))
                    {
                        if (BossSignals.Confirm(frame) != null)
                            throw new BossConfirmationBlocked("出现未确认的传送弹窗，停止补点");
                        if (BossSignals.DailyLabel(frame) != null || BossSignals.ActionButton(frame,point.Color=="yellow") != null)
                        { open = true; break; }
                    }
                    await context.Execution.DelayAsync(PanelPollInterval, token);
                }
                if (open) break;
                BossDiagnostics.Save(context, "Boss 详情未打开");
                if (iconClicks >= 3)
                {
                    context.Log("三次点击后仍未确认详情面板，不传送，等待补跑");
                    if (!readCount) throw new BossPanelChanged("未确认详情，停止本次传送");
                    return null;
                }
                context.Log($"详情面板未打开，重新定位图标后补点（{iconClicks}/2）");
                current = await WaitAsync(session, o => o.Page == NavigationPage.LocalMap && Displayed(o,map)
                    && o.Registration != null, "补点前确认地区地图", token, stability:NavigationStability.Registration);
            }
            catch (BossPanelChanged ex) when (attempt < 4 && context.Execution.Generation == _generation)
            {
                Guard();
                if (attempt == 1) BossDiagnostics.Save(context, ex.Message + "，重定位前");
                context.Log($"「{point.Name}」点击前{ex.Message}，丢弃旧坐标，等待地图稳定后重新定位（{attempt}/3）");
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(450), token);
                current = await WaitAsync(session, o => o.Page == NavigationPage.LocalMap && Displayed(o,map)
                    && o.Registration != null, "重新确认图标位置", token, stability:NavigationStability.Registration);
                Guard();
            }
        }
        Guard();
        var remaining = readCount ? await ReadCountAsync(session,token) : null;
        if (readCount && (remaining is null or 0))
        {
            var last=await context.Frames.ReadForInputCheckAsync(Stopwatch.GetElapsedTime(0),token);
            Guard();
            if(remaining==null) BossDiagnostics.Save(context,"次数识别超时",last);
            for(int close=0; close<2; close++)
            {
                Guard();
                if(last==null || !NavigationSession.Fresh(last) || !context.Execution.IsObservationCurrent(last) ||
                    BossSignals.Confirm(last)!=null ||
                    (BossSignals.DailyLabel(last)==null && BossSignals.ActionButton(last,point.Color=="yellow")==null)) break;
                await context.Input.PressKeyAsync(last,GameKey.Escape,token);
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(700),token);
                var next=await context.Frames.ReadForInputCheckAsync(Stopwatch.GetElapsedTime(0),token);
                Guard();
                if(next==null || next.Id<=last.Id || !last.SameViewport(next)) break;
                last=next;
            }
            context.Log(remaining==0 ? "本日次数已用尽，跳过传送和战斗" : "次数未确认，跳过传送和战斗");
            return remaining;
        }
        await TrackOrTeleportAsync(point,token);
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
        var withoutProgress = 0;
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
                if (MapDragPlanner.PlanBoss(transform, point.X, point.Y, origin) is not { } fresh)
                    context.Log("推算目标已经靠近视口中心，不再拖动，重新取一次对齐结果");
                else
                {
                    var plan = fresh;
                    if (noMoveDrags >= 3)
                    {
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
            var moved = current.Registration is { } after
                ? after.Unproject(point.X, point.Y)
                : projected;
            var beforeDistance = MapDragPlanner.TargetDistance(transform, point.X, point.Y);
            var afterDistance = MapDragPlanner.TargetDistance(current.Registration!, point.X, point.Y);
            withoutProgress = afterDistance < beforeDistance - 8 ? 0 : withoutProgress + 1;
            if (!Clickable(moved) && withoutProgress >= 6)
                throw new NavigationException("连续 6 次拖动未靠近 Boss 图标，停止拖动并重新定位。");
            noMoveDrags = Math.Abs(moved.X - projected.X) < 8 && Math.Abs(moved.Y - projected.Y) < 8
                ? noMoveDrags + 1
                : 0;
        }
    }

    /// <summary>把地图上的点按像素偏移，并夹在画布安全区内（拖动起点不能跑到屏幕外）。</summary>
    private static ClientPoint Offset(ClientPoint point, int dx, int dy) =>
        new(Math.Clamp(point.X + dx, 60, 1860), Math.Clamp(point.Y + dy, 60, 1020));

    /// <summary>点击图标。点击前用现有对齐结果重新推算一次，再取一帧新鲜画面去点。</summary>
    private async Task ClickIconAsync(NavigationSession session,
        BossFarmPoint point, CancellationToken token)
    {
        Guard();
        var map=recognizer.Maps.Single(m=>m.Id==point.MapId);
        var check=await WaitAsync(session,o=>o.Page==NavigationPage.LocalMap && Displayed(o,map)
            && o.Registration!=null,"点击前复核地图",token,stableMilliseconds:0,stability:NavigationStability.Registration);
        var xy=check.Registration!.Unproject(point.X,point.Y);
        if(!Clickable(xy)) throw new BossPanelChanged("图标已移出可点击范围");
        var fresh=await context.Frames.ReadForInputCheckAsync(Stopwatch.GetElapsedTime(0),token);
        Guard();
        if(fresh==null || fresh.Id<=check.Frame.Id || !NavigationSession.Fresh(fresh) || !context.Execution.IsObservationCurrent(fresh) ||
            !check.Frame.SameViewport(fresh) || !SameCanvas(check.Frame,fresh))
            throw new BossPanelChanged("地图已变化");
        if (BossSignals.Confirm(fresh)!=null) throw new BossConfirmationBlocked("图标点击前出现传送弹窗");
        if (BossSignals.DailyLabel(fresh)!=null || BossSignals.ActionButton(fresh,point.Color=="yellow")!=null)
            throw new BossPanelChanged("已显示详情面板");
        await context.Input.ClickAsync(fresh,new ClientPoint((int)Math.Round(xy.X),(int)Math.Round(xy.Y)),token);
    }

    // “取消追踪”里的追踪比独立的“追踪”向右约一个字。补点只允许居中的独立按钮。
    internal static bool RetryTrackAllowed(ClientPoint previous,ClientPoint current) =>
        Math.Abs(current.X-1668)<=6 && Math.Abs(previous.Y-current.Y)<=5 &&
        (Math.Abs(previous.X-current.X)<=5 || previous.X-current.X is >=19 and <=31);

    internal static bool CanClickWorldMap(FrameSnapshot basis,FrameSnapshot next,ClientPoint button)
    {
        if(!basis.SameViewport(next) || next.Id<=basis.Id || next.SystemTimestamp<=basis.SystemTimestamp ||
            button.X<48 || button.X>=basis.Width-48 || button.Y<15 || button.Y>=basis.Height-15 ||
            basis.Pixels.Length<basis.Stride*basis.Height || next.Pixels.Length<next.Stride*next.Height ||
            !SameCanvas(basis,next)) return false;
        int changed=0;
        for(int y=button.Y-14;y<=button.Y+14;y+=2)
            for(int x=button.X-46;x<=button.X+46;x+=2)
            {
                int pos=y*basis.Stride+x*4+1;
                if(Math.Abs(basis.Pixels.Span[pos]-next.Pixels.Span[pos])>28) changed++;
            }
        return changed<42;
    }

    private static bool SameCanvas(FrameSnapshot a,FrameSnapshot b)
    {
        if (a.Width!=b.Width || a.Height!=b.Height) return false;
        int changed=0;
        for(int y=160;y<a.Height-150;y+=50)
            for(int x=200;x<a.Width-200;x+=50)
            {
                int i=y*a.Stride+x*4;
                if(Math.Abs(a.Pixels.Span[i+1]-b.Pixels.Span[i+1])>28) changed++;
            }
        return changed<45;
    }

    /// <summary>用现取的新鲜画面拖动画布（地图页点击/拖动都不能用配准帧，帧龄会超过 600ms）。</summary>
    private async Task DragOnMapAsync((ClientPoint From, ClientPoint To) plan, CancellationToken token)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var frame = await context.Frames.ReadForInputCheckAsync(Stopwatch.GetElapsedTime(0), token);
            if (frame is not null)
            {
                try
                {
                    Guard();
                    await context.Input.DragAsync(frame, plan.From, plan.To, DragPace.Slow, token);
                    return;
                }
                catch (ObservationInvalidatedException) { throw; }
            }
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(80), token);
        }
        throw new NavigationException("连续几次都拿不到可用于拖动的新画面，没能拖动画布。");
    }

    /// <summary>两张不同的新画面必须读到相同的 N/5，否则跳过。</summary>
    private async Task<int?> ReadCountAsync(NavigationSession session, CancellationToken token)
    {
        if (assets.CountRegion is not { } region)
        {
            context.Log("layout.json 里没有配置读次数的区域，这次不读面板次数。");
            return null;
        }
        var clock = Stopwatch.StartNew();
        int? last=null;
        long previousId=-1;
        for (var attempt = 1; clock.Elapsed < PanelReadWindow; attempt++)
        {
            try
            {
                var shotFrame = await context.Frames.ReadForInputCheckAsync(Stopwatch.GetElapsedTime(0),token);
                Guard();
                int? count=shotFrame is null || !NavigationSession.Fresh(shotFrame) || !context.Execution.IsObservationCurrent(shotFrame) ? null : await BossCountReader.ReadRemainingAsync(ocr,shotFrame,region,token,context.Log);
                Guard();
                if(count!=null && count==last && shotFrame!.Id>previousId) return count;
                previousId=shotFrame?.Id??-1;
                last=count;
                context.Log($"第 {attempt} 次没读到「本日剩余挑战次数」，{PanelPollInterval.TotalMilliseconds:0} 毫秒后重试");
            }
            catch (NavigationException ex)
            {
                context.Log("读取面板次数时没取到稳定画面：" + ex.Message);
            }
            await context.Execution.DelayAsync(PanelPollInterval, token);
        }
        context.Log("没有连续两帧可信的剩余次数，本次跳过");
        return null;
    }

    /// <summary>黄色点「追踪」再确认；红/蓝直接点「传送」。</summary>
    private async Task TrackOrTeleportAsync(BossFarmPoint point,CancellationToken token)
    {
        bool yellow=point.Color=="yellow";
        var frame=await context.Frames.ReadForInputCheckAsync(Stopwatch.GetElapsedTime(0),token);
        Guard();
        if(frame==null || !NavigationSession.Fresh(frame) || !context.Execution.IsObservationCurrent(frame) || BossSignals.DailyLabel(frame)==null || BossSignals.ActionButton(frame,yellow) is not { } action)
            throw new BossPanelChanged("未确认 Boss 面板及操作按钮，不点击");
        context.Log($"已确认面板，点击{(yellow?"追踪":"传送")} ({action.X},{action.Y})，帧 {frame.Id}");
        await context.Input.ClickMenuAsync(frame, action, token, FrameSnapshot.NavigationInputMaxAge);
        if(yellow)
        {
            var until=Stopwatch.StartNew();
            int hits=0, gone=0, clicks=0;
            long lastId=frame.Id;
            int valid=0, unchanged=0;
            bool retried=false, sawDialog=false;
            var lastClick=TimeSpan.Zero;
            while(until.Elapsed.TotalSeconds<10)
            {
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(180),token);
                var shot=await context.Frames.ReadForInputCheckAsync(Stopwatch.GetElapsedTime(0),token);
                Guard();
                if(shot==null || shot.Id<=lastId || !frame.SameViewport(shot) || !NavigationSession.Fresh(shot)
                    || !context.Execution.IsObservationCurrent(shot))
                {
                    hits=gone=unchanged=0;
                    continue;
                }
                valid++;
                lastId=shot.Id;
                if (BossSignals.Confirm(shot) is { } confirm)
                {
                    gone=0;
                    sawDialog=true;
                    if (++hits<2 || clicks>=2 || clicks>0 && until.Elapsed-lastClick<TimeSpan.FromSeconds(2)) continue;
                    Guard();
                    try
                    {
                        await context.Input.ClickMenuAsync(shot, confirm, token, FrameSnapshot.NavigationInputMaxAge, retry: clicks > 0);
                    }
                    catch (ObservationInvalidatedException) when (!token.IsCancellationRequested && _generation == context.Execution.Generation)
                    {
                        // 点击间隔可能使确认帧失效。保留原弹窗的超时和点击上限，只接受两张新的有效帧。
                        hits=gone=unchanged=0;
                        context.Log("传送确认画面已失效，重新核对弹窗，不重复追踪");
                        continue;
                    }
                    context.Log($"确认传送：地图面板和双按钮已连续识别，点击 ({confirm.X},{confirm.Y})");
                    lastClick=until.Elapsed;
                    hits=0;
                    clicks++;
                }
                else
                {
                    hits=0;
                    bool panel=BossSignals.DailyLabel(shot)!=null;
                    if(clicks>0)
                    {
                        if(panel) gone=0;
                        else if(++gone>=3) break;
                    }
                    // 只对同一张稳定详情上的“追踪”补点一次，绝不对空白处补点确认。
                    if(!sawDialog && !retried && until.Elapsed.TotalSeconds>=3 && panel &&
                        BossSignals.ActionButton(shot,true) is { } retry &&
                        RetryTrackAllowed(action,retry) && SameCanvas(frame,shot))
                    {
                        if(++unchanged<3) continue;
                        Guard();
                        BossDiagnostics.Save(context,"追踪未响应，补点前",shot);
                        context.Log($"追踪后详情未变化，重新识别到追踪 ({retry.X},{retry.Y})，仅补点一次");
                        await context.Input.ClickMenuAsync(shot, retry, token, FrameSnapshot.NavigationInputMaxAge, retry: true);
                        retried=true;
                    }
                    else unchanged=0;
                }
            }
            if(clicks==0 || gone<3)
            {
                var shot=await context.Frames.ReadForInputCheckAsync(Stopwatch.GetElapsedTime(0),token);
                if(shot!=null) BossDiagnostics.Save(context,"传送确认未完成",shot);
                context.Log($"确认传送未完成：有效帧 {valid}，出现弹窗 {sawDialog}，补点追踪 {retried}，确认次数 {clicks}，消失帧 {gone}");
                throw new BossConfirmationBlocked("无法确认传送弹窗状态，已停止本轮，未继续点击其他点位");
            }
            context.Log("已确认传送弹窗消失");
        }
        await context.Execution.DelayAsync(TimeSpan.FromSeconds(2),token);
        Guard();
    }


    /// <summary>观察封装：这一路只读画面，不点传送点，所以允许画面稍旧（地图配准本身要几百毫秒）。</summary>
    private Task<NavigationObservation> WaitAsync(NavigationSession session, Func<NavigationObservation, bool> accept, string step,
        CancellationToken token, double timeoutSeconds = MapWaitSeconds, double stableMilliseconds = 500,
        NavigationStability stability = NavigationStability.Target, bool observationOnly = true) =>
        // 追踪图标只需地图配准，无需逐帧查找角色箭头。点击前仍会复核画布并获取新帧。
        session.WaitAsync(accept, step, token, timeoutSeconds, stableMilliseconds, stability,
            teleportOnly: true, observationOnly: observationOnly);

    /// <summary>图标是否已经在"可以安全点击"的范围内（红框再往里缩 ClickMargin）。</summary>
    private static bool Clickable(Point2d point) =>
        point.X is > ClickLeft + ClickMargin and < ClickRight - ClickMargin
        && point.Y is > ClickTop + ClickMargin and < ClickBottom - ClickMargin;

    private static bool Displayed(NavigationObservation observation, NavigationMap map) =>
        observation.DisplayedMapId == map.Id || (observation.DisplayedMapId is null && observation.Position?.MapId == map.Id);
}

internal sealed class BossPanelChanged(string reason) : Exception(reason);
internal sealed class BossConfirmationBlocked(string reason) : Exception(reason);
