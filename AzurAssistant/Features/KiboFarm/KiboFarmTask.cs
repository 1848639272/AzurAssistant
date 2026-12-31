using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;

namespace AzurAssistant.Features.KiboFarm;

/// <summary>
/// 星临图志奇波主动技速刷：从「奇波小屋 a 号 x1 栏位」跑到「小屋 b 号 x2 栏位」，
/// 每 3 个栏位一组替换上场，进入「塑流圆影 I」完成设定轮次后退出关卡，再换下一组。
/// 驱动在 <see cref="ExecuteAsync"/> 里按 <see cref="TaskContext"/> 现建，便于离线用假驱动校验。
/// </summary>
public sealed class KiboFarmTask : IGameTask
{
    public const int MaxPageTurnAttempts = 3;
    /// <summary>页码核对最多几轮（每轮都按差值一次翻到位）。</summary>
    public const int MaxPageVerifyAttempts = 3;
    /// <summary>连续多少轮过程异常就停止（防止在异常状态下无限重打）。</summary>
    public const int MaxRoundAnomalies = 3;
    private readonly Func<TaskContext, IKiboFarmDriver> _createDriver;
    private readonly int _startPage;
    private readonly int _startSlot;
    private readonly int _endPage;
    private readonly int _endSlot;
    private readonly int _rounds;
    private readonly Action<int, int>? _onBatchDone;
    private readonly Func<int, CancellationToken, Task> _delay;
    private readonly Func<TaskContext, CancellationToken, Task<KiboFarmAtlasFilter>>? _prepareAtlasFilter;
    /// <summary>未开启图鉴过滤模式时仍按图志+速刷历史记录每段完成轮次，保证图志进度与战斗同步（没有图志快照时返回 null，不自动扫描）。</summary>
    private readonly Func<TaskContext, CancellationToken, Task<KiboFarmAtlasFilter?>>? _prepareHistory;
    private readonly KiboFarmProgressStore? _progressStore;
    private bool _progressErrorLogged;
    private IKiboFarmDriver _driver = null!;
    private TaskContext? _context;
    private bool _replacePageOpen;
    /// <summary>本次运行是否只允许向右翻页（小屋名称读不出来时的降级模式）。</summary>
    private bool _rightOnly;
    private readonly int _pageCount;
    /// <summary>当前确认过的小屋面号；0 表示未知，需要重新读一次。</summary>
    private int _currentKiboPage;
    /// <summary>下一个要处理的栏位下标；一组的三个号位共用。</summary>
    private int _index;
    /// <summary>每个号位这一组是用哪一格上阵的；开始挑战前用它给空号位补上阵。</summary>
    private readonly KiboFarmPlan.FarmSlot?[] _assignedCells = new KiboFarmPlan.FarmSlot?[KiboFarmPlan.GroupSize + 1];
    private readonly string?[] _assignedNames = new string?[KiboFarmPlan.GroupSize + 1];
    private readonly Dictionary<(int Page, int Slot), string?> _cellNameCache = [];
    private KiboFarmAtlasFilter? _atlasFilter;
    private KiboFarmAtlasFilter? _historyFilter;
    private bool _showNameChecked;
    /// <summary>补上阵最多重试几次。</summary>
    public const int SlotRefillAttempts = 2;
    /// <summary>栏位名对不上图鉴时最多重读几次（含第一次）；OCR 偶发错字，重抓一帧往往就能读对。</summary>
    public const int CellNameReadAttempts = 3;
    /// <summary>图鉴过滤模式组队时最多向前预览多少个候选栏位来做“按次数优化”。</summary>
    public const int LookaheadCandidates = 9;
    /// <summary>图鉴里查不到（或没读出名字）的奇波，按配置轮次当作它的剩余次数保守处理。</summary>
    private readonly Dictionary<KiboFarmPlan.FarmSlot, int> _virtualRemaining = [];
    /// <summary>图鉴过滤模式里再也找不到替补的号位（标记后不再补位/补上阵）。</summary>
    private readonly bool[] _slotRetired = new bool[KiboFarmPlan.GroupSize + 1];
    /// <summary>图鉴过滤模式下尚未处理（没上阵、也没判定已满/空栏）的栏位，按顺序保留。</summary>
    private List<KiboFarmPlan.FarmSlot> _pendingSlots = [];

    /// <summary>一个在场号位的计划信息：剩余次数与本段需要刷的轮数（同名多只按每轮多倍次数折算）。</summary>
    private readonly record struct ActiveSlotPlan(
        int TeamSlot, string? Name, KiboFarmPlan.FarmSlot Cell, int RemainingCasts, int NeededRounds, bool Known);

    private sealed record CandidateCell(KiboFarmPlan.FarmSlot Cell, string? Name);

    public KiboFarmTask(Func<TaskContext, IKiboFarmDriver> createDriver,
        int startPage, int startSlot, int endPage, int endSlot, int rounds,
        Action<int, int>? onBatchDone = null, Func<int, CancellationToken, Task>? delay = null,
        int pageCount = 20,
        Func<TaskContext, CancellationToken, Task<KiboFarmAtlasFilter>>? prepareAtlasFilter = null,
        KiboFarmProgressStore? progressStore = null,
        Func<TaskContext, CancellationToken, Task<KiboFarmAtlasFilter?>>? prepareHistory = null)
    {
        _createDriver = createDriver ?? throw new ArgumentNullException(nameof(createDriver));
        _startPage = startPage;
        _startSlot = startSlot;
        _endPage = endPage;
        _endSlot = endSlot;
        _rounds = rounds;
        _onBatchDone = onBatchDone;
        _delay = delay ?? (static (ms, ct) => Task.Delay(ms, ct));
        _pageCount = Math.Max(1, pageCount);
        _prepareAtlasFilter = prepareAtlasFilter;
        _prepareHistory = prepareHistory;
        _progressStore = progressStore;
    }

    /// <summary>离线校验用：直接给一个固定驱动。</summary>
    public KiboFarmTask(IKiboFarmDriver driver,
        int startPage, int startSlot, int endPage, int endSlot, int rounds,
        Action<int, int>? onBatchDone = null, Func<int, CancellationToken, Task>? delay = null,
        int pageCount = 20,
        Func<TaskContext, CancellationToken, Task<KiboFarmAtlasFilter>>? prepareAtlasFilter = null,
        KiboFarmProgressStore? progressStore = null,
        Func<TaskContext, CancellationToken, Task<KiboFarmAtlasFilter?>>? prepareHistory = null)
        : this(_ => driver, startPage, startSlot, endPage, endSlot, rounds, onBatchDone, delay, pageCount, prepareAtlasFilter, progressStore, prepareHistory) { }

