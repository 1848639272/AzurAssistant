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
        var startedAt = context.Execution.Elapsed;
        var totalBudget = request.MaxTotalDuration ?? TimeSpan.FromMinutes(Math.Clamp(request.MaxAttempts, 1, 99) * 8 + 10);
        var afterTimestamp = TimeSpan.Zero;
        var exitRequested = false;
        var lastPage = DuelPage.Unknown;
        string? opponentName = null;
        DuelState? lastState = null;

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
                afterTimestamp = frame.SystemTimestamp;

                RawDuelObservation raw;
                try
                {
                    raw = await recognizer.ObserveAsync(frame, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) when (ex is InvalidOperationException)
                {
                    return BuildOutcome(DuelOutcomeKind.Failed, tracker, false, opponentName, lastPage, ex.Message);
                }

                var state = tracker.Update(raw);
                lastState = state;
                opponentName = state.OpponentName ?? opponentName;

                if (state.Page != lastPage)
                {
                    context.Log($"页面切换：{lastPage} → {state.Page}（胜{state.Victories}/负{state.Defeats}/场{state.MatchesPlayed}）");
                    if (state.Page == DuelPage.Result && state.Result is { } res)
                        context.Log($"结算判定：{(res.IsVictory == true ? "胜利" : "失败")}（标题={res.TitleText ?? "无"}）");
                    lastPage = state.Page;
                }

                // 如果已点击退出挑战，等待回到大世界确认。
                if (exitRequested)
                {
                    if (state.Page == DuelPage.World)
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

                string decisionSummary = "wait";
                ActionReceipt? receipt = null;

                try
                {
                    // Never send clicks based on a stale stable page while raw observation is transitioning/different.
                    if (state.RawPage != state.Page && state.Page is DuelPage.World or DuelPage.Lobby or DuelPage.LineupEditor
                        or DuelPage.StarterSelect or DuelPage.BattlePlacing or DuelPage.BattleReplace or DuelPage.BattleAbandon
                        or DuelPage.Result or DuelPage.ResultLevelUp)
                    {
                        decisionSummary = $"page-mismatch-wait:{state.Page}->{state.RawPage}";
                    }
                    else
                    switch (state.Page)
                    {
                        case DuelPage.World:
                            if (request.EnterFromWorldPrompt && state.HasWorldInteractPrompt && !request.ObserveOnly)
                            {
                                decisionSummary = "enter-from-world";
                                receipt = await executor.EnterFromWorldAsync(frame, context, token).ConfigureAwait(false);
                                tracker.RecordAction(receipt);
                            }
                            else
                            {
                                decisionSummary = "world-idle";
                            }
                            break;

                        case DuelPage.Lobby:
                        case DuelPage.LineupEditor:
                        {
                            var decision = strategies.Lineup.Decide(state, request);
                            decisionSummary = $"lineup:{decision.Kind} ({decision.Reason})";
                            if (decision.Kind != LineupActionKind.Wait)
                            {
                                context.Log(decision.Reason);
                                receipt = await executor.ExecuteLineupAsync(frame, decision, state, context, token).ConfigureAwait(false);
                                tracker.RecordAction(receipt);
                            }
                            break;
                        }

                        case DuelPage.StarterSelect:
                        {
                            var decision = strategies.Starter.Decide(state, request);
                            decisionSummary = $"starter:{decision.Kind} ({decision.Reason})";
                            if (decision.Kind != StarterActionKind.Wait)
                            {
                                context.Log(decision.Reason);
                                receipt = await executor.ExecuteStarterAsync(frame, decision, state, context, token).ConfigureAwait(false);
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
                                receipt = await executor.ExecuteBattleAsync(frame, decision, state, context, token).ConfigureAwait(false);
                                tracker.RecordAction(receipt);
                            }
                            break;
                        }

                        case DuelPage.Result:
                        case DuelPage.ResultLevelUp:
                        {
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
                                receipt = await executor.ExecutePostMatchAsync(frame, decision, state, context, token).ConfigureAwait(false);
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
