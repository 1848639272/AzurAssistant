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
/// W1034：ReadName 只读当前选中后已显示详情的蛋名（不点选、不额外取帧/等待、不改末次详情状态），仅用于跳过日志。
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
/// W990：起点显示索引 = k + S + B。显示索引从 0 开始；本桩在孵蛋排最前（0..k-1 隐藏），候选从 k 起按真实位置顺序。
/// 第 1 轮从 k 起逐张点选探测：选中后按钮为「取消孵化」→ busy（不点取消孵化，W1034 仅读已显示详情蛋名记日志）；非 busy 前「S − 已并入脚本孵化数」
/// （不符跳过数）张为已跳过前缀，直接跳过、S 不变（W1034 仅读已显示详情蛋名记日志）；之后第一个非 busy 为新蛋。新蛋读详情：不符 → S+1（当场）；
/// 符合 → 开始孵化 → k+1（本桩脚本孵化数桩末才并入 S）→ 本轮结束重读桩。
/// 同一桩第 2 轮起：B 已探明一部分，直接用 起点 = k + S + B 定位显示索引开扫，不再从 k 重探前缀与已计过的 busy；
/// 从该位置起遇到 busy 累加 B，第一个非 busy 即新蛋。
/// 失败：k/S/B 不变，下一轮从同一位置原地重试；同一张连续 2 轮失败按现有规矩跳过该蛋、不计数。
/// 只在本轮日常内存内记忆（HatchRunState 挂在 HatcheryWorkflow 实例上），不落盘、不跨重启。
/// </summary>
internal sealed class HatchSiftEngine(HatchEggFilterOptions options, HatchSiftIo io, string pileLabel,
    HatchRunState? runState = null, int? pileNumber = null)
{
    public const int MaxRounds = 8;
    public const int ConsecutiveFailureLimit = 2;
    private readonly HatchRunState _run = runState ?? new HatchRunState();
    private readonly Dictionary<string, int> _skips = new(StringComparer.Ordinal);
    private readonly HashSet<int> _failedSkipped = [];
    private int _prefixRemaining;
    private int? _resumeIndex;
    private int? _lastFailureIndex;
    private int _consecutiveFailures;
    private int _pileStartS;
    private int _pileStartMismatch;
    private int _observationLogs;
    private string PileTag => pileNumber is int number ? $"NO.{number}" : "未知";
    private int _pileStartScript;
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
    public int MismatchSkipped => _run.MismatchSkipped;
    public int ScriptHatched => _run.ScriptHatched;
    public int LastBusy => _run.CurrentPileBusy;
    public int BusyProbed => _run.BusyProbed;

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
                    _pileStartS = _run.GlobalSkipped;
                    _pileStartMismatch = _run.MismatchSkipped;
                    _pileStartScript = _run.ScriptHatched;
                    _run.BeginPile(pileNumber, pile.OccupiedSlots);
                    // 已跳过前缀张数 = S − 已并入 S 的脚本孵化数 = 不符跳过数（新桩第 1 轮从 k 起跳过）。
                    _prefixRemaining = _run.MismatchSkipped;
                    begun = true;
                    io.Log($"{pileLabel} 进入筛选：k={_run.CurrentPileIncubating}；S={_run.GlobalSkipped}"
                        + $"（不符跳过={_run.MismatchSkipped}，已并入脚本孵化={_run.ScriptHatched}）；B=0（进新桩清零）；"
                        + $"待跳过前缀={_prefixRemaining} 张");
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
                    LogSummary(EndReason);
                    return;
                }
                if (pile.MayHaveHiddenCards)
                    io.Log($"{pileLabel} 存在不可见蛋卡未遍历（本轮不滚动，只判可见卡）");

                // k = 当帧槽位占用数；与当帧最小候选索引核对（不一致以最小候选索引为准并告警）。
                var kRaw = Math.Max(0, pile.OccupiedSlots);
                var minCandidate = ordered[0].Index;
                var kConsistent = kRaw == minCandidate;
                var kEff = kConsistent ? kRaw : minCandidate;
                if (!kConsistent)
                    io.Log($"{pileLabel} 槽位核对告警：k（当帧 slot-occupied）={kRaw} 与当帧最小候选索引={minCandidate} 不一致，"
                        + $"以最小候选索引 {minCandidate} 为准（告警）");
                var formulaStart = Math.Max(0, kEff + _run.GlobalSkipped + _run.CurrentPileBusy);
                int scanStart;
                string startSource;
                if (round == 0)
                {
                    scanStart = kEff;
                    startSource = "第 1 轮从 k 起逐张探测";
                }
                else if (_resumeIndex is int resume)
                {
                    scanStart = Math.Max(0, resume);
                    startSource = "失败原地重试（上轮失败卡位）";
                }
                else
                {
                    scanStart = formulaStart;
                    startSource = "第 2 轮起按公式 k+S+B 直跳";
                }
                var candidates = string.Join("、", ordered.Select(c => c.Index));
                io.Log($"{pileLabel} 第 {round + 1}/{MaxRounds} 轮：k={kRaw}（当帧槽位占用={pile.OccupiedSlots}，空闲={pile.IdleSlots}；"
                    + $"与最小候选索引 {minCandidate} 核对={(kConsistent ? "一致" : "不一致，以最小候选索引为准")}）；"
                    + $"S={_run.GlobalSkipped}（不符跳过={_run.MismatchSkipped}，已并入脚本孵化={_run.ScriptHatched}）；"
                    + $"B={_run.CurrentPileBusy}（不同 busy 蛋数={_run.BusyProbed} − 已并入脚本孵化={_run.ScriptHatched}，下限 0）；"
                    + $"当帧候选索引=[{candidates}]；起点公式 k+S+B={kEff}+{_run.GlobalSkipped}+{_run.CurrentPileBusy}={formulaStart}；"
                    + $"实际开始索引={scanStart}（{startSource}）");

                var hatchedThisRound = false;
                var retryNeeded = false;
                var processedThisRound = 0;
                var skippedFailedThisRound = 0;
                foreach (var card in ordered)
                {
                    if (card.Index < scanStart) continue;
                    if (_failedSkipped.Contains(card.Index))
                    {
                        skippedFailedThisRound++;
                        io.Log($"{pileLabel} 卡位={card.Index} 跳过（此前连续 {ConsecutiveFailureLimit} 轮失败已跳过该蛋、不计数）");
                        continue;
                    }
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
                        // 选中后按钮为「取消孵化」→ 别桩在孵蛋（busy）：不点取消孵化、不进 S（W1034 仅读已显示详情蛋名记日志）。
                        // B = max(0, 本桩已探到的不同 busy 蛋数 − 已并入 S 的脚本孵化数)：脚本孵的别桩蛋已在 S，手动/遗留的计入 B。
                        _run.RecordBusy();
                        BusySkipped++;
                        _skips["该蛋已在孵化中（busy）"] = _skips.GetValueOrDefault("该蛋已在孵化中（busy）") + 1;
                        var busyEggName = await ReadEggNameFieldAsync(probe, token);
                        LogObservation($"{pileLabel} 桩号={PileTag} 卡位={card.Index} {busyEggName} "
                            + "动作=busy（选中后按钮为「取消孵化」）→ "
                            + $"不同 busy 蛋数={_run.BusyProbed}，"
                            + $"B=max(0,{_run.BusyProbed}−{_run.ScriptHatched})={_run.CurrentPileBusy}"
                            + $"（k+S+B={kEff}+{_run.GlobalSkipped}+{_run.CurrentPileBusy}={formulaStart + _run.CurrentPileBusy}）；"
                            + "跳过继续（不点取消孵化、不进 S；仅读已显示详情蛋名）");
                        continue;
                    }
                    if (probe.Busy is null)
                    {
                        ProbeFailures++;
                        var reason = probe.SkipReason.Length > 0 ? probe.SkipReason : "点选后按钮状态未确认";
                        _skips[reason] = _skips.GetValueOrDefault(reason) + 1;
                        if (HandleConsecutiveFailure(card.Index))
                        {
                            _failedSkipped.Add(card.Index);
                            _resumeIndex = null;
                            retryNeeded = true;
                            io.Log($"{pileLabel} 卡位={card.Index} 点选失败（{reason}）：连续 {ConsecutiveFailureLimit} 轮失败，"
                                + "按现有规矩跳过该蛋、不计数，继续下一张");
                            continue;
                        }
                        _resumeIndex = card.Index;
                        io.Log($"{pileLabel} 卡位={card.Index} 点选失败（{reason}）：k/S/B 不变，下轮原地重试（计数不变、原地重试）");
                        retryNeeded = true;
                        break;
                    }

                    // 非 busy 卡：第 1 轮（新桩）前「不符跳过数」张非 busy 卡为已跳过前缀，直接跳过不读详情、S 不变。
                    processedThisRound++;
                    if (_prefixRemaining > 0)
                    {
                        _prefixRemaining--;
                        PrefixSkipped++;
                        var prefixEggName = await ReadEggNameFieldAsync(probe, token);
                        LogObservation($"{pileLabel} 桩号={PileTag} 卡位={card.Index} {prefixEggName} "
                            + $"动作=非busy，已跳过前缀（剩余前缀 {_prefixRemaining} 张）"
                            + $"→ 直接跳过、S 不变（{_run.GlobalSkipped}）；仅读已显示详情蛋名");
                        continue;
                    }

                    // 之后第一个非 busy 为新蛋。
                    io.Log($"{pileLabel} 卡位={card.Index} 动作=新蛋（不符跳过={_run.MismatchSkipped}，已并入脚本孵化={_run.ScriptHatched}，"
                        + $"B={_run.CurrentPileBusy}）；实际开始索引={card.Index}（k+S+B={kEff}+{_run.GlobalSkipped}+{_run.CurrentPileBusy}"
                        + $"={kEff + _run.GlobalSkipped + _run.CurrentPileBusy}）");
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
                            _failedSkipped.Add(card.Index);
                            _resumeIndex = null;
                            retryNeeded = true;
                            io.Log($"{pileLabel} 卡位={card.Index} 详情读取失败（{reason}）：连续 {ConsecutiveFailureLimit} 轮失败，"
                                + "按现有规矩跳过该蛋、不计数，继续下一张");
                            continue;
                        }
                        _resumeIndex = card.Index;
                        io.Log($"{pileLabel} 卡位={card.Index} 详情读取失败（{reason}）：k/S/B 不变，下轮原地重试（计数不变、原地重试）");
                        retryNeeded = true;
                        break;
                    }

                    var decision = HatchEggClassifier.Judge(detail, options);
                    var traitUnrecognized = detail.TraitsReadFailed; // W992 P-3：词条未识别走未识别失败路径（不通过、不计 S）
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
                                ShiftFailedSkipped(card.Index);
                                hatchedThisRound = true;
                                _resumeIndex = null;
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
                    else if (traitUnrecognized)
                    {
                        _skips[decision.SkipKey] = _skips.GetValueOrDefault(decision.SkipKey) + 1;
                        // W992 P-3：未识别不是「不符跳过」，不计 S（与详情读取失败同口径），下一轮原地重试。
                    }
                    else
                    {
                        _skips[decision.SkipKey] = _skips.GetValueOrDefault(decision.SkipKey) + 1;
                        _run.RecordMismatchSkip();
                    }

                    var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    io.Log($"{pileLabel} 卡位={card.Index} 蛋名=[{detail.Name}] 详情OCR标签=[{traits.LabelText}] "
                        + $"说明=[{traits.DescriptionText}] 最低置信={traits.MinConfidence:F2} 词条={traitText} "
                        + $"判定={(decision.Pass ? "通过" : "不通过")}({decision.Reason}) "
                        + (traitUnrecognized ? $"词条诊断=[{detail.Diagnostic}] " : "")
                        + $"开始孵化={(hatchClicked ? "是" : "否")}"
                        + $"{(startReason.Length > 0 ? "(跳过原因=" + startReason + ")" : "")} "
                        + $"坐标=({card.Point.X},{card.Point.Y}) 耗时={elapsed:0}ms");

                    if (!decision.Pass)
                    {
                        if (traitUnrecognized)
                        {
                            if (HandleConsecutiveFailure(card.Index))
                            {
                                _failedSkipped.Add(card.Index);
                                _resumeIndex = null;
                                retryNeeded = true;
                                io.Log($"{pileLabel} 卡位={card.Index} 蛋名=[{detail.Name}] 词条未识别（{detail.Diagnostic}）："
                                    + $"连续 {ConsecutiveFailureLimit} 轮失败，按现有规矩跳过该蛋、不计数"
                                    + $"（不计 S，S={_run.GlobalSkipped}），继续下一张");
                                continue;
                            }
                            _resumeIndex = card.Index;
                            retryNeeded = true;
                            io.Log($"{pileLabel} 卡位={card.Index} 蛋名=[{detail.Name}] 词条未识别（{detail.Diagnostic}）："
                                + $"不通过、不计 S，k/S/B 不变，下轮原地重试（计数不变、原地重试）；S={_run.GlobalSkipped}");
                            break;
                        }
                        io.Log($"{pileLabel} 卡位={card.Index} 蛋名=[{detail.Name}] 词条/特殊蛋不符合（{decision.Reason}）："
                            + $"S+1 → {_run.GlobalSkipped}（不符跳过 {_run.MismatchSkipped} + 已并入脚本孵化 {_run.ScriptHatched}；当场 +1，所有桩共用）");
                        continue;
                    }
                    if (hatchClicked)
                    {
                        io.Log($"{pileLabel} 卡位={card.Index} 蛋名=[{detail.Name}] 开始孵化成功："
                            + $"k 随当帧槽位 +1 → {_run.CurrentPileIncubating}（本桩脚本孵化={_run.CurrentPileHatched}，桩末一次性并入 S）；"
                            + $"本轮结束，重读桩进入下一轮（S={_run.GlobalSkipped}，B={_run.CurrentPileBusy}）");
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
                        LogObservation($"{pileLabel} 桩号={PileTag} 卡位={card.Index} 蛋名=[{detail.Name}] 开始孵化时按钮为「取消孵化」（busy）→ "
                            + $"不同 busy 蛋数={_run.BusyProbed}，B={_run.CurrentPileBusy}；不计入 S、不点取消孵化，继续下一张");
                        continue;
                    }
                    if (startFailed)
                    {
                        if (HandleConsecutiveFailure(card.Index))
                        {
                            _failedSkipped.Add(card.Index);
                            _resumeIndex = null;
                            retryNeeded = true;
                            io.Log($"{pileLabel} 卡位={card.Index} 蛋名=[{detail.Name}] 开始孵化失败（{startReason}）："
                                + $"连续 {ConsecutiveFailureLimit} 轮失败，按现有规矩跳过该蛋、不计数，继续下一张");
                            continue;
                        }
                        _resumeIndex = card.Index;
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
                EndReason = processedThisRound == 0 && skippedFailedThisRound > 0
                    ? "候选蛋均已连续失败跳过（不计数），无新蛋可判定，正常结束"
                    : "无符合条件蛋，正常结束";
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

    /// <summary>本桩成功孵化后显示索引位移：位于被孵蛋之前的候选卡索引 +1，之后的保持不变。</summary>
    private void ShiftFailedSkipped(int hatchIndex)
    {
        var before = FormatFailedSkipped();
        LogObservation($"{pileLabel} 桩号={PileTag} 位移入口：被孵蛋卡位={hatchIndex}；失败跳过索引集合=[{before}]；"
            + "规则=位于被孵蛋之前的候选卡索引+1、之后的保持不变、被孵蛋自身移除");
        if (_failedSkipped.Count == 0)
        {
            LogObservation($"{pileLabel} 桩号={PileTag} 位移出口：被孵蛋卡位={hatchIndex}；失败跳过索引集合=[空]（入口为空，无变化）");
            return;
        }
        var shifted = new HashSet<int>();
        foreach (var index in _failedSkipped)
        {
            if (index == hatchIndex) continue;
            shifted.Add(index < hatchIndex ? index + 1 : index);
        }
        _failedSkipped.Clear();
        foreach (var index in shifted) _failedSkipped.Add(index);
        LogObservation($"{pileLabel} 桩号={PileTag} 位移出口：被孵蛋卡位={hatchIndex}；"
            + $"失败跳过索引集合=[{FormatFailedSkipped()}]（入口=[{before}]）");
    }

    private string FormatFailedSkipped() => _failedSkipped.Count == 0
        ? "空"
        : string.Join("、", _failedSkipped.OrderBy(index => index));

    /// <summary>W1034：只读已显示详情的蛋名日志字段；读取失败只记录原因，不影响跳过/判定/计数与流程。</summary>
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

    private void LogObservation(string message)
    {
        _observationLogs++;
        io.Log(message);
    }

    private void LogSummary(string endReason)
    {
        var afterS = _run.GlobalSkipped + _run.CurrentPileHatched;
        var afterScript = _run.ScriptHatched + _run.CurrentPileHatched;
        io.Log($"{pileLabel} 本桩汇总：新孵={Hatched}；S 前={_pileStartS}（不符跳过={_pileStartMismatch}，已并入脚本孵化={_pileStartScript}）"
            + $"→ S 后={afterS}（不符跳过={_run.MismatchSkipped}，已并入脚本孵化={afterScript}，含本桩 {_run.CurrentPileHatched}）；"
            + $"不同 busy 蛋数={_run.BusyProbed}；B={_run.CurrentPileBusy}；已跳过前缀跳过={PrefixSkipped}；"
            + $"扫描={Scanned}；通过={Passed}；详情失败={DetailFailures}；点选失败={ProbeFailures}；"
            + $"本桩异动记录={_observationLogs}；"
            + $"结束={endReason}；跳过分布={DescribeSkips()}");
    }

    public string DescribeSkips() => _skips.Count == 0
        ? "无"
        : string.Join("、", _skips.OrderByDescending(pair => pair.Value).Select(pair => $"{pair.Key}:{pair.Value}"));
}
