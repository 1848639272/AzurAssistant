using System;
using System.Collections.Generic;
using System.Linq;

namespace AzurAssistant.Features.HomeCenter;

/// <summary>
/// W988：本次日常运行内的孵化选蛋起始位置记忆（只活在 HatcheryWorkflow 实例里，一轮日常 new 一次自动清零；
/// 同一轮跨桩不清零；不落盘、不跨重启）。
/// 起始位置 = 当前桩在孵数 + 全局已跳过数 + 其他脚本孵过的桩的在孵数之和。
/// - 全局已跳过数：所有桩共用，只统计「词条/特殊蛋不符合条件」的跳过；busy 蛋卡、详情读取失败、开始孵化失败不计。
/// - 当前桩在孵数：进入桩时读取槽位占用数（slot-occupied）作为基线，脚本每成功开始孵化一次 +1。
/// - 其他桩：本轮脚本自己成功开始孵化过 ≥1 张的桩，记离开该桩时的在孵数；纯用户手动放蛋的桩不计。
/// </summary>
internal sealed class HatchRunState
{
    private readonly Dictionary<int, int> _scriptPilesIncubating = [];
    private int? _currentPileNumber;
    private int _currentPileIncubating;
    private bool _currentPileScriptHatched;

    public int GlobalSkipped { get; private set; }
    public IReadOnlyDictionary<int, int> ScriptPilesIncubating => _scriptPilesIncubating;
    public int? CurrentPileNumber => _currentPileNumber;
    public int CurrentPileIncubating => _currentPileIncubating;

    /// <summary>进入一个桩：读取当前槽位占用数作为基线（不含已经完成孵化的蛋）。</summary>
    public void BeginPile(int? pileNumber, int occupiedBaseline)
    {
        _currentPileNumber = pileNumber;
        _currentPileIncubating = Math.Max(0, occupiedBaseline);
        _currentPileScriptHatched = false;
    }

    /// <summary>离开当前桩：只有本轮脚本在该桩成功开始孵化过至少 1 张才计入「其他桩」，并记下离开时的在孵数。</summary>
    public void EndPile()
    {
        if (_currentPileNumber is int number && _currentPileScriptHatched)
            _scriptPilesIncubating[number] = _currentPileIncubating;
        _currentPileNumber = null;
        _currentPileIncubating = 0;
        _currentPileScriptHatched = false;
    }

    /// <summary>其他「脚本本轮成功孵化过」的桩的在孵数合计（不含当前桩）。</summary>
    public int OtherPilesIncubating() => _scriptPilesIncubating
        .Where(pair => pair.Key != _currentPileNumber)
        .Sum(pair => pair.Value);

    /// <summary>日志用：其他各脚本桩在孵数与合计。</summary>
    public string DescribeOtherPiles()
    {
        var others = _scriptPilesIncubating
            .Where(pair => pair.Key != _currentPileNumber)
            .OrderBy(pair => pair.Key)
            .ToArray();
        var detail = others.Length == 0
            ? "无"
            : string.Join("、", others.Select(pair => $"NO.{pair.Key}={pair.Value}"));
        return $"{detail}（合计 {others.Sum(pair => pair.Value)}）";
    }

    /// <summary>当轮起始位置（5×5 网格位置索引）。</summary>
    public int StartOffset => Math.Max(0, _currentPileIncubating) + Math.Max(0, GlobalSkipped) + OtherPilesIncubating();

    /// <summary>词条/特殊蛋不符合条件：全局已跳过数 +1（所有桩共用）。</summary>
    public void RecordSkip() => GlobalSkipped++;

    /// <summary>开始孵化成功：当前桩在孵数 +1。</summary>
    public void RecordHatch()
    {
        _currentPileIncubating++;
        _currentPileScriptHatched = true;
    }
}
