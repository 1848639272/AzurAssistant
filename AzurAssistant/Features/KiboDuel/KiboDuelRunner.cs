using AzurAssistant.Contracts;

namespace AzurAssistant.Features.KiboDuel;

/// <summary>可选诊断记录钩子，解耦核心编排与文件落盘。</summary>
public interface IKiboDuelDiagnostics
{
    void Record(FrameSnapshot frame, RawDuelObservation raw, DuelState state, string decisionSummary, ActionReceipt? receipt = null);
    void Flush();
}

/// <summary>
/// 奇波对决主控编排器：
/// 画面识别层 → 信息汇总层 → 策略决策层 → 游玩释放层 → 回执反馈。
/// 支持从大厅、编辑、首发、战斗、结算任意页面无缝接管，也支持 Dry-Run 仅观察模式。
/// </summary>
public sealed class KiboDuelRunner(
    IKiboDuelRecognizer recognizer,
    IKiboDuelExecutor executor,
    KiboDuelStrategySet strategies,
    KiboDuelTiming timing,
    IKiboDuelDiagnostics? diagnostics = null) : IKiboDuelService
{
    public async Task<KiboDuelOutcome> RunAsync(TaskContext context, KiboDuelRequest request, CancellationToken token)
    {
        var tracker = new DuelStateTracker(timing);
        // 即使调用方误传实操执行器，仅观察请求也不能触发输入。
        var actions = request.ObserveOnly ? new DryRunKiboDuelExecutor() : executor;
        if (request.ObserveOnly) request = request with { ExitToWorldWhenDone = false };
        var startedAt = context.Execution.Elapsed;
        var totalBudget = request.MaxTotalDuration ?? TimeSpan.FromMinutes(Math.Clamp(request.MaxAttempts, 1, 99) * 8 + 10);
        var afterTimestamp = TimeSpan.Zero;
        var exitRequested = false;
        var lastPage = DuelPage.Unknown;
        var pageSince = startedAt;
        var lastFrameAt = startedAt;
        var lastInputAt = startedAt;
        FrameSnapshot? selectedHand = null;
        var deployWindow = timing.DeployConfirmTimeout + timing.ClickSettle;
        TimeSpan? matchSince = null;
        string? pending = null;
        var pendingSince = startedAt;
        string? opponentName = null;
        DuelState? lastState = null;
        var firstBatch = strategies.Lineup is SequentialBoxLineupStrategy && !request.ObserveOnly ? 2 : int.MaxValue;
        var candidateLimit = firstBatch;

        context.Log($"奇波对决启动：目标={request.GoalKind}(上限 {request.MaxAttempts})，编队={request.LineupMode}，完成后退出={(request.ExitToWorldWhenDone ? "是" : "否")}{(request.ObserveOnly ? " [仅观察模式]" : "")}");

        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                await context.Execution.WaitAsync(token).ConfigureAwait(false);

                if (context.Execution.Elapsed - startedAt > totalBudget)
                {
                    return BuildOutcome(DuelOutcomeKind.Timeout, tracker, false, opponentName, lastPage, "奇波对决超过总时长预算");
                }

                var now = context.Execution.Elapsed;
                if (selectedHand is not null && now - lastInputAt > deployWindow)
                    return BuildOutcome(DuelOutcomeKind.Timeout, tracker, false, opponentName, lastPage, "选牌后未确认可投放区域，已停止以免重复选牌");
                if (now - lastFrameAt > timing.LoadingTimeout)
                    return BuildOutcome(DuelOutcomeKind.Timeout, tracker, false, opponentName, lastPage, "持续未收到新的对决画面，已停止");
                if ((pending is not null || exitRequested) && now - pendingSince > timing.LoadingTimeout)
                    return BuildOutcome(DuelOutcomeKind.Timeout, tracker, false, opponentName, lastPage, "未能确认对决页面切换，已停止");
                if (matchSince is { } start && now - start > timing.MaxMatchDuration)
                    return BuildOutcome(DuelOutcomeKind.Timeout, tracker, false, opponentName, lastPage, "单场对决超时，已停止");
                FrameSnapshot frame;
                try
                {
                    frame = await context.Frames.ReadAfterAsync(afterTimestamp, token).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    await context.Execution.DelayAsync(timing.PollInterval, token).ConfigureAwait(false);
                    continue;
                }
                if (frame.SystemTimestamp <= afterTimestamp || !context.Execution.IsObservationCurrent(frame))
                {
                    await context.Execution.DelayAsync(timing.PollInterval, token).ConfigureAwait(false);
                    continue;
                }
                lastFrameAt = context.Execution.Elapsed;
                afterTimestamp = frame.SystemTimestamp;

                RawDuelObservation raw;
                try
                {
                    raw = await recognizer.ObserveAsync(frame, token, candidateLimit).ConfigureAwait(false);
                    if (raw.Page != DuelPage.LineupEditor) candidateLimit = firstBatch;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) when (ex is InvalidOperationException)
                {
                    return BuildOutcome(DuelOutcomeKind.Failed, tracker, false, opponentName, lastPage, ex.Message);
                }

                token.ThrowIfCancellationRequested();
                if (!context.Execution.IsObservationCurrent(frame)) continue;
                if (selectedHand is not null)
                {
                    if (raw.Page is DuelPage.Result or DuelPage.ResultLevelUp or DuelPage.BattleReplace)
                        selectedHand = null;
                    else
                    {
                        if (!selectedHand.SameViewport(frame) || !context.Execution.IsObservationCurrent(selectedHand))
                            return BuildOutcome(DuelOutcomeKind.Interrupted, tracker, false, opponentName, lastPage, "选牌后窗口或观察状态改变，已停止投放");
                        if (frame.SystemTimestamp - selectedHand.SystemTimestamp > deployWindow
                            || context.Execution.Elapsed - lastInputAt > deployWindow)
                            return BuildOutcome(DuelOutcomeKind.Timeout, tracker, false, opponentName, lastPage, "选牌后未确认可投放区域，已停止以免重复选牌");

                        if (KiboDuelRecognizer.HasDeploymentField(frame, raw))
                            raw = raw with { Page = DuelPage.BattlePlacing, Diagnostic = raw.Diagnostic + ", blue-field" };
                        if (raw.Page != DuelPage.BattlePlacing || raw.Battle is null)
                        {
                            // 等待期间不把普通战斗帧当成新一轮选牌机会。
                            if (lastState is not null) diagnostics?.Record(frame, raw, lastState, "waiting-deployment-field");
                            await context.Execution.DelayAsync(timing.PollInterval, token).ConfigureAwait(false);
                            continue;
                        }
                    }
                }
                var state = tracker.Update(raw);
                lastState = state;
                opponentName = state.OpponentName ?? opponentName;

                if (state.Page != lastPage)
                {
                    context.Log($"页面切换：{lastPage} → {state.Page}（胜{state.Victories}/负{state.Defeats}/场{state.MatchesPlayed}）");
                    if (state.Page == DuelPage.Result && state.Result is { } res)
                        context.Log($"结算判定：{(res.IsVictory switch { true => "胜利", false => "失败", null => "待确认" })}（标题={res.TitleText ?? "无"}）");
                    lastPage = state.Page;
                    pageSince = context.Execution.Elapsed;
                }

                // 如果已点击退出挑战，等待回到大世界确认。
                if (exitRequested)
                {
                    if (state.Page == DuelPage.World && raw.Page == DuelPage.World)
                    {
                        diagnostics?.Record(frame, raw, state, "returned-to-world");
                        var kind = state.Victories > 0 ? DuelOutcomeKind.Victory : DuelOutcomeKind.Defeat;
                        return BuildOutcome(kind, tracker, true, opponentName, state.Page,
                            $"奇波对决结束并已返回大世界（共 {state.MatchesPlayed} 场，胜 {state.Victories}，负 {state.Defeats}）");
                    }
                    diagnostics?.Record(frame, raw, state, "waiting-world-return");
                    await context.Execution.DelayAsync(timing.PollInterval, token).ConfigureAwait(false);
                    continue;
                }

                if (pending is not null)
                {
                    // 不根据残留结算、读取中或未知画面重复点击再次挑战、保存或开始。
                    var advanced = pending switch
                    {
                        "save-lineup" => raw.Page == DuelPage.Lobby,
                        "select-starter" => raw.Page is DuelPage.Battle or DuelPage.BattlePlacing or DuelPage.BattleReplace or DuelPage.Result or DuelPage.ResultLevelUp,
                        _ => raw.Page is DuelPage.StarterSelect or DuelPage.Battle or DuelPage.BattlePlacing or DuelPage.BattleReplace
                    };
                    if (!advanced)
                    {
                        diagnostics?.Record(frame, raw, state, $"waiting-{pending}");
                        await context.Execution.DelayAsync(timing.PollInterval, token).ConfigureAwait(false);
                        continue;
                    }
                    pending = null;
                }
                if (state.Page is DuelPage.Battle or DuelPage.BattlePlacing or DuelPage.BattleAbandon or DuelPage.BattleReplace)
                    matchSince ??= now;
                else if (state.Page == DuelPage.Result)
                    matchSince = null;
                var pageAge = context.Execution.Elapsed - pageSince;
                var idle = context.Execution.Elapsed - lastInputAt;
                if ((state.Page == DuelPage.Loading && pageAge > timing.LoadingTimeout)
                    || (!request.ObserveOnly && state.Page is DuelPage.Unknown or DuelPage.World or DuelPage.Result or DuelPage.ResultLevelUp
                        or DuelPage.StarterSelect or DuelPage.Lobby && pageAge > timing.PageTransitionTimeout)
                    || (!request.ObserveOnly && state.Page == DuelPage.LineupEditor && pageAge > timing.LoadingTimeout)
                    || (!request.ObserveOnly && matchSince is null && idle > timing.LoadingTimeout && pageAge > timing.PageTransitionTimeout))
                    return BuildOutcome(DuelOutcomeKind.Timeout, tracker, false, opponentName, state.Page,
                        $"未能确认对决进度（{state.Page}），请检查单人对决界面");
                string decisionSummary = "wait";
                ActionReceipt? receipt = null;

                try
                {
                    if (state.RawPage != state.Page)
                    {
                        decisionSummary = $"page-mismatch-wait:{state.Page}->{state.RawPage}";
                    }
                    else
                    switch (state.Page)
                    {
                        case DuelPage.World:
                            decisionSummary = "world-idle";
                            break;

                        case DuelPage.Lobby:
                        case DuelPage.LineupEditor:
                        {
                            if (pageAge < timing.PollInterval || (state.Page == DuelPage.Lobby && raw.Lobby is null)
                                || (state.Page == DuelPage.LineupEditor && raw.Editor is null))
                            {
                                decisionSummary = "lineup-confirming";
                                break;
                            }
                            if (!request.AllowLineupEdits && !request.ObserveOnly
                                && (state.Page == DuelPage.LineupEditor || state.Lobby is { ReadyToStart: false }))
                                return BuildOutcome(DuelOutcomeKind.Failed, tracker, false, opponentName, state.Page,
                                    "当前阵容未就绪，请先手动配置或允许调整并保存阵容");
                            var decision = strategies.Lineup.Decide(state, request);
                            // 只读前几张时，顺序策略已找到的首选卡有效。翻页、移除或判空前必须读完。
                            // 每轮从新帧重读右侧和候选，不跨帧沿用卡片、焦点或预算。
                            if (raw.Editor is { HasUnreadCandidates: true } && !state.InActionCooldown
                                && decision.Kind is not (LineupActionKind.AddLeftCard or LineupActionKind.SelectRightSlot))
                            {
                                candidateLimit = candidateLimit >= 16 ? int.MaxValue : candidateLimit * 2;
                                decisionSummary = "lineup:read-more";
                                break;
                            }
                            decisionSummary = $"lineup:{decision.Kind} ({decision.Reason})";
                            if (decision.Kind != LineupActionKind.Wait
                                && (request.AllowLineupEdits || request.ObserveOnly || decision.Kind == LineupActionKind.StartDirectly))
                            {
                                context.Log(decision.Reason);
                                receipt = await actions.ExecuteLineupAsync(frame, decision, state, context, token).ConfigureAwait(false);
                                candidateLimit = firstBatch;
                                tracker.RecordAction(receipt);
                            }
                            break;
                        }

                        case DuelPage.StarterSelect:
                        {
                            if (raw.Starter is null) break;
                            var decision = strategies.Starter.Decide(state, request);
                            decisionSummary = $"starter:{decision.Kind} ({decision.Reason})";
                            if (decision.Kind != StarterActionKind.Wait)
                            {
                                context.Log(decision.Reason);
                                receipt = await actions.ExecuteStarterAsync(frame, decision, state, context, token).ConfigureAwait(false);
                                tracker.RecordAction(receipt);
                            }
                            break;
                        }

                        case DuelPage.Battle:
                        case DuelPage.BattlePlacing:
                        case DuelPage.BattleReplace:
                        case DuelPage.BattleAbandon:
                        {
                            var decision = strategies.Battle.Decide(state, request);
                            decisionSummary = $"battle:{decision.Kind} ({decision.Reason})";
                            if (decision.Kind != BattleActionKind.Wait)
                            {
                                context.Log(decision.Reason);
                                receipt = await actions.ExecuteBattleAsync(frame, decision, state, context, token).ConfigureAwait(false);
                                tracker.RecordAction(receipt);
                            }
                            break;
                        }

                        case DuelPage.Result:
                        case DuelPage.ResultLevelUp:
                        {
                            if (state.Page == DuelPage.Result && raw.Result is null) break;
                            var decision = strategies.PostMatch.Decide(state, request);
                            decisionSummary = $"result:{decision.Kind} ({decision.Reason})";
                            if (decision.Kind == PostMatchActionKind.StopHere)
                            {
                                diagnostics?.Record(frame, raw, state, decisionSummary);
                                var kind = state.Victories > 0 ? DuelOutcomeKind.Victory : DuelOutcomeKind.Defeat;
                                return BuildOutcome(kind, tracker, false, opponentName, state.Page,
                                    $"奇波对决结束（共 {state.MatchesPlayed} 场，胜 {state.Victories}，负 {state.Defeats}）");
                            }
                            if (decision.Kind != PostMatchActionKind.Wait)
                            {
                                context.Log(decision.Reason);
                                receipt = await actions.ExecutePostMatchAsync(frame, decision, state, context, token).ConfigureAwait(false);
                                tracker.RecordAction(receipt);
                                if (decision.Kind == PostMatchActionKind.ExitToWorld && receipt.Succeeded && !request.ObserveOnly)
                                    exitRequested = true;
                            }
                            break;
                        }

                        default:
                            decisionSummary = state.Page == DuelPage.Loading ? "loading" : "unknown";
                            break;
                    }
                }
                catch (ObservationInvalidatedException ex)
                {
                    context.Log($"观察失效，重新取帧：{ex.Message}");
                    decisionSummary = "observation-invalidated";
                    await context.Execution.DelayAsync(timing.EffectiveFocusLostBackoff, token).ConfigureAwait(false);
                }
                catch (InputUnavailableException ex)
                {
                    context.Log($"输入暂不可用，等待恢复：{ex.Message}");
                    decisionSummary = "input-unavailable";
                    await context.Execution.DelayAsync(timing.EffectiveFocusLostBackoff, token).ConfigureAwait(false);
                }

                if (receipt is { Succeeded: true })
                {
                    lastInputAt = context.Execution.Elapsed;
                    if (receipt.ActionTag == "deploy-start" && !request.ObserveOnly) selectedHand = frame;
                    else if (receipt.ActionTag == "click-deploy") selectedHand = null;
                    if (receipt.Timestamp > afterTimestamp) afterTimestamp = receipt.Timestamp;
                    if (!request.ObserveOnly && receipt.ActionTag is "rematch" or "start-duel" or "save-lineup" or "select-starter" or "exit-duel")
                    {
                        pending = receipt.ActionTag;
                        pendingSince = lastInputAt;
                    }
                }
                diagnostics?.Record(frame, raw, state, decisionSummary, receipt);
                await context.Execution.DelayAsync(timing.PollInterval, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            return BuildOutcome(DuelOutcomeKind.Stopped, tracker, false, opponentName, lastPage,
                $"已停止奇波对决（共 {lastState?.MatchesPlayed ?? tracker.MatchesPlayed} 场，胜 {tracker.Victories}，负 {tracker.Defeats}）");
        }
        finally
        {
            diagnostics?.Flush();
        }
    }

    private static KiboDuelOutcome BuildOutcome(
        DuelOutcomeKind kind, DuelStateTracker tracker, bool returnedToWorld, string? opponentName, DuelPage finalPage, string message) =>
        new(kind, tracker.MatchesPlayed, tracker.Victories, tracker.Defeats, returnedToWorld, opponentName, finalPage, message);
}
