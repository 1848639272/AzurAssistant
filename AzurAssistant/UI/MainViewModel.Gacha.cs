using AzurAssistant.Features.Gacha;

namespace AzurAssistant.UI;

public sealed partial class MainViewModel
{
    internal void WriteGachaLog(string message) => log?.Write(message);

    internal async Task<GachaOcrOutcome> CollectGachaAsync(GachaStore store, GachaMappings mappings,
        IProgress<string>? progress, CancellationToken token)
    {
        var task = new GachaOcrTask(store, mappings, progress, token);
        var completion = automation?.StartGacha(task)
            ?? throw new InvalidOperationException(automation?.LastStartError ?? "抽卡采集任务调度尚未就绪。");
        Refresh();
        try
        {
            var result = await completion;
            if (result.Stopped || token.IsCancellationRequested) throw new OperationCanceledException(token);
            if (!result.Success || task.Outcome is null) throw new InvalidOperationException(result.Message);
            return task.Outcome;
        }
        finally { Refresh(); }
    }
}
