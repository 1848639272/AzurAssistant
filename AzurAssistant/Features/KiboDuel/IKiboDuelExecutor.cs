using AzurAssistant.Contracts;

namespace AzurAssistant.Features.KiboDuel;

/// <summary>游玩释放层接口：把高层策略决策翻译为可靠的键鼠操作并返回执行回执。</summary>
public interface IKiboDuelExecutor
{
    Task<ActionReceipt> EnterFromWorldAsync(FrameSnapshot frame, TaskContext context, CancellationToken token);
    Task<ActionReceipt> ExecuteLineupAsync(FrameSnapshot frame, LineupDecision decision, DuelState state, TaskContext context, CancellationToken token);
    Task<ActionReceipt> ExecuteStarterAsync(FrameSnapshot frame, StarterDecision decision, DuelState state, TaskContext context, CancellationToken token);
    Task<ActionReceipt> ExecuteBattleAsync(FrameSnapshot frame, BattleDecision decision, DuelState state, TaskContext context, CancellationToken token);
    Task<ActionReceipt> ExecutePostMatchAsync(FrameSnapshot frame, PostMatchDecision decision, DuelState state, TaskContext context, CancellationToken token);
}