    public string Id => "kibo-farm";
    public string Name => "星临图志速刷";

    /// <summary>参数不合法时的提示；null 表示可以启动。</summary>
    public string? ValidationError => KiboFarmPlan.Validate(_startPage, _startSlot, _endPage, _endSlot, _rounds);

    public async Task<TaskResult> ExecuteAsync(TaskContext context, CancellationToken token)
    {
        if (ValidationError is { } error) return new(false, error);
        _driver = _createDriver(context);
        _context = context;
        _replacePageOpen = false;
        _showNameChecked = false;
        _cellNameCache.Clear();
        _virtualRemaining.Clear();
        _pendingSlots = [];
        Array.Clear(_slotRetired);
        _atlasFilter = null;
        _historyFilter = null;
        _progressErrorLogged = false;
        var slots = KiboFarmPlan.Range(_startPage, _startSlot, _endPage, _endSlot);
        context.Log($"星临图志速刷：小屋 {_startPage} 号第 {_startSlot} 栏位 → 小屋 {_endPage} 号第 {_endSlot} 栏位；" +
                    $"共 {slots.Count} 个栏位，每组 {_rounds} 轮" +
                    (_prepareAtlasFilter is null ? "" : "（已启用图鉴过滤模式）"));
        try
        {
            if (_prepareAtlasFilter is not null)
                _atlasFilter = await _prepareAtlasFilter(context, token);
            else if (_prepareHistory is not null)
            {
                _historyFilter = await _prepareHistory(context, token);
                if (_historyFilter is not null)
                    context.Log("未启用图鉴过滤模式：本次仍会把每段完成轮次记入速刷历史，图志进度随战斗同步");
            }

            var resume = LoadResume(context);
            // 图鉴过滤模式：先满先换（中途换阵、重新算轮次），并按剩余次数优化组队（同名可上 1–3 只）。
            if (_atlasFilter is not null)
                return await ExecuteFilteredAsync(context, token, slots, resume);
            var resumedRoundsDone = 0;
            _index = 0;
            if (resume is not null)
            {
                var target = new KiboFarmPlan.FarmSlot(resume.GroupStartPage, resume.GroupStartSlot).GlobalIndex;
                for (var i = 0; i < slots.Count; i++)
                {
                    if (slots[i].GlobalIndex != target) continue;
                    _index = i;
                    break;
                }
                // 图鉴过滤模式按当前图鉴基线对应的速刷历史推算剩余轮次，断点里记录的已打轮次可能已被重新扫描覆盖，
                // 只用于普通模式的扣减；图鉴过滤模式的实际偏移在算出 batchRounds 后按（总轮次 − 本次所需）回推。
                resumedRoundsDone = resume.CompletedRoundsInGroup;
                context.Log($"检测到未完成进度：从 {resume.GroupStartPage} 号第 {resume.GroupStartSlot} 栏位继续" +
                            (resumedRoundsDone > 0 && _atlasFilter is null ? $"（该组上次已打 {resumedRoundsDone} 轮）" : ""));
            }

            await EnterLevelDetailAsync(context, token);
            var batch = 0;
            while (_index < slots.Count)
            {
                token.ThrowIfCancellationRequested();
                // 本组的起始栏位；填充过程会推进 _index，所以先记下来供断点使用。
                var groupStart = slots[_index];
                var groupRoundsOffset = 0;
                if (resumedRoundsDone > 0)
                {
                    groupRoundsOffset = resumedRoundsDone;
                    resumedRoundsDone = 0;
                }
                var assigned = 0;
                Array.Clear(_assignedCells);
                Array.Clear(_assignedNames);
                for (var slotNumber = 1; slotNumber <= KiboFarmPlan.GroupSize && _index < slots.Count; slotNumber++)
                    if (await FillSlotAsync(slotNumber, slots, token)) assigned++;
                if (assigned == 0)
                {
                    context.Log(_atlasFilter is null
                        ? "剩余栏位都是空格子，速刷结束"
                        : "剩余栏位为空格或均已达图志上限，速刷结束");
                    break;
                }
                // 开始挑战前逐个号位复核：点同一只已上阵的奇波会被判为「下阵」，
                // 只要发现哪个号位空了，就按它原本该上阵的那一格重新上阵一次，避免空着进关卡。
                await EnsureSlotsFilledAsync(context, slots, token);
                var activeNames = new List<string?>(assigned);
                for (var s = 1; s <= KiboFarmPlan.GroupSize; s++)
                    if (_assignedCells[s] is not null) activeNames.Add(_assignedNames[s]);

                var batchRounds = _atlasFilter is null
                    ? _rounds
                    : _atlasFilter.ComputeBatchRounds(activeNames, _rounds);
                // 本次这一组要从第几轮开始计数：普通模式用断点扣减，图鉴过滤模式按「总轮次 − 本次所需」回推，
                // 这样断点数字和新扫描后的历史不一致时也不会出现「第 2/51 轮」这种错位。
                var roundsBefore = _atlasFilter is null
                    ? groupRoundsOffset
                    : Math.Clamp(_rounds - batchRounds, 0, _rounds);
                if (_atlasFilter is null && groupRoundsOffset > 0)
                {
                    // 断点所在组：扣掉上次已经打过的轮次，只补剩余轮次。
                    batchRounds = Math.Max(0, batchRounds - groupRoundsOffset);
                    if (batchRounds > 0)
                        context.Log($"断点续跑：本组上次已完成 {groupRoundsOffset} 轮，还需 {batchRounds} 轮");
                }
                if (batchRounds <= 0)
                {
                    context.Log(_atlasFilter is null && groupRoundsOffset > 0
                        ? $"断点所在的组已完成全部 {_rounds} 轮，跳过本组"
                        : "本组奇波均已达主动技上限，跳过本组");
                    if (_index < slots.Count)
                    {
                        SaveProgress(slots[_index].Page, slots[_index].Slot, 0);
                        _onBatchDone?.Invoke(slots[_index].Page, slots[_index].Slot);
                    }
                    continue;
                }
                if (_atlasFilter is not null && batchRounds < _rounds)
                    context.Log($"图鉴过滤模式：本组仅需 {batchRounds} 轮即可达上限（已从 {_rounds} 轮缩减）");

                await _driver.TapStartChallengeAsync(token);
                await _driver.DismissLevelIntroAsync(token);
                await PlayRoundsAsync(context, assigned, batchRounds, activeNames, token, groupStart, roundsBefore);
                // 本组轮次已全部完成：先记下「这一组已打完」。万一退出关卡时中断，
                // 重开后会把这组当作已完成、直接去下一组，而不是把整组再打一遍。
                SaveProgress(groupStart.Page, groupStart.Slot, Math.Min(_rounds, roundsBefore + batchRounds));
                await _driver.ReturnFromLevelAsync(token);
                await _driver.WaitForPageAsync(KiboFarmPage.LevelDetail, token);
                // 退出关卡后回到详情页，替换页已关闭，下一组要重新打开。
                _replacePageOpen = false;
                batch++;
                if (_index < slots.Count)
                {
                    SaveProgress(slots[_index].Page, slots[_index].Slot, 0);
                    _onBatchDone?.Invoke(slots[_index].Page, slots[_index].Slot);
                    context.Log($"已完成第 {batch} 组；下一组从 {slots[_index].Page} 号第 {slots[_index].Slot} 栏位继续");
                }
                else
                {
                    context.Log($"已完成第 {batch} 组；指定区间已刷完");
                }
            }
            ClearProgress();
            return new(true, _atlasFilter is null
                ? $"星临图志速刷完成：共 {batch} 组、每组 {_rounds} 轮"
                : $"星临图志速刷完成：共 {batch} 组（已启用图鉴过滤模式）");
        }
        catch (NavigationException ex) { return new(false, ex.Message); }
        catch (InputUnavailableException ex) { return new(false, ex.Message); }
    }

