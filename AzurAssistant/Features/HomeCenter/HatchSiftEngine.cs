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
/// 选中后先探测占用状态，再决定是否读取词条详情。
/// Busy=true 表示选中后按钮为「取消孵化」（该蛋已在孵化中）；Busy=false 表示按钮为「开始孵化」（非 busy），
/// 需要读详情时调用 ReadDetail；Busy=null 表示点选后未能确认按钮状态或点选失败（SkipReason 说明）。
/// ReadName 只读当前选中后已显示详情的蛋名（不点选、不额外取帧/等待、不改末次详情状态），仅用于跳过日志。
/// </summary>
internal sealed record HatchEggProbe(bool? Busy, string SkipReason, Func<CancellationToken, Task<HatchEggPick>>? ReadDetail,
    Func<CancellationToken, Task<string?>>? ReadName = null);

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
/// 新增 Probe（只点选、判定 busy/非 busy，不读详情）；未提供时退回 SelectAndRead 兼容旧用例。</summary>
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
/// 按估算起点正序筛选当前桩可见卡位：同桩入队后从下一卡位继续，跨桩首轮从累计估算偏移开始；
/// 若起点之后无可用蛋，回绕补扫此前跳过的前段，保证不漏孵且每张待孵蛋仍经实时详情判定。
/// </summary>
internal sealed class HatchSiftEngine(HatchEggFilterOptions options, HatchSiftIo io, string pileLabel,
    HatchRunState? runState = null, int? pileNumber = null)
{
    private enum CandidateOutcome { Continue, Hatched, StageEnded }

    public const int MaxRounds = 8;
    public const int ConsecutiveFailureLimit = 2;
    private readonly HatchRunState _run = runState ?? new();
    private readonly Dictionary<string, int> _skips = new(StringComparer.Ordinal);
    public int Scanned { get; private set; }
    public int Passed { get; private set; }
    public int Hatched { get; private set; }
    public int DetailFailures { get; private set; }
    public int ProbeFailures { get; private set; }
    public int BusySkipped { get; private set; }
    public bool CardDepleted { get; private set; }
    public string EndReason { get; private set; } = "";
    public IReadOnlyDictionary<string, int> Skips => _skips;

    public async Task RunAsync(CancellationToken token)
    {
        var minIndex = -1;
        var wrapped = false;
        int? wrappedEndExclusive = null;
        for (var round = 1; round <= MaxRounds; round++)
        {
            token.ThrowIfCancellationRequested();
            var pile = await io.ReadPile(token);
            if (pile.CardDepleted) { Finish("星结卡不足，停止孵化并跳过整段", true); return; }
            if (pile.IdleSlots <= 0) { Finish("没有空闲孵化位，正常结束"); return; }
            if (pile.MayHaveHiddenCards) io.Log($"{pileLabel} 本轮只筛选可见蛋卡，未滚动");

            var ordered = pile.Cards.OrderBy(card => card.Index).ToArray();
            if (minIndex < 0)
                minIndex = Math.Max(0, pile.OccupiedSlots + _run.EstimatedSkipOffset);
            var startIndex = minIndex;
            var candidates = ordered.Where(card => card.Index >= startIndex
                && (wrappedEndExclusive is null || card.Index < wrappedEndExclusive.Value)).ToArray();
            var skippedPrefix = ordered.Count(card => card.Index < startIndex);

            io.Log($"{pileLabel} 桩号={pileNumber} 第 {round}/{MaxRounds} 轮，可见候选 {ordered.Length}，"
                + $"空闲 {pile.IdleSlots}，占用 {pile.OccupiedSlots}，"
                + (skippedPrefix > 0
                    ? $"从估算起点卡位={startIndex} 起正序筛选（跳过前 {skippedPrefix} 张）"
                    : "从首张候选正序筛选"));

            var started = false;
            foreach (var card in candidates)
            {
                var outcome = await TryProcessCandidateAsync(card, countTowardsOffset: !wrapped, token);
                minIndex = card.Index + 1;
                if (outcome == CandidateOutcome.StageEnded) return;
                if (outcome == CandidateOutcome.Hatched)
                {
                    started = true;
                    break;
                }
            }

            if (!started && !wrapped && skippedPrefix > 0)
            {
                wrapped = true;
                wrappedEndExclusive = startIndex;
                io.Log($"{pileLabel} 估算起点卡位={startIndex} 之后无可用蛋，回绕检查前 {skippedPrefix} 张候选");
                foreach (var card in ordered.Where(card => card.Index < startIndex))
                {
                    var outcome = await TryProcessCandidateAsync(card, countTowardsOffset: false, token);
                    if (outcome == CandidateOutcome.StageEnded) return;
                    if (outcome == CandidateOutcome.Hatched)
                    {
                        minIndex = card.Index + 1;
                        _run.ResetEstimatedOffset();
                        started = true;
                        break;
                    }
                }
            }

            if (!started) { Finish("已检查本屏可见候选，没有可继续孵化的蛋"); return; }
        }
        Finish("单桩重扫达到上限");
    }

    private async Task<CandidateOutcome> TryProcessCandidateAsync(HatchEggCard card, bool countTowardsOffset,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var detail = await ReadCandidateAsync(card, token);
        if (detail is null) return CandidateOutcome.Continue;
        var decision = HatchEggClassifier.Judge(detail, options);
        var traits = detail.Traits;
        io.Log($"{pileLabel} 卡位={card.Index} 蛋名=[{detail.Name}] 详情OCR标签=[{traits.LabelText}] "
            + $"说明=[{traits.DescriptionText}] 最低置信={traits.MinConfidence:F2} "
            + $"判定={(decision.Pass ? "通过" : "不通过")}({decision.Reason})");
        if (!decision.Pass)
        {
            _run.RecordMismatchSkip(countTowardsOffset);
            Skip(decision.SkipKey);
            return CandidateOutcome.Continue;
        }

        Passed++;
        token.ThrowIfCancellationRequested();
        var result = await io.StartHatch(token);
        if (result.StageEnded) { Finish("星结卡不足，停止孵化并跳过整段", true); return CandidateOutcome.StageEnded; }
        if (!result.Started)
        {
            if (HatchSiftDecisions.IsBusySkipReason(result.SkipReason))
            {
                BusySkipped++;
                Skip(result.SkipReason);
                return CandidateOutcome.Continue;
            }
            if (result.NotSent)
            {
                Skip(result.SkipReason);
                return CandidateOutcome.Continue;
            }
            throw new HatchStageFatalException($"{pileLabel} 卡位={card.Index} 开始孵化未确认，停止孵化阶段，"
                + $"请核对队列。{result.SkipReason}");
        }
        Hatched++;
        _run.RecordHatch(countTowardsOffset);
        io.Log($"{pileLabel} 卡位={card.Index} 已确认入队，刷新槽位和候选");
        return CandidateOutcome.Hatched;
    }

    // 只有选卡和读取可以在同一轮重试。每次重新探测按钮，绝不沿用上次的详情闭包。
    private async Task<HatchEggDetail?> ReadCandidateAsync(HatchEggCard card, CancellationToken token)
    {
        for (var attempt = 1; attempt <= ConsecutiveFailureLimit; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var reading = false;
            string reason;
            try
            {
                var probe = await RunProbe(card, token);
                if (probe.Busy == true)
                {
                    BusySkipped++;
                    Skip("已在孵化中");
                    var name = await ReadEggNameFieldAsync(probe, token);
                    io.Log($"{pileLabel} 卡位={card.Index} {name} 已在孵化中，跳过");
                    return null;
                }
                if (probe.Busy == false && probe.ReadDetail is not null)
                {
                    reading = true;
                    var pick = await probe.ReadDetail(token);
                    Scanned++;
                    if (pick.Detail is { TraitsReadFailed: false } detail) return detail;
                    reason = pick.Detail is { } unread ? $"词条未识别 {unread.Diagnostic}" : pick.SkipReason;
                }
                else reason = probe.SkipReason;
            }
            catch (UiStepException error) { reason = error.Message; }
            if (reading) DetailFailures++;
            else ProbeFailures++;
            io.Log($"{pileLabel} 卡位={card.Index} 读取失败 {attempt}/{ConsecutiveFailureLimit}，{reason}");
        }
        Skip("点选或详情未确认");
        return null;
    }

    private void Skip(string reason) => _skips[reason] = _skips.GetValueOrDefault(reason) + 1;

    private void Finish(string reason, bool depleted = false)
    {
        EndReason = reason;
        CardDepleted = depleted;
        io.Log($"{pileLabel} 本桩汇总，扫描={Scanned}，通过={Passed}，孵化={Hatched}，已占用={BusySkipped}，"
            + $"点选失败={ProbeFailures}，详情失败={DetailFailures}，结束={reason}，跳过={DescribeSkips()}");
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

    private static async Task<string> ReadEggNameFieldAsync(HatchEggProbe probe, CancellationToken token)
    {
        if (probe.ReadName is null) return "蛋名=未读取（无已显示详情可读）";
        try
        {
            var name = await probe.ReadName(token);
            return string.IsNullOrWhiteSpace(name) ? "蛋名=未读取（已显示详情OCR未识别）" : $"蛋名=[{name}]";
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error)
        {
            return $"蛋名=未读取（已显示详情OCR异常：{error.Message}）";
        }
    }

    public string DescribeSkips() => _skips.Count == 0
        ? "无"
        : string.Join("、", _skips.OrderByDescending(pair => pair.Value).Select(pair => $"{pair.Key}:{pair.Value}"));
}
