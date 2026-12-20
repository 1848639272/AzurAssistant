using System;

namespace AzurAssistant.Features.HomeCenter;

/// <summary>
/// W989：本次日常运行内的孵化选蛋起点记忆（只活在 HatcheryWorkflow 实例里，一轮日常 new 一次自动清零；
/// 同一轮跨桩共享 S；不落盘、不跨重启）。
/// 起点公式：起点 = k + S + B
/// - k：当前桩在孵数（当帧 slot-occupied 读数；每轮重读，与当帧最小候选索引对照，不一致以最小候选索引为准并告警）。
/// - S：全局已跳过数，所有桩共用；只统计词条/特殊蛋不符（每张蛋只计一次）；busy、详情失败、开始孵化失败不计。
/// - B：当前桩本轮扫描中、起点之前的别桩在孵蛋（busy）数；每桩每轮从 0 重置，不跨桩、不跨轮结转。
/// </summary>
internal sealed class HatchRunState
{
    public int GlobalSkipped { get; private set; }
    public int? CurrentPileNumber { get; private set; }
    public int CurrentPileIncubating { get; private set; }
    public int CurrentPileBusy { get; private set; }

    /// <summary>当前轮起点公式值 k + S + B。</summary>
    public int StartFormula => Math.Max(0, CurrentPileIncubating) + Math.Max(0, GlobalSkipped) + Math.Max(0, CurrentPileBusy);

    /// <summary>进入一个桩：读取当帧槽位占用数作为基线。</summary>
    public void BeginPile(int? pileNumber, int occupiedBaseline)
    {
        CurrentPileNumber = pileNumber;
        CurrentPileIncubating = Math.Max(0, occupiedBaseline);
        CurrentPileBusy = 0;
    }

    /// <summary>离开当前桩：不保留跨桩在孵登记（W989 已删除「其他脚本桩在孵数之和」）。</summary>
    public void EndPile()
    {
        CurrentPileNumber = null;
        CurrentPileIncubating = 0;
        CurrentPileBusy = 0;
    }

    /// <summary>每轮按当帧重读当前桩在孵数 k。</summary>
    public void UpdateIncubating(int occupied) => CurrentPileIncubating = Math.Max(0, occupied);

    /// <summary>每轮重置 B。</summary>
    public void ResetRoundBusy() => CurrentPileBusy = 0;

    /// <summary>遇到别桩在孵蛋（点选后按钮为取消孵化）：B+1。</summary>
    public void RecordBusy() => CurrentPileBusy++;

    /// <summary>词条/特殊蛋不符合条件：全局已跳过数 S+1（所有桩共用）。</summary>
    public void RecordSkip() => GlobalSkipped++;

    /// <summary>开始孵化成功：当前桩在孵数 k+1（下一轮仍以当帧槽位为准）。</summary>
    public void RecordHatch() => CurrentPileIncubating++;
}