    /// <summary>
    /// 图鉴过滤模式主流程：先满先换（中途换阵、重新算轮次），并按剩余次数优化组队
    /// （同名奇波可以同时上 1–3 只，每轮按只数多倍计次）。每段只刷到最先达上限的那只满为止，
    /// 然后退出关卡把满的号位换下、按剩余次数重新组队并重算下一段轮次。
    /// </summary>
    private async Task<TaskResult> ExecuteFilteredAsync(TaskContext context, CancellationToken token,
        IReadOnlyList<KiboFarmPlan.FarmSlot> slots, KiboFarmProgress? resume)
    {
        _pendingSlots = [];
        Array.Clear(_assignedCells);
        Array.Clear(_assignedNames);
        Array.Clear(_slotRetired);
        _virtualRemaining.Clear();

        if (resume is not null)
        {
            // 图鉴过滤模式每次启动都从区间起点完整扫描：小屋每页的奇波会变动，不能按上次的栏位号续跑。
            // 已刷次数记在速刷历史里，扫描时按「图鉴快照 + 速刷历史」自动跳过已满的奇波。
            var last = resume.GroupNames is { Count: > 0 } names ? string.Join("、", names) : null;
            context.Log(last is not null
                ? $"检测到未完成进度：{last} 已打 {resume.CompletedRoundsInGroup} 轮；按图鉴 + 速刷历史重新扫描并跳过已满奇波"
                : $"检测到未完成进度：按图鉴 + 速刷历史重新扫描并跳过已满奇波（上次已打 {resume.CompletedRoundsInGroup} 轮）");
        }
        _pendingSlots.AddRange(slots);

        await EnterLevelDetailAsync(context, token);
        await FillTeamAsync(context, slots, token);
        if (!HasActiveSlot())
        {
            context.Log("剩余栏位为空格或均已达图志上限，速刷结束");
            ClearProgress();
            return new(true, "星临图志速刷完成：没有需要刷取的栏位（已启用图鉴过滤模式）");
        }

        var batch = 0;
        var totalRounds = 0;
        while (HasActiveSlot())
        {
            token.ThrowIfCancellationRequested();
            await EnsureSlotsFilledAsync(context, slots, token);
            if (!HasActiveSlot()) break;

            var plans = DescribeActiveSlots();
            var positive = plans.Where(p => p.NeededRounds > 0).ToList();
            if (positive.Count == 0)
            {
                DetachFullSlots(context);
                await FillTeamAsync(context, slots, token);
                continue;
            }

            var moreCandidates = _pendingSlots.Count > 0;
            var planned = moreCandidates
                ? positive.Min(p => p.NeededRounds)
                : positive.Max(p => p.NeededRounds);
            var chunkRounds = Math.Clamp(planned, 1, _rounds);
            var ordered = plans.OrderBy(p => p.TeamSlot).ToList();
            var activeNames = ordered.Select(p => p.Name).ToList();
            var maxSlot = ordered.Max(p => p.TeamSlot);
            var roster = string.Join("、", ordered.Select(DescribePlan));
            context.Log($"当前上阵：{roster}；本段刷 {chunkRounds} 轮" +
                        (moreCandidates ? "（先满先换）" : "（区间内已无更多替补，刷到全部满为止）"));

            SaveProgress(0, 0, 0);
            await _driver.TapStartChallengeAsync(token);
            await _driver.DismissLevelIntroAsync(token);
            await PlayRoundsAsync(context, maxSlot, chunkRounds, activeNames, token, default, 0);
            await _driver.ReturnFromLevelAsync(token);
            await _driver.WaitForPageAsync(KiboFarmPage.LevelDetail, token);
            _replacePageOpen = false;
            batch++;
            totalRounds += chunkRounds;

            foreach (var plan in plans)
            {
                if (plan.Known) continue;
                var left = _virtualRemaining.GetValueOrDefault(plan.Cell) - chunkRounds;
                _virtualRemaining[plan.Cell] = Math.Max(0, left);
            }

            DetachFullSlots(context);
            await FillTeamAsync(context, slots, token);
            if (HasActiveSlot())
            {
                SaveProgress(0, 0, 0);
                var marker = EarliestRelevantCell();
                _onBatchDone?.Invoke(marker.Page, marker.Slot);
            }
        }

        ClearProgress();
        return new(true, $"星临图志速刷完成：共 {totalRounds} 轮、{batch} 段（已启用图鉴过滤模式）");
    }

    private static string DescribePlan(ActiveSlotPlan plan)
    {
        var name = string.IsNullOrWhiteSpace(plan.Name) ? "未识别奇波" : plan.Name;
        return plan.Known
            ? $"{name}（剩 {plan.RemainingCasts} 次）"
            : $"{name}（图鉴未收录，按 {plan.RemainingCasts} 次估算）";
    }

