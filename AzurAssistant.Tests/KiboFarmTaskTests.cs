using AzurAssistant.Contracts;
using AzurAssistant.Features.KiboFarm;

namespace AzurAssistant.Tests;

/// <summary>
/// <see cref="KiboFarmTask"/> 的状态机校验：用 <see cref="FakeKiboDriver"/> 记录调用，
/// 检查页面链路、替换顺序、局内循环次数、空格子顺延、翻页与失败提示。
/// </summary>
public sealed class KiboFarmTaskTests
{
    private static readonly Func<int, CancellationToken, Task> NoDelay = static (_, _) => Task.CompletedTask;

    // 状态机不使用 Frames/Input，只通过 driver 出画面与输入。
    private static readonly TaskContext Context = new(null!, null!, static _ => { });

    private static KiboFarmTask NewTask(
        FakeKiboDriver driver, (int Page, int Slot) from, (int Page, int Slot) to, int rounds,
        Action<int, int>? onBatchDone = null) =>
        new(driver, from.Page, from.Slot, to.Page, to.Slot, rounds, onBatchDone, NoDelay);

    [Fact]
    public async Task 正常一组应成功()
    {
        var driver = new FakeKiboDriver();

        var result = await NewTask(driver, (1, 1), (1, 3), rounds: 3).ExecuteAsync(Context, CancellationToken.None);

        Assert.True(result.Success, result.Message);
    }

    [Fact]
    public async Task 进入关卡详情应交给驱动按当前页面推进()
    {
        var driver = new FakeKiboDriver();

        await NewTask(driver, (1, 1), (1, 3), rounds: 1).ExecuteAsync(Context, CancellationToken.None);

        // 状态机只要求「停在详情页」，怎么走到那儿由驱动按当前画面决定。
        Assert.Equal(1, driver.Count("ensure:" + KiboFarmPage.LevelDetail));
        // 退出关卡后再确认一次详情页。
        Assert.Equal(1, driver.Count("wait:" + KiboFarmPage.LevelDetail));
    }

    [Fact]
    public async Task 首次替换应先打开替换页()
    {
        var driver = new FakeKiboDriver();

        await NewTask(driver, (1, 1), (1, 3), rounds: 1).ExecuteAsync(Context, CancellationToken.None);

        // 一组只打开一次替换页，之后三个号位都在同一页上换。
        Assert.Equal(1, driver.Count("wait:" + KiboFarmPage.KiboReplace));
    }

    [Fact]
    public async Task 空栏位应被跳过并顺延()
    {
        var driver = new FakeKiboDriver();
        driver.EmptyCells.Add(1);

        var result = await NewTask(driver, (1, 1), (1, 3), rounds: 1).ExecuteAsync(Context, CancellationToken.None);

        Assert.True(result.Success, result.Message);
        // 1 号栏位空着：先试 1（跳过），顺延到 2、3 各上一只，仍然只进一次关卡。
        Assert.Equal(1, driver.Count("cell:1"));
        Assert.Equal(1, driver.Count("cell:2"));
        Assert.Equal(1, driver.Count("cell:3"));
        Assert.Equal(1, driver.Count("start"));
    }

    [Fact]
    public async Task 点到已上阵的同一只时应补回来而不是留在下阵状态()
    {
        var driver = new FakeKiboDriver();
        // 模拟断点续跑：1 号位已经上阵的是 1 号栏位那只。
        driver.Icons[1] = "icon-1";

        var result = await NewTask(driver, (1, 1), (1, 3), rounds: 1).ExecuteAsync(Context, CancellationToken.None);

        Assert.True(result.Success, result.Message);
        // 第一只被点成下阵后补点一次，最终 1 号位仍应上阵。
        Assert.Equal(2, driver.Count("cell:1"));
        Assert.Equal("icon-1", driver.Icons[1]);
    }

