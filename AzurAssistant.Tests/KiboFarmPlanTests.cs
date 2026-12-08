using AzurAssistant.Features.KiboFarm;

namespace AzurAssistant.Tests;

/// <summary>
/// <see cref="KiboFarmPlan"/> 的纯计算校验：栏位网格、跨面区间、分组、格心、小屋名称解析与参数校验。
/// 这些用例不依赖游戏画面，也不依赖素材目录。
/// </summary>
public sealed class KiboFarmPlanTests
{
    [Fact]
    public void 区间_同面不应跨页()
    {
        var range = KiboFarmPlan.Range(1, 1, 1, 3);

        Assert.Equal(3, range.Count);
        Assert.Equal(new KiboFarmPlan.FarmSlot(1, 1), range[0]);
        Assert.Equal(new KiboFarmPlan.FarmSlot(1, 3), range[2]);
    }

    [Fact]
    public void 跨面区间应在换页处连续()
    {
        KiboFarmPlan.FarmSlot[] expected =
        [
            new(1, 29), new(1, 30), new(2, 1), new(2, 2), new(2, 3),
        ];

        Assert.Equal(expected, KiboFarmPlan.Range(1, 29, 2, 3));
    }

    [Fact]
    public void 分组_5个栏位应切成3加2()
    {
        var batches = KiboFarmPlan.Batches(KiboFarmPlan.Range(1, 29, 2, 3));

        Assert.Equal(2, batches.Count);
        Assert.Equal(3, batches[0].Count);
        Assert.Equal(2, batches[1].Count);
    }

    [Fact]
    public void 全局编号应能还原为页与栏位()
    {
        var slot = KiboFarmPlan.FromGlobalIndex(31);

        Assert.Equal(2, slot.Page);
        Assert.Equal(1, slot.Slot);
    }

    [Theory]
    [InlineData(1, 0, 0)]
    [InlineData(5, 4, 0)]
    [InlineData(6, 0, 1)]
    [InlineData(30, 4, 5)]
    public void 栏位应按5列折行(int slot, int column, int row)
    {
        var cell = KiboFarmPlan.Cell(slot);

        Assert.Equal((column, row), cell);
    }

    [Fact]
    public void 格心坐标应按首格与间距换算()
    {
        // 7 号位 = 0 基第 2 行第 2 列。
        var center = KiboFarmPlan.CellCenter(7, firstX: 100, firstY: 200, columnStep: 40, rowStep: 50);

        Assert.Equal((140, 250), center);
    }

    [Theory]
    [InlineData("奇波小屋 3号", 3)]
    [InlineData("奇波小屋3号", 3)]
    [InlineData("奇波小屋 12 号", 12)]
    [InlineData("奇波小屋 １３号", 13)]
    public void 小屋名称应解析出页码(string name, int expected)
    {
        Assert.Equal(expected, KiboFarmPlan.ParsePageName(name));
    }

    [Theory]
    [InlineData("刷奇波 3号")]   // 玩家改过名字，前缀不再是「奇波小屋」
    [InlineData("奇波小屋")]      // 没有页码
    [InlineData("")]
    [InlineData(null)]
    public void 无法确定页码时应返回空(string? name)
    {
        Assert.Null(KiboFarmPlan.ParsePageName(name));
    }

    [Fact]
    public void 合法区间应通过校验()
    {
        Assert.Null(KiboFarmPlan.Validate(startPage: 1, startSlot: 1, endPage: 3, endSlot: 30, rounds: 10));
    }

    [Fact]
    public void 结束点早于起始点应被拒绝()
    {
        Assert.NotNull(KiboFarmPlan.Validate(startPage: 2, startSlot: 1, endPage: 1, endSlot: 30, rounds: 3));
    }

    [Fact]
    public void 页号越界应被拒绝()
    {
        Assert.NotNull(KiboFarmPlan.Validate(startPage: 0, startSlot: 1, endPage: 1, endSlot: 30, rounds: 3));
        Assert.NotNull(KiboFarmPlan.Validate(startPage: 1, startSlot: 1, endPage: KiboFarmPlan.MaxPage + 1, endSlot: 1, rounds: 3));
    }

    [Fact]
    public void 栏位越界应被拒绝()
    {
        Assert.NotNull(KiboFarmPlan.Validate(startPage: 1, startSlot: 0, endPage: 1, endSlot: 3, rounds: 3));
        Assert.NotNull(KiboFarmPlan.Validate(startPage: 1, startSlot: 1, endPage: 1, endSlot: KiboFarmPlan.SlotsPerPage + 1, rounds: 3));
    }

    [Fact]
    public void 轮次越界应被拒绝()
    {
        Assert.NotNull(KiboFarmPlan.Validate(startPage: 1, startSlot: 1, endPage: 1, endSlot: 30, rounds: KiboFarmPlan.MinRounds - 1));
        Assert.NotNull(KiboFarmPlan.Validate(startPage: 1, startSlot: 1, endPage: 1, endSlot: 30, rounds: KiboFarmPlan.MaxRounds + 1));
    }
}