    private bool HasActiveSlot()
    {
        for (var s = 1; s <= KiboFarmPlan.GroupSize; s++)
            if (_assignedCells[s] is not null) return true;
        return false;
    }

    /// <summary>当前正在处理的栏位标记（只给云游戏监督的回调当进度提示用，不写进图鉴过滤模式断点）。</summary>
    private KiboFarmPlan.FarmSlot EarliestRelevantCell()
    {
        KiboFarmPlan.FarmSlot? best = null;
        for (var s = 1; s <= KiboFarmPlan.GroupSize; s++)
        {
            if (_assignedCells[s] is not { } cell) continue;
            if (best is null || cell.GlobalIndex < best.Value.GlobalIndex) best = cell;
        }
        if (best is not null) return best.Value;
        return _pendingSlots.Count > 0 ? _pendingSlots[0] : new KiboFarmPlan.FarmSlot(_endPage, _endSlot);
    }

    /// <summary>按当前在场号位与同名只数折算每只奇波还需要刷多少轮。</summary>
    private List<ActiveSlotPlan> DescribeActiveSlots()
    {
        var entries = new List<ActiveSlotPlan>();
        var knownByKey = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (var s = 1; s <= KiboFarmPlan.GroupSize; s++)
        {
            if (_assignedCells[s] is not { } cell) continue;
            var name = _assignedNames[s];
            var remaining = _atlasFilter!.GetRemainingCasts(name);
            if (remaining is null)
            {
                if (!_virtualRemaining.TryGetValue(cell, out var virtualRemaining))
                {
                    virtualRemaining = _rounds;
                    _virtualRemaining[cell] = virtualRemaining;
                }
                entries.Add(new ActiveSlotPlan(s, name, cell, virtualRemaining, Math.Max(0, virtualRemaining), false));
                continue;
            }
            var key = _atlasFilter.ResolveName(name ?? "");
            if (!knownByKey.TryGetValue(key, out var indexList))
                knownByKey[key] = indexList = [];
            entries.Add(new ActiveSlotPlan(s, name, cell, Math.Max(0, remaining.Value), 0, true));
            indexList.Add(entries.Count - 1);
        }
        foreach (var indexList in knownByKey.Values)
        {
            var remaining = Math.Max(0, entries[indexList[0]].RemainingCasts);
            var needed = remaining > 0 ? (remaining + indexList.Count - 1) / indexList.Count : 0;
            foreach (var i in indexList)
                entries[i] = entries[i] with { NeededRounds = needed };
        }
        return entries;
    }

    /// <summary>把已达上限的号位换下（清空号位记录，交给 <see cref="FillTeamAsync"/> 用剩余栏位补位）。</summary>
    private void DetachFullSlots(TaskContext context)
    {
        var plans = DescribeActiveSlots();
        foreach (var plan in plans)
        {
            if (plan.NeededRounds > 0) continue;
            var s = plan.TeamSlot;
            var name = _assignedNames[s];
            _assignedCells[s] = null;
            _assignedNames[s] = null;
            _slotRetired[s] = false;
            _virtualRemaining.Remove(plan.Cell);
            context.Log($"{s} 号位（{(string.IsNullOrWhiteSpace(name) ? "未识别奇波" : name)}）已达主动技上限，换下");
        }
    }

    private double ScoreTeam(IReadOnlyList<ActiveSlotPlan> basePlans, IReadOnlyList<CandidateCell> chosen)
    {
        var groups = new Dictionary<string, (int Copies, int Remaining)>(StringComparer.Ordinal);
        foreach (var plan in basePlans)
        {
            if (!plan.Known)
            {
                groups["?" + plan.Cell.GlobalIndex] = (1, Math.Max(0, plan.RemainingCasts));
                continue;
            }
            var key = _atlasFilter!.ResolveName(plan.Name ?? "");
            groups[key] = groups.TryGetValue(key, out var existing)
                ? (existing.Copies + 1, existing.Remaining)
                : (1, Math.Max(0, plan.RemainingCasts));
        }
        foreach (var cand in chosen)
        {
            var remaining = cand.Name is null ? null : _atlasFilter!.GetRemainingCasts(cand.Name);
            if (remaining is null)
            {
                groups["?" + cand.Cell.GlobalIndex] = (1, _rounds);
                continue;
            }
            var key = _atlasFilter!.ResolveName(cand.Name!);
            groups[key] = groups.TryGetValue(key, out var existing)
                ? (existing.Copies + 1, existing.Remaining)
                : (1, remaining.Value);
        }

        // 同一轮结束的奇波越多，需要退出关卡换阵的段数越少；单只多出来的溢出次数越少越省。
        var waves = new HashSet<int>();
        double waste = 0;
        foreach (var (copies, remaining) in groups.Values)
        {
            if (remaining <= 0) continue;
            var needed = (remaining + copies - 1) / copies;
            waves.Add(needed);
            waste += copies * needed - remaining;
        }
        return 5.0 * waves.Count + 0.35 * waste;
    }

    private List<CandidateCell> ChooseBestCells(IReadOnlyList<ActiveSlotPlan> basePlans,
        IReadOnlyList<CandidateCell> pool, int pickCount)
    {
        var best = new List<CandidateCell>();
        var bestScore = double.MaxValue;
        var current = new List<CandidateCell>(pickCount);
        void Recurse(int start, int left)
        {
            if (left == 0)
            {
                var score = ScoreTeam(basePlans, current);
                if (score < bestScore - 1e-9)
                {
                    bestScore = score;
                    best = new List<CandidateCell>(current);
                }
                return;
            }
            for (var i = start; i <= pool.Count - left; i++)
            {
                current.Add(pool[i]);
                Recurse(i + 1, left - 1);
                current.RemoveAt(current.Count - 1);
            }
        }
        Recurse(0, Math.Min(pickCount, pool.Count));
        return best;
    }

    /// <summary>读取某栏位名称（带缓存，不点击）：只有名称缓存里没有时才翻页做 OCR。</summary>
    private async Task<string?> PeekCellNameAsync(KiboFarmPlan.FarmSlot cell, CancellationToken token)
    {
        return await ReadCellNameCheckedAsync(cell, token);
    }

