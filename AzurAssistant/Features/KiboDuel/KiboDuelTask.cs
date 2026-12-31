using AzurAssistant.Contracts;

namespace AzurAssistant.Features.KiboDuel;

/// <summary>实用工具页的奇波对决任务入口，是对 <see cref="IKiboDuelService"/> 的薄封装。</summary>
public sealed class KiboDuelTask(IKiboDuelService service, KiboDuelRequest request) : IGameTask
{
    public string Id => "kibo-duel";
    public string Name => "自动奇波对决";

    public async Task<TaskResult> ExecuteAsync(TaskContext context, CancellationToken token)
    {
        var outcome = await service.RunAsync(context, request, token).ConfigureAwait(false);
        return new TaskResult(outcome.Success, outcome.Message)
        {
            Stopped = outcome.Kind == DuelOutcomeKind.Stopped
        };
    }
}
