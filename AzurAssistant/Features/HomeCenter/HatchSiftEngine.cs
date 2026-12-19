using System.Diagnostics;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Ui;

namespace AzurAssistant.Features.HomeCenter;

/// <summary>孵化阶段的致命异常（页面无法恢复/连续 Unknown/取帧失败等）：不按单卡跳过，直接停止孵化阶段并给出可理解原因。</summary>
internal sealed class HatchStageFatalException(string message) : Exception(message);

internal sealed record HatchEggCard(int Index, ClientPoint Point);

/// <summary>点选一张蛋卡的结果：读到详情，或给出可跳过原因（busy/详情未刷新/点选异常）。</summary>
internal sealed record HatchEggPick(HatchEggDetail? Detail, string SkipReason);

internal sealed record HatchPileView(int IdleSlots, int OccupiedSlots, IReadOnlyList<HatchEggCard> Cards, bool CardDepleted,
    bool MayHaveHiddenCards);

/// <summary>从识别目标里挑出可选蛋卡：busy-egg-*（已在孵化中/已选中且按钮为取消孵化）一律不作为候选。</summary>
internal static class HatchEggTargetPicker
{
    public static (IReadOnlyList<HatchEggCard> Cards, IReadOnlyList<int> Busy) Select(
        IReadOnlyDictionary<string, ClientPoint> targets)
    {
        var busy = new SortedSet<int>();
        foreach (var key in targets.Keys)
        {
            if (key.StartsWith("busy-egg-", StringComparison.Ordinal)
                && int.TryParse(key.AsSpan("busy-egg-".Length), out var index))
                busy.Add(index);
        }
        var cards = new List<HatchEggCard>();
        for (var index = 0; index < 25; index++)
        {
            if (!targets.TryGetValue("egg-" + index, out var point)) continue;
            if (busy.Contains(index)) continue;
            cards.Add(new HatchEggCard(index, point));
        }
        return (cards, busy.ToArray());
    }
}

/// <summary>筛选流程依赖的外部动作，便于离线自检用假实现替换真实导航。</summary>
internal sealed record HatchSiftIo(Func<CancellationToken, Task<HatchPileView>> ReadPile,
    Func<HatchEggCard, CancellationToken, Task<HatchEggPick>> SelectAndRead,
    Func<CancellationToken, Task<HatchStartResult>> StartHatch, Action<string> Log);

/// <summary>筛选/开始孵化的纯判定与有界轮询策略（可离线自检）。</summary>
internal static class HatchSiftDecisions
{
    public static readonly TimeSpan PollDelay = TimeSpan.FromMilliseconds(200);
    public static readonly TimeSpan CardBudget = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan UnknownRecoverTimeout = TimeSpan.FromSeconds(3);
    public const int ClickAttempts = 2;
    public const int DetailPolls = 10;

    /// <summary>「开始孵化」按钮是否就绪：页面=Hatchery、命中 id=start、且不是「取消孵化」（该蛋已在孵化中）。
    /// 同时命中 start 与 start-egg-{i} 时直接算就绪，不要求整页目标集合稳定。</summary>
    public static bool StartReady(ObservedUi page) =>
        page.Ui.Page == DailyPage.Hatchery && page.Ui.Has("start") && !page.Ui.Has("cancel-egg");

    /// <summary>当前帧是否显示该蛋已在孵化中：按钮为「取消孵化」或存在任意 busy-egg-* 徽章。</summary>
    public static bool IsBusyButton(ObservedUi page) =>
        page.Ui.Has("cancel-egg")
        || page.Ui.Targets.Keys.Any(key => key.StartsWith("busy-egg-", StringComparison.Ordinal));

    /// <summary>异常消息是否为「识别帧已过期」：必须重新取帧再判定，不能拿同一帧重试。</summary>
    public static bool IsStaleFrameError(UiStepException error) =>
        error.Message.Contains("识别帧已过期", StringComparison.Ordinal);