    /// <summary>
    /// 读栏位名并校验是否为图鉴里存在的奇波：对不上（OCR 错字/漏读）就重新抓帧再读，
    /// 最多 <see cref="CellNameReadAttempts"/> 次。速刷列表里的奇波不可能不在图鉴里，
    /// 所以对不上时先重读，而不是把错名当成新奇波去刷。
    /// 返回最终读到的名字（可能仍对不上，由调用方决定跳过还是继续）。
    /// </summary>
    private async Task<string?> ReadCellNameCheckedAsync(KiboFarmPlan.FarmSlot cell, CancellationToken token)
    {
        var filter = _atlasFilter ?? _historyFilter;
        var key = (cell.Page, cell.Slot);
        if (_cellNameCache.TryGetValue(key, out var cached) && !string.IsNullOrWhiteSpace(cached)
            && (filter is null || filter.TryResolveExact(cached, out _)))
            return cached;

        string? last = null;
        for (var attempt = 1; attempt <= CellNameReadAttempts; attempt++)
        {
            token.ThrowIfCancellationRequested();
            if (_currentKiboPage != cell.Page) await EnsurePageAsync(cell.Page, token);
            var rowNames = await _driver.ReadVisibleRowNamesAsync(cell.Slot, token);
            foreach (var (c, name) in rowNames)
            {
                // 空/漏读不覆盖同一行之前读到的有效名字，避免一次偶发漏读把缓存抹掉。
                if (!string.IsNullOrWhiteSpace(name)
                    || !_cellNameCache.TryGetValue((cell.Page, c), out var old) || string.IsNullOrWhiteSpace(old))
                    _cellNameCache[(cell.Page, c)] = name;
            }
            _cellNameCache.TryGetValue(key, out last);
            if (filter is null || filter.TryResolveExact(last ?? "", out _))
                return last;
            if (attempt < CellNameReadAttempts)
            {
                _context?.Log($"{cell.Page} 号第 {cell.Slot} 栏位名字读作「{(string.IsNullOrWhiteSpace(last) ? "空" : last)}」，" +
                              $"图鉴里没有这只奇波，重新识别（第 {attempt + 1}/{CellNameReadAttempts} 次）");
                await _delay(250, token);
            }
        }
        return last;
    }

    /// <summary>
    /// 按剩余次数从候选池里挑出最合适的组合填满空号位：允许同名的 1–3 只一起上阵，
    /// 优先让同段结束（需要轮数一致）且溢出次数最少的组合（见 <see cref="ScoreTeam"/>）。
    /// </summary>
    private async Task FillTeamAsync(TaskContext context, IReadOnlyList<KiboFarmPlan.FarmSlot> slots, CancellationToken token)
    {
        var openSlots = new List<int>();
        for (var s = 1; s <= KiboFarmPlan.GroupSize; s++)
            if (_assignedCells[s] is null && !_slotRetired[s]) openSlots.Add(s);
        if (openSlots.Count == 0) return;
        if (_pendingSlots.Count == 0)
        {
            foreach (var s in openSlots)
            {
                _slotRetired[s] = true;
                context.Log($"剩余栏位已用完，{s} 号位不再补位");
            }
            return;
        }

        // 读名称与翻页都要在奇波上阵页里做，先把某个空号位的替换面板打开。
        await OpenReplacePanelAsync(openSlots[0], token);
        if (!_showNameChecked)
        {
            await _driver.EnsureShowNameEnabledAsync(token);
            _showNameChecked = true;
        }

        while (openSlots.Count > 0 && _pendingSlots.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            var basePlans = DescribeActiveSlots();
            var pool = new List<CandidateCell>();
            for (var i = 0; i < _pendingSlots.Count && pool.Count < LookaheadCandidates;)
            {
                var cell = _pendingSlots[i];
                var name = await PeekCellNameAsync(cell, token);
                if (string.IsNullOrWhiteSpace(name))
                {
                    // 图鉴过滤模式下奇波列表里不可能有图鉴没有的奇波：重读多次仍读不出/对不上，
                    // 说明这一格识别失败，跳过不刷，避免把错名当未知奇波按估算轮次空转。
                    context.Log($"{cell.Page} 号第 {cell.Slot} 栏位名字重读 {CellNameReadAttempts} 次仍读不出，跳过该栏位");
                    _pendingSlots.RemoveAt(i);
                    continue;
                }
                if (!_atlasFilter!.IsRecognized(name))
                {
                    context.Log($"{cell.Page} 号第 {cell.Slot} 栏位名字「{name}」重读 {CellNameReadAttempts} 次仍不在图鉴里，跳过该栏位");
                    _pendingSlots.RemoveAt(i);
                    continue;
                }
                var canonical = _atlasFilter.ResolveName(name);
                if (!string.Equals(canonical, name.Trim(), StringComparison.Ordinal))
                    context.Log($"{cell.Page} 号第 {cell.Slot} 栏位名字「{name}」按「{canonical}」处理");
                if (_atlasFilter.ShouldSkip(canonical, out _))
                {
                    var shown = string.Equals(canonical, name.Trim(), StringComparison.Ordinal) ? canonical : $"{name.Trim()} → {canonical}";
                    context.Log($"{cell.Page} 号第 {cell.Slot} 栏位（{shown}）已达主动技上限（{_atlasFilter.SkillMaxCount} 次），跳过");
                    _pendingSlots.RemoveAt(i);
                    continue;
                }
                pool.Add(new CandidateCell(cell, canonical));
                i++;
            }
            var need = openSlots.Count;
            if (pool.Count == 0)
            {
                foreach (var s in openSlots)
                {
                    _slotRetired[s] = true;
                    context.Log($"剩余栏位里没有可上阵的奇波，{s} 号位不再补位");
                }
                break;
            }

            var chosen = ChooseBestCells(basePlans, pool, Math.Min(need, pool.Count));
            if (chosen.Count == 0) break;
            foreach (var cand in chosen)
            {
                if (openSlots.Count == 0) break;
                _pendingSlots.Remove(cand.Cell);
                var slotNumber = openSlots[0];
                if (await PlaceCandidateAsync(slotNumber, cand.Cell, cand.Name, token))
                    openSlots.RemoveAt(0);
            }
        }

        foreach (var s in openSlots)
        {
            _slotRetired[s] = true;
            context.Log($"没有更多可上阵的奇波，{s} 号位不再补位");
        }
    }

