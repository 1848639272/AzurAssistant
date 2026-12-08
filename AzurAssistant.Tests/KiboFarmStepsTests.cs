using AzurAssistant.Features.KiboFarm;

namespace AzurAssistant.Tests;

/// <summary><see cref="KiboFarmSteps"/> 的局内循环序列：步数、顺序、时长与轮次拼接。</summary>
public sealed class KiboFarmStepsTests
{
    [Fact]
    public void 一轮应为8步()
    {
        Assert.Equal(8, KiboFarmSteps.Round().Count);
    }

    [Fact]
    public void 动作顺序应符合设计()
    {
        KiboFarmStepKind[] expected =
        [
            KiboFarmStepKind.HoldForward, KiboFarmStepKind.Skill,
            KiboFarmStepKind.Switch, KiboFarmStepKind.Skill,
            KiboFarmStepKind.Switch, KiboFarmStepKind.Skill,
            KiboFarmStepKind.Escape, KiboFarmStepKind.Restart,
        ];

        Assert.Equal(expected, KiboFarmSteps.Round().Select(step => step.Kind));
    }

    [Fact]
    public void 开局应前进3秒且不再额外等待()
    {
        var first = KiboFarmSteps.Round()[0];

        Assert.Equal(KiboFarmSteps.ForwardHoldMilliseconds, first.HoldMilliseconds);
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
    public void 各步应带稳定等待()
    {
        var round = KiboFarmSteps.Round();

        Assert.Equal(KiboFarmSteps.SkillWaitMilliseconds, round[1].WaitMilliseconds);
        Assert.Equal(KiboFarmSteps.SwitchWaitMilliseconds, round[2].WaitMilliseconds);
        Assert.Equal(KiboFarmSteps.MenuWaitMilliseconds, round[6].WaitMilliseconds);
        Assert.Equal(KiboFarmSteps.MenuWaitMilliseconds, round[7].WaitMilliseconds);
    }

    [Fact]
    public void 一轮耗时应为8000毫秒()
    {
        // 3000 前进 + 3×800 技能 + 2×500 换人 + 2×800 菜单 = 8000
        Assert.Equal(8000, KiboFarmSteps.RoundMilliseconds());
    }

    [Fact]
    public void 应按轮次拼接序列()
    {
        Assert.Equal(8 * 3, KiboFarmSteps.Sequence(3).Count);
    }

    [Fact]
    public void 轮次越界应被拒绝()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => KiboFarmSteps.Sequence(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => KiboFarmSteps.Sequence(KiboFarmPlan.MaxRounds + 1));
    }
}
