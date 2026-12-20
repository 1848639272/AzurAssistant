using System;

namespace AzurAssistant.Features.HomeCenter;

/// <summary>
/// W990：本次日常运行内的孵化选蛋起点记忆（只活在 HatcheryWorkflow 实例里，一轮日常 new 一次自动清零；
/// 同一轮跨桩共享 S；不落盘、不跨重启）。
/// 起点公式：起点显示索引 = k + S + B（显示索引从 0 开始；本桩在孵蛋排最前 0..k-1 隐藏，候选从 k 起按真实位置顺序）。
/// - S（全局）= 不符跳过数 + 已并入 S 的脚本孵化数：
///   词条/特殊蛋不符当场 S+1；本桩脚本成功孵化数只在本桩结束后一次性并入 S；用户手动孵化的蛋不计入 S。
/// - k = 当前桩当帧在孵数（槽位占用数）；本桩脚本每次成功开始孵化 k+1（桩内先记在 k，不马上进 S）。
/// - B = 当前桩内、未被 S 计入的别桩在孵蛋数（用户手动/历史遗留的）；别桩脚本孵的蛋已并入 S，不再进 B。
///   B = max(0, 本桩已探到的不同 busy 蛋数 − 已并入 S 的脚本孵化数)；按桩跨轮保留，进新桩清零。
/// </summary>
internal sealed class HatchRunState
{
    /// <summary>不符跳过数（全局，立即 +1）。</summary>
    public int MismatchSkipped { get; private set; }

    /// <summary>已并入 S 的脚本孵化数（全局，各桩结束时一次性并入）。</summary>
    public int ScriptHatched { get; private set; }

    /// <summary>S = 不符跳过数 + 已并入 S 的脚本孵化数（跨桩全局）。</summary>
    public int GlobalSkipped => MismatchSkipped + ScriptHatched;

    public int? CurrentPileNumber { get; private set; }

    /// <summary>当前桩在孵数 k（每轮按当帧 slot-occupied 重读；桩内脚本成功孵化一次 +1）。</summary>
    public int CurrentPileIncubating { get; private set; }

    /// <summary>本桩已探到的不同 busy 蛋数（进新桩清零）。</summary>
    public int BusyProbed { get; private set; }

    /// <summary>本桩脚本成功孵化数（桩末一次性并入 ScriptHatched）。</summary>
    public int CurrentPileHatched { get; private set; }

    /// <summary>B = max(0, 本桩已探到的不同 busy 蛋数 − 已并入 S 的脚本孵化数)；按桩跨轮保留，进新桩清零。</summary>
    public int CurrentPileBusy => Math.Max(0, BusyProbed - ScriptHatched);

    /// <summary>当前起点公式值 k + S + B。</summary>
    public int StartFormula => Math.Max(0, CurrentPileIncubating) + GlobalSkipped + CurrentPileBusy;

    /// <summary>进入一个桩：读取当帧槽位占用数作为 k 基线；B 与不同 busy 蛋数清零。</summary>
    public void BeginPile(int? pileNumber, int occupiedBaseline)
    {
        CurrentPileNumber = pileNumber;
        CurrentPileIncubating = Math.Max(0, occupiedBaseline);
        BusyProbed = 0;
        CurrentPileHatched = 0;
    }

    /// <summary>离开当前桩：本桩脚本成功孵化数一次性并入 S（脚本孵化数），随后清空桩内状态。</summary>
    public void EndPile()
    {
        ScriptHatched += CurrentPileHatched;
        CurrentPileNumber = null;
        CurrentPileIncubating = 0;
        BusyProbed = 0;
        CurrentPileHatched = 0;
    }

    /// <summary>每轮按当帧重读当前桩在孵数 k。</summary>
    public void UpdateIncubating(int occupied) => CurrentPileIncubating = Math.Max(0, occupied);

    /// <summary>探到一张不同的 busy 蛋（别桩在孵）：不同 busy 蛋数 +1（B 由公式推导）。</summary>
    public void RecordBusy() => BusyProbed++;

    /// <summary>词条/特殊蛋不符合条件：不符跳过数 +1（S 当场 +1，所有桩共用）。</summary>
    public void RecordMismatchSkip() => MismatchSkipped++;

    /// <summary>本桩脚本成功开始孵化：k+1，本桩脚本孵化数 +1（桩末才并入 S）。</summary>
    public void RecordHatch()
    {
        CurrentPileIncubating++;
        CurrentPileHatched++;
    }
}