    /// <summary>把预览选中的栏位真正点到指定号位上；空格子会返回 false 并被消耗。</summary>
    private async Task<bool> PlaceCandidateAsync(int slotNumber, KiboFarmPlan.FarmSlot cell, string? kiboName, CancellationToken token)
    {
        await OpenReplacePanelAsync(slotNumber, token);
        if (!_showNameChecked)
        {
            await _driver.EnsureShowNameEnabledAsync(token);
            _showNameChecked = true;
        }
        if (_currentKiboPage != cell.Page) await EnsurePageAsync(cell.Page, token);
        var hadKibo = !await _driver.IsSlotEmptyAsync(slotNumber, token);
        if (!await _driver.TapCellAsync(cell.Slot, token))
        {
            _context?.Log($"{cell.Page} 号第 {cell.Slot} 栏位是空栏位，跳过");
            return false;
        }
        var filled = !await _driver.IsSlotEmptyAsync(slotNumber, token);
        if (!filled && hadKibo)
        {
            _context?.Log($"{slotNumber} 号位点的是已上阵的同一只，被下阵了（空位图标得分 {_driver.SlotEmptyScore:0.00}），再点一次补回来");
            await _driver.TapCellAsync(cell.Slot, token);
            filled = !await _driver.IsSlotEmptyAsync(slotNumber, token);
        }
        if (!filled)
        {
            _context?.Log($"{cell.Page} 号第 {cell.Slot} 栏位点了号位仍然空着，当作空栏位跳过");
            return false;
        }
        _assignedCells[slotNumber] = cell;
        _assignedNames[slotNumber] = kiboName;
        _slotRetired[slotNumber] = false;
        _context?.Log($"{slotNumber} 号位上阵完成：{cell.Page} 号第 {cell.Slot} 栏位" +
                      (string.IsNullOrWhiteSpace(kiboName) ? "" : $"（{kiboName}）"));
        return true;
    }

    /// <summary>读取与当前区间匹配的断点；不匹配或已损坏的旧断点会被清掉。</summary>
    private KiboFarmProgress? LoadResume(TaskContext context)
    {
        if (_progressStore is null) return null;
        var progress = _progressStore.Load();
        if (progress is null)
        {
            if (_progressStore.Error is { } error) context.Log($"读取速刷断点失败：{error}");
            return null;
        }
        if (progress.Matches(_startPage, _startSlot, _endPage, _endSlot, _rounds, _atlasFilter is not null)) return progress;
        context.Log("忽略与当前区间不匹配的旧速刷断点（模式、轮次或格式已变化）");
        ClearProgress();
        return null;
    }

    /// <summary>记录断点：当前组从哪一栏开始、这组已经打了多少轮。保存失败只记一次日志，不打断速刷。</summary>
    private void SaveProgress(int page, int slot, int completedRoundsInGroup)
    {
        if (_progressStore is null) return;
        IReadOnlyList<string>? groupNames = null;
        if (_atlasFilter is not null)
        {
            // 图鉴过滤模式：小屋每页的奇波会变动，断点不记位置，只记这组正在刷的奇波与已打轮次；
            // 实际进度靠「图鉴快照 + 速刷历史（按奇波名累计次数）」在续跑时重新扫描算出来。
            var names = new List<string>();
            for (var s = 1; s <= KiboFarmPlan.GroupSize; s++)
            {
                if (_assignedCells[s] is null) continue;
                var name = _assignedNames[s];
                if (!string.IsNullOrWhiteSpace(name)) names.Add(name.Trim());
            }
            groupNames = names.Count > 0 ? names : null;
            page = 0;
            slot = 0;
        }
        var progress = new KiboFarmProgress(KiboFarmProgress.CurrentSchema,
            _startPage, _startSlot, _endPage, _endSlot, _rounds,
            page, slot, completedRoundsInGroup, DateTimeOffset.Now, groupNames, _atlasFilter is not null);
        if (_progressStore.Save(progress) || _progressErrorLogged) return;
        _progressErrorLogged = true;
        _context?.Log($"断点进度保存失败：{_progressStore.Error}");
    }

    private void ClearProgress()
    {
        if (_progressStore is null) return;
        if (_progressStore.Clear() || _progressErrorLogged) return;
        _progressErrorLogged = true;
        _context?.Log($"清除断点进度失败：{_progressStore.Error}");
    }

    /// <summary>
    /// 走到「塑流圆影 I 详情页」。交给驱动按当前所在页面向前推进：
    /// 已经在详情页（或更靠后的替换页）就直接继续，不会被退回主菜单。
    /// </summary>
    private async Task EnterLevelDetailAsync(TaskContext context, CancellationToken token)
    {
        await _driver.EnsurePageAsync(KiboFarmPage.LevelDetail, token);
        context.Log("已进入塑流圆影 I 关卡详情页");
    }

