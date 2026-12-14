using System.Diagnostics;
using System.IO;
using AzurAssistant.Contracts;
using AzurAssistant.Features.Routes;
using AzurAssistant.Game.Combat;
using AzurAssistant.Game.Navigation;
using AzurAssistant.Runtime;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.BossFarm;

/// <summary>给界面/日志的进度回调。</summary>
public sealed record BossFarmStatus(int Index, int Count, string PointName, int Kills, string Message);

/// <summary>
/// 每日 Boss 速刷：每个点位「开地图传送 → 走到战位 → 打完今天剩下的次数」，再换下一个点位。
/// 战斗直接复用路线那套（<see cref="RouteCombat"/> + <see cref="FieldCombat"/>）；
/// 「这个点位今天是否刷完」由 <see cref="BossPointProgress"/> 判定。
/// </summary>
public sealed class BossFarmTask(
    INavigationRecognizer recognizer,
    IReadOnlyList<BossFarmPoint> points,
    CombatTemplate? combat = null,
    Action<BossFarmStatus>? report = null,
    PpOcrReader? ocr = null,
    bool walkOnly = false) : IGameTask
{
    /// <summary>单场战斗上限；超过按「判负」处理（不点复苏，直接回战位）。</summary>
    public static readonly TimeSpan FightLimit = TimeSpan.FromMinutes(5);
    /// <summary>
    /// **蓝 Boss（多管血、血厚）战斗上限 10 分钟**（用户 12-14 要求），其他 Boss 仍是 5 分钟。
    /// 原因：一场打完要 ~2 分钟、遇到多管血+输出不够很容易超过 5 分钟；而"战斗超时"会累加 defeats，
    /// 连到 <see cref="MaxConsecutiveDefeats"/>(2) 次就直接判"跳过这个点位"，等于白丢一只 Boss
    /// （23:41 阿玛尔蒂亚第一次就被 5 分钟上限打断）。
    /// </summary>
    public static readonly TimeSpan BlueFightLimit = TimeSpan.FromMinutes(10);
    /// <summary>连续多少次判负就跳过这个点位。</summary>
    public const int MaxConsecutiveDefeats = 2;
    /// <summary>同一个点位出错后最多重来几次（先不做放弃：一次异常不跳过整只 Boss）。</summary>
    /// <summary>面板剩余次数低于等于它就换下一个点位（正式应为 0，测试期设为 3）。</summary>
    public const int StopRemaining = 3;
    public const int PointRetries = 3;
    /// <summary>整点重来的额外轮数（焦点被抢/画面失效这类外部原因，云端常见）。</summary>
    public const int OutsideRetries = 2;
    /// <summary>走到战位失败时最多重试几次，再失败就跳过这个点位。</summary>
    public const int WalkRetries = 2;
    /// <summary>观察 Boss 血条 / 等复活的轮询间隔。</summary>
    public static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>单段接力走的距离：CoordinateMover 只吃 250 参考像素内的短距离，留足余量。</summary>
    public const double WalkHopDistance = 200;
    /// <summary>
    /// **到点位（落地）之后，至少这么多秒之内不许切下一个点位**（用户 12-14 的要求：
    /// "在 boss 场景落地后，限制 AI 30 秒内不允许去做切下个点位的操作，这能避免很多奇怪的问题，开销还很低"）。
    /// 纯跑图模式用它当"盯血条"的窗口，战斗模式用同一数值当"到达后一直没血条 → 判定今天刷完"的窗口。
    /// </summary>
    public static readonly TimeSpan ArrivalGuard = TimeSpan.FromSeconds(30);

    /// <summary>
    /// 最近一次在某个 Boss 点位落地/到战位的时刻。**落地后 30 秒内禁止传送**（用户 12-14 硬规定）：
    /// 好几次刚落地、马上要进战斗，就因为一次异常被判"点位没走通"而整点重传，直接把人传走。
    /// </summary>
    private TimeSpan lastLandingAt = TimeSpan.FromSeconds(-120);
    /// <summary>
    /// 落地后被挡住走不到战位 → **重新传送这个点位重跑几次**（用户 12-14：第一次被阻塞就重试，
    /// 第二次才去切下一个点位；对所有 Boss 一视同仁）。
    /// </summary>
    private const int BlockRetries = 1;
    /// <summary>离战位多近算走到了。</summary>
    public const double WalkArrivalRadius = 30;
    /// <summary>最多接几段（200 × 16 = 3200 像素，覆盖全部已知点位）。</summary>
    public const int WalkHopLimit = 16;
    private static TimeSpan Now => Stopwatch.GetElapsedTime(0);

    public string Id => "boss-farm";
    public string Name => "每日 Boss 速刷";

    /// <summary>只做走位（给「测走位」用）：不传送、不打怪、不下坐骑。</summary>
    public async Task WalkOnlyAsync(NavigationMap map, MapPosition target, TaskContext context, CancellationToken token)
    {
        try { await WalkToPointAsync(context, map, target, token); }   // 只测走位，不用它的返回值
        finally { context.Input.ReleaseAll(); }
    }

    public async Task<TaskResult> ExecuteAsync(TaskContext context, CancellationToken token)
    {
        if (points.Count == 0) return new(false, "没有勾选任何 Boss 点位。" );
        context.Log($"本次跑 {points.Count} 个点位：{string.Join("、", points.Take(6).Select(p => p.Name))}{(points.Count > 6 ? " …" : "")}");
        // 先报一次游戏画面尺寸：识别模板是按 1920×1080、前台世界画面采的，
        // 窗口被改成别的尺寸/比例、或者游戏被切到后台，都会表现成"卡在正在观察游戏画面"。
        if (await context.Frames.ReadForInputCheckAsync(
                System.Diagnostics.Stopwatch.GetElapsedTime(0) - TimeSpan.FromMilliseconds(400), token) is { } probe)
        {
            var ratio = probe.Height > 0 ? probe.Width / (double)probe.Height : 0;
            context.Log($"游戏画面 {probe.Width}×{probe.Height}（识别按 {FrameNormalizer.ReferenceWidth}×{FrameNormalizer.ReferenceHeight} 归一）");
            if (Math.Abs(ratio - 16 / 9d) > .02)
                context.Log($"⚠ 游戏窗口不是 16:9（{ratio:F3}），HUD 位置会整体偏，请把游戏窗口调成 1920×1080 或最大化");
        }
        else context.Log("⚠ 还没拿到游戏画面：请让游戏窗口保持在前台、而且不要最小化");
        // 战斗监视器只在「打一场」时使用；走位期间不接管，免得路过小怪就停下来。
        // **云游戏的原始帧常是 1918×1080，HasTravelHud（模板匹配，坐标按 1920×1080 写死）在这种帧上认不出世界**
        // → 战斗轮换的 `world` 判断为 false → 一次都不出手（22:18 菜鸡"进入战斗但不会攻击"）。
        // 所以这里给一个宽容的世界判定：认不出世界 HUD 时，只要屏幕上还有 Boss 血条/破防提示，也算在世界里。
        var watch = new RouteCombat(context, combat ?? CombatTemplates.Default,
            frame => recognizer.HasTravelHud(frame) || EnemyHealthBars.Visible(frame) || CombatHud.BreakPrompt(frame));
        var fight = context with { Frames = watch };
        var assets = new BossFarmAssets(BossFarmPoints.DirectoryPath);
        assets.LogOnce(context.Log);
        var skipped = new List<string>();
        var finished = 0;
        try
        {
            for (var index = 0; index < points.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                await fight.Execution.WaitAsync(token);
                var point = points[index];
                context.Log($"Boss 点位 {index + 1}/{points.Count}：{point.Display}（{point.Color}）");
                if (!point.HasCoordinates)
                {
                    skipped.Add($"{point.Id}（坐标未录入）");
                    context.Log($"点位 {point.Display} 的坐标还没录入，先跳过");
                    continue;
                }
                Progress(index, point, 0, "开始");
                // 先不做放弃：同一点位出错就重来（最多 3 次），别因为一次异常把整只 Boss 跳过。
                var outsideRetries = 0;
                var blockRetries = 0;
                for (var attempt = 1; ; attempt++)
                {
                    try
                    {
                        var result = await RunPointAsync(index, point, fight, watch, assets, token);
                        // **落地后被挡住、走不到战位**：先重新传送这个点位再跑一次（第一次被阻塞就重试），
                        // 第二次还是被挡住才认了、换下一个点位。所有 Boss 都走这条，不特殊对待。
                        if (result.Blocked && blockRetries < BlockRetries)
                        {
                            blockRetries++;
                            // **落地后 30 秒内先别判失败**（用户 12-14 硬规定，修正版）：压一次再决定重传。
                            await HoldFailureVerdictAsync(fight, token);
                            context.Log($"点位 {point.Display} 落地后走不到战位（{result.Message}）→ 第 {blockRetries}/{BlockRetries} 次重新传送这个点位再来");
                            Progress(index, point, 0, $"走位被挡，重传（{blockRetries}/{BlockRetries}）");
                            await fight.Execution.DelayAsync(TimeSpan.FromSeconds(3), token);
                            continue;
                        }
                        finished++;
                        if (result.Blocked)
                            context.Log($"点位 {point.Display} 重传后仍然走不到战位，这次先换下一个点位");
                        context.Log($"点位 {point.Display} 结束：{result.Message}");
                        Progress(index, point, result.Kills, result.Message);
                        break;
                    }
                    catch (Exception ex) when (ex is NavigationException or InputUnavailableException && !token.IsCancellationRequested)
                    {
                        // **落地后 30 秒内先别判失败**（用户 12-14 硬规定，修正版）：等够再决定重来/跳过，
                        // 等待期间照常看 Boss 血条。刚落地就被异常判死、整点重传，是最气人的一种失败。
                        await HoldFailureVerdictAsync(fight, token);
                        if (attempt < PointRetries)
                        {
                            context.Log($"点位 {point.Display} 第 {attempt} 次没走通（{ex.Message}），重来一遍");
                            Progress(index, point, 0, $"重试（{attempt}/{PointRetries}）");
                            await fight.Execution.DelayAsync(TimeSpan.FromSeconds(2), token);
                            continue;
                        }
                        // 焦点被抢（云端常见）不该直接丢点位：多等一会儿再整点重来一轮。
                        if (outsideRetries < OutsideRetries)
                        {
                            outsideRetries++;
                            context.Log($"点位 {point.Display} 连续 {PointRetries} 次没走通（{ex.Message}），等 5 秒后整点重来（{outsideRetries}/{OutsideRetries}）");
                            Progress(index, point, 0, $"等待重试（{outsideRetries}/{OutsideRetries}）");
                            await fight.Execution.DelayAsync(TimeSpan.FromSeconds(5), token);
                            attempt = 0;
                            continue;
                        }
                        skipped.Add($"{point.Id}（{ex.Message}）");
                        context.Log($"点位 {point.Display} 连续 {PointRetries} 次没走通，先跳过：{ex.Message}");
                        Progress(index, point, 0, "跳过：" + ex.Message);
                        break;
                    }
                }
            }
            var note = skipped.Count == 0 ? "" : $"；跳过 {skipped.Count} 个点位：{string.Join("、", skipped)}";
            return new(true, $"每日 Boss 速刷完成：{finished}/{points.Count} 个点位{note}");
        }
        catch (RouteCombatException ex) { return new(false, ex.Message); }
        finally { context.Input.ReleaseAll(); }
    }

    private void Progress(int index, BossFarmPoint point, int kills, string message) =>
        report?.Invoke(new BossFarmStatus(index + 1, points.Count, point.Display, kills, message));

    /// <summary>
    /// 战斗中"血条消失多久才算这一场打完了"（用户 12-14：Boss 有多管血，转阶段时血条会短暂消失）。
    /// 3 秒太短：一阶段打空就被判成击杀、停手走人 → 被二阶段的 Boss 团灭。
    /// </summary>
    private static readonly TimeSpan ClearConfirm = TimeSpan.FromSeconds(12);

    /// <summary>击杀之后等 Boss 复活的上限（用户 12-14：1 分 20 秒）。超时 = 判负 → 重新飞这个点位。</summary>
    private static readonly TimeSpan RespawnWait = TimeSpan.FromSeconds(80);
    /// <summary>步行回中心点时"到点"的半径：离中心 &lt; 5 米就原地站住不再移动（用户 12-14）。</summary>
    private const double CentreRadius = 5;

    /// <summary>读秒等 Boss 血条（归一化世界帧上判断）。返回 true = 期间看到了血条。</summary>
    private async Task<bool> WaitBossBarAsync(TaskContext fight, TimeSpan window, CancellationToken token)
    {
        var deadline = Now + window;
        while (Now < deadline && !token.IsCancellationRequested)
        {
            // 用**正上方那条 Boss 血条**判断（不是野外小怪的浮动血条）：否则旁边一只小怪
            // 就会被当成"Boss 复活了"，白打一场。走位阶段盯血条用的也是这个。
            if (await ReadCombatWorldAsync(fight, token) is { } frame && EnemyHealthBars.BossFrameOnly(frame)) return true;
            await fight.Execution.DelayAsync(PollInterval, token);
        }
        return false;
    }

    /// <summary>
    /// 战斗里取一帧**归一化后的世界画面**（1920×1080）。
    /// 不能直接用 <see cref="ReadWorldAsync"/>：它要求 <c>HasTravelHud</c>，而云游戏原始帧是 1918×1080，
    /// 模板匹配（坐标按 1920×1080 写死）认不出世界 → 读帧永远拿不到 → 战斗里既看不到血条也读不到槽位
    /// （22:18 菜鸡"进入战斗但不会攻击"就是这个：连一行"战斗观察"都没打出来）。
    /// 这里和走路阶段一样：取新鲜帧 → <c>WorldForInputAsync</c> 归一化。
    /// </summary>
    private async Task<FrameSnapshot?> ReadCombatWorldAsync(TaskContext fight, CancellationToken token)
    {
        for (var attempt = 0; attempt < 6; attempt++)
        {
            token.ThrowIfCancellationRequested();
            if (await fight.Frames.ReadForInputCheckAsync(Now, token) is { } fresh)
            {
                try { return (await new NavigationSession(fight, recognizer).WorldForInputAsync(fresh, token)).Frame; }
                catch (Exception ex) when (ex is InputUnavailableException or ObservationInvalidatedException
                    or NavigationWaitTimeoutException)
                {
                    fight.Log("战斗里取可输入画面失败（第 " + attempt + " 次）：" + ex.Message);
                }
            }
            await fight.Execution.DelayAsync(PollInterval, token);
        }
        return null;
    }

    /// <summary>
    /// **落地后 30 秒内的"失败判定"先压一次**（用户 12-14 硬规定，修正版）：
    /// 传送只发生在"这个点位结束"之后，成功时不需要拦；**要拦的是"判定失败 / 重跑 / 跳过"的那一刻**——
    /// 好几次刚落地、马上要进战斗，就因为一次异常被判"点位没走通"而整点重传，人直接被传走。
    /// 等待期间照常看 Boss 血条（出现就说明还在点位上，立刻结束等待）。
    /// </summary>
    private async Task HoldFailureVerdictAsync(TaskContext fight, CancellationToken token)
    {
        if (Now - lastLandingAt >= ArrivalGuard) return;
        var held = ArrivalGuard - (Now - lastLandingAt);
        fight.Log($"上次落地才 {(Now - lastLandingAt).TotalSeconds:F0} 秒 → 落地后 {ArrivalGuard.TotalSeconds:0} 秒内先不判失败，"
            + $"等 {held.TotalSeconds:F0} 秒（期间照常看血条）");
        var deadline = Now + held;
        while (Now < deadline && !token.IsCancellationRequested)
        {
            if (await ReadCombatWorldAsync(fight, token) is { } shot && EnemyHealthBars.Visible(shot))
            {
                fight.Log("等待期间屏幕上出现 Boss 血条 → 说明还在点位上");
                break;
            }
            await fight.Execution.DelayAsync(TimeSpan.FromMilliseconds(400), token);
        }
    }

    /// <summary>回退路径：直接传送到这个点位登记的传统传送点（老实现，已验证可用）。</summary>
    private async Task<int?> FallbackTeleportAsync(TaskContext fight, BossFarmPoint point, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(point.TeleportId))
            throw new NavigationException("这个点位没有可回退的传统传送点（红/蓝 Boss 需要靠地图面板传送）。");
        fight.Log($"改用直接传送到 {point.TeleportId}");
        await new MapTeleporter(fight, recognizer, new NavigationSession(fight, recognizer))
            .RunAsync(point.MapId, point.TeleportId, token);
        return null;
    }

    private sealed record PointResult(int Kills, string Message, bool Blocked = false);

    private enum FightOutcome { Killed, Defeated, Timeout }

    /// <summary>
    /// 跑完一个点位：传送 → 走到战位 → 循环「观察 / 开打 / 等复活」，直到 <see cref="BossPointProgress"/> 判定今天刷完。
    /// 每次脱战、判负、团灭之后都重新走回战位（应对被击退、掉到别处、回出生点）。
    /// </summary>
    private async Task<PointResult> RunPointAsync(int index, BossFarmPoint point, TaskContext fight,
        RouteCombat watch, BossFarmAssets assets, CancellationToken token)
    {
        var map = recognizer.Maps.Single(m => m.Id == point.MapId);
        var target = map.Position(point.X, point.Y);
        // 首选正确路径：开地图 → 点这只 Boss 的图标 → 读面板剩余次数 → 黄色点「追踪」、红蓝点「传送」。
        // 这条路没走通（layout 没校准、面板没弹、OCR 没读到又能点空……）就退回"直接传送到传统节点"。
        int? remaining = null;
        if (ocr is not null)
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    remaining = await new BossPanelStep(fight, recognizer, assets, ocr).OpenAndTravelAsync(point, token, readCount: !walkOnly);
                    fight.Log(remaining is { } count
                        ? $"面板读到今日剩余 {count} 次，这个点位按它来"
                        : "面板次数没读到（不影响打，按每天 5 次兜底）");
                    break;
                }
                catch (Exception ex) when (ex is NavigationException or InputUnavailableException or InvalidOperationException
                    && !token.IsCancellationRequested)
                {
                    // 焦点被抢/画面失效这类小问题很常见（尤其后台有别的窗口在抢前台），先重试一次再回退。
                    if (attempt < 2)
                    {
                        fight.Log($"地图面板那条路没走通（{ex.Message}），重试一次");
                        // 把当时的画面存下来：页面认不出（Unknown）时只有看帧才知道抓到了什么。
                        if (await fight.Frames.ReadForInputCheckAsync(
                                System.Diagnostics.Stopwatch.GetElapsedTime(0) - TimeSpan.FromMilliseconds(400), token) is { } shot)
                        {
                            var saved = DiagnosticScreenshotStore.TrySave(
                                Path.Combine(AppContext.BaseDirectory, "logs"), shot,
                                "boss-farm", point.Id, "page-unknown", out var saveError);
                            fight.Log(saved is null ? "诊断截图没存下来：" + saveError : "诊断截图已保存：" + saved);
                        }
                        await fight.Execution.DelayAsync(TimeSpan.FromSeconds(1), token);
                        continue;
                    }
                    fight.Log($"地图面板那条路没走通（{ex.Message}），改用直接传送到传统节点");
                    remaining = await FallbackTeleportAsync(fight, point, token);
                    break;
                }
            }
        }
        else
        {
            remaining = await FallbackTeleportAsync(fight, point, token);
        }
        // 测试用：剩余次数 <= StopRemaining 就换下一个点位（原本是 == 0，先临时改成 3 方便验证）。
        if (remaining is { } left && left <= StopRemaining)
            return new PointResult(0, $"面板显示本日剩余次数 {left}/5（<= {StopRemaining}），跳过这个点位");
        // **入场动画的 SKIP 逻辑已整体删除**（用户 12-14 要求）：那几下点击一旦落在大世界里就是普通左键（平A）。
        // 纯跑图模式（只为检验走位）：走到战位 / 看到 Boss 血条就换下一个点位，不开打。
        // 正式版本走下面的战斗循环，所以这段是纯测试用的逻辑。
        if (walkOnly)
        {
            var (_, barSeenOnTheWay, walkBlocked) = await WalkToPointAsync(fight, map, target, token, point);
            // **落地后走不到战位（被挡住）**：不在原地磨，交给上层"重新传送这个点位再来一次"。
            if (walkBlocked)
                return new PointResult(0, "落地后走不到战位（被挡住）", true);
            // 到达后再盯**至少 30 秒**（<see cref="ArrivalGuard"/>）：血条要等 Boss 靠近才出现。
            // 用 Visible() 会把野外普通怪的浮动血条也算进来（炎晶甲就是 Boss 没亮血条就被判"见到"）。
            // **走位那段已经看到血条就别再等了**：19:02 菜鸡那一场，血条 19:02:58 就认出来了，
            // 这里又老老实实盯满 8 秒 —— 用户看到的就是"落地后有血条，却迟迟不切下一个 Boss"。
            var sawBoss = barSeenOnTheWay;
            var frames = 0;
            var hudMiss = 0;
            var stale = 0;
            var after = Now;
            var deadline = Now + ArrivalGuard;
            while (!sawBoss && Now < deadline && !token.IsCancellationRequested)
            {
                // 这里刻意**不要求"HUD 认得出大世界"**才看血条：血条本身就是一条只在世界里出现的东西，
                // 多一层门只会把"血条明明在屏幕上"的帧挡掉（8 秒一帧都没看成，日志里却是空白）。
                if (await fight.Frames.ReadForInputCheckAsync(after, token) is { } probe)
                {
                    after = probe.SystemTimestamp;
                    frames++;
                    if (EnemyHealthBars.BossFrameOnly(probe)) { sawBoss = true; break; }
                    if (!recognizer.HasTravelHud(probe)) hudMiss++;
                    else if (!NavigationSession.Fresh(probe)) stale++;
                }
                await fight.Execution.DelayAsync(TimeSpan.FromMilliseconds(200), token);
            }
            if (!sawBoss && (hudMiss > 0 || stale > 0))
                fight.Log($"盯血条这 {ArrivalGuard.TotalSeconds:0} 秒看了 {frames} 帧：{hudMiss} 帧认不出世界 HUD、{stale} 帧画面太旧，都没看到 Boss 血条");
            fight.Log(sawBoss
                ? $"纯跑图模式：「{point.Name}」识别到 Boss 血条 → 跑图完成，换下一个点位"
                : $"纯跑图模式：「{point.Name}」已走到战位（{ArrivalGuard.TotalSeconds:0} 秒没看到血条）→ 换下一个点位");
            Progress(index, point, 0, sawBoss ? "跑图完成（见到血条）" : "跑图完成（未见到血条）");
            return new PointResult(0, sawBoss ? "纯跑图模式：见到血条即完成" : "纯跑图模式：到达即完成");
        }
        var progress = new BossPointProgress(remaining);
        var defeats = 0;
        // 第一次走位用点位配置的爬升秒数；**只有打完 Boss 回中心那次**才用 0.1 秒。
        var walks = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            // walks==0：首次从传送点走到 Boss（按点位配置的爬升秒数）；
            // walks>0 ：打完一场回中心（只起飞 0.1 秒，别爬到天上绕圈）。
            var (arrivedAt, barSeenOnTheWay, walkBlocked) = await WalkToPointAsync(fight, map, target, token, point, backToCentre: walks > 0);
            walks++;
            // 落地后走不到战位（被挡住）：第一次重新传送这个点位重跑（还没有击杀记录时才算"被挡"），
            // 已经打过几只的就继续在当前位置打，别把战果丢了。
            if (walkBlocked && progress.Kills == 0)
                return new PointResult(0, "落地后走不到战位（被挡住）", true);
            // 走位本身要几十秒，这段时间不算"看不到血条"的等待窗口，否则会被误判成今天刷完了。
            progress.Rearmed();
            Progress(index, point, progress.Kills, "已到达战位");
            // **走位期间已经看到过 Boss 血条 = 已经到点位**：按用户规则，这时候要立刻放弃跑图逻辑、
            // 进入战斗逻辑（只有纯跑图那种测试分支才会"见到血条即完成"）。
            // 所以第一轮观察时把"已确认看到血条"算进去，绝不允许因为读帧失败又退回去等。
            var assumeBar = barSeenOnTheWay;
            if (assumeBar) fight.Log("走位期间已经出现 Boss 血条 → 放弃跑图逻辑，直接进入战斗");
            while (true)
            {
                token.ThrowIfCancellationRequested();
                await fight.Execution.WaitAsync(token);
                var now = Now;
                // **这里必须用归一化帧**（ReadCombatWorldAsync）：ReadWorldAsync 要求 HasTravelHud，
                // 云游戏原始 1918×1080 帧上认不出世界 → 一直返回 null → 这个循环只会空转等待，
                // 永远走不到 FightAsync（22:24 菜鸡"进入战斗但不会攻击"就是卡在这一行）。
                var frame = await ReadCombatWorldAsync(fight, token);
                var visible = frame is { } current && EnemyHealthBars.Visible(current);
                if (!visible && assumeBar)
                {
                    // 血条确认过了，但这一帧没读成"世界画面"：那就再要一帧，不许当作"没看见"。
                    if (frame is null)
                    {
                        await fight.Execution.DelayAsync(PollInterval, token);
                        continue;
                    }
                    visible = true;
                }
                assumeBar = false;
                var verdict = progress.Observe(visible, now, arrivedAt);
                if (verdict == BossWaitVerdict.Done)
                    return new PointResult(progress.Kills, progress.Reason);
                if (verdict == BossWaitVerdict.Wait)
                {
                    await fight.Execution.DelayAsync(PollInterval, token);
                    continue;
                }
                var outcome = await FightAsync(frame!, fight, watch, assets,
                    point.Color == "blue" ? BlueFightLimit : FightLimit, token);
                if (outcome == FightOutcome.Killed)
                {
                    progress.Kill();
                    defeats = 0;
                    Progress(index, point, progress.Kills, $"已击杀 {progress.Kills} 次");
                    // **最后一次击杀**：本次目标已达成 → 直接结束这个点位（外层去下一个 Boss），不再走位过场。
                    if (progress.Kills >= progress.Target)
                    {
                        fight.Log($"已击杀 {progress.Kills} 次，达到本次目标（面板剩余到 {BossPointProgress.StopRemaining}/{BossPointProgress.DailyKills}）→ 换下一个点位");
                        return new PointResult(progress.Kills,
                            $"已击杀 {progress.Kills} 次（面板剩余 {Math.Max(0, progress.RemainingAfterKills)}/{BossPointProgress.DailyKills}，"
                            + $"到 {BossPointProgress.StopRemaining}/{BossPointProgress.DailyKills} 就换点位）");
                    }
                    // **不是最后一次**：用户要求**步行**回中心点等复活，不许再起飞乱跑
                    // （以前这里走 WalkToPointAsync(backToCentre) → 开坐骑贴地飞，看着就是"到处乱跑"）。
                    fight.Log($"已击杀 {progress.Kills}/{progress.Target} 次 → 步行回场地中心等复活（不开坐骑、不起飞）");
                    var walkedBack = await new BossFlyMover(fight, recognizer, 0.1, ocr)
                        .WalkBackToCentreAsync(map.Id, target, CentreRadius, token);
                    // **注意返回值含义**（我一开始写反了）：WalkBackToCentreAsync 返回的是"被挡住/走不回去"，
                    // 即 true = 没走成，false = 到了或者路上看到血条了（那是好情况！）。
                    // 之前写成 if (!walkedBack) 就用"重新飞这个点位"处理，于是**一看到血条反而被传走**
                    // （00:03 星鳐、00:09 菇噜噜：日志里明明写着"屏幕上已经出现 Boss 血条 → 到点位了"）。
                    // 现在：走不回去 → 不再盲走，原地站着等血条（后面本来就是读秒 80 秒等复活）；
                    // 走成了或者看到血条 → 直接往下走（血条在的话下面会立刻开打）。
                    if (walkedBack)
                        fight.Log("击杀后没能走回中心点（读不到坐标/被挡）→ 不再盲走，原地站着等 Boss 血条");
                    // **读秒等复活**（用户 12-14：1 分 20 秒没再看到 Boss 血条就判负、重飞这个点位）。
                    if (!await WaitBossBarAsync(fight, RespawnWait, token))
                    {
                        fight.Log($"{RespawnWait.TotalSeconds:0} 秒没再看到 Boss 血条 → 判负，重新飞这个点位");
                        return new PointResult(progress.Kills, "等待 Boss 复活超时", true);
                    }
                    fight.Log("Boss 血条又出现了 → 继续打");
                    progress.Rearmed();
                    continue;   // 回到内层观察循环：血条可见 → 直接开打
                }
                defeats++;
                var reason = outcome == FightOutcome.Defeated ? "战败" : "战斗超时";
                fight.Log($"{reason}（第 {defeats}/{MaxConsecutiveDefeats} 次），这一场不计入进度");
                if (defeats >= MaxConsecutiveDefeats)
                    return new PointResult(progress.Kills, $"连续 {defeats} 次{reason}，跳过这个点位");
                break; // 回到外层：重新走到战位再观察
            }
        }
    }

    /// <summary>
    /// 走到战位：**只走飞行坐骑**（<see cref="BossFlyMover"/>）。
    /// 飞不起来或对不准就跳过这个点位并写清原因，不再混用步行兜底——
    /// 混用会让现象变成"飞一下、蠕动几下、又传送走"，根本看不出问题在哪。
    /// </summary>
    private async Task<(TimeSpan ArrivedAt, bool BarSeen, bool Blocked)> WalkToPointAsync(TaskContext fight,
        NavigationMap map, MapPosition target, CancellationToken token, BossFarmPoint? point = null, bool backToCentre = false)
    {
        // 打完 Boss 回中心：按用户要求**只起飞 0.1 秒**（反正是贴地飞几步，不用爬升）。
        var takeOff = backToCentre ? 0.1 : point?.TakeOff ?? 6;
        var route = (point?.RouteToBoss ?? [(target.X, target.Y)])
            .Select(step => map.Position(step.X, step.Y)).ToList();
        fight.Log("走位方式：飞行坐骑");
        fight.Log($"起飞爬升：{takeOff:0.#} 秒");
        var mover = new BossFlyMover(fight, recognizer, takeOff, ocr);
        try { var outcome = await mover.FlyRouteAsync(map.Id, route, token); return (Now, outcome.BarSeen, outcome.Blocked); }
        finally
        {
            // **落地时刻从 mover 内部取**（用 finally 保证异常时也记下来）：
            // 异常经常发生在走位内部，只有这样才能让"落地后 30 秒内不判失败"真正生效。
            lastLandingAt = mover.LandedAt ?? Now;
        }
    }

    /// <summary>走一站：先试自带寻路的分段走法；失败就退回直接走位。返回到达后距目标的距离。</summary>
    private async Task<double> WalkStationAsync(TaskContext fight, NavigationMap map, MapPosition target, CancellationToken token)
    {
        try
        {
            var position = await WalkInHopsAsync(fight, map, target, token);
            return position.DistanceTo(target);
        }
        catch (Exception ex) when (ex is NavigationException or InputUnavailableException or ObservationInvalidatedException
            && !token.IsCancellationRequested)
        {
            fight.Log($"自带寻路这一站没走通（{ex.Message}），改用直接走位");
            await new BossWalkSimple(fight, recognizer).WalkToAsync(map.Id, target, token);
            return 0;
        }
    }

    private async Task<MapPosition> WalkInHopsAsync(TaskContext fight, NavigationMap map, MapPosition target, CancellationToken token)
    {
        var first = await new NavigationSession(fight, recognizer).PrepareRouteAsync(token, map.Id);
        var position = first.Position ?? throw new NavigationException("没能读出当前坐标");
        var startDistance = position.DistanceTo(target);
        fight.Log(startDistance <= 2
            ? "落地即在战位附近"
            : $"从 ({position.X:0}, {position.Y:0}) 走向战位，直线距离 {startDistance:0}");
        for (var hop = 0; hop < WalkHopLimit; hop++)
        {
            token.ThrowIfCancellationRequested();
            if (position.DistanceTo(target) <= WalkArrivalRadius) return position;
            var step = HopTarget(map, position, target, WalkHopDistance);
            var session = new NavigationSession(fight, recognizer);
            var observation = await session.PrepareRouteAsync(token, map.Id);
            if (observation.Position is { } current) position = current;
            var mover = new CoordinateMover(fight, session, observation);
            position = await mover.MoveAsync(step, token);
            fight.Log($"第 {hop + 1} 段走到 ({position.X:0}, {position.Y:0})，还差 {position.DistanceTo(target):0}");
        }
        return position;
    }

    /// <summary>沿当前位置到战位的直线取一个不超过 <paramref name="step"/> 的落点。</summary>
    private static MapPosition HopTarget(NavigationMap map, MapPosition from, MapPosition target, double step)
    {
        var distance = from.DistanceTo(target);
        if (distance <= step) return target;
        var ratio = step / distance;
        return map.Position(from.X + (target.X - from.X) * ratio, from.Y + (target.Y - from.Y) * ratio);
    }

    /// <summary>取一帧「大世界 HUD」可见的画面；取不到返回 null。</summary>
    private async Task<FrameSnapshot?> ReadWorldAsync(TaskContext fight, TimeSpan after, CancellationToken token)
    {
        for (var attempt = 0; attempt < 8; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var frame = await fight.Frames.ReadForInputCheckAsync(after, token);
            if (frame is { } fresh)
            {
                after = fresh.SystemTimestamp;
                if (recognizer.HasTravelHud(fresh) && NavigationSession.Fresh(fresh)) return fresh;
            }
            await fight.Execution.DelayAsync(PollInterval, token);
        }
        return null;
    }

    /// <summary>
    /// 打一场：交给路线战斗模板，直到「脱战确认」；期间识别到战败窗口就点「复苏」并按判负处理。
    /// </summary>
    private async Task<FightOutcome> FightAsync(FrameSnapshot initial, TaskContext fight, RouteCombat watch,
        BossFarmAssets assets, TimeSpan limit, CancellationToken token)
    {
        using var deadline = fight.Execution.CreateDeadline(token);
        deadline.CancelAfter(limit);
        // 自己再挂一个取消源：**血条消失 3 秒就算这场打完**，不依赖 RouteCombat 内部那套脱战判定
        // （那套要 worldHud 成立，云游戏原始帧上不一定成立）。
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var fighting = watch.FightAsync(initial, stop.Token);
        try
        {
            var nextProbe = Now + TimeSpan.FromSeconds(3);
            var clearSince = TimeSpan.Zero;
            var noWorldSince = TimeSpan.Zero;
            while (true)
            {
                if (fighting.IsCompleted) break;
                var frame = await ReadCombatWorldAsync(fight, deadline.Token);
                if (frame is null)
                {
                    // **读不到大世界画面**（页面一直是 Unknown）→ 多半是团灭/战败页（23:27 阿玛尔蒂亚）。
                    // 先用**原始帧**查战败模板（战败页本来就不是大世界，用世界帧永远查不到）；
                    // 没校模板就按"连续 8 秒读不到世界"兜底：点一次「复苏」坐标，然后重跑这个点位。
                    noWorldSince = noWorldSince == TimeSpan.Zero ? Now : noWorldSince;
                    var defeat = await fight.Frames.ReadForInputCheckAsync(Now, token) is { } raw && assets.IsDefeat(raw);
                    if (defeat || Now - noWorldSince >= TimeSpan.FromSeconds(8))
                    {
                        fight.Log(defeat
                            ? "原始帧命中战败模板 → 点「复苏」重跑这个点位"
                            : "连续 8 秒读不到大世界画面（疑似团灭/战败页）→ 点一次「复苏」重跑这个点位");
                        await RecoverFromDefeatAsync(fight, assets, token);
                        try { stop.Cancel(); } catch (ObjectDisposedException) { }
                        try { await fighting; } catch (Exception) { /* 被打断，忽略 */ }
                        return FightOutcome.Defeated;
                    }
                    await fight.Execution.DelayAsync(PollInterval, deadline.Token);
                    continue;
                }
                noWorldSince = TimeSpan.Zero;
                if (frame is { } seen)
                {
                    if (EnemyHealthBars.Visible(seen)) clearSince = TimeSpan.Zero;
                    else if (clearSince == TimeSpan.Zero) clearSince = Now;
                    // **Boss 有多管血（分阶段）**：第一管血打空时血条会短暂消失（转阶段动画），
                    // 以前 3 秒就判"这一场结束" → 停手、走人 → Boss 在二阶段把人打团灭（23:35 阿玛尔蒂亚）。
                    // 所以确认窗口放宽到 12 秒：转阶段的血条空窗远小于它；真打死的话血条要消失 60 秒才开始复活。
                    else if (Now - clearSince >= ClearConfirm)
                    {
                        fight.Log($"屏幕上 Boss 血条已经消失 {ClearConfirm.TotalSeconds:0} 秒 → 这一场结束");
                        try { stop.Cancel(); } catch (ObjectDisposedException) { }
                        try { await fighting; } catch (Exception) { /* 被打断，忽略 */ }
                        return FightOutcome.Killed;
                    }
                }
                // **诊断**：每 3 秒报一次"战斗观察"，用来查"进了战斗却不出手"到底卡在哪一环
                // （世界 HUD 认不出 / 读不到槽位 / 没看到血条）。
                if (frame is { } probe && Now >= nextProbe)
                {
                    nextProbe = Now + TimeSpan.FromSeconds(3);
                    var panel = CombatHud.Read(probe);
                    fight.Log($"战斗观察：画面 {probe.Width}×{probe.Height}，世界 HUD={(recognizer.HasTravelHud(probe) ? "有" : "无")}，"
                        + $"Boss 血条={(EnemyHealthBars.Visible(probe) ? "有" : "无")}，槽位={panel.Slot}，技能 R={(panel.R?.ToString() ?? "未知")} E={(panel.E?.ToString() ?? "未知")} Q={(panel.Q?.ToString() ?? "未知")}");
                }
                if (frame is { } current && assets.IsDefeat(current))
                {
                    await RecoverFromDefeatAsync(fight, assets, token);
                    try { await fighting; } catch (Exception) { /* 已被打断，忽略 */ }
                    return FightOutcome.Defeated;
                }
                await fight.Execution.DelayAsync(PollInterval, deadline.Token);
            }
            await fighting;
            return FightOutcome.Killed;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return FightOutcome.Timeout;
        }
        catch (RouteCombatException ex)
        {
            fight.Log("战斗未能确认脱战：" + ex.Message);
            return FightOutcome.Timeout;
        }
    }

    /// <summary>团灭后点「复苏」回到出生点；没校准按钮就只记录一笔。</summary>
    private async Task RecoverFromDefeatAsync(TaskContext fight, BossFarmAssets assets, CancellationToken token)
    {
        var revive = assets.ReviveButton;
        if (revive is null)
        {
            fight.Log("检测到战败窗口，但「复苏」按钮尚未校准，请手动处理");
            return;
        }
        fight.Log("检测到战败窗口，点「复苏」回到出生点");
        // **点复苏不能要求"已经是世界画面"**：战败页本来就不是大世界，以前用 ReadWorldAsync 取帧 →
        // 永远拿不到帧 → 一下都点不出去。这里只要一帧新鲜画面就行。
        var frame = await fight.Frames.ReadForInputCheckAsync(Now, token);
        if (frame is { } current)
        {
            try { await fight.Input.ClickAsync(current, new ClientPoint(revive.X, revive.Y), token); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                fight.Log("点「复苏」失败：" + ex.Message);
            }
        }
        await fight.Execution.DelayAsync(TimeSpan.FromSeconds(3), token);
    }
}
