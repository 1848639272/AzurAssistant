using System.Diagnostics;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Ui;

namespace AzurAssistant.Features.HomeCenter;

/// <summary>孵化阶段的致命异常（页面无法恢复/连续 Unknown/取帧失败等）：不按单卡跳过，直接停止孵化阶段并给出可理解原因。</summary>
internal sealed class HatchStageFatalException(string message) : Exception(message);

internal sealed record HatchEggCard(int Index, ClientPoint Point);

/// <summary>点选一张蛋卡的结果：读到详情，或给出可跳过原因（busy/详情未刷新/点选异常）。</summary>
internal sealed record HatchEggPick(HatchEggDetail? Detail, string SkipReason);

/// <summary>
/// W989：点选一张蛋卡后的状态探测（只点选、不读详情，用于区分 busy 与已跳过前缀）：
/// Busy=true 表示选中后按钮为「取消孵化」（该蛋已在孵化中）；Busy=false 表示按钮为「开始孵化」（非 busy），
/// 需要读详情时调用 ReadDetail；Busy=null 表示点选后未能确认按钮状态或点选失败（SkipReason 说明）。
/// </summary>
internal sealed record HatchEggProbe(bool? Busy, string SkipReason, Func<CancellationToken, Task<HatchEggPick>>? ReadDetail);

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

