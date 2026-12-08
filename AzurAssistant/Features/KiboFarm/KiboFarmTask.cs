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
    private readonly Func<TaskContext, IKiboFarmDriver> _createDriver;
    private readonly int _startPage;
    private readonly int _startSlot;
    private readonly int _endPage;
    private readonly int _endSlot;
    private readonly int _rounds;
    private readonly Action<int, int>? _onBatchDone;
    private readonly Func<int, CancellationToken, Task> _delay;
    private IKiboFarmDriver _driver = null!;
    private bool _replacePageOpen;

    public KiboFarmTask(Func<TaskContext, IKiboFarmDriver> createDriver,
        int startPage, int startSlot, int endPage, int endSlot, int rounds,
        Action<int, int>? onBatchDone = null, Func<int, CancellationToken, Task>? delay = null)
    {
        _createDriver = createDriver ?? throw new ArgumentNullException(nameof(createDriver));
        _startPage = startPage;
        _startSlot = startSlot;
        _endPage = endPage;
        _endSlot = endSlot;
        _rounds = rounds;
        _onBatchDone = onBatchDone;
        _delay = delay ?? (static (ms, ct) => Task.Delay(ms, ct));
    }

    /// <summary>离线校验用：直接给一个固定驱动。</summary>
    public KiboFarmTask(IKiboFarmDriver driver,
        int startPage, int startSlot, int endPage, int endSlot, int rounds,
        Action<int, int>? onBatchDone = null, Func<int, CancellationToken, Task>? delay = null)
        : this(_ => driver, startPage, startSlot, endPage, endSlot, rounds, onBatchDone, delay) { }

    public string Id => "kibo-farm";
    public string Name => "星临图志速刷";

    /// <summary>参数不合法时的提示；null 表示可以启动。</summary>
    public string? ValidationError => KiboFarmPlan.Validate(_startPage, _startSlot, _endPage, _endSlot, _rounds);

    public async Task<TaskResult> ExecuteAsync(TaskContext context, CancellationToken token)
    {
        if (ValidationError is { } error) return new(false, error);
        _driver = _createDriver(context);
        _replacePageOpen = false;
        var slots = KiboFarmPlan.Range(_startPage, _startSlot, _endPage, _endSlot);
        context.Log($"星临图志速刷：小屋 {_startPage} 号第 {_startSlot} 栏位 → 小屋 {_endPage} 号第 {_endSlot} 栏位；" +
                    $"共 {slots.Count} 个栏位，每组 {_rounds} 轮");
        try
        {
            await EnterLevelDetailAsync(context, token);
            var index = 0;
            var batch = 0;
            while (index < slots.Count)
            {
                token.ThrowIfCancellationRequested();
                var assigned = 0;
                for (var slotNumber = 1; slotNumber <= KiboFarmPlan.GroupSize && index < slots.Count; slotNumber++)
                {
                    // 同一号位可能连续遇到空格子；逐个栏位顺延，直到替换生效或区间用完。
                    var placed = false;
                    while (!placed && index < slots.Count)
                    {
                        placed = await ReplaceAsync(slotNumber, slots[index], token);
                        index++;
                    }
                    if (placed) assigned++;
                }
                if (assigned == 0)
                {
                    context.Log("剩余栏位都是空格子，速刷结束");
                    break;
                }
                await _driver.TapStartChallengeAsync(token);
                await _driver.DismissLevelIntroAsync(token);
                await PlayRoundsAsync(context, token);
                await _driver.ReturnFromLevelAsync(token);
                await _driver.WaitForPageAsync(KiboFarmPage.LevelDetail, token);
                // 退出关卡后回到详情页，替换页已关闭，下一组要重新打开。
                _replacePageOpen = false;
                batch++;
                if (index < slots.Count)
                {
                    _onBatchDone?.Invoke(slots[index].Page, slots[index].Slot);
                    context.Log($"已完成第 {batch} 组；下一组从 {slots[index].Page} 号第 {slots[index].Slot} 栏位继续");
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
    /// 从大世界走到「塑流圆影 I 详情页」：
    /// 委托 → 星协集会 → 日渡尘影 → 副本总选 → 塑流圆影列表 → 向左滑动 → 塑流圆影 I。
    /// </summary>
    private async Task EnterLevelDetailAsync(TaskContext context, CancellationToken token)
    {
        await _driver.TapCommissionEntryAsync(token);
        await _driver.WaitForPageAsync(KiboFarmPage.Commission, token);
        await _driver.TapEntryAsync(KiboFarmPage.StarMeeting, token);
        await _driver.WaitForPageAsync(KiboFarmPage.StarMeeting, token);
        await _driver.TapEntryAsync(KiboFarmPage.DuskShadow, token);
        await _driver.WaitForPageAsync(KiboFarmPage.DuskShadow, token);
        // 日渡尘影默认落在汐变圆影，要先返回副本总选页。
        await _driver.TapEntryAsync(KiboFarmPage.DuskShadowHome, token);
        await _driver.WaitForPageAsync(KiboFarmPage.DuskShadowHome, token);
        await _driver.TapEntryAsync(KiboFarmPage.PlasticShadow, token);
        await _driver.WaitForPageAsync(KiboFarmPage.PlasticShadow, token);
        // 列表默认停在 III–VII，向左滑动才能露出塑流圆影 I。
        await _driver.SwipeLevelListAsync(token);
        await _driver.TapEntryAsync(KiboFarmPage.LevelDetail, token);
        await _driver.WaitForPageAsync(KiboFarmPage.LevelDetail, token);
        context.Log("已进入塑流圆影 I 关卡详情页");
    }

    /// <summary>把指定栏位的奇波替换到号位；返回是否替换生效（空格子返回 false）。</summary>
    private async Task<bool> ReplaceAsync(int slotNumber, KiboFarmPlan.FarmSlot cell, CancellationToken token)
    {
        await OpenReplacePageAsync(slotNumber, token);
        await EnsurePageAsync(cell.Page, token);
        var before = await _driver.SampleSlotIconAsync(slotNumber, token);
        await _driver.TapReplaceSlotAsync(slotNumber, token);
        await _driver.TapCellAsync(cell.Slot, token);
        var after = await _driver.SampleSlotIconAsync(slotNumber, token);
        // 号位图标没有变化就说明该栏位是空格子，判据只看图标前后差异。
        return !string.Equals(before, after, StringComparison.Ordinal);
    }

    /// <summary>首次替换要先点号位的小奇波图标把替换页打开。</summary>
    private async Task OpenReplacePageAsync(int slotNumber, CancellationToken token)
    {
        if (_replacePageOpen) return;
        await _driver.TapReplaceSlotAsync(slotNumber, token);
        await _driver.WaitForPageAsync(KiboFarmPage.KiboReplace, token);
        _replacePageOpen = true;
    }

    /// <summary>翻到目标面；连续翻页仍未到位则抛异常。</summary>
    private async Task EnsurePageAsync(int page, CancellationToken token)
    {
        for (var attempt = 0; attempt < MaxPageTurnAttempts; attempt++)
        {
            var current = await _driver.ReadKiboPageNumberAsync(token)
                ?? throw new NavigationException("读不到奇波小屋面号，请确认小屋名称未被修改。");
            if (current == page) return;
            await _driver.TurnKiboPageAsync(page > current, token);
        }
        var final = await _driver.ReadKiboPageNumberAsync(token);
        if (final == page) return;
        throw new NavigationException($"连续翻页 {MaxPageTurnAttempts} 次仍未到小屋 {page} 号（当前 {final?.ToString() ?? "读不到"}）。");
    }

    /// <summary>
    /// 按固定序列跑完设定轮次。轮与轮之间用 ESC →「重新挑战本间」重开，
    /// 重开后角色回到入场点，所以每轮都会重新前进一次。
    /// </summary>
    private async Task PlayRoundsAsync(TaskContext context, CancellationToken token)
    {
        for (var round = 1; round <= _rounds; round++)
        {
            token.ThrowIfCancellationRequested();
            foreach (var step in KiboFarmSteps.Round())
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
            context.Log($"第 {round}/{_rounds} 轮完成");
            if (round >= _rounds) break;
            await _driver.PressEscapeAsync(token);
            await _driver.TapRestartAsync(token);
            await _driver.DismissLevelIntroAsync(token);
        }
    }
}