    [Fact]
    public async Task 每个号位都应先点右侧再点左侧上阵()
    {
        var driver = new FakeKiboDriver();

        await NewTask(driver, (1, 1), (1, 3), rounds: 1).ExecuteAsync(Context, CancellationToken.None);

        // 正确顺序：点右侧号位 → 左侧弹窗 → 点左侧栏位，三个号位各走一遍。
        foreach (var slot in new[] { 1, 2, 3 })
        {
            Assert.Equal(1, driver.Count("select:" + slot));
            Assert.Equal(1, driver.Count("cell:" + slot));
        }
    }

    [Fact]
    public async Task 一组应进出关卡各一次()
    {
        var driver = new FakeKiboDriver();

        await NewTask(driver, (1, 1), (1, 3), rounds: 1).ExecuteAsync(Context, CancellationToken.None);

        // 一组只进出关卡一次，轮次在关卡内循环。
        Assert.Equal(1, driver.Count("start"));
        Assert.Equal(1, driver.Count("return"));
    }

    [Fact]
    public async Task 三轮应放九次奇波技()
    {
        var driver = new FakeKiboDriver();

        await NewTask(driver, (1, 1), (1, 3), rounds: 3).ExecuteAsync(Context, CancellationToken.None);

        // 每个号位每轮一次，3 个号位 × 3 轮。
        Assert.Equal(9, driver.Count("skill"));
    }

    [Fact]
    public async Task 每轮应换2号位与3号位各一次()
    {
        var driver = new FakeKiboDriver();

        await NewTask(driver, (1, 1), (1, 3), rounds: 3).ExecuteAsync(Context, CancellationToken.None);

        Assert.Equal(3, driver.Count("team:2"));
        Assert.Equal(3, driver.Count("team:3"));
    }

    [Fact]
    public async Task 轮次之间应重开而最后一轮停在暂停页()
    {
        var driver = new FakeKiboDriver();

        await NewTask(driver, (1, 1), (1, 3), rounds: 3).ExecuteAsync(Context, CancellationToken.None);

        // 每轮结束都要按一次 ESC 确认暂停页；重开只发生在前两轮之后。
        Assert.Equal(3, driver.Count("esc"));
        Assert.Equal(2, driver.Count("restart"));
        // 首次进入 + 两次重开，各要关一次开场横幅。
        Assert.Equal(3, driver.Count("intro"));
    }

    [Theory]
    [InlineData(KiboRoundExit.EscapeRetried)]
    [InlineData(KiboRoundExit.DefeatRecovered)]
    public async Task 过程异常的一轮应重打且不计数(KiboRoundExit anomaly)
    {
        var driver = new FakeKiboDriver();
        driver.PendingExits.Enqueue(anomaly);

        var result = await NewTask(driver, (1, 1), (1, 3), rounds: 2).ExecuteAsync(Context, CancellationToken.None);

        Assert.True(result.Success, result.Message);
        // 2 轮目标 + 1 轮异常重打 = 打了 3 轮、放了 9 次技。
        Assert.Equal(9, driver.Count("skill"));
        Assert.Equal(3, driver.Count("esc"));
        Assert.Equal(2, driver.Count("restart"));
    }

