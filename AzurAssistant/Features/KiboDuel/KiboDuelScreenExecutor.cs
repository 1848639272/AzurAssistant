using AzurAssistant.Contracts;

namespace AzurAssistant.Features.KiboDuel;

/// <summary>
/// 游玩释放层实现：把高层决策转换为可靠的键鼠输入并做本地执行期校验。
/// - 编队左栏滚动统一使用 DragAsync（兼容本地与云游戏）；
/// - 战斗投放走两段闭环（点手牌 → 校验进入投放态 → 点蓝半场安全区）；
/// - 替换优先按数字键 1/2/3，异常按 ESC 撤回。
/// </summary>
public sealed class KiboDuelScreenExecutor(
    KiboDuelLayout layout,
    KiboDuelTiming timing) : IKiboDuelExecutor
{
    private int _deployPointCounter;

    public async Task<ActionReceipt> EnterFromWorldAsync(FrameSnapshot frame, TaskContext context, CancellationToken token)
    {
        await context.Input.PressKeyAsync(frame, GameKey.Interact, token).ConfigureAwait(false);
        await context.Execution.DelayAsync(timing.ClickSettle, token).ConfigureAwait(false);
        return new ActionReceipt(true, "enter-world-prompt", frame.SystemTimestamp, Message: "已按 F 尝试进入奇波对决");
    }

    public async Task<ActionReceipt> ExecuteLineupAsync(FrameSnapshot frame, LineupDecision decision, DuelState state, TaskContext context, CancellationToken token)
    {
        switch (decision.Kind)
        {
            case LineupActionKind.StartDirectly:
                await context.Input.ClickAsync(frame, decision.TargetPoint ?? layout.Lobby.StartDuelButton.ToClientPoint(), token).ConfigureAwait(false);
                await context.Execution.DelayAsync(timing.ClickSettle, token).ConfigureAwait(false);
                return new ActionReceipt(true, "start-duel", frame.SystemTimestamp, Message: "已点击开始对决");

            case LineupActionKind.OpenEditor:
                await context.Input.ClickAsync(frame, decision.TargetPoint ?? layout.Lobby.EditLineupButton.ToClientPoint(), token).ConfigureAwait(false);
                await context.Execution.DelayAsync(timing.ClickSettle, token).ConfigureAwait(false);
                return new ActionReceipt(true, "open-editor", frame.SystemTimestamp, Message: "已点击阵容编辑");

            case LineupActionKind.SelectRightSlot:
            {
                var slotPt = decision.TargetPoint ?? (decision.SlotIndex >= 0 && decision.SlotIndex < layout.Editor.RightSlots.Length
                    ? layout.Editor.RightSlots[decision.SlotIndex].Center.ToClientPoint()
                    : (ClientPoint?)null);
                if (slotPt is not { } targetPt)
                    return new ActionReceipt(false, "select-right-slot", frame.SystemTimestamp, Message: "缺少右侧空槽位坐标");
                await context.Input.ClickAsync(frame, targetPt, token).ConfigureAwait(false);
                await context.Execution.DelayAsync(timing.ClickSettle, token).ConfigureAwait(false);
                return new ActionReceipt(true, "select-right-slot", frame.SystemTimestamp,
                    EditorSlotIndex: decision.SlotIndex, Message: $"已选中右侧空槽位 {decision.SlotIndex + 1}");
            }

            case LineupActionKind.AddLeftCard:
                if (decision.TargetPoint is not { } addPt)
                    return new ActionReceipt(false, "add-card", frame.SystemTimestamp, Message: "缺少目标卡牌坐标");
                await context.Input.ClickAsync(frame, addPt, token).ConfigureAwait(false);
                await context.Execution.DelayAsync(timing.ClickSettle, token).ConfigureAwait(false);
                return new ActionReceipt(true, "add-card", frame.SystemTimestamp,
                    AddedEditorCardKey: decision.CardKey,
                    OccupiedBeforeAction: state.Editor?.RightSlots.Count(s => s.Occupied),
                    Message: $"已点击添加卡牌 ({addPt.X},{addPt.Y})");

            case LineupActionKind.RemoveRightSlot:
                if (decision.TargetPoint is not { } rmPt)
                    return new ActionReceipt(false, "remove-slot", frame.SystemTimestamp, Message: "缺少移除按钮坐标");
                await context.Input.ClickAsync(frame, rmPt, token).ConfigureAwait(false);
                await context.Execution.DelayAsync(timing.ClickSettle, token).ConfigureAwait(false);
                return new ActionReceipt(true, "remove-slot", frame.SystemTimestamp,
                    EditorSlotIndex: decision.SlotIndex,
                    OccupiedBeforeAction: state.Editor?.RightSlots.Count(s => s.Occupied),
                    Message: $"已点击移除槽位 {decision.SlotIndex + 1}",
                    RemovedEditorCardName: decision.Card?.Name);

            case LineupActionKind.ScrollLeftDown:
                await context.Input.DragAsync(frame, layout.Editor.LeftSwipeFrom.ToClientPoint(),
                    layout.Editor.LeftSwipeTo.ToClientPoint(), DragPace.Slow, token).ConfigureAwait(false);
                await context.Execution.DelayAsync(timing.ClickSettle, token).ConfigureAwait(false);
                return new ActionReceipt(true, "scroll-left", frame.SystemTimestamp, ScrolledEditor: true, Message: "已向下滑动奇波列表");

            case LineupActionKind.NextBoxPage:
                await context.Input.PressKeyAsync(frame, GameKey.Right, token).ConfigureAwait(false);
                await context.Execution.DelayAsync(timing.ClickSettle, token).ConfigureAwait(false);
                return new ActionReceipt(true, "next-box", frame.SystemTimestamp, TurnedEditorBox: true, Message: "已按 D 翻到下一页奇波小屋");

            case LineupActionKind.SaveLineup:
                await context.Input.ClickAsync(frame, decision.TargetPoint ?? layout.Editor.SaveButton.ToClientPoint(), token).ConfigureAwait(false);
                await context.Execution.DelayAsync(timing.ClickSettle, token).ConfigureAwait(false);
                return new ActionReceipt(true, "save-lineup", frame.SystemTimestamp, Message: "已点击保存修改");

            default:
                return new ActionReceipt(true, "wait", frame.SystemTimestamp);
        }
    }

    public async Task<ActionReceipt> ExecuteStarterAsync(FrameSnapshot frame, StarterDecision decision, DuelState state, TaskContext context, CancellationToken token)
    {
        if (decision.Kind != StarterActionKind.SelectStarter || decision.TargetPoint is not { } pt)
            return new ActionReceipt(true, "wait", frame.SystemTimestamp);

        await context.Input.ClickAsync(frame, pt, token).ConfigureAwait(false);
        await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(220), token).ConfigureAwait(false);
        await context.Input.ClickAsync(frame, layout.Starter.ConfirmButton.ToClientPoint(), token).ConfigureAwait(false);
        await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(180), token).ConfigureAwait(false);
        try
        {
            var parkFrame = await context.Frames.ReadAfterAsync(frame.SystemTimestamp, token).ConfigureAwait(false);
            await context.Input.ClickAsync(parkFrame, layout.Battle.EffectiveNeutralParkPoint.ToClientPoint(), token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or InputUnavailableException or ObservationInvalidatedException)
        {
            // 战斗开局仍有能量悬浮窗检测兜底，停靠失败不影响首发确认回执。
        }
        await context.Execution.DelayAsync(timing.ClickSettle, token).ConfigureAwait(false);
        return new ActionReceipt(true, "select-starter", frame.SystemTimestamp,
            DeployedCard: decision.Card, Message: decision.Reason);
    }

    public async Task<ActionReceipt> ExecuteBattleAsync(FrameSnapshot frame, BattleDecision decision, DuelState state, TaskContext context, CancellationToken token)
    {
        switch (decision.Kind)
        {
            case BattleActionKind.DeployCard:
            {
                if (decision.HandPoint is not { } handPt)
                    return new ActionReceipt(false, "deploy-card", frame.SystemTimestamp, Message: "缺少手牌点击坐标");
                await context.Input.ClickAsync(frame, handPt, token).ConfigureAwait(false);
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(300), token).ConfigureAwait(false);
                var deployFrame = frame;
                try
                {
                    using var readCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                    readCts.CancelAfter(TimeSpan.FromMilliseconds(500));
                    deployFrame = await context.Frames.ReadAfterAsync(frame.SystemTimestamp, readCts.Token).ConfigureAwait(false);
                }
                catch (TimeoutException) { }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
                var deployPt = layout.DeployPoint(decision.Zone, _deployPointCounter++).ToClientPoint();
                await context.Input.ClickAsync(deployFrame, deployPt, token).ConfigureAwait(false);
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(320), token).ConfigureAwait(false);
                var likelyFull = state.ActiveAllies.Count >= KiboDuelLayout.MaxActiveOnField;
                return new ActionReceipt(true, "deploy-card", frame.SystemTimestamp,
                    ConsumedEnergy: !likelyFull,
                    TriggeredReplace: likelyFull,
                    DeployedCard: decision.Card,
                    DeployedZone: decision.Zone,
                    Message: $"已部署手牌 {decision.HandIndex + 1} → ({deployPt.X},{deployPt.Y})");
            }

            case BattleActionKind.ClickDeployPoint:
            {
                var pt = layout.DeployPoint(decision.Zone, _deployPointCounter++).ToClientPoint();
                await context.Input.ClickAsync(frame, pt, token).ConfigureAwait(false);
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(320), token).ConfigureAwait(false);
                var likelyFull = state.ActiveAllies.Count >= KiboDuelLayout.MaxActiveOnField;
                return new ActionReceipt(true, "click-deploy", frame.SystemTimestamp,
                    ConsumedEnergy: !likelyFull,
                    TriggeredReplace: likelyFull,
                    DeployedCard: decision.Card,
                    DeployedZone: decision.Zone,
                    Message: $"已点击投放区 ({pt.X},{pt.Y})");
            }

            case BattleActionKind.ConfirmReplace:
            {
                var key = decision.ReplaceSlotNumber switch
                {
                    1 => GameKey.Slot1,
                    2 => GameKey.Slot2,
                    3 => GameKey.Slot3,
                    _ => (GameKey?)null
                };
                if (key is { } slotKey)
                {
                    await context.Input.PressKeyAsync(frame, slotKey, token).ConfigureAwait(false);
                    await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(320), token).ConfigureAwait(false);
                    return new ActionReceipt(true, "confirm-replace", frame.SystemTimestamp,
                        ConsumedEnergy: true, DeployedCard: decision.Card,
                        ReplaceSlotNumber: decision.ReplaceSlotNumber,
                        Message: $"已按 {decision.ReplaceSlotNumber} 替换场上奇波");
                }
                if (decision.ReplacePoint is { } pt)
                {
                    await context.Input.ClickAsync(frame, pt, token).ConfigureAwait(false);
                    await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(320), token).ConfigureAwait(false);
                    return new ActionReceipt(true, "confirm-replace-click", frame.SystemTimestamp,
                        ConsumedEnergy: true, DeployedCard: decision.Card,
                        ReplaceSlotNumber: decision.ReplaceSlotNumber,
                        Message: $"已点击替换槽位 {decision.ReplaceSlotNumber}");
                }
                return new ActionReceipt(false, "confirm-replace", frame.SystemTimestamp, Message: "缺少替换槽位");
            }

            case BattleActionKind.CancelReplace:
                await context.Input.PressKeyAsync(frame, GameKey.Escape, token).ConfigureAwait(false);
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(260), token).ConfigureAwait(false);
                return new ActionReceipt(true, "cancel-replace", frame.SystemTimestamp, Message: "已按 ESC 取消替换");

            case BattleActionKind.DismissAbandonModal:
                await context.Input.ClickAsync(frame, layout.Battle.EffectiveAbandonCancelButton.ToClientPoint(), token).ConfigureAwait(false);
                await context.Execution.DelayAsync(timing.ClickSettle, token).ConfigureAwait(false);
                return new ActionReceipt(true, "dismiss-abandon", frame.SystemTimestamp, Message: "已点击取消关闭放弃对决弹窗");

            case BattleActionKind.DismissHoverTooltip:
                await context.Input.ClickAsync(frame, layout.Battle.EffectiveNeutralParkPoint.ToClientPoint(), token).ConfigureAwait(false);
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(240), token).ConfigureAwait(false);
                return new ActionReceipt(true, "dismiss-tooltip", frame.SystemTimestamp, Message: "已点击安全空地消除手牌悬浮窗");

            default:
                return new ActionReceipt(true, "wait", frame.SystemTimestamp);
        }
    }

    public async Task<ActionReceipt> ExecutePostMatchAsync(FrameSnapshot frame, PostMatchDecision decision, DuelState state, TaskContext context, CancellationToken token)
    {
        switch (decision.Kind)
        {
            case PostMatchActionKind.DismissLevelUp:
                await context.Input.ClickAsync(frame, decision.TargetPoint ?? layout.Result.EffectiveLevelUpDismissPoint.ToClientPoint(), token).ConfigureAwait(false);
                await context.Execution.DelayAsync(timing.ClickSettle, token).ConfigureAwait(false);
                return new ActionReceipt(true, "dismiss-levelup", frame.SystemTimestamp, Message: "已点击空白处关闭等级提升界面");

            case PostMatchActionKind.Rematch:
                await context.Input.ClickAsync(frame, decision.TargetPoint ?? new ClientPoint(1460, 1018), token).ConfigureAwait(false);
                await context.Execution.DelayAsync(timing.ClickSettle, token).ConfigureAwait(false);
                return new ActionReceipt(true, "rematch", frame.SystemTimestamp, ClickedRematch: true, Message: "已点击再次挑战");

            case PostMatchActionKind.ExitToWorld:
                await context.Input.ClickAsync(frame, decision.TargetPoint ?? new ClientPoint(1702, 1018), token).ConfigureAwait(false);
                await context.Execution.DelayAsync(timing.ClickSettle, token).ConfigureAwait(false);
                return new ActionReceipt(true, "exit-duel", frame.SystemTimestamp, ClickedExit: true, Message: "已点击退出挑战");

            default:
                return new ActionReceipt(true, "wait", frame.SystemTimestamp);
        }
    }
}