    /// <summary>
    /// 给一个号位选一只奇波：点一次右侧奇波图标，然后在左侧按顺序看栏位，遇到空栏位就在左侧顺延到下一个。
    /// 判定只看**号位到底有没有奇波**（游戏状态），不看图标指纹——云游戏画面抖动会让指纹假变，
    /// 上一版因此把「点了个空栏位、游戏毫无反应」误判成上阵成功。
    /// </summary>
    private async Task<bool> FillSlotAsync(int slotNumber, IReadOnlyList<KiboFarmPlan.FarmSlot> slots, CancellationToken token)
    {
        await OpenReplacePanelAsync(slotNumber, token);
        // 图鉴过滤模式要按名字跳过已满奇波；普通模式若挂了速刷历史记录，也要读名字才能把完成轮次记到对应奇波上。
        var wantNames = _atlasFilter is not null || _historyFilter is not null;
        if (wantNames && !_showNameChecked)
        {
            await _driver.EnsureShowNameEnabledAsync(token);
            _showNameChecked = true;
        }
        while (_index < slots.Count)
        {
            token.ThrowIfCancellationRequested();
            var cell = slots[_index];
            // 目标在别的面时才翻页；同一面连续看几个栏位时不重复读页码（省掉不少 OCR）。
            if (_currentKiboPage != cell.Page) await EnsurePageAsync(cell.Page, token);

            string? kiboName = null;
            if (wantNames)
            {
                kiboName = await ReadCellNameCheckedAsync(cell, token);
                var filter = _atlasFilter ?? _historyFilter;
                if (filter is not null && !filter.IsRecognized(kiboName))
                {
                    if (_atlasFilter is not null)
                    {
                        _context?.Log(string.IsNullOrWhiteSpace(kiboName)
                            ? $"{cell.Page} 号第 {cell.Slot} 栏位名字重读 {CellNameReadAttempts} 次仍读不出，跳过该栏位"
                            : $"{cell.Page} 号第 {cell.Slot} 栏位名字「{kiboName}」重读 {CellNameReadAttempts} 次仍不在图鉴里，跳过该栏位");
                        _index++;
                        continue;
                    }
                    // 普通模式只记录历史，名字认不出也照常上阵，不因识别失败停刷。
                }
                else if (!string.IsNullOrWhiteSpace(kiboName) && filter is not null)
                {
                    var rawName = kiboName.Trim();
                    var canonical = filter.ResolveName(kiboName);
                    if (!string.Equals(canonical, rawName, StringComparison.Ordinal))
                        _context?.Log($"{cell.Page} 号第 {cell.Slot} 栏位名字「{rawName}」按「{canonical}」处理");
                    kiboName = canonical;
                }
                if (_atlasFilter is not null && _atlasFilter.ShouldSkip(kiboName, out _))
                {
                    _context?.Log($"{cell.Page} 号第 {cell.Slot} 栏位（{kiboName}）已达主动技上限（{_atlasFilter.SkillMaxCount} 次），跳过");
                    _index++;
                    continue;
                }
            }

            // 点之前这一位有没有奇波：用来区分「下阵」和「空格子」。
            var hadKibo = !await _driver.IsSlotEmptyAsync(slotNumber, token);
            if (!await _driver.TapCellAsync(cell.Slot, token))
            {
                // 驱动已经判出这是空底座，压根没点：这个栏位算处理完，接着看左侧下一个。
                _context?.Log($"{cell.Page} 号第 {cell.Slot} 栏位是空栏位，不点，接着看左侧下一个栏位");
                _index++;
                continue;
            }
            var filled = !await _driver.IsSlotEmptyAsync(slotNumber, token);
            if (!filled && hadKibo)
            {
                // 点中正是该号位已上阵的那一只 → 被判「下阵」了；同一格再点一次就恢复上阵。
                _context?.Log($"{slotNumber} 号位点的是已上阵的同一只，被下阵了（空位图标得分 {_driver.SlotEmptyScore:0.00}），再点一次补回来");
                await _driver.TapCellAsync(cell.Slot, token);
                filled = !await _driver.IsSlotEmptyAsync(slotNumber, token);
            }
            _index++;
            if (!filled)
            {
                _context?.Log($"{cell.Page} 号第 {cell.Slot} 栏位点了号位仍然空着，当作空栏位继续看左侧下一个");
                continue;
            }
            _assignedCells[slotNumber] = cell;
            _assignedNames[slotNumber] = kiboName;
            _context?.Log($"{slotNumber} 号位上阵完成：{cell.Page} 号第 {cell.Slot} 栏位" +
                          (string.IsNullOrWhiteSpace(kiboName) ? "" : $"（{kiboName}）"));
            return true;
        }
        _context?.Log($"{slotNumber} 号位在剩余栏位里没找到可上阵的奇波");
        return false;
    }

    /// <summary>选中某个号位准备替换：点右侧奇波图标，必要时等替换页出现，并清掉页号缓存。</summary>
    private async Task OpenReplacePanelAsync(int slotNumber, CancellationToken token)
    {
        await _driver.TapReplaceSlotAsync(slotNumber, token);
        if (!_replacePageOpen)
        {
            await _driver.WaitForPageAsync(KiboFarmPage.KiboReplace, token);
            _replacePageOpen = true;
        }
        // 点右侧奇波图标后左侧会跳到「这只奇波所在的小屋」，所以页号必须重新确认，不能沿用上一次的。
        _currentKiboPage = 0;
    }

    /// <summary>
    /// 开始挑战前逐个号位复核：只看游戏状态——哪一位是空的就补上阵，
    /// 包括「从头到尾都没点中过」的号位（上一版会把这些直接跳过，结果带着空号位进关卡）。
    /// </summary>
    private async Task EnsureSlotsFilledAsync(TaskContext context, IReadOnlyList<KiboFarmPlan.FarmSlot> slots, CancellationToken token)
    {
        for (var slotNumber = 1; slotNumber <= KiboFarmPlan.GroupSize; slotNumber++)
        {
            if (_slotRetired[slotNumber]) continue;
            if (!await _driver.IsSlotEmptyAsync(slotNumber, token)) continue;
            if (_assignedCells[slotNumber] is not { } target)
            {
                // 这个号位还没装上任何奇波：继续用剩余栏位找一只，找不到就交给游戏的「编队未满」确认。
                context.Log($"{slotNumber} 号位还没有奇波，继续找下一个非空栏位补上");
                if (await FillSlotAsync(slotNumber, slots, token)) continue;
                context.Log($"警告：{slotNumber} 号位仍然没有奇波");
                continue;
            }
            context.Log($"{slotNumber} 号位是空的（空位图标得分 {_driver.SlotEmptyScore:0.00}；{target.Page} 号第 {target.Slot} 栏位没装上），重新上阵一次");
            for (var attempt = 1; attempt <= SlotRefillAttempts; attempt++)
            {
                // 重新点右侧奇波图标会把这号位的当前奇波卸下来，再点同一格就是重新上阵。
                await OpenReplacePanelAsync(slotNumber, token);
                _currentKiboPage = 0;
                await EnsurePageAsync(target.Page, token);
                await _driver.TapCellAsync(target.Slot, token);
                if (!await _driver.IsSlotEmptyAsync(slotNumber, token)) break;
                context.Log($"{slotNumber} 号位补上阵第 {attempt}/{SlotRefillAttempts} 次仍是空的");
            }
            if (await _driver.IsSlotEmptyAsync(slotNumber, token))
                context.Log($"警告：{slotNumber} 号位仍然空着（空位图标得分 {_driver.SlotEmptyScore:0.00}），这一组会带着空号位进关卡");
        }
    }

