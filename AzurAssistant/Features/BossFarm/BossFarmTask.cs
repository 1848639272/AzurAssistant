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
    /// <summary>面板剩余次数低于等于它就换下一个点位。正式版 = 0（今天的次数刷完才换）。</summary>
    /// <summary>面板剩余次数 &lt;= 这个值就跳过这个点位。正式版 = 0（到 0/5 才算刷完）。</summary>
    public const int StopRemaining = BossPointProgress.StopRemaining;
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

    private BossRunJournal journal = new(points, walkOnly);
    internal IGameTask WithReport(IGameTask task, bool cloud)
    {
        journal.EnvironmentName = cloud ? "云游戏" : "本地游戏";
        return new BossRunJournal.ReportingTask(task, journal);
    }
    internal BossFarmTask Restart()
    {
        journal.Interrupt("云端重连后重新确认点位");
        return new BossFarmTask(recognizer, points, combat, report, ocr, walkOnly) { journal = this.journal };
    }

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
        var diagnostics = new BossDiagnostics(watch);
        context.Log(diagnostics.Enabled ? "Boss 诊断截图已开启，战斗满 60 秒后每 15 秒采样" : "Boss 诊断截图已关闭");
        var fight = context with { Frames = diagnostics };
        var assets = new BossFarmAssets(BossFarmPoints.DirectoryPath);
        assets.LogOnce(context.Log);

        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                await fight.Execution.WaitAsync(token);
                var index = journal.Next();
                if (index == points.Count)
                {
                    if (journal.PrepareNextPass() is not { } delay) break;
                    fight.Input.ReleaseAll();
                    var pending = journal.Rows.Where(r => !r.Complete && !r.Permanent).Select(r => r.Name);
                    context.Log($"第 {journal.Pass-1} 轮补跑将在 {delay.TotalSeconds:0} 秒后开始，目标 {string.Join("、",pending)}");
                    await fight.Execution.DelayAsync(delay,token);
                    continue;
                }
                journal.Begin();
                var row = journal.Rows[index];
                var point = points[index];
                context.Log($"Boss 点位 {index + 1}/{points.Count}：{point.Display}（{point.Color}）");
                if (!point.HasCoordinates)
                {
                    journal.Finish(false, "坐标未录入", permanent:true);
                    context.Log($"点位 {point.Display} 的坐标还没录入，先跳过");
                    continue;
                }
                Progress(index, point, row.Kills, journal.Pass == 1 ? "开始" : $"补跑第 {journal.Pass-1} 轮");
                // 先不做放弃：同一点位出错就重来（最多 3 次），别因为一次异常把整只 Boss 跳过。
                var outsideRetries = 0;
                var blockRetries = 0;
                for (var attempt = 1; ; attempt++)
                {
                    try
                    {
                        diagnostics.Begin(point.Display);
                        var result = await RunPointAsync(index, point, fight, assets, token);
                        while (result.Resume)
                        {
                            token.ThrowIfCancellationRequested();
                            result = await RunPointAsync(index, point, fight, assets, token, result.Kills, result.Left);
                        }
                        // **落地后被挡住、走不到战位**：先重新传送这个点位再跑一次（第一次被阻塞就重试），
                        // 第二次还是被挡住才认了、换下一个点位。所有 Boss 都走这条，不特殊对待。
                        if (result.Retry && !result.Checked && blockRetries >= BlockRetries) BossDiagnostics.Save(fight,result.Message);
                        if (result.Retry && blockRetries < BlockRetries)
                        {
                            if (!result.Checked && await RetryInterruptedAsync(fight,diagnostics,result.Message,token))
                            {
                                if (walkOnly) { journal.Finish(true,"纯跑图见血条"); break; }
                                await FinishExistingBattleAsync(fight,assets,token);
                                continue;
                            }
                            row.Retries++;
                            row.Issue(result.Message);
                            blockRetries++;
                            // **落地后 30 秒内先别判失败**（用户 12-14 硬规定，修正版）：压一次再决定重传。
                            await HoldFailureVerdictAsync(fight, token);
                            context.Log($"点位 {point.Display} {result.Message}→ 第 {blockRetries}/{BlockRetries} 次重新传送这个点位再来");
                            Progress(index, point, result.Kills, $"{result.Message}，重传（{blockRetries}/{BlockRetries}）");
                            await fight.Execution.DelayAsync(TimeSpan.FromSeconds(3), token);
                            continue;
                        }
                        journal.Finish(!result.Retry && !result.Incomplete, result.Message, permanent:ocr == null);
                        if (result.Retry)
                            context.Log($"点位 {point.Display} 重传后仍未完成（{result.Message}），换下一个点位");
                        context.Log($"点位 {point.Display} 结束：{result.Message}");
                        Progress(index, point, result.Kills, result.Message);
                        break;
                    }
                    catch (Exception ex) when (ex is NavigationException or InputUnavailableException && !token.IsCancellationRequested)
                    {
                        // **落地后 30 秒内先别判失败**（用户 12-14 硬规定，修正版）：等够再决定重来/跳过，
                        // 等待期间照常看 Boss 血条。刚落地就被异常判死、整点重传，是最气人的一种失败。
                        if (attempt < PointRetries || outsideRetries < OutsideRetries)
                        {
                            row.Retries++;
                            row.Issue(ex.Message);
                            if (await RetryInterruptedAsync(fight,diagnostics,ex.Message,token))
                            {
                                if (walkOnly) { journal.Finish(true,"纯跑图见血条"); break; }
                                await FinishExistingBattleAsync(fight,assets,token);
                                continue;
                            }
                        }
                        else BossDiagnostics.Save(fight,ex.Message);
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
                        journal.Finish(false, ex.Message);
                        context.Log($"点位 {point.Display} 连续 {PointRetries} 次没走通，先跳过：{ex.Message}");
                        Progress(index, point, 0, "跳过：" + ex.Message);
                        break;
                    }
                }
            }
            return Summary(journal.Completed, points.Count, journal.Unfinished);
        }
        catch (BossConfirmationBlocked ex) { BossDiagnostics.Save(fight,ex.Message); return new(false, ex.Message); }
        catch (RouteCombatException ex) { BossDiagnostics.Save(fight,ex.Message); return new(false, ex.Message); }
        catch (Exception ex) when (ex is not OperationCanceledException && !token.IsCancellationRequested)
        {
            BossDiagnostics.Save(fight,ex.Message);
            throw;
        }
        finally { context.Input.ReleaseAll(); }
    }

    internal static TaskResult Summary(int finished, int count, IReadOnlyList<string> skipped) =>
        skipped.Count == 0
            ? new(true, $"每日 Boss 速刷完成：{finished}/{count} 个点位")
            : new(false, $"每日 Boss 速刷未全部完成，完成 {finished}/{count} 个点位，跳过 {skipped.Count} 个点位：{string.Join("、", skipped)}");

    private void Progress(int index, BossFarmPoint point, int kills, string message) =>
        report?.Invoke(new BossFarmStatus(index + 1, points.Count, point.Display, kills, message));

    /// <summary>步行回中心点时"到点"的半径：离中心 &lt; 5 米就原地站住不再移动（用户 12-14）。</summary>
    private const double CentreRadius = 5;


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
                if (BossSignals.Revive(fresh)!=null)
                {
                    BossDiagnostics.Save(fight,"战败，复苏前",fresh);
                    if (journal.Current is { } defeated) defeated.Defeats++;
                    await RecoverFromDefeatAsync(fight,token);
                    throw new NavigationException("战败后重新确认目标");
                }
                try { return (await new NavigationSession(fight, recognizer).WorldForInputAsync(fresh, token)).Frame; }
                catch (Exception ex) when (ex is InputUnavailableException or ObservationInvalidatedException
                    or NavigationWaitTimeoutException)
                {
                    fight.Log("战斗里取可输入画面失败（第 " + attempt + " 次）：" + ex.Message);
                    if (attempt==0 && ex is NavigationWaitTimeoutException)
                    {
                        try { return await BossBattleGate.ReturnToWorldAsync(fight,recognizer,token); }
                        catch (NavigationWaitTimeoutException) { }
                    }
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
    private async Task<bool> HoldFailureVerdictAsync(TaskContext fight, CancellationToken token)
    {
        if (Now - lastLandingAt >= ArrivalGuard) return false;
        var held = ArrivalGuard - (Now - lastLandingAt);
        fight.Log($"上次落地才 {(Now - lastLandingAt).TotalSeconds:F0} 秒 → 落地后 {ArrivalGuard.TotalSeconds:0} 秒内先不判失败，"
            + $"等 {held.TotalSeconds:F0} 秒（期间照常看血条）");
        var deadline = Now + held;
        while (Now < deadline && !token.IsCancellationRequested)
        {
            if (await ReadCombatWorldAsync(fight, token) is { } shot && EnemyHealthBars.BossFrameOnly(shot))
            {
                fight.Log("等待期间屏幕上出现 Boss 血条");
                return true;
            }
            await fight.Execution.DelayAsync(TimeSpan.FromMilliseconds(400), token);
        }
        return false;
    }

    /// <summary>回退路径：直接传送到这个点位登记的传统传送点（老实现，已验证可用）。</summary>


    private async Task<bool> RetryInterruptedAsync(TaskContext fight, BossDiagnostics diagnostics, string reason,
        CancellationToken token)
    {
        if (await BossBattleGate.ProbeAsync(fight,token)!=null ||
            await diagnostics.BeforeRetryAsync(fight,recognizer,reason,token) ||
            await BossBattleGate.ProbeAsync(fight,token)!=null)
        {
            fight.Log("重跑前出现 Boss 血条，取消重传");
            return true;
        }
        return false;
    }

    private async Task FinishExistingBattleAsync(TaskContext fight, BossFarmAssets assets, CancellationToken token)
    {
        var current=await BossBattleGate.ReturnToWorldAsync(fight,recognizer,token);
        if (!EnemyHealthBars.BossGauge(current)) return;
        fight.Log("先完成当前 Boss 战斗，结束后重新读取目标面板，不直接计入目标次数");
        var switches = new SwitchMonitor();
        var outcome=await FightAsync(current,fight,assets,BlueFightLimit,token,switches);
        if (outcome == FightOutcome.Killed) journal.UnassignedKills++;
        if (outcome == FightOutcome.Killed && switches.UnavailableSlot > 0)
            await RecoverTeamAsync(fight, assets, token);
        if (outcome==FightOutcome.Timeout)
            throw new BossConfirmationBlocked("当前 Boss 战斗超时，停止自动传送");
    }

    private async Task RecoverTeamAsync(TaskContext fight, BossFarmAssets assets, CancellationToken token)
    {
        if (walkOnly || ocr == null) return;
        fight.Input.ReleaseAll();
        try
        {
            await new BossPanelStep(fight, recognizer, assets, ocr).RecoverTeamAsync(BossFarmPoints.Load(), token);
            if (journal.Current is { } row) row.Heals++;
        }
        catch (BossOnScreenException)
        {
            fight.Log("回血前出现 Boss 血条，取消回血，优先接管战斗");
            await BossBattleGate.ReturnToWorldAsync(fight, recognizer, token);
        }
        catch (Exception ex) when (ex is NavigationException or InputUnavailableException or
            ObservationInvalidatedException or BossPanelChanged && !token.IsCancellationRequested)
        {
            journal.Current?.Issue("战后回血未确认");
            BossDiagnostics.Save(fight, "战后回血未确认");
            fight.Log($"战后回血未确认，本场不再重复追踪，重新确认任务页面。{ex.Message}");
        }
    }

    private sealed record PointResult(int Kills, string Message, bool Retry = false,
        bool Checked = false, bool Resume = false, int Left = 0, bool Incomplete = false);

    internal enum FightOutcome { Killed, Defeated, Timeout }

    /// <summary>
    /// 跑完一个点位：传送 → 走到战位 → 循环「观察 / 开打 / 等复活」，直到 <see cref="BossPointProgress"/> 判定今天刷完。
    /// 每次脱战、判负、团灭之后都重新走回战位（应对被击退、掉到别处、回出生点）。
    /// </summary>
    private async Task<PointResult> RunPointAsync(int index, BossFarmPoint point, TaskContext fight,
        BossFarmAssets assets, CancellationToken token, int priorKills = 0, int? priorLeft = null)
    {
        if (await fight.Frames.ReadForInputCheckAsync(Now,token) is { } start && assets.IsDefeat(start))
        {
            BossDiagnostics.Save(fight,"开始点位时发现战败",start);
            if (journal.Current is { } defeated) defeated.Defeats++;
            await RecoverFromDefeatAsync(fight,token);
        }
        if (!walkOnly && await BossBattleGate.ProbeAsync(fight,token)!=null)
            await FinishExistingBattleAsync(fight,assets,token);
        var map = recognizer.Maps.Single(m => m.Id == point.MapId);
        var target = map.Position(point.X, point.Y);
        // 首选正确路径：开地图 → 点这只 Boss 的图标 → 读面板剩余次数 → 黄色点「追踪」、红蓝点「传送」。
        // 这条路没走通（layout 没校准、面板没弹、OCR 没读到又能点空……）就退回"直接传送到传统节点"。
        if (ocr is null) return new PointResult(0,"缺少面板识别，跳过", Incomplete:true);
        int? remaining;
        try
        {
            for (int attempt=0; ; attempt++)
            {
                try
                {
                    remaining=await new BossPanelStep(fight,recognizer,assets,ocr).OpenAndTravelAsync(point,token,readCount:!walkOnly,
                        makeup:journal.Pass > 1, issue:journal.Rows[index].Issue);
                    break;
                }
                catch (BossOnScreenException)
                {
                    if (attempt>=2) throw new BossConfirmationBlocked("仍在战斗中，停止自动传送");
                    await FinishExistingBattleAsync(fight,assets,token);
                }
            }
        }
        catch (BossPanelChanged ex) { BossDiagnostics.Save(fight,ex.Message); return new PointResult(0,"跳过："+ex.Message, Incomplete:true); }
        if (!walkOnly && remaining==null) return new PointResult(0,"次数不可信，跳过", Incomplete:true);
        if (remaining is { } read) journal.Current?.PanelReads.Add(read);
        fight.Log(walkOnly ? "纯走位，面板操作已确认" : $"面板确认剩余 {remaining}/5");
        // 剩余次数 <= StopRemaining（正式版 = 0）就跳过这个点位。
        if (priorLeft.HasValue && remaining == 0)
            return new PointResult(priorKills, $"回血后确认次数已用尽，已击杀 {priorKills} 次");
        if (priorLeft.HasValue && remaining > priorLeft)
            return new PointResult(priorKills, $"回血后次数异常增加至 {remaining}/5，跳过", Incomplete:true);
        if (remaining is { } left && left <= StopRemaining)
            return new PointResult(0, $"面板显示本日剩余次数 {left}/5，次数已用尽，无需挑战");
        // **入场动画的 SKIP 逻辑已整体删除**（用户 12-14 要求）：那几下点击一旦落在大世界里就是普通左键（平A）。
        // 纯跑图模式（只为检验走位）：走到战位 / 看到 Boss 血条就换下一个点位，不开打。
        // 正式版本走下面的战斗循环，所以这段是纯测试用的逻辑。
        if (walkOnly)
        {
            var (_, barSeenOnTheWay, walkBlocked) = await WalkToPointAsync(fight, map, target, token, point);
            // **落地后走不到战位（被挡住）**：不在原地磨，交给上层"重新传送这个点位再来一次"。
            if (walkBlocked)
                return new PointResult(0, "未确认安全到达战位", true);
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
            token.ThrowIfCancellationRequested();
            if (!sawBoss) BossDiagnostics.Save(fight,"纯跑图等待 Boss 血条超时");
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
        // 第一次走位用点位配置的爬升秒数；**战败重试**才用 0.1 秒。
        var walks = 0;
        bool resumeBattle=false;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            // walks==0：首次从传送点走到 Boss（按点位配置的爬升秒数）；
            // walks>0 ：战败后重试（只起飞 0.1 秒，别爬到天上绕圈）。
            bool seen = resumeBattle;
            resumeBattle=false;
            var arrivedAt=fight.Execution.Elapsed;
            if (!seen)
            {
                var arrival=await WalkToPointAsync(fight,map,target,token,point,backToCentre:walks>0);
                walks++;
                if (arrival.Blocked) return new PointResult(priorKills + progress.Kills,"未确认安全到达战位",true);
                seen=arrival.BarSeen;
                arrivedAt=arrival.ArrivedAt;
            }
            // 走位本身要几十秒，这段时间不算"看不到血条"的等待窗口，否则会被误判成今天刷完了。
            progress.Rearmed();
            Progress(index, point, priorKills + progress.Kills, "已到达战位");
            var reportAt = arrivedAt;
            int frames = 0;

            while (true)
            {
                token.ThrowIfCancellationRequested();
                await fight.Execution.WaitAsync(token);
                // **这里必须用归一化帧**（ReadCombatWorldAsync）：ReadWorldAsync 要求 HasTravelHud，
                // 云游戏原始 1918×1080 帧上认不出世界 → 一直返回 null → 这个循环只会空转等待，
                // 永远走不到 FightAsync（22:24 菜鸡"进入战斗但不会攻击"就是卡在这一行）。
                var frame = seen ? await BossBattleGate.ReturnToWorldAsync(fight,recognizer,token)
                    : await ReadCombatWorldAsync(fight, token);
                var now = fight.Execution.Elapsed;
                var visible=frame is not null && (EnemyHealthBars.BossFrameOnly(frame) || seen && EnemyHealthBars.BossGauge(frame));
                seen=false;
                var verdict = progress.Observe(visible, now, arrivedAt);
                if (verdict == BossWaitVerdict.Retry && fight.Frames is BossDiagnostics retryDiagnostics)
                {
                    // 仍在已知战位，截图期间刷新就保留本点进度，不进入任务启动时的独立接管流程。
                    if (!await RetryInterruptedAsync(fight, retryDiagnostics, progress.Reason, token))
                        return new PointResult(priorKills + progress.Kills, $"{progress.Reason}，预计剩余 {progress.RemainingAfterKills}/5", true, Checked:true);
                    frame = await BossBattleGate.ReturnToWorldAsync(fight, recognizer, token);
                    if (!EnemyHealthBars.BossGauge(frame))
                        return new PointResult(priorKills + progress.Kills, progress.Reason, true, Checked:true);
                    fight.Log($"重新确认当前战位血槽，保留已击杀 {priorKills + progress.Kills} 次的进度");
                    verdict = progress.Observe(true, fight.Execution.Elapsed, arrivedAt);
                }
                if (verdict is BossWaitVerdict.Done or BossWaitVerdict.Retry)
                    return new PointResult(priorKills + progress.Kills, progress.Reason, verdict == BossWaitVerdict.Retry);
                if (verdict == BossWaitVerdict.Wait)
                {
                    if (frame != null) frames++;
                    if (now >= reportAt && progress.RespawnDeadline is { } deadline)
                    {
                        fight.Log($"等待 Boss 刷新，剩余 {(deadline-now).TotalSeconds:0} 秒，本段有效画面 {frames} 帧");
                        frames = 0;
                        reportAt = now + TimeSpan.FromSeconds(10);
                    }
                    await fight.Execution.DelayAsync(PollInterval, token);
                    continue;
                }
                if (progress.RespawnDeadline.HasValue) fight.Log("Boss 血条又出现了 → 继续打");
                var switches = new SwitchMonitor();
                var outcome = await FightAsync(frame!, fight, assets,
                    point.Color == "blue" ? BlueFightLimit : FightLimit, token, switches);
                if (outcome == FightOutcome.Killed)
                {
                    progress.Kill(fight.Execution.Elapsed);
                    journal.Rows[index].Kills++;
                    defeats = 0;
                    int total = priorKills + progress.Kills;
                    Progress(index, point, total, $"已击杀 {total} 次");
                    if (switches.UnavailableSlot > 0)
                    {
                        await RecoverTeamAsync(fight, assets, token);
                        if (progress.NeedsCentreReturn)
                            return new PointResult(total, "回血后重新读取原目标次数", Resume:true, Left:progress.RemainingAfterKills);
                    }
                    if (!progress.NeedsCentreReturn)
                        return new PointResult(total,$"已击杀 {total} 次，次数用尽，直接结束点位");
                    fight.Log($"已击杀 {total}/{priorKills + progress.Target} 次，开地区地图确认位置并回中心");
                    var centre = await BossCentreReturn.RunAsync(fight,recognizer,target,CentreRadius,token);
                    token.ThrowIfCancellationRequested();
                    if (centre == CentreResult.Hold)
                    {
                        journal.Current?.Issue("回中心未确认");
                        fight.Log("回中心未确认，已停止移动，保留剩余刷新时间");
                        try { await BossBattleGate.ReturnToWorldAsync(fight,recognizer,token); }
                        catch (Exception ex) when (ex is NavigationException or InputUnavailableException)
                        { fight.Log("战后页面等待恢复："+ex.Message); }
                    }
                    seen=centre==CentreResult.BossVisible;
                    reportAt = fight.Execution.Elapsed;
                    frames = 0;
                    continue; // 以新帧决定是否开打，回中心耗时已包含在刷新窗口内。
                }
                defeats++;
                journal.Current?.Issue(outcome == FightOutcome.Defeated ? "战败" : "战斗超时");
                var reason = outcome == FightOutcome.Defeated ? "战败" : "战斗超时";
                if (defeats < MaxConsecutiveDefeats && fight.Frames is BossDiagnostics diagnostics)
                    resumeBattle=await RetryInterruptedAsync(fight,diagnostics,reason,token);
                else if (outcome==FightOutcome.Timeout) BossDiagnostics.Save(fight,reason);
                fight.Log($"{reason}（第 {defeats}/{MaxConsecutiveDefeats} 次），这一场不计入进度");
                if (defeats >= MaxConsecutiveDefeats)
                    return new PointResult(priorKills + progress.Kills, $"连续 {defeats} 次{reason}，跳过这个点位", Incomplete:true);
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
        // 战败后重试：按用户要求**只起飞 0.1 秒**（反正是贴地飞几步，不用爬升）。
        var takeOff = backToCentre ? 0.1 : point?.TakeOff ?? 6;
        var route = (point?.RouteToBoss ?? [(target.X, target.Y)])
            .Select(step => map.Position(step.X, step.Y)).ToList();
        fight.Log("走位方式：飞行坐骑");
        fight.Log($"起飞爬升：{takeOff:0.#} 秒");
        var mover = new BossFlyMover(fight, recognizer, takeOff, ocr)
        { ReportIssue = message => journal.Current?.Issue(message) };
        try
        {
            var outcome = await mover.FlyRouteAsync(map.Id, route, token);
            if (outcome.Blocked && mover.LandedAt is { } at)
            {
                lastLandingAt = at;
                if (await HoldFailureVerdictAsync(fight,token))
                    return (fight.Execution.Elapsed,true,false);
            }
            return (fight.Execution.Elapsed, outcome.BarSeen, outcome.Blocked);
        }
        finally
        {
            // **落地时刻从 mover 内部取**（用 finally 保证异常时也记下来）：
            // 异常经常发生在走位内部，只有这样才能让"落地后 30 秒内不判失败"真正生效。
            if (mover.LandedAt is { } landed) lastLandingAt = landed;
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
    internal async Task<FightOutcome> FightAsync(FrameSnapshot initial, TaskContext fight,
        BossFarmAssets assets, TimeSpan limit, CancellationToken token, SwitchMonitor? switches = null)
    {
        using var deadline=fight.Execution.CreateDeadline(token);
        deadline.CancelAfter(limit);
        var ct=deadline.Token;
        var rotation=new FieldCombat(combat ?? CombatTemplates.Default,f=>recognizer.HasTravelHud(f) || EnemyHealthBars.BossGauge(f),resetAfterGap:false,confirmedBoss:true,switches:switches);
        var samples=new FightDiagnostics(fight.Execution.Elapsed);
        var evidence=new KillEvidence();
        var generation=fight.Execution.Generation;
        var previous=initial;
        evidence.Observe(initial.SystemTimestamp,true,true,false);
        try
        {
            while(true)
            {
                await fight.Execution.DelayAsync(TimeSpan.FromMilliseconds(90),ct);
                var frame=await fight.Frames.ReadForInputCheckAsync(previous.SystemTimestamp,ct);
                if (generation!=fight.Execution.Generation)
                {
                    fight.Input.ReleaseAll();
                    evidence.Interrupt();
                    var resumed=await BossBattleGate.ReturnToWorldAsync(fight,recognizer,ct);
                    if (!EnemyHealthBars.BossGauge(resumed)) throw new NavigationException("恢复后未见原 Boss，重新确认目标");
                    generation=fight.Execution.Generation;
                    previous=initial=resumed;
                    journal.Current?.Issue("战斗画面恢复");
                    fight.Log("恢复后确认 Boss 血槽，继续当前战斗");
                    continue;
                }
                if(frame==null || frame.SystemTimestamp<=previous.SystemTimestamp ||
                    !NavigationSession.Fresh(frame) || !fight.Execution.IsObservationCurrent(frame))
                {
                    evidence.Interrupt();
                    continue;
                }
                if (!frame.SameViewport(initial))
                {
                    fight.Input.ReleaseAll();
                    evidence.Interrupt();
                    if (frame.WindowHandle!=initial.WindowHandle || frame.ProcessId!=initial.ProcessId)
                        throw new NavigationException("战斗窗口已变化，重新确认目标");
                    if (!recognizer.HasTravelHud(frame) && !EnemyHealthBars.BossGauge(frame) && !assets.IsDefeat(frame)) continue;
                    fight.Log("战斗画面尺寸或视口变化，已松键并重新识别");
                    previous=initial=frame;
                    continue;
                }
                previous=frame;
                if (assets.IsDefeat(frame))
                {
                    fight.Input.ReleaseAll();
                    BossDiagnostics.Save(fight,"战败，复苏前",frame);
                    if (journal.Current is { } active) active.Defeats++;
                    await RecoverFromDefeatAsync(fight,ct);
                    return FightOutcome.Defeated;
                }
                var live=EnemyHealthBars.BossFrameOnly(frame);
                var gauge=EnemyHealthBars.BossGauge(frame);
                samples.Sample(fight,fight.Execution.Elapsed,frame,live,gauge,rotation.LastAttackAt);
                if (!gauge && !recognizer.HasTravelHud(frame))
                {
                    evidence.Interrupt();
                    continue;
                }
                if (gauge)
                {
                    try { await rotation.ObserveAsync(frame,fight,ct); }
                    catch (InputUnavailableException) when (generation!=fight.Execution.Generation)
                    {
                        evidence.Interrupt();
                        continue;
                    }
                }
                if (evidence.Observe(frame.SystemTimestamp,gauge,gauge,rotation.AttackIssued))
                {
                    fight.Log("已见 Boss 并发出攻击，血槽持续消失 12 秒，确认击杀");
                    return FightOutcome.Killed;
                }
            }
        }
        catch(OperationCanceledException) when(!token.IsCancellationRequested){return FightOutcome.Timeout;}
        finally {fight.Input.ReleaseAll();}
    }

    internal static async Task RecoverFromDefeatAsync(TaskContext fight,CancellationToken token)
    {
        var generation=fight.Execution.Generation;
        for(int i=0;i<3;i++)
        {
            var frame=await fight.Frames.ReadForInputCheckAsync(Now,token);
            if(generation!=fight.Execution.Generation) throw new NavigationException("暂停后重新确认战败页面");
            if(frame==null || !NavigationSession.Fresh(frame) || !fight.Execution.IsObservationCurrent(frame))
            {
                await fight.Execution.DelayAsync(TimeSpan.FromMilliseconds(250),token);
                continue;
            }
            if(BossSignals.Revive(frame) is not { } button) return;
            await fight.Input.ClickAsync(frame,button,token);
            fight.Log($"战败画面已确认，点击复苏 ({button.X},{button.Y})");
            await fight.Execution.DelayAsync(TimeSpan.FromSeconds(2),token);
        }
        var check=await fight.Frames.ReadForInputCheckAsync(Now,token);
        if(check==null || BossSignals.Revive(check)!=null)
            throw new NavigationException("复苏后仍未确认页面变化，停止当前操作");
    }
}
