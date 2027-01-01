using AzurAssistant.Contracts;

namespace AzurAssistant.Features.Gacha;

internal sealed class GachaOcrTask(GachaStore store, GachaMappings mappings, IProgress<string>? progress,
    CancellationToken collectionToken) : IGameTask
{
    public string Id => "gacha-ocr";
    public string Name => "抽卡 OCR 采集";
    internal GachaOcrOutcome? Outcome { get; private set; }

    public async Task<TaskResult> ExecuteAsync(TaskContext context, CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, collectionToken);
        try
        {
            Outcome = await GachaOcrCollector.CollectAsync(store, mappings, context, progress, linked.Token);
            return new(true, $"抽卡采集完成：UID {Outcome.Uid}，新增 {Outcome.Added} 条");
        }
        catch (OperationCanceledException) when (collectionToken.IsCancellationRequested)
        {
            context.RequestStop("已停止抽卡 OCR 采集");
            throw;
        }
    }
}