    /// <summary>该跳过原因是否属于「该蛋已在孵化中」类（重试无意义，直接跳过本张）。</summary>
    public static bool IsBusySkipReason(string reason) =>
        reason.StartsWith("按钮为取消孵化", StringComparison.Ordinal)
        || reason.Contains("已在孵化中", StringComparison.Ordinal);

    /// <summary>
    /// 有界重试：每次尝试前先调用 <paramref name="refresh"/> 取新鲜帧（绝不复用上一帧），
    /// 尝试失败/帧过期/timeout 后固定等待 <see cref="PollDelay"/> 再重试，最多 <see cref="ClickAttempts"/> 次且总耗时受 <see cref="CardBudget"/> 约束。
    /// </summary>
    public static async Task<(bool Ok, int Attempts)> AttemptWithFreshFrameAsync(
        Func<CancellationToken, Task<ObservedUi>> refresh,
        Func<ObservedUi, CancellationToken, Task<bool>> attempt,
        CancellationToken token, Action<string>? log = null)
    {
        var startedAt = Stopwatch.GetTimestamp();
        var attempts = 0;
        var refreshed = 0;
        while (attempts < ClickAttempts && Stopwatch.GetElapsedTime(startedAt) < CardBudget)
        {
            attempts++;
            token.ThrowIfCancellationRequested();
            var fresh = await refresh(token);
            refreshed++;
            try
            {
                if (await attempt(fresh, token)) return (true, attempts);
            }
            catch (UiStepException error)
            {
                log?.Invoke($"第 {attempts}/{ClickAttempts} 次尝试失败：{error.Message}；已取新帧 {refreshed} 次，"
                    + (IsStaleFrameError(error) ? "识别帧已过期→重新取帧后重试" : "重新取帧后重试"));
            }
            if (attempts < ClickAttempts)
                await Task.Delay(PollDelay, token);
        }
        return (false, attempts);
    }
}

