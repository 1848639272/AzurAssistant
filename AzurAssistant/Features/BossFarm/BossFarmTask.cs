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
    bool walkOnly = false,
    string? logDirectory = null) : IGameTask
{
    /// <summary>单场战斗上限；超过按「判负」处理（不点复苏，直接回战位）。</summary>
    public static readonly TimeSpan FightLimit = TimeSpan.FromMinutes(5);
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
    public static readonly TimeSpan ArrivalGuard = TimeSpan.FromSeconds(30);

    private readonly BossArrivalGate arrivalGate = new(walkOnly);
    private TimeSpan lastLandingAt = TimeSpan.FromSeconds(-120);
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
        return new BossRunJournal.ReportingTask(task, journal, logDirectory);
    }
    internal BossFarmTask Restart()
    {
        journal.Interrupt("云端重连后重新确认点位");
        return new BossFarmTask(recognizer, points, combat, report, ocr, walkOnly, logDirectory)
        {
            journal = this.journal, StopOnSpecialKibo = this.StopOnSpecialKibo,
            CounterMobs = this.CounterMobs, SingleBattle = this.SingleBattle,
            CentreStepLimitMs = this.CentreStepLimitMs,
            ExtendedProbeMs = this.ExtendedProbeMs
        };
    }

    public string Id => "boss-farm";
    public string Name => "每日 Boss 速刷";

    /// <summary>只做走位（给「测走位」用）：不传送、不打怪、不下坐骑。</summary>
    public async Task WalkOnlyAsync(NavigationMap map, MapPosition target, TaskContext context, CancellationToken token)
    {
        try { await WalkToPointAsync(context, map, target, token); }   // 只测走位，不用它的返回值
        finally { context.Input.ReleaseAll(); }
    }

    internal int ExtendedProbeMs { get; init; } = FlightCourse.LocalProbeMs;
    internal int CentreStepLimitMs { get; init; } = CentrePlan.LocalLimitMs;
    internal bool StopOnSpecialKibo { get; init; }
    internal bool CounterMobs { get; init; }
    internal bool SingleBattle { get; private set; }

    internal void LimitToSingleBattle(string id)
    {
        if (walkOnly || points.Count != 1 || !string.Equals(points[0].Id, id, StringComparison.Ordinal)
            || !points[0].HasCoordinates)
            throw new InvalidDataException("单场挑战需要指定一个已录入坐标的 Boss，并关闭纯跑图。");
        SingleBattle = true;
    }

    internal const string SpecialKiboStopMessage = "发现特殊奇波，已停止本次每日 Boss 速刷";

    public async Task<TaskResult> ExecuteAsync(TaskContext context, CancellationToken token)
    {
        if (points.Count == 0) return new(false, "没有勾选任何 Boss 点位。");
        if (SingleBattle && !journal.TryClaimSingleBattle())
            return journal.Rows[0].Kills == 1
                ? new(true, "单场已确认击杀，未重复挑战。")
                : new(false, "单场挑战已中断，结果未确认，不重复挑战。") { Stopped = true, AllowPageRecovery = false };
        journal.Monitoring = StopOnSpecialKibo;
        if (!StopOnSpecialKibo) return await RunFarmAsync(context, token);

        using var session = CancellationTokenSource.CreateLinkedTokenSource(token);
        var current = session.Token;
        var monitor = new SpecialKiboMonitor(context, recognizer.HasTravelHud, _ => Stop(SpecialKiboStopMessage));
        context.Log("已开启特殊奇波检测，确认图标后停止全部 Boss 点位。");
        var worker = Task.Run(async () =>
        {
            try { await monitor.RunAsync(current); }
            catch (Exception ex)
            {
                if (!current.IsCancellationRequested) Stop("特殊奇波检测失败，已停止本次每日 Boss 速刷，" + ex.Message);
            }
        });
        try
        {
            return await RunFarmAsync(context, current);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && journal.MonitorStopReason is not null)
        {
            return new(false, journal.MonitorStopReason) { Stopped = true, AllowPageRecovery = false };
        }
        finally
        {
            session.Cancel();
            try { await worker; }
            finally { context.Input.ReleaseAll(); }
        }

        void Stop(string reason)
        {
            if (current.IsCancellationRequested) return;
            journal.MonitorStopReason = reason;
            if (!context.RequestStop(reason)) session.Cancel();
        }
    }

    private async Task<TaskResult> RunFarmAsync(TaskContext context, CancellationToken token)
    {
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
        // 走位期间只观察目标。进入战斗后用归一化画面确认血条和出战栏位。
        var watch = new RouteCombat(context, combat ?? CombatTemplates.Default,
            frame => recognizer.HasTravelHud(frame) || EnemyHealthBars.Visible(frame) || CombatHud.BreakPrompt(frame));
        var diagnostics = new BossDiagnostics(watch, logDirectory: logDirectory);
        context.Log(diagnostics.Enabled ? "Boss 诊断截图已开启，战斗满 60 秒后每 15 秒采样" : "Boss 诊断截图已关闭");
        var fight = context with { Frames = diagnostics };
        var assets = new BossFarmAssets(BossFarmPoints.DirectoryPath);
        assets.LogOnce(context.Log);

        try
        {
            if (SingleBattle) return await RunSingleBattleAsync(fight, diagnostics, assets, token);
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
                lastLandingAt = TimeSpan.FromSeconds(-120);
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
                var movementRetries = 0; // 前面绕路失败不能耗掉移动中断后的重跑机会。
                for (var attempt = 1; ; attempt++)
                {
                    try
                    {
                        arrivalGate.BeginAttempt();
                        diagnostics.Begin(point.Display);
                        PointResult result;
                        bool movementInterrupted = false;
                        try
                        {
                            result = await RunPointAsync(index, point, fight, assets, token);
                            while (result.Resume)
                            {
                                token.ThrowIfCancellationRequested();
                                result = await RunPointAsync(index, point, fight, assets, token, result.Kills, result.Left);
                            }
                        }
                        catch (BossStepRetry ex) when (!token.IsCancellationRequested)
                        {
                            movementInterrupted = true;
                            if (ex.Defeat is { } defeat)
                            {
                                BossDiagnostics.Save(fight, "移动中战败，复苏前", defeat);
                                row.Defeats++;
                                await RecoverFromDefeatAsync(fight, token);
                            }
                            fight.Log($"{ex.Message}，停止走位，重新确认当前点位");
                            result = new PointResult(row.Kills, ex.Message, Retry:true);
                        }
                        // **落地后被挡住、走不到战位**：先重新传送这个点位再跑一次（第一次被阻塞就重试），
                        // 第二次还是被挡住才认了、换下一个点位。所有 Boss 都走这条，不特殊对待。
                        var retries = movementInterrupted ? movementRetries : blockRetries;
                        if (result.Retry && !result.Checked && retries >= BlockRetries) BossDiagnostics.Save(fight,result.Message);
                        if (result.Retry && retries < BlockRetries)
                        {
                            if (!result.Checked && await RetryInterruptedAsync(fight,diagnostics,result.Message,token))
                            {
                                if (walkOnly) { journal.Finish(true,"纯跑图见血条"); break; }
                                await FinishExistingBattleAsync(fight,assets,token);
                                continue;
                            }
                            row.Retries++;
                            row.Issue(result.Message);
                            retries = movementInterrupted ? ++movementRetries : ++blockRetries;
                            await HoldFailureVerdictAsync(fight, token);
                            context.Log($"点位 {point.Display} {result.Message}→ 第 {retries}/{BlockRetries} 次重新传送这个点位再来");
                            Progress(index, point, result.Kills, $"{result.Message}，重传（{retries}/{BlockRetries}）");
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
                        if (attempt < PointRetries || outsideRetries < OutsideRetries)
                        {
                            row.Retries++;
                            row.Issue(ex.Message);
                            bool interrupted;
                            try { interrupted = await RetryInterruptedAsync(fight, diagnostics, ex.Message, token); }
                            catch (ObservationInvalidatedException) when (!token.IsCancellationRequested)
                            {
                                // Still no fresh picture. Return to the bounded point loop without issuing input.
                                fight.Input.ReleaseAll();
                                fight.Log("重跑前画面仍不可用，停止输入，等待重新确认当前点位");
                                await fight.Execution.DelayAsync(TimeSpan.FromSeconds(2), token);
                                if (attempt >= PointRetries) { outsideRetries++; attempt = 0; }
                                continue;
                            }
                            if (interrupted)
                            {
                                if (walkOnly) { journal.Finish(true,"纯跑图见血条"); break; }
                                await FinishExistingBattleAsync(fight,assets,token);
                                continue;
                            }
                        }
                        else BossDiagnostics.Save(fight,ex.Message);
                        if (attempt < PointRetries || outsideRetries < OutsideRetries)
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

    // 单场复用正常的面板、移动和战斗识别，但不参与整点重试、补跑或跨点接管。
    private async Task<TaskResult> RunSingleBattleAsync(TaskContext fight, BossDiagnostics diagnostics,
        BossFarmAssets assets, CancellationToken token)
    {
        await fight.Execution.WaitAsync(token);
        var point = points[0];
        journal.Begin();
        arrivalGate.BeginAttempt();
        diagnostics.Begin(point.Display);
        Progress(0, point, 0, "单场挑战开始");
        string message;
        try
        {
            var result = await RunPointAsync(0, point, fight, assets, token);
            message = result.Message;
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is BossConfirmationBlocked
            or BossStepRetry or RouteCombatException or NavigationException or InputUnavailableException
            or ObservationInvalidatedException)
        {
            fight.Input.ReleaseAll();
            BossDiagnostics.Save(fight, ex.Message);
            message = ex.Message;
        }
        var kills = journal.Rows[0].Kills;
        var success = kills == 1;
        journal.Finish(success, message, permanent: true);
        Progress(0, point, kills, message);
        return new(success, $"{point.Display} 单场挑战：{message}") { Stopped = !success, AllowPageRecovery = false };
    }

    internal static TaskResult Summary(int finished, int count, IReadOnlyList<string> skipped) =>
        skipped.Count == 0
            ? new(true, $"每日 Boss 速刷完成：{finished}/{count} 个点位")
            : new(false, $"每日 Boss 速刷未全部完成，完成 {finished}/{count} 个点位，跳过 {skipped.Count} 个点位：{string.Join("、", skipped)}");

    private void Progress(int index, BossFarmPoint point, int kills, string message) =>
        report?.Invoke(new BossFarmStatus(index + 1, points.Count, point.Display, kills, message));

    private const double CentreRadius = 5;

    // Only the paired reward title and blank-area prompt authorize this click.
    internal static async Task<bool> DismissRewardAsync(TaskContext fight, FrameSnapshot first, CancellationToken token)
    {
        if (BossSignals.RewardClose(first) is not { } button || !fight.Execution.IsObservationCurrent(first)) return false;
        fight.Input.ReleaseAll();
        var generation = fight.Execution.Generation;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            await fight.Execution.DelayAsync(TimeSpan.FromMilliseconds(attempt == 0 ? 160 : 850),token);
            var next = await fight.Frames.ReadForInputCheckAsync(Now,token);
            if (generation != fight.Execution.Generation || next == null || !first.SameViewport(next)
                || next.Id <= first.Id || next.SystemTimestamp <= first.SystemTimestamp
                || !fight.Execution.IsObservationCurrent(next) || !NavigationSession.Fresh(next))
                throw new ObservationInvalidatedException();
            if (BossSignals.RewardClose(next) is not { } current ||
                Math.Abs(current.X-button.X)>5 || Math.Abs(current.Y-button.Y)>5) return true;
            if (!NavigationSession.Fresh(next) || !fight.Execution.IsObservationCurrent(next))
                throw new ObservationInvalidatedException();
            await fight.Input.ClickAsync(next,current,token);
            fight.Log($"已确认获得奖励和关闭提示，点击下方空白区域（{attempt+1}/2）");
            first = next;
        }
        await fight.Execution.DelayAsync(TimeSpan.FromMilliseconds(850),token);
        var check = await fight.Frames.ReadForInputCheckAsync(Now,token);
        if (check == null || !first.SameViewport(check) || !NavigationSession.Fresh(check)
            || generation != fight.Execution.Generation || !fight.Execution.IsObservationCurrent(check))
            throw new ObservationInvalidatedException();
        if (BossSignals.RewardClose(check)!=null)
            throw new BossConfirmationBlocked("奖励弹窗两次关闭未成功，停止重复点击");
        return true;
    }


    /// <summary>先归一化云端画面再识别战斗界面，避免原始宽度偏差导致漏读。</summary>
    private async Task<FrameSnapshot?> ReadCombatWorldAsync(TaskContext fight, CancellationToken token)
    {
        for (var attempt = 0; attempt < 6; attempt++)
        {
            token.ThrowIfCancellationRequested();
            if (await fight.Frames.ReadForInputCheckAsync(Now, token) is { } fresh)
            {
                if (await DismissRewardAsync(fight,fresh,token)) continue;
                if (BossSignals.Revive(fresh)!=null)
                {
                    BossDiagnostics.Save(fight,"战败，复苏前",fresh);
                    if (journal.Current is { } defeated) defeated.Defeats++;
                    await RecoverFromDefeatAsync(fight,token);
                    throw new NavigationException("战败后重新确认目标");
                }
                try
                {
                    if ((await recognizer.ObserveMarkerPageAsync(fresh,token)).Page == NavigationPage.LocalMap)
                    {
                        fight.Log("等待战斗时仍在地区地图，重新确认并关图");
                        return await BossBattleGate.ReturnToWorldAsync(fight,recognizer,token);
                    }
                    return (await new NavigationSession(fight, recognizer).WorldForInputAsync(fresh, token)).Frame;
                }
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

    /// <summary>使用点位登记的普通传送点作为备用入口。</summary>


    private async Task<bool> RetryInterruptedAsync(TaskContext fight, BossDiagnostics diagnostics, string reason,
        CancellationToken token)
    {
        if (!arrivalGate.CanUseBar)
        {
            fight.Input.ReleaseAll();
            fight.Log("本次走位还未确认起点，重试时不以血条判定到达");
            return false;
        }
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
        if (SingleBattle) throw new BossConfirmationBlocked("现场已有 Boss 血条，单场挑战不接管战斗。");
        var current=await BossBattleGate.ReturnToWorldAsync(fight,recognizer,token);
        if (!EnemyHealthBars.BossGauge(current)) return;
        fight.Log("先完成当前 Boss 战斗，结束后重新读取目标面板，不直接计入目标次数");
        var switches = new SwitchMonitor();
        var outcome=await FightAsync(current,fight,assets,BlueFightLimit,token,switches);
        if (outcome == FightOutcome.Killed) journal.RecordTakeover();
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
        if (await fight.Frames.ReadForInputCheckAsync(Now,token) is { } start &&
            !await DismissRewardAsync(fight,start,token) && assets.IsDefeat(start))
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
        catch (BossPanelChanged ex)
        {
            journal.Current?.RecordPanel(null);
            BossDiagnostics.Save(fight,ex.Message);
            return new PointResult(0,"跳过："+ex.Message, Incomplete:true);
        }
        if (!walkOnly && journal.Current is { } row)
        {
            int missing = row.RecordPanel(remaining);
            if (missing > 0) fight.Log($"面板扣次但未确认本点击杀 {missing} 次，仅记录差额");
        }
        if (!walkOnly && remaining==null) return new PointResult(0,"次数不可信，跳过", Incomplete:true);
        fight.Log(walkOnly ? "纯走位，面板操作已确认" : $"面板确认剩余 {remaining}/5");
        // 剩余次数 <= StopRemaining（正式版 = 0）就跳过这个点位。
        if (priorLeft.HasValue && remaining == 0)
            return new PointResult(priorKills, $"回血后确认次数已用尽，已击杀 {priorKills} 次");
        if (priorLeft.HasValue && remaining > priorLeft)
            return new PointResult(priorKills, $"回血后次数异常增加至 {remaining}/5，跳过", Incomplete:true);
        if (remaining is { } left && left <= StopRemaining)
            return new PointResult(0, $"面板显示本日剩余次数 {left}/5，次数已用尽，无需挑战");
        if (walkOnly)
        {
            var (_, barSeenOnTheWay, walkBlocked) = await WalkToPointAsync(fight, map, target, token, point);
            // **落地后走不到战位（被挡住）**：不在原地磨，交给上层"重新传送这个点位再来一次"。
            if (walkBlocked)
                return new PointResult(0, "未确认安全到达战位", true);
            // 走位时已经确认过 Boss 血条就直接交接，否则在到达保护期内继续观察。
            var sawBoss = barSeenOnTheWay;
            var frames = 0;
            var hudMiss = 0;
            var stale = 0;
            var after = Now;
            var deadline = Now + ArrivalGuard;
            while (!sawBoss && Now < deadline && !token.IsCancellationRequested)
            {
                // 单独识别 Boss 血条，不依赖大世界控件。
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
            BossMobCounter? counter = null;
            Progress(index, point, priorKills + progress.Kills, "已到达战位");
            var reportAt = arrivedAt;
            int frames = 0;

            while (true)
            {
                token.ThrowIfCancellationRequested();
                await fight.Execution.WaitAsync(token);
                // 同一张规范化的新帧用于血条判断与战斗轮换。
                var frame = seen ? await BossBattleGate.ReturnToWorldAsync(fight,recognizer,token)
                    : await ReadCombatWorldAsync(fight, token);
                if (frame == null || !NavigationSession.Fresh(frame) || !fight.Execution.IsObservationCurrent(frame))
                {
                    fight.Input.ReleaseAll();
                    fight.Log("未取得有效大世界画面，暂停刷新判定并确认当前页面");
                    try { frame = await BossBattleGate.ReturnToWorldAsync(fight, recognizer, token); }
                    catch (NavigationWaitTimeoutException)
                    {
                        BossDiagnostics.Save(fight, "等待刷新未能恢复大世界");
                        return new PointResult(priorKills + progress.Kills, "大世界未恢复，保留点位待补跑", Incomplete:true);
                    }
                }
                var now = fight.Execution.Elapsed;
                var visible=EnemyHealthBars.BossFrameOnly(frame) || seen && EnemyHealthBars.BossGauge(frame);
                seen=false;
                var verdict = progress.Observe(visible, now, arrivedAt);
                if (verdict == BossWaitVerdict.Retry && !SingleBattle && fight.Frames is BossDiagnostics retryDiagnostics)
                {
                    // 仍在已知战位，截图期间刷新就保留本点进度，不进入任务启动时的独立接管流程。
                    await RetryInterruptedAsync(fight, retryDiagnostics, progress.Reason, token);
                    try { frame = await BossBattleGate.ReturnToWorldAsync(fight, recognizer, token); }
                    catch (NavigationWaitTimeoutException)
                    {
                        BossDiagnostics.Save(fight, "重传前未确认大世界");
                        return new PointResult(priorKills + progress.Kills, "重传前未确认大世界，待补跑", Incomplete:true);
                    }
                    if (!EnemyHealthBars.BossGauge(frame))
                        return new PointResult(priorKills + progress.Kills, $"{progress.Reason}，预计剩余 {progress.RemainingAfterKills}/5", true, Checked:true);
                    fight.Log($"重新确认当前战位血槽，保留已击杀 {priorKills + progress.Kills} 次的进度");
                    verdict = progress.Observe(true, fight.Execution.Elapsed, arrivedAt);
                }
                if (verdict is BossWaitVerdict.Done or BossWaitVerdict.Retry)
                    return new PointResult(priorKills + progress.Kills, progress.Reason, verdict == BossWaitVerdict.Retry);
                if (verdict == BossWaitVerdict.Wait)
                {
                    if (counter is not null && frame is not null && counter.CanStart(frame))
                    {
                        // 反击不产生 Boss 击杀证据。交接后只用下一张大世界新帧判定是否开战。
                        var action = await counter.RunAsync(frame, token);
                        token.ThrowIfCancellationRequested();
                        if (action == CounterResult.BossVisible) seen = true;
                        else if (counter.Engaged && action == CounterResult.Resume)
                        {
                            // The last attack may have displaced the player even at the refresh boundary.
                            fight.Log("等待期间反击结束，重新开图确认战位，沿用原刷新时间");
                            var position = await BossCentreReturn.RunAsync(fight, recognizer, target,
                                CentreRadius, CentreStepLimitMs, token, counter);
                            seen = position == CentreResult.BossVisible;
                            if (position == CentreResult.Hold)
                                journal.Current?.Issue("反击后回中心未确认");
                        }
                        continue;
                    }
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
                    if (SingleBattle) return new PointResult(total, "已确认击杀 1 次，单场挑战结束");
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
                    counter = BossMobCounter.Create(CounterMobs, progress, fight, recognizer.HasTravelHud,
                        combat ?? CombatTemplates.Default);
                    var centre = await BossCentreReturn.RunAsync(fight, recognizer, target, CentreRadius, CentreStepLimitMs, token, counter);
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
                if (SingleBattle)
                    return new PointResult(0, outcome == FightOutcome.Defeated ? "战败，未重复挑战" : "战斗超时，未重复挑战", Incomplete:true);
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
        var takeOff = backToCentre ? 0.1 : point?.TakeOff ?? 6;
        var route = (point?.RouteToBoss ?? [(target.X, target.Y)])
            .Select(step => map.Position(step.X, step.Y)).ToList();
        fight.Log("走位方式：飞行坐骑");
        fight.Log($"起飞爬升：{takeOff:0.#} 秒");
        var mover = new BossFlyMover(fight, recognizer, takeOff, ocr)
        {
            ReportIssue = message => journal.Current?.Issue(message),
            ArrivalGate = arrivalGate,
            ExtendedProbeMs = this.ExtendedProbeMs
        };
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
        var lastTrusted = initial.SystemTimestamp;
        var lostGauge = false;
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
                    if (SingleBattle) throw new BossConfirmationBlocked("单场战斗中断，无法确认原目标，已停止。");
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
                    if (SingleBattle) throw new BossConfirmationBlocked("单场战斗视口变化，无法确认原目标，已停止。");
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
                if (!gauge) rotation.SuspendStrategy();
                if (!gauge && !recognizer.HasTravelHud(frame))
                {
                    evidence.Interrupt();
                    if (await DismissRewardAsync(fight,frame,ct))
                        journal.Current?.Issue("战斗中关闭获得奖励弹窗");
                    continue;
                }
                if (SingleBattle)
                {
                    // 失去连续观测后不能把新血槽视为上一场，也不能把缺帧当成击杀。
                    if (frame.SystemTimestamp - lastTrusted > TimeSpan.FromSeconds(2) || (gauge && lostGauge))
                        throw new BossConfirmationBlocked("单场战斗未确认击杀，无法确认仍为原目标，已停止。");
                    lastTrusted = frame.SystemTimestamp;
                    if (!gauge && rotation.AttackIssued) lostGauge = true;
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