    [Fact]
    public async Task 连续异常超过上限应停止()
    {
        var driver = new FakeKiboDriver();
        for (var i = 0; i <= KiboFarmTask.MaxRoundAnomalies; i++) driver.PendingExits.Enqueue(KiboRoundExit.EscapeRetried);

        var result = await NewTask(driver, (1, 1), (1, 3), rounds: 2).ExecuteAsync(Context, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("过程异常", result.Message);
        Assert.Equal(KiboFarmTask.MaxRoundAnomalies, driver.Count("restart"));
    }

    [Fact]
    public async Task 正常一轮后应清空连续异常计数()
    {
        var driver = new FakeKiboDriver();
        // 两轮异常 → 一轮正常 → 再两轮异常：若不重置计数，第二次就会撞上限而中止。
        driver.PendingExits.Enqueue(KiboRoundExit.EscapeRetried);
        driver.PendingExits.Enqueue(KiboRoundExit.EscapeRetried);
        driver.PendingExits.Enqueue(KiboRoundExit.Normal);
        driver.PendingExits.Enqueue(KiboRoundExit.EscapeRetried);
        driver.PendingExits.Enqueue(KiboRoundExit.EscapeRetried);

        var result = await NewTask(driver, (1, 1), (1, 3), rounds: 3).ExecuteAsync(Context, CancellationToken.None);

        Assert.True(result.Success, result.Message);
        // 中间夹着正常轮次，两次孤立的异常不该累加到「连续异常」上限。
        Assert.Equal(7, driver.Count("esc"));
        Assert.Equal(21, driver.Count("skill"));
    }

    [Fact]
    public async Task 每轮前进时长应固定()
    {
        var driver = new FakeKiboDriver();

        await NewTask(driver, (1, 1), (1, 3), rounds: 3).ExecuteAsync(Context, CancellationToken.None);

        Assert.Equal(3, driver.CountPrefix("forward:"));
        Assert.Equal(3, driver.Count("forward:" + KiboFarmSteps.ForwardHoldMilliseconds));
    }

    [Fact]
    public async Task 空格子应顺延到下一个栏位()
    {
        var driver = new FakeKiboDriver();
        driver.EmptyCells.Add(2);

        var result = await NewTask(driver, (1, 1), (1, 3), rounds: 2).ExecuteAsync(Context, CancellationToken.None);

        Assert.True(result.Success, result.Message);
        // 2 号格空了，多试一个栏位才凑齐一组，但只需进一次关卡。
        Assert.Equal(1, driver.Count("start"));
        Assert.True(driver.CountPrefix("cell:") >= 3);
    }

    [Fact]
    public async Task 栏位全空应直接结束()
    {
        var driver = new FakeKiboDriver();
        for (var slot = 1; slot <= KiboFarmPlan.SlotsPerPage; slot++) driver.EmptyCells.Add(slot);

        var result = await NewTask(driver, (1, 1), (1, 30), rounds: 3).ExecuteAsync(Context, CancellationToken.None);

        Assert.True(result.Success, result.Message);
        Assert.Equal(0, driver.Count("start"));
        Assert.Contains("0 组", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 跨面应自动翻页()
    {
        var driver = new FakeKiboDriver();

        var result = await NewTask(driver, (1, 30), (2, 2), rounds: 1).ExecuteAsync(Context, CancellationToken.None);

        Assert.True(result.Success, result.Message);
        Assert.True(driver.Count("turn:+") >= 1, "应向后翻页");
        Assert.Equal(1, driver.Count("cell:30"));
        Assert.Equal(1, driver.Count("cell:1"));
        Assert.Equal(1, driver.Count("cell:2"));
    }

    [Fact]
    public async Task 读不到面号时改为只向右翻并继续执行()
    {
        var driver = new FakeKiboDriver { PageNumberReadable = false };

        var result = await NewTask(driver, (1, 1), (1, 3), rounds: 1).ExecuteAsync(Context, CancellationToken.None);

        // 名称读不出来时不再直接失败：强制向右翻，且本次运行只向右翻。
        Assert.True(driver.Count("turn:+") >= 3, $"应向右翻页，实际 {driver.Count("turn:+")}");
        Assert.Equal(0, driver.Count("turn:-"));
        Assert.True(result.Success, result.Message);
    }

    [Fact]
    public async Task 翻页应走最短路径并支持环绕()
    {
        // 当前 19 号，要去 2 号：直接往左要 17 页，绕过末页往右只要 3 页。
        var driver = new FakeKiboDriver { CurrentPage = 19, PageCount = 20 };

        var result = await NewTask(driver, (2, 1), (2, 3), rounds: 1).ExecuteAsync(Context, CancellationToken.None);

        Assert.True(result.Success, result.Message);
        Assert.Equal(3, driver.Count("turn:+"));
        Assert.Equal(0, driver.Count("turn:-"));
    }

    [Fact]
    public async Task 就近时也可以向左翻页()
    {
        // 当前 9 号，要去 2 号：向右 13 页，向左 7 页，应选向左。
        var driver = new FakeKiboDriver { CurrentPage = 9, PageCount = 20 };

        var result = await NewTask(driver, (2, 1), (2, 3), rounds: 1).ExecuteAsync(Context, CancellationToken.None);

        Assert.True(result.Success, result.Message);
        Assert.Equal(7, driver.Count("turn:-"));
        Assert.Equal(0, driver.Count("turn:+"));
    }

    [Fact]
    public async Task 进度回调应报告下一组起点()
    {
        var driver = new FakeKiboDriver();
        var progress = new List<(int Page, int Slot)>();

        await NewTask(driver, (1, 1), (1, 4), rounds: 1, onBatchDone: (page, slot) => progress.Add((page, slot)))
            .ExecuteAsync(Context, CancellationToken.None);

        // 1-4 只有一组（1,2,3），下一组起点是 4。
        var next = Assert.Single(progress);
        Assert.Equal(1, next.Page);
        Assert.Equal(4, next.Slot);
    }

    [Fact]
    public async Task 参数非法应直接返回且不碰画面()
    {
        var driver = new FakeKiboDriver();
        var task = new KiboFarmTask(driver, 1, 1, 1, 3, rounds: 0, null, NoDelay);
        Assert.NotNull(task.ValidationError);

        var result = await task.ExecuteAsync(Context, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Empty(driver.Calls);
    }

    [Fact]
    public async Task 目标面在当前面之前应向前翻页()
    {
        // 小屋停在 3 号，区间从 1 号开始，需要往回翻两次。
        var driver = new FakeKiboDriver { CurrentPage = 3 };

        var result = await NewTask(driver, (1, 1), (1, 3), rounds: 1).ExecuteAsync(Context, CancellationToken.None);

        Assert.True(result.Success, result.Message);
        Assert.Equal(2, driver.Count("turn:-"));
        Assert.Equal(0, driver.Count("turn:+"));
    }

    [Fact]
    public async Task 需要连翻多页时应能到达()
    {
        // 小屋停在 1 号，区间从 6 号开始：要连翻 5 页，不能因为翻页次数多就放弃。
        var driver = new FakeKiboDriver { CurrentPage = 1 };

        var result = await NewTask(driver, (6, 1), (6, 3), rounds: 1).ExecuteAsync(Context, CancellationToken.None);

        Assert.True(result.Success, result.Message);
        Assert.Equal(5, driver.Count("turn:+"));
        Assert.Equal(1, driver.Count("start"));
    }

    [Fact]
    public async Task 取消应立即停止且不进关卡()
    {
        var driver = new FakeKiboDriver();
        using var source = new CancellationTokenSource();
        await source.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            NewTask(driver, (1, 1), (1, 30), rounds: 1).ExecuteAsync(Context, source.Token));

        Assert.Equal(0, driver.Count("start"));
    }

    [Fact]
    public async Task 每三个栏位应进出关卡一次()
    {
        var driver = new FakeKiboDriver();

        var result = await NewTask(driver, (1, 1), (1, 6), rounds: 2).ExecuteAsync(Context, CancellationToken.None);

        Assert.True(result.Success, result.Message);
        Assert.Equal(2, driver.Count("start"));
        Assert.Equal(2, driver.Count("return"));
        Assert.Equal(6, driver.CountPrefix("cell:"));
        // 2 组 × 2 轮 × 3 个号位各一次技能。
        Assert.Equal(12, driver.Count("skill"));
    }

    [Fact]
    public async Task 末组不足三只也应进关卡()
    {
        var driver = new FakeKiboDriver();

        var result = await NewTask(driver, (1, 1), (1, 4), rounds: 1).ExecuteAsync(Context, CancellationToken.None);

        Assert.True(result.Success, result.Message);
        // 第一组 1/2/3，第二组只剩 4，仍要单独进一次关卡。
        Assert.Equal(2, driver.Count("start"));
        Assert.Equal(4, driver.CountPrefix("cell:"));
    }
}