/// <summary>
/// 单桩筛选：按行优先遍历可见蛋卡 → 点选读详情 → 三档判定 → 通过点开始孵化 / 不通过点下一张。
/// 四桩共用同一份条件；单桩没有合格蛋属正常结束（返回而不抛错）。星结卡不足由 ReadPile/StartHatch 报回并整体停止。
/// W988：每轮按「起始位置 = 当前桩在孵数 + 全局已跳过数 + 其他脚本孵过的桩在孵数之和」，
/// 从网格索引 ≥ 起始位置的第一张候选卡开始扫；不跨轮缓存裸索引，不按名字记忆。
/// </summary>
internal sealed class HatchSiftEngine(HatchEggFilterOptions options, HatchSiftIo io, string pileLabel,
    HatchRunState? runState = null, int? pileNumber = null)
{
    private readonly HatchRunState _run = runState ?? new HatchRunState();
    private readonly Dictionary<string, int> _skips = new(StringComparer.Ordinal);
    public int Scanned { get; private set; }
    public int Passed { get; private set; }
    public int Hatched { get; private set; }
    public int DetailFailures { get; private set; }
    public bool CardDepleted { get; private set; }
    public string EndReason { get; private set; } = "";
    public IReadOnlyDictionary<string, int> Skips => _skips;
    public HatchRunState RunState => _run;

    public async Task RunAsync(CancellationToken token)
    {
        var begun = false;
        try
        {
            for (var round = 0; round < 8; round++)
            {
                token.ThrowIfCancellationRequested();
                var pile = await io.ReadPile(token);
                if (!begun)
                {
                    _run.BeginPile(pileNumber, pile.OccupiedSlots);
                    begun = true;
                }
                if (pile.CardDepleted)
                {
                    CardDepleted = true;
                    EndReason = "星结卡不足，停止孵化并跳过整段";
                    io.Log($"{pileLabel} {EndReason}");
                    return;
                }
                if (pile.IdleSlots <= 0)
                {
                    EndReason = "没有空闲孵化位，正常结束";
                    io.Log($"{pileLabel} {EndReason}（本轮扫描 {Scanned} 张，通过 {Passed}，孵化 {Hatched}）");
                    return;
                }
                if (pile.Cards.Count == 0)
                {
                    EndReason = "无符合条件蛋，正常结束";
                    io.Log($"{pileLabel} 无符合条件蛋，正常结束（当前屏没有可点选的蛋卡，扫描 {Scanned} 张，通过 {Passed}）");
                    return;
                }
                if (pile.MayHaveHiddenCards)
                    io.Log($"{pileLabel} 存在不可见蛋卡未遍历（本轮不滚动，只判可见卡）");

                var ordered = pile.Cards.OrderBy(candidate => candidate.Index).ToArray();
                var offset = _run.StartOffset;
                var candidates = string.Join("、", ordered.Select(candidate => candidate.Index));
                var first = ordered.FirstOrDefault(candidate => candidate.Index >= offset);
                io.Log($"{pileLabel} 本轮起始偏移：当前桩在孵={_run.CurrentPileIncubating}；全局已跳过={_run.GlobalSkipped}；"
                    + $"其他脚本桩在孵={_run.DescribeOtherPiles()}；结果=起始位置 {offset}；"
                    + $"当帧实际起始卡位={(first is null ? "无（起始位置之后没有候选卡）" : $"索引 {first.Index}")}；"
                    + $"当帧候选卡=[{candidates}]");

                var hatchedThisRound = false;
                var retryNeeded = false;
                foreach (var card in ordered)
                {
                    token.ThrowIfCancellationRequested();
                    if (card.Index < offset) continue; // 起始位置之前的候选卡本轮不点选
                    var started = Stopwatch.GetTimestamp();
                    io.Log($"{pileLabel} 卡位={card.Index} 进入点选 坐标=({card.Point.X},{card.Point.Y})");
                    HatchEggPick? pick;
                    try
                    {
                        pick = await io.SelectAndRead(card, token);
                    }
                    catch (UiStepException error)
                    {
                        pick = new HatchEggPick(null, "点选异常");
                        io.Log($"{pileLabel} 卡位={card.Index} 点选/读取详情异常：{error.Message}");
                    }
                    Scanned++;
                    var detail = pick?.Detail;
                    if (detail is null)
                    {
                        var reason = pick is { SkipReason.Length: > 0 } ? pick.SkipReason : "详情读取失败";
                        _skips[reason] = _skips.GetValueOrDefault(reason) + 1;
                        if (HatchSiftDecisions.IsBusySkipReason(reason))
                        {
                            // busy 蛋卡（点选后为取消孵化）：不计入全局已跳过数，不点 cancel-egg，继续下一张。
                            io.Log($"{pileLabel} 卡位={card.Index} busy 蛋卡（{reason}）：不计入全局已跳过数，继续下一张");
                            continue;
                        }
                        DetailFailures++;
                        io.Log($"{pileLabel} 卡位={card.Index} 跳过（原因={reason}；不盲判、不点开始孵化）：计数不变、下轮原地重试");
                        retryNeeded = true;
                        break;
                    }

                    var decision = HatchEggClassifier.Judge(detail, options);
                    var traits = detail.Traits;
                    var traitText = traits.AnyLabel
                        ? $"资质:{HatchEggClassifier.LevelName(traits.Quality)}/星彩:{HatchEggClassifier.LevelName(traits.Sunburst)}/"
                          + $"闪光:{HatchEggClassifier.LevelName(traits.Shine)}"
                        : "无词条";
                    var hatchClicked = false;
                    var startReason = "";
                    var stageEnded = false;
                    var stopRoundAfterCard = false;
                    if (decision.Pass)
                    {
                        Passed++;
                        try
                        {
                            var start = await io.StartHatch(token);
                            hatchClicked = start.Started;
                            startReason = start.SkipReason;
                            stageEnded = start.StageEnded;
                            if (hatchClicked)
                            {
                                Hatched++;
                                _run.RecordHatch();
                                hatchedThisRound = true;
                            }
                            else if (!stageEnded)
                            {
                                var key = startReason.Length > 0 ? startReason : "开始孵化失败";
                                _skips[key] = _skips.GetValueOrDefault(key) + 1;
                                if (!HatchSiftDecisions.IsBusySkipReason(key))
                                {
                                    retryNeeded = true;
                                    stopRoundAfterCard = true;
                                }
                            }
                        }
                        catch (UiStepException error)
                        {
                            startReason = "开始孵化异常（" + error.Message + "）";
                            _skips["开始孵化异常"] = _skips.GetValueOrDefault("开始孵化异常") + 1;
                            retryNeeded = true;
                            stopRoundAfterCard = true;
                        }
                    }
                    else
                    {
                        _skips[decision.SkipKey] = _skips.GetValueOrDefault(decision.SkipKey) + 1;
                        _run.RecordSkip();
                    }

                    var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    io.Log($"{pileLabel} 卡位={card.Index} 蛋名=[{detail.Name}] 详情OCR标签=[{traits.LabelText}] "
                        + $"说明=[{traits.DescriptionText}] 最低置信={traits.MinConfidence:F2} 词条={traitText} "
                        + $"判定={(decision.Pass ? "通过" : "不通过")}({decision.Reason}) "
                        + $"开始孵化={(hatchClicked ? "是" : "否")}"
                        + $"{(startReason.Length > 0 ? "(跳过原因=" + startReason + ")" : "")} "
                        + $"坐标=({card.Point.X},{card.Point.Y}) 耗时={elapsed:0}ms");

                    if (!decision.Pass)
                    {
                        io.Log($"{pileLabel} 卡位={card.Index} 蛋名=[{detail.Name}] 词条/特殊蛋不符合（{decision.Reason}）："
                            + $"全局已跳过数 +1 → {_run.GlobalSkipped}（所有桩共用）");
                    }
                    else if (hatchClicked)
                    {
                        io.Log($"{pileLabel} 卡位={card.Index} 蛋名=[{detail.Name}] 开始孵化成功："
                            + $"当前桩在孵数 +1 → {_run.CurrentPileIncubating}（全局已跳过={_run.GlobalSkipped}）");
                    }
                    else if (!stageEnded)
                    {
                        if (HatchSiftDecisions.IsBusySkipReason(startReason))
                            io.Log($"{pileLabel} 卡位={card.Index} 蛋名=[{detail.Name}] 开始孵化按钮为「取消孵化」（busy）："
                                + "不计入全局已跳过数，继续下一张（不点取消孵化）");
                        else
                            io.Log($"{pileLabel} 卡位={card.Index} 蛋名=[{detail.Name}] 开始孵化失败（{startReason}）："
                                + "计数不变、下轮原地重试");
                    }

                    if (stageEnded)
                    {
                        CardDepleted = true;
                        EndReason = "星结卡不足，停止孵化并跳过整段";
                        io.Log($"{pileLabel} {EndReason}");
                        return;
                    }
                    if (hatchClicked || stopRoundAfterCard) break;
                }

                if (hatchedThisRound) continue;
                if (retryNeeded)
                {
                    io.Log($"{pileLabel} 本轮有详情/开始孵化失败：计数不变，下一轮从同一位置重试（已到第 {round + 2}/8 轮）");
                    continue;
                }
                EndReason = "无符合条件蛋，正常结束";
                io.Log($"{pileLabel} {EndReason}（扫描 {Scanned} 张，通过 {Passed}，详情失败 {DetailFailures}，"
                    + $"跳过分布={DescribeSkips()}，全局已跳过={_run.GlobalSkipped}）");
                return;
            }
            EndReason = "单桩重扫达到上限，正常结束";
            io.Log($"{pileLabel} {EndReason}（扫描 {Scanned} 张，通过 {Passed}，孵化 {Hatched}，全局已跳过={_run.GlobalSkipped}）");
        }
        finally
        {
            if (begun) _run.EndPile();
        }
    }

    public string DescribeSkips() => _skips.Count == 0
        ? "无"
        : string.Join("、", _skips.OrderByDescending(pair => pair.Value).Select(pair => $"{pair.Key}:{pair.Value}"));
}
