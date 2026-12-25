namespace AzurAssistant.Features.HomeCenter;

/// <summary>本次运行各桩的读数统计。卡片可能重排，相同位置或相同蛋名都不能作为跨轮身份。</summary>
internal sealed class HatchRunState
{
    public int MismatchSkipped { get; private set; }
    public int ScriptHatched { get; private set; }

    public void RecordMismatchSkip() => MismatchSkipped++;
    public void RecordHatch() => ScriptHatched++;
}