/// <summary>筛选流程依赖的外部动作，便于离线自检用假实现替换真实导航。
/// W989 新增 Probe（只点选、判定 busy/非 busy，不读详情）；未提供时退回 SelectAndRead 兼容旧用例。</summary>
internal sealed record HatchSiftIo(Func<CancellationToken, Task<HatchPileView>> ReadPile,
    Func<HatchEggCard, CancellationToken, Task<HatchEggPick>> SelectAndRead,
    Func<CancellationToken, Task<HatchStartResult>> StartHatch, Action<string> Log,
    Func<HatchEggCard, CancellationToken, Task<HatchEggProbe>>? Probe = null);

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
/// W989：起点 = k + S + B。每轮从当帧 k 起按显示索引升序逐张顺延（k 与当帧最小候选索引核对，不一致以最小候选索引为准并告警）：
/// 选中后按钮为「取消孵化」→ busy：B+1，跳过继续（不读详情、不点取消孵化、不进 S）；
/// 选中后按钮为「开始孵化」→ 非 busy：本轮前 S 张非 busy 卡认定为已跳过的蛋，直接跳过（不读详情、S 不变）；
/// 第 S+1 张非 busy 卡起是新蛋：读详情，词条/特殊蛋不符 → S+1 继续下一张；符合 → 点开始孵化 → k+1，本轮结束重读桩；
/// 详情/开始孵化失败 → k/S/B 不变，下一轮原地重试；同一张连续失败按现有规矩跳过该蛋、不计数。
/// 只在本轮日常内存内记忆（HatchRunState 挂在 HatcheryWorkflow 实例上），不落盘、不跨重启。
/// </summary>
internal sealed class HatchSiftEngine(HatchEggFilterOptions options, HatchSiftIo io, string pileLabel,
    HatchRunState? runState = null, int? pileNumber = null)
{
    public const int MaxRounds = 8;
    public const int ConsecutiveFailureLimit = 2;
    private readonly HatchRunState _run = runState ?? new HatchRunState();
    private readonly Dictionary<string, int> _skips = new(StringComparer.Ordinal);
    private int? _lastFailureIndex;
    private int _consecutiveFailures;
    public int Scanned { get; private set; }
    public int Passed { get; private set; }
    public int Hatched { get; private set; }
    public int DetailFailures { get; private set; }
    public int ProbeFailures { get; private set; }
    public int PrefixSkipped { get; private set; }
    public int BusySkipped { get; private set; }
    public bool CardDepleted { get; private set; }
    public string EndReason { get; private set; } = "";
    public IReadOnlyDictionary<string, int> Skips => _skips;
    public HatchRunState RunState => _run;
    public int GlobalSkipped => _run.GlobalSkipped;
    public int LastBusy => _run.CurrentPileBusy;

    public async Task RunAsync(CancellationToken token)
    {
        var begun = false;
        try
        {
            for (var round = 0; round < MaxRounds; round++)
            {
                token.ThrowIfCancellationRequested();
                var pile = await io.ReadPile(token);
                if (!begun)
                {
                    _run.BeginPile(pileNumber, pile.OccupiedSlots);
                    begun = true;
                }
                _run.UpdateIncubating(pile.OccupiedSlots);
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
                    LogSummary(EndReason);
                    return;
                }
                var ordered = pile.Cards.OrderBy(candidate => candidate.Index).ToArray();
                if (ordered.Length == 0)
                {
                    EndReason = "无符合条件蛋，正常结束";
                    io.Log($"{pileLabel} 无符合条件蛋，正常结束（当前屏没有可点选的蛋卡，扫描 {Scanned} 张，通过 {Passed}）");
                    return;
                }
                if (pile.MayHaveHiddenCards)
                    io.Log($"{pileLabel} 存在不可见蛋卡未遍历（本轮不滚动，只判可见卡）");

                // k（当前桩在孵数）每轮按当帧重读，并与当帧最小候选索引核对；不一致以最小候选索引为准并告警。
                var k = Math.Max(0, pile.OccupiedSlots);
                var minCandidate = ordered[0].Index;
                var kConsistent = k == minCandidate;
                var scanStart = minCandidate;
                if (!kConsistent)
                    io.Log($"{pileLabel} 槽位核对告警：k（当帧 slot-occupied）={k} 与当帧最小候选索引={minCandidate} 不一致，"
                        + $"以最小候选索引 {minCandidate} 为准开始扫描");
                _run.ResetRoundBusy();
                var candidates = string.Join("、", ordered.Select(c => c.Index));
                io.Log($"{pileLabel} 第 {round + 1}/{MaxRounds} 轮：k={_run.CurrentPileIncubating}"
                    + $"（当帧槽位占用={pile.OccupiedSlots}，空闲={pile.IdleSlots}；与最小候选索引 {minCandidate} 核对="
                    + $"{(kConsistent ? "一致" : "不一致，以最小候选索引为准")}）；S={_run.GlobalSkipped}；B=0（每轮重置）；"
                    + $"当帧候选索引=[{candidates}]；起点公式 k+S+B={_run.StartFormula}；实际开始扫描位置=索引 {scanStart}");

                var hatchedThisRound = false;
                var retryNeeded = false;
                var nonBusySeen = 0;
                foreach (var card in ordered)
                {
                    if (card.Index < scanStart) continue;
                    token.ThrowIfCancellationRequested();
                    var started = Stopwatch.GetTimestamp();
                    io.Log($"{pileLabel} 卡位={card.Index} 动作=点选探测 busy/非busy 坐标=({card.Point.X},{card.Point.Y})");
                    HatchEggProbe? probe;
                    try
                    {
                        probe = await RunProbe(card, token);
                    }
                    catch (UiStepException error)
                    {
                        io.Log($"{pileLabel} 卡位={card.Index} 点选/判定按钮状态异常：{error.Message}");
                        probe = new HatchEggProbe(null, "点选异常", null);
                    }
                    if (probe is null) probe = new HatchEggProbe(null, "点选未返回结果", null);

                    if (probe.Busy == true)
                    {
                        // 选中后按钮为「取消孵化」→ 别桩在孵蛋（busy）：B+1，跳过继续；不读详情、不点取消孵化、不进 S。
                        _run.RecordBusy();
                        BusySkipped++;
                        _skips["该蛋已在孵化中（busy）"] = _skips.GetValueOrDefault("该蛋已在孵化中（busy）") + 1;
                        io.Log($"{pileLabel} 卡位={card.Index} 动作=busy（选中后按钮为「取消孵化」）→ B+1={_run.CurrentPileBusy}"
                            + $"（k+S+B={_run.CurrentPileIncubating}+{_run.GlobalSkipped}+{_run.CurrentPileBusy}={_run.StartFormula}）；"
                            + "跳过继续（不读详情、不点取消孵化、不进 S）");
                        continue;
                    }
                    if (probe.Busy is null)
                    {
                        ProbeFailures++;
                        var reason = probe.SkipReason.Length > 0 ? probe.SkipReason : "点选后按钮状态未确认";
                        _skips[reason] = _skips.GetValueOrDefault(reason) + 1;
                        if (HandleConsecutiveFailure(card.Index))
                        {
                            retryNeeded = true;
                            io.Log($"{pileLabel} 卡位={card.Index} 点选失败（{reason}）：连续 {ConsecutiveFailureLimit} 轮失败，"
                                + "按现有规矩跳过该蛋、不计数，继续下一张");
                            continue;
                        }
                        io.Log($"{pileLabel} 卡位={card.Index} 点选失败（{reason}）：k/S/B 不变，下轮原地重试（计数不变、原地重试）");
                        retryNeeded = true;
                        break;
                    }

                    // 非 busy 卡：本轮第 1..S 张非 busy 卡认定为已跳过的蛋，直接跳过（不读详情、S 不变）。
                    nonBusySeen++;
                    if (nonBusySeen <= _run.GlobalSkipped)
                    {
                        PrefixSkipped++;
                        io.Log($"{pileLabel} 卡位={card.Index} 动作=非busy，已跳过前缀（本轮第 {nonBusySeen}/{_run.GlobalSkipped} 张非 busy 卡）"
                            + $"→ 直接跳过、不读详情、S 不变（{_run.GlobalSkipped}）");
                        continue;
                    }

                    // 第 S+1 张非 busy 卡起是新蛋。
                    io.Log($"{pileLabel} 卡位={card.Index} 动作=新蛋（本轮第 {nonBusySeen} 张非 busy 卡，S={_run.GlobalSkipped}）"
                        + $"；实际开始位置=索引 {card.Index}（k+S+B={_run.CurrentPileIncubating}+{_run.GlobalSkipped}+{_run.CurrentPileBusy}={_run.StartFormula}）");
                    HatchEggPick pick;
                    try
                    {
                        pick = probe.ReadDetail is null
                            ? new HatchEggPick(null, probe.SkipReason.Length > 0 ? probe.SkipReason : "详情读取失败")
                            : await probe.ReadDetail(token);
                    }
                    catch (UiStepException error)
                    {
                        io.Log($"{pileLabel} 卡位={card.Index} 读取详情异常：{error.Message}");
                        pick = new HatchEggPick(null, "读取详情异常");
                    }
                    Scanned++;
                    var detail = pick.Detail;
                    if (detail is null)
                    {
                        var reason = pick.SkipReason.Length > 0 ? pick.SkipReason : "详情读取失败";
                        DetailFailures++;
                        _skips[reason] = _skips.GetValueOrDefault(reason) + 1;
                        if (HandleConsecutiveFailure(card.Index))
                        {
                            retryNeeded = true;
                            io.Log($"{pileLabel} 卡位={card.Index} 详情读取失败（{reason}）：连续 {ConsecutiveFailureLimit} 轮失败，"
                                + "按现有规矩跳过该蛋、不计数，继续下一张");
                            continue;
                        }
                        io.Log($"{pileLabel} 卡位={card.Index} 详情读取失败（{reason}）：k/S/B 不变，下轮原地重试（计数不变、原地重试）");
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
                    var startFailed = false;
                    var startBusy = false;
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
                                _lastFailureIndex = null;
                                _consecutiveFailures = 0;
                            }
                            else if (!stageEnded && HatchSiftDecisions.IsBusySkipReason(startReason))
                            {
                                startBusy = true;
                                _run.RecordBusy();
                                BusySkipped++;
                                _skips[startReason] = _skips.GetValueOrDefault(startReason) + 1;
                            }
                            else if (!stageEnded)
                            {
                                startFailed = true;
                                var key = startReason.Length > 0 ? startReason : "开始孵化失败";
                                _skips[key] = _skips.GetValueOrDefault(key) + 1;
                            }
                        }
                        catch (UiStepException error)
                        {
                            startReason = "开始孵化异常（" + error.Message + "）";
                            _skips["开始孵化异常"] = _skips.GetValueOrDefault("开始孵化异常") + 1;
                            startFailed = true;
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
                            + $"S+1 → {_run.GlobalSkipped}（全局已跳过，所有桩共用）");
                        continue;
                    }
                    if (hatchClicked)
                    {
                        io.Log($"{pileLabel} 卡位={card.Index} 蛋名=[{detail.Name}] 开始孵化成功："
                            + $"k 随当帧槽位 +1 → {_run.CurrentPileIncubating}；本轮结束，重读桩进入下一轮（S={_run.GlobalSkipped}，B 下轮重置）");
                        break;
                    }
                    if (stageEnded)
                    {
                        CardDepleted = true;
                        EndReason = "星结卡不足，停止孵化并跳过整段";
                        io.Log($"{pileLabel} {EndReason}");
                        return;
                    }
                    if (startBusy)
                    {
                        io.Log($"{pileLabel} 卡位={card.Index} 蛋名=[{detail.Name}] 开始孵化时按钮为「取消孵化」（busy）→ "
                            + $"B+1={_run.CurrentPileBusy}；不计入 S、不点取消孵化，继续下一张");
                        continue;
                    }
                    if (startFailed)
                    {
                        if (HandleConsecutiveFailure(card.Index))
                        {
                            retryNeeded = true;
                            io.Log($"{pileLabel} 卡位={card.Index} 蛋名=[{detail.Name}] 开始孵化失败（{startReason}）："
                                + $"连续 {ConsecutiveFailureLimit} 轮失败，按现有规矩跳过该蛋、不计数，继续下一张");
                            continue;
                        }
                        io.Log($"{pileLabel} 卡位={card.Index} 蛋名=[{detail.Name}] 开始孵化失败（{startReason}）："
                            + "k/S/B 不变，下轮原地重试（计数不变、原地重试）");
                        retryNeeded = true;
                        break;
                    }
                }

                if (hatchedThisRound) continue;
                if (retryNeeded)
                {
                    io.Log($"{pileLabel} 本轮有失败：k/S/B 不变，下一轮从同一位置重试（计数不变、原地重试；已到第 {round + 2}/{MaxRounds} 轮）");
                    continue;
                }
                EndReason = "无符合条件蛋，正常结束";
                LogSummary(EndReason);
                return;
            }
            EndReason = "单桩重扫达到上限，正常结束";
            LogSummary(EndReason);
        }
        finally
        {
            if (begun) _run.EndPile();
        }
    }

    private async Task<HatchEggProbe> RunProbe(HatchEggCard card, CancellationToken token)
    {
        if (io.Probe is not null) return await io.Probe(card, token);
        // 兼容旧用例：未提供 Probe 时用 SelectAndRead 的返回值推断 busy / 非 busy。
        var pick = await io.SelectAndRead(card, token);
        if (pick.Detail is not null) return new HatchEggProbe(false, "", _ => Task.FromResult(pick));
        if (HatchSiftDecisions.IsBusySkipReason(pick.SkipReason))
            return new HatchEggProbe(true, pick.SkipReason, null);
        return new HatchEggProbe(false, "", _ => Task.FromResult(pick));
    }

    /// <summary>记录同一卡位连续失败次数；达到上限返回 true（调用方跳过该蛋、不计数，并清零计数）。</summary>
    private bool HandleConsecutiveFailure(int index)
    {
        if (_lastFailureIndex == index) _consecutiveFailures++;
        else
        {
            _lastFailureIndex = index;
            _consecutiveFailures = 1;
        }
        if (_consecutiveFailures < ConsecutiveFailureLimit) return false;
        _lastFailureIndex = null;
        _consecutiveFailures = 0;
        return true;
    }

    private void LogSummary(string endReason) =>
        io.Log($"{pileLabel} 本桩汇总：k={_run.CurrentPileIncubating}；跨桩 S={_run.GlobalSkipped}；本桩 B(末轮)={_run.CurrentPileBusy}；"
            + $"本桩 busy 卡累计={BusySkipped}；已跳过前缀跳过={PrefixSkipped}；新孵={Hatched}；扫描={Scanned}；通过={Passed}；"
            + $"详情失败={DetailFailures}；点选失败={ProbeFailures}；结束={endReason}；跳过分布={DescribeSkips()}");

    public string DescribeSkips() => _skips.Count == 0
        ? "无"
        : string.Join("、", _skips.OrderByDescending(pair => pair.Value).Select(pair => $"{pair.Key}:{pair.Value}"));
}
