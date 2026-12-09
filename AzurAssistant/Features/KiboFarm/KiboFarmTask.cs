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
    /// <summary>补上阵最多重试几次。</summary>
    public const int SlotRefillAttempts = 2;

    public KiboFarmTask(Func<TaskContext, IKiboFarmDriver> createDriver,
        int startPage, int startSlot, int endPage, int endSlot, int rounds,
        Action<int, int>? onBatchDone = null, Func<int, CancellationToken, Task>? delay = null,
        int pageCount = 20)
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
    }

    /// <summary>离线校验用：直接给一个固定驱动。</summary>
    public KiboFarmTask(IKiboFarmDriver driver,
        int startPage, int startSlot, int endPage, int endSlot, int rounds,
        Action<int, int>? onBatchDone = null, Func<int, CancellationToken, Task>? delay = null,
        int pageCount = 20)
        : this(_ => driver, startPage, startSlot, endPage, endSlot, rounds, onBatchDone, delay, pageCount) { }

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
        var slots = KiboFarmPlan.Range(_startPage, _startSlot, _endPage, _endSlot);
        context.Log($"星临图志速刷：小屋 {_startPage} 号第 {_startSlot} 栏位 → 小屋 {_endPage} 号第 {_endSlot} 栏位；" +
                    $"共 {slots.Count} 个栏位，每组 {_rounds} 轮");
        try
        {
            await EnterLevelDetailAsync(context, token);
            _index = 0;
            var batch = 0;
            while (_index < slots.Count)
            {
                token.ThrowIfCancellationRequested();
                var assigned = 0;
                Array.Clear(_assignedCells);
                for (var slotNumber = 1; slotNumber <= KiboFarmPlan.GroupSize && _index < slots.Count; slotNumber++)
                    if (await FillSlotAsync(slotNumber, slots, token)) assigned++;
                if (assigned == 0)
                {
                    context.Log("剩余栏位都是空格子，速刷结束");
                    break;
                }
                // 开始挑战前逐个号位复核：点同一只已上阵的奇波会被判为「下阵」，
                // 只要发现哪个号位空了，就按它原本该上阵的那一格重新上阵一次，避免空着进关卡。
                await EnsureSlotsFilledAsync(context, token);
                await _driver.TapStartChallengeAsync(token);
                await _driver.DismissLevelIntroAsync(token);
                await PlayRoundsAsync(context, assigned, token);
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
            return new(true, $"星临图志速刷完成：共 {batch} 组、每组 {_rounds} 轮");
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
    /// 把指定栏位的奇波替换到号位；返回是否替换生效（空格子返回 false）。
    /// 顺序是：点右侧该号位的小奇波图标 → 左侧弹出替换窗口 → 确认页码 → 点左侧栏位上阵。
    /// </summary>
    /// <summary>
    /// 给一个号位选一只奇波：点一次右侧奇波图标，然后在左侧按顺序看栏位。
    /// 遇到空栏位就在左侧接着看下一个，不重新点右侧图标（一页只有几只奇波时能省几十次点击）。
    /// 返回是否真的上阵成功。
    /// </summary>
    private async Task<bool> FillSlotAsync(int slotNumber, IReadOnlyList<KiboFarmPlan.FarmSlot> slots, CancellationToken token)
    {
        await _driver.TapReplaceSlotAsync(slotNumber, token);
        if (!_replacePageOpen)
        {
            await _driver.WaitForPageAsync(KiboFarmPage.KiboReplace, token);
            _replacePageOpen = true;
        }
        // 关键：点右侧奇波图标后左侧列表会跳到「这只奇波所在的小屋」，不一定是我们上次确认过的那一面，
        // 所以每次换号位都必须重新读小屋号，不能沿用上一次的结果。
        _currentKiboPage = 0;
        // 号位图标只在真的点中栏位后才会变，所以每次点击后取一次就够。
        var current = await _driver.SampleSlotIconAsync(slotNumber, token);
        while (_index < slots.Count)
        {
            token.ThrowIfCancellationRequested();
            var cell = slots[_index];
            // 目标在别的面时才翻页；同一面连续看几个栏位时不重复读页码（省掉不少 OCR）。
            if (_currentKiboPage != cell.Page) await EnsurePageAsync(cell.Page, token);
            if (!await _driver.TapCellAsync(cell.Slot, token))
            {
                // 空栏位：这个栏位算处理完了，直接在左侧看下一个栏位。
                _context?.Log($"{cell.Page} 号第 {cell.Slot} 栏位是空的，接着看左侧下一个栏位");
                _index++;
                continue;
            }
            var after = await _driver.SampleSlotIconAsync(slotNumber, token);
            if (string.Equals(current, after, StringComparison.Ordinal))
            {
                _context?.Log($"{cell.Page} 号第 {cell.Slot} 栏位点了号位也没变化，接着看左侧下一个栏位");
                _index++;
                continue;
            }
            current = after;
            _index++;
            _assignedCells[slotNumber] = cell;
            if (await _driver.IsSlotEmptyAsync(slotNumber, token))
            {
                // 点下去之后号位变空了：说明点的正是该号位已有的同一只，这会被判为「下阵」。
                // 再点一次把它补回上阵状态。
                _context?.Log($"{slotNumber} 号位点的是已上阵的同一只，被下阵了，再点一次补回来");
                await _driver.TapCellAsync(cell.Slot, token);
                return !await _driver.IsSlotEmptyAsync(slotNumber, token);
            }
            _context?.Log($"{slotNumber} 号位上阵完成：{cell.Page} 号第 {cell.Slot} 栏位");
            return true;
        }
        return false;
    }

    /// <summary>
    /// 开始挑战前复核三个号位：只要发现哪一位是空的（典型原因是「点中的正是该号位已上阵的同一只」
    /// 被判成下阵、或那一位压根没点上），就按它原本该上阵的那一格重新上阵一次。
    /// </summary>
    private async Task EnsureSlotsFilledAsync(TaskContext context, CancellationToken token)
    {
        for (var slotNumber = 1; slotNumber <= KiboFarmPlan.GroupSize; slotNumber++)
        {
            var cell = _assignedCells[slotNumber];
            if (cell is not { } target) continue;
            if (!await _driver.IsSlotEmptyAsync(slotNumber, token)) continue;
            context.Log($"{slotNumber} 号位是空的（{target.Page} 号第 {target.Slot} 栏位没装上），重新上阵一次");
            for (var attempt = 1; attempt <= SlotRefillAttempts; attempt++)
            {
                // 重新点右侧奇波图标会把这号位的当前奇波卸下来，再点同一格就是重新上阵。
                await _driver.TapReplaceSlotAsync(slotNumber, token);
                _currentKiboPage = 0;
                await EnsurePageAsync(target.Page, token);
                await _driver.TapCellAsync(target.Slot, token);
                if (!await _driver.IsSlotEmptyAsync(slotNumber, token)) break;
                context.Log($"{slotNumber} 号位补上阵第 {attempt}/{SlotRefillAttempts} 次仍是空的");
            }
            if (await _driver.IsSlotEmptyAsync(slotNumber, token))
                context.Log($"警告：{slotNumber} 号位仍然空着，这一组会带着空号位进关卡");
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
    private async Task PlayRoundsAsync(TaskContext context, int assigned, CancellationToken token)
    {
        var completed = 0;
        var anomalies = 0;
        while (completed < _rounds)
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
            context.Log($"第 {completed}/{_rounds} 轮完成");
            if (completed >= _rounds) break;
            await _driver.TapRestartAsync(token);
            await _driver.DismissLevelIntroAsync(token);
        }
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