    /// <summary>
    /// 翻到目标面。列表会停在「当前上阵那只奇波」所在的页，事先不知道要翻几页；
    /// 按最短路径翻（可以绕过最后一页回到第 1 页），翻完再读一次页码确认。
    /// 读不到「奇波小屋N号」时强制向右翻，并在本次运行中只允许向右翻，避免整条流程瘫痪。
    /// </summary>
    private async Task EnsurePageAsync(int page, CancellationToken token)
    {
        for (var attempt = 0; attempt < MaxPageVerifyAttempts; attempt++)
        {
            var read = await _driver.ReadKiboPageNumberAsync(token);
            if (read is not { } current)
            {
                if (!_rightOnly)
                {
                    _rightOnly = true;
                    _context?.Log("读不到「奇波小屋N号」，本次运行改为只向右翻页");
                }
                else
                {
                    _context?.Log("仍读不到小屋名称，继续向右翻一页");
                }
                _currentKiboPage = 0;
                await _driver.TurnKiboPageAsync(true, token);
                continue;
            }
            if (current == page)
            {
                _currentKiboPage = page;
                return;
            }
            var right = (page - current + _pageCount) % _pageCount;
            var left = (current - page + _pageCount) % _pageCount;
            var forward = _rightOnly || right <= left;
            var steps = forward ? right : left;
            _context?.Log($"小屋 {current} 号 → {page} 号：向{(forward ? "右" : "左")}连续翻 {steps} 页" +
                          (_rightOnly ? "（本次运行只允许向右）" : ""));
            _currentKiboPage = 0;
            for (var turn = 0; turn < steps; turn++) await _driver.TurnKiboPageAsync(forward, token);
        }
        var final = await _driver.ReadKiboPageNumberAsync(token);
        if (final == page)
        {
            _currentKiboPage = page;
            return;
        }
        if (final is null)
        {
            // 名称读不出来时按「只向右」继续跑，比整条流程停下更有用；点错会在替换判据里被发现。
            _context?.Log("始终读不到小屋名称，按当前页继续执行");
            _currentKiboPage = page;
            return;
        }
        throw new NavigationException($"翻页后仍未到小屋 {page} 号（当前 {final}）。");
    }

    /// <summary>
    /// 按固定序列跑完设定轮次。每轮结束都用 ESC 打开暂停页：
    /// 只有「按一下 ESC 就出现暂停页」才算这一轮完成；补按过 ESC 或中途撞上挑战失败结算的那一轮
    /// 属于过程异常，不计入轮次、在暂停页点「重新挑战本间」重打一次。
    /// 重开后角色回到入场点，所以每轮都会重新前进一次；最后一轮正常结束后停在暂停页，
    /// 交给 <see cref="ExecuteAsync"/> 的退出关卡流程点「编队调整」。
    /// </summary>
    private async Task PlayRoundsAsync(TaskContext context, int assigned, int targetRounds, IReadOnlyList<string?> batchNames, CancellationToken token,
        KiboFarmPlan.FarmSlot groupStart, int roundsBefore)
    {
        var completed = 0;
        var recorded = 0;
        var anomalies = 0;
        string? saveError = null;
        var recorder = _atlasFilter ?? _historyFilter;
        var historyBroken = false;
        var namesText = string.Join("、", batchNames.Where(n => !string.IsNullOrWhiteSpace(n)));
        try
        {
            while (completed < targetRounds)
            {
                token.ThrowIfCancellationRequested();
                await PlayOneRoundAsync(assigned, token);
                var exit = await _driver.ExitRoundAsync(token);
                if (exit != KiboRoundExit.Normal)
                {
                    // 这一轮过程异常（ESC 被吞或关卡已结算），不计入轮次，重打。
                    if (++anomalies > MaxRoundAnomalies)
                        throw new NavigationException($"连续 {MaxRoundAnomalies} 轮过程异常（{exit}），已停止。");
                    context.Log($"本轮过程异常（{exit}），不计入轮次，重打（连续异常 {anomalies}/{MaxRoundAnomalies}）");
                    await _driver.TapRestartAsync(token);
                    await _driver.DismissLevelIntroAsync(token);
                    continue;
                }
                anomalies = 0;
                completed++;
                // 每完成一轮就把「这一组打到第几轮」落盘，中断后重开只需补打剩余轮次。
                SaveProgress(groupStart.Page, groupStart.Slot, Math.Min(_rounds, roundsBefore + completed));
                // 每完成一轮也立刻把这一轮次数写入速刷历史，图志进度界面按秒检查文件变化。
                if (recorder is not null && !historyBroken)
                {
                    if (recorder.RecordBatchCompleted(batchNames, 1))
                    {
                        recorded++;
                    }
                    else
                    {
                        historyBroken = true;
                        var historyError = $"本组已完成 {completed} 轮，但速刷历史未保存。请检查数据目录，重新扫描星临图志后再继续。";
                        context.Log($"{historyError} {namesText} {recorder.HistoryError}");
                        // 图鉴过滤模式靠速刷历史决定跳过与轮次，写不进去必须停；普通模式只是记录进度，不打断刷取。
                        if (_atlasFilter is not null)
                        {
                            saveError = historyError;
                            break;
                        }
                    }
                }
                context.Log($"第 {roundsBefore + completed}/{roundsBefore + targetRounds} 轮完成");
                if (completed >= targetRounds) break;
                await _driver.TapRestartAsync(token);
                await _driver.DismissLevelIntroAsync(token);
            }
        }
        finally
        {
            if (recorder is not null && !historyBroken)
            {
                // 兜底：正常情况下每轮已逐步写入，这里只补记尚未落盘的轮次并给出本组总结日志。
                var remainingRounds = completed - recorded;
                if (remainingRounds > 0 && !recorder.RecordBatchCompleted(batchNames, remainingRounds))
                {
                    var historyError = $"本组已完成 {completed} 轮，但速刷历史未保存。请检查数据目录，重新扫描星临图志后再继续。";
                    context.Log($"{historyError} {namesText} {recorder.HistoryError}");
                    if (_atlasFilter is not null) saveError ??= historyError;
                }
                else if (completed > 0)
                {
                    context.Log(string.IsNullOrEmpty(namesText)
                        ? $"已记录本组 {completed} 轮速刷历史"
                        : $"已记录速刷历史（+{completed} 轮）：{namesText}");
                }
            }
        }
        // Do not replace cancellation or a round failure with a persistence exception.
        if (saveError is not null) throw new InputUnavailableException(saveError);
    }

    /// <summary>打一轮：前进 → 奇波技 → 换 2 号位放技 → 换 3 号位放技。</summary>
    private async Task PlayOneRoundAsync(int assigned, CancellationToken token)
    {
        foreach (var step in KiboFarmSteps.Round(assigned))
        {
            switch (step.Kind)
            {
                case KiboFarmStepKind.HoldForward:
                    await _driver.HoldForwardAsync(step.HoldMilliseconds, token);
                    break;
                case KiboFarmStepKind.Skill:
                    await _driver.PressSkillAsync(token);
                    break;
                case KiboFarmStepKind.Switch:
                    await _driver.PressTeamSlotAsync(step.Slot, token);
                    break;
                default:
                    throw new NavigationException($"未登记的速刷动作：{step.Kind}");
            }
            if (step.WaitMilliseconds > 0) await _delay(step.WaitMilliseconds, token);
        }
    }
}
