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
    private bool _showNameChecked;
    /// <summary>补上阵最多重试几次。</summary>
    public const int SlotRefillAttempts = 2;

    public KiboFarmTask(Func<TaskContext, IKiboFarmDriver> createDriver,
        int startPage, int startSlot, int endPage, int endSlot, int rounds,
        Action<int, int>? onBatchDone = null, Func<int, CancellationToken, Task>? delay = null,
        int pageCount = 20,
        Func<TaskContext, CancellationToken, Task<KiboFarmAtlasFilter>>? prepareAtlasFilter = null)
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
    }

    /// <summary>离线校验用：直接给一个固定驱动。</summary>
    public KiboFarmTask(IKiboFarmDriver driver,
        int startPage, int startSlot, int endPage, int endSlot, int rounds,
        Action<int, int>? onBatchDone = null, Func<int, CancellationToken, Task>? delay = null,
        int pageCount = 20,
        Func<TaskContext, CancellationToken, Task<KiboFarmAtlasFilter>>? prepareAtlasFilter = null)
        : this(_ => driver, startPage, startSlot, endPage, endSlot, rounds, onBatchDone, delay, pageCount, prepareAtlasFilter) { }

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
        _atlasFilter = null;
        var slots = KiboFarmPlan.Range(_startPage, _startSlot, _endPage, _endSlot);
        context.Log($"星临图志速刷：小屋 {_startPage} 号第 {_startSlot} 栏位 → 小屋 {_endPage} 号第 {_endSlot} 栏位；" +
                    $"共 {slots.Count} 个栏位，每组 {_rounds} 轮" +
                    (_prepareAtlasFilter is null ? "" : "（已启用图鉴过滤模式）"));
        try
        {
            if (_prepareAtlasFilter is not null)
                _atlasFilter = await _prepareAtlasFilter(context, token);

            await EnterLevelDetailAsync(context, token);
            _index = 0;
            var batch = 0;
            while (_index < slots.Count)
            {
                token.ThrowIfCancellationRequested();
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
                if (batchRounds <= 0)
                {
                    context.Log("本组奇波均已达主动技上限，跳过本组");
                    if (_index < slots.Count)
                        _onBatchDone?.Invoke(slots[_index].Page, slots[_index].Slot);
                    continue;
                }
                if (_atlasFilter is not null && batchRounds < _rounds)
                    context.Log($"图鉴过滤模式：本组仅需 {batchRounds} 轮即可达上限（已从 {_rounds} 轮缩减）");

                await _driver.TapStartChallengeAsync(token);
                await _driver.DismissLevelIntroAsync(token);
                await PlayRoundsAsync(context, assigned, batchRounds, activeNames, token);
                await _driver.ReturnFromLevelAsync(token);
                await _driver.WaitForPageAsync(KiboFarmPage.LevelDetail, token);
                // 退出关卡后回到详情页，替换页已关闭，下一组要重新打开。
                _replacePageOpen = false;
                batch++;
                if (_index < slots.Count)
                {
                    _onBatchDone?.Invoke(slots[_index].Page, slots[_index].Slot);
                    context.Log($"已完成第 {batch} 组；下一组从 {slots[_index].Page} 号第 {slots[_index].Slot} 栏位继续");
                }
                else
                {
                    context.Log($"已完成第 {batch} 组；指定区间已刷完");
                }
            }
            return new(true, _atlasFilter is null
                ? $"星临图志速刷完成：共 {batch} 组、每组 {_rounds} 轮"
                : $"星临图志速刷完成：共 {batch} 组（已启用图鉴过滤模式）");
        }
        catch (NavigationException ex) { return new(false, ex.Message); }
        catch (InputUnavailableException ex) { return new(false, ex.Message); }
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
        if (_atlasFilter is not null && !_showNameChecked)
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
            if (_atlasFilter is not null)
            {
                if (!_cellNameCache.TryGetValue((cell.Page, cell.Slot), out kiboName))
                {
                    var rowNames = await _driver.ReadVisibleRowNamesAsync(cell.Slot, token);
                    foreach (var (c, name) in rowNames)
                        _cellNameCache[(cell.Page, c)] = name;
                    _cellNameCache.TryGetValue((cell.Page, cell.Slot), out kiboName);
                }
                if (_atlasFilter.ShouldSkip(kiboName, out _))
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
    private async Task PlayRoundsAsync(TaskContext context, int assigned, int targetRounds, IReadOnlyList<string?> batchNames, CancellationToken token)
    {
        var completed = 0;
        var anomalies = 0;
        string? saveError = null;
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
                context.Log($"第 {completed}/{targetRounds} 轮完成");
                if (completed >= targetRounds) break;
                await _driver.TapRestartAsync(token);
                await _driver.DismissLevelIntroAsync(token);
            }
        }
        finally
        {
            if (_atlasFilter is not null && completed > 0)
            {
                var namesText = string.Join("、", batchNames.Where(n => !string.IsNullOrWhiteSpace(n)));
                if (_atlasFilter.RecordBatchCompleted(batchNames, completed))
                {
                    context.Log(string.IsNullOrEmpty(namesText)
                        ? $"已记录本组 {completed} 轮速刷历史"
                        : $"已记录速刷历史（+{completed} 轮）：{namesText}");
                }
                else
                {
                    saveError = $"本组已完成 {completed} 轮，但速刷历史未保存。请检查数据目录，重新扫描星临图志后再继续。";
                    context.Log($"{saveError} {namesText} {_atlasFilter.HistoryError}");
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
