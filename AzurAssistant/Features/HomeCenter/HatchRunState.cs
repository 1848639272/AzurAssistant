namespace AzurAssistant.Features.HomeCenter;

/// <summary>本次运行各桩的读数统计与跨桩起始扫描位置估算。</summary>
internal sealed class HatchRunState
{
    public int MismatchSkipped { get; private set; }
    public int ScriptHatched { get; private set; }

    /// <summary>
    /// 跨桩估算的已处理前缀数（脚本已确认入队 + 正常扫描确认不符的蛋）。
    /// 仅作为新桩首轮的优先搜索起点；起点后无可用蛋时会回绕补扫前缀。
    /// </summary>
    public int EstimatedSkipOffset { get; private set; }

    public void RecordMismatchSkip(bool countTowardsOffset = true)
    {
        MismatchSkipped++;
        if (countTowardsOffset) EstimatedSkipOffset++;
    }

    public void RecordHatch(bool countTowardsOffset = true)
    {
        ScriptHatched++;
        if (countTowardsOffset) EstimatedSkipOffset++;
    }

    /// <summary>回绕前段后发现可孵蛋时重置估算偏移，避免后续桩继续越过可用蛋。</summary>
    public void ResetEstimatedOffset() => EstimatedSkipOffset = 0;
}
