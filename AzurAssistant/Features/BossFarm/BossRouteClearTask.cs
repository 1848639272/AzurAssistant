using System.IO;
using AzurAssistant.Contracts;

namespace AzurAssistant.Features.BossFarm;

/// <summary>清空某只 Boss 的中转点（录歪了想重来时用）。</summary>
public sealed class BossRouteClearTask(string pointId) : IGameTask
{
    public string Id => "boss-route-clear";
    public string Name => "清空中转点";

    public Task<TaskResult> ExecuteAsync(TaskContext context, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            BossFarmPoints.ClearWaypoints(pointId);
            var point = BossFarmPoints.Load().FirstOrDefault(p => string.Equals(p.Id, pointId, StringComparison.OrdinalIgnoreCase));
            var text = $"「{point?.Name ?? pointId}」的中转点已清空，接下来只走直线。";
            context.Log(text);
            return Task.FromResult(new TaskResult(true, text));
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return Task.FromResult(new TaskResult(false, "清空中转点失败：" + ex.Message));
        }
    }
}
