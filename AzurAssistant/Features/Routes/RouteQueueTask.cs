using AzurAssistant.Contracts;

namespace AzurAssistant.Features.Routes;

internal sealed class RouteQueueTask(IReadOnlyList<IGameTask> routes, int rounds, RouteTraceRecording? trace = null) : IGameTask
{
    public string Id => "route-queue";
    public string Name => "路线队列";
    public async Task<TaskResult> ExecuteAsync(TaskContext context, CancellationToken token)
    {
        for (var round = 1; round <= rounds; round++)
            for (var index = 0; index < routes.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                await context.Execution.WaitAsync(token);
                var route = routes[index];
                trace?.BeginRoute(index + 1, round);
                context.Log($"第 {round}/{rounds} 轮 · {route.Name}");
                var result = await route.ExecuteAsync(context, token);
                if (!result.Success) return result;
            }
        return new(true, $"已完成 {rounds} 轮路线。");
    }
}
