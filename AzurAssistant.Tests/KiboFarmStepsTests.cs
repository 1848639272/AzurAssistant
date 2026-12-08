using AzurAssistant.Features.KiboFarm;

namespace AzurAssistant.Tests;

/// <summary>
/// <see cref="KiboFarmSteps"/> 的局内循环序列：步数、顺序、时长与轮次拼接。
/// 时长按实机口径：前进 2.5 秒，每步之间只停 0.2 秒。
/// </summary>
public sealed class KiboFarmStepsTests
{
    [Fact]
    public void 一轮应为6步()
    {
        Assert.Equal(6, KiboFarmSteps.Round().Count);
    }

    [Fact]
    public void 动作顺序应符合设计()
    {
        KiboFarmStepKind[] expected =
        [
            KiboFarmStepKind.HoldForward, KiboFarmStepKind.Skill,
            KiboFarmStepKind.Switch, KiboFarmStepKind.Skill,
            KiboFarmStepKind.Switch, KiboFarmStepKind.Skill,
        ];

        Assert.Equal(expected, KiboFarmSteps.Round().Select(step => step.Kind));
    }

    [Fact]
    public void 开局应前进两点五秒且不再额外等待()
    {
        var first = KiboFarmSteps.Round()[0];

        Assert.Equal(2500, first.HoldMilliseconds);
        Assert.Equal(0, first.WaitMilliseconds);
    }

    [Fact]
    public void 应按2号位再3号位换人()
    {
        var round = KiboFarmSteps.Round();

        Assert.Equal(2, round[2].Slot);
        Assert.Equal(3, round[4].Slot);
    }

    [Fact]
    public void 每一步应带零点七秒冷却()
    {
        var round = KiboFarmSteps.Round();

        // 实机基础 0.2 秒 + 0.5 秒界面切换冷却。
        foreach (var step in round.Where(step => step.Kind != KiboFarmStepKind.HoldForward))
            Assert.Equal(700, step.WaitMilliseconds);
    }

    [Fact]
    public void 一轮耗时应为6000毫秒()
    {
        // 2500 前进 + 5×700 稳定等待
        Assert.Equal(6000, KiboFarmSteps.RoundMilliseconds());
    }

    [Fact]
    public void 应按轮次拼接序列()
    {
        Assert.Equal(6 * 3, KiboFarmSteps.Sequence(3).Count);
    }

    [Fact]
    public void 轮次越界应被拒绝()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => KiboFarmSteps.Sequence(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => KiboFarmSteps.Sequence(KiboFarmPlan.MaxRounds + 1));
    }
}
