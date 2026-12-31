using AzurAssistant.Contracts;

namespace AzurAssistant.Features.KiboDuel;

/// <summary>
/// 对外复用的奇波对决服务接口。后续自动寻路、连打任务只需调用 RunAsync 即可共享
/// 当前采集帧、输入租约、暂停/停止快捷键及分层日志，并获得结构化的胜负与退出状态。
/// </summary>
public interface IKiboDuelService
{
    Task<KiboDuelOutcome> RunAsync(TaskContext context, KiboDuelRequest request, CancellationToken token);
}