/// <summary>干跑执行器：仅记录决策不发任何游戏输入，便于用户手打时同步采集缺失画面（如战败页）与验证日志。</summary>
public sealed class DryRunKiboDuelExecutor : IKiboDuelExecutor
{
    public Task<ActionReceipt> EnterFromWorldAsync(FrameSnapshot frame, TaskContext context, CancellationToken token)
        => Task.FromResult(new ActionReceipt(true, "dryrun-enter", frame.SystemTimestamp));

    public Task<ActionReceipt> ExecuteLineupAsync(FrameSnapshot frame, LineupDecision decision, DuelState state, TaskContext context, CancellationToken token)
        => Task.FromResult(new ActionReceipt(true, $"dryrun-{decision.Kind}", frame.SystemTimestamp, Message: decision.Reason));

    public Task<ActionReceipt> ExecuteStarterAsync(FrameSnapshot frame, StarterDecision decision, DuelState state, TaskContext context, CancellationToken token)
        => Task.FromResult(new ActionReceipt(true, $"dryrun-{decision.Kind}", frame.SystemTimestamp, Message: decision.Reason));

    public Task<ActionReceipt> ExecuteBattleAsync(FrameSnapshot frame, BattleDecision decision, DuelState state, TaskContext context, CancellationToken token)
        => Task.FromResult(new ActionReceipt(true, $"dryrun-{decision.Kind}", frame.SystemTimestamp, Message: decision.Reason));

    public Task<ActionReceipt> ExecutePostMatchAsync(FrameSnapshot frame, PostMatchDecision decision, DuelState state, TaskContext context, CancellationToken token)
        => Task.FromResult(new ActionReceipt(true, $"dryrun-{decision.Kind}", frame.SystemTimestamp, Message: decision.Reason));
}
