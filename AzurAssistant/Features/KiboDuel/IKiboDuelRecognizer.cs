using AzurAssistant.Contracts;

namespace AzurAssistant.Features.KiboDuel;

/// <summary>画面识别层接口：输入单帧，输出原始观测，不持有状态、不发送输入。</summary>
public interface IKiboDuelRecognizer
{
    Task<RawDuelObservation> ObserveAsync(FrameSnapshot frame, CancellationToken token);

    // 顺序补阵可只读取前几张未选卡，未支持分批识别的实现仍返回完整观测。
    Task<RawDuelObservation> ObserveAsync(FrameSnapshot frame, CancellationToken token, int candidateLimit)
        => ObserveAsync(frame, token);
}
