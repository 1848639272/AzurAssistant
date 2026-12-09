namespace AzurAssistant.Features.KiboFarm;

/// <summary>局内循环中的一步动作。</summary>
public enum KiboFarmStepKind
{
    /// <summary>按住前进键一段时间后释放。</summary>
    HoldForward,
    /// <summary>按奇波技键（默认 Q）。</summary>
    Skill,
    /// <summary>切换到指定队伍位置（1–3）。</summary>
    Switch,
}

/// <summary>
/// 一步动作：<paramref name="WaitMilliseconds"/> 是动作之后的稳定等待，
/// <paramref name="HoldMilliseconds"/> 仅按住类动作使用，<paramref name="Slot"/> 仅切换角色使用。
/// </summary>
public sealed record KiboFarmStep(KiboFarmStepKind Kind, int WaitMilliseconds, int HoldMilliseconds = 0, int Slot = 0);

/// <summary>
/// 深渊内一轮的动作序列（按实机走位实测：重开后角色回到入场点，所以每轮都要先前进）：
/// 前进 2.5 秒 → 按 Q → 换 2 号位按 Q → 换 3 号位按 Q，每一步之间只停 0.2 秒。
/// 重开（ESC →「重新挑战本间」）不在这里，由 <see cref="KiboFarmTask"/> 在轮次之间触发。
/// </summary>
public static class KiboFarmSteps
{
    /// <summary>开局前进时长；把角色带离入场位置，避免技能空放。</summary>
    public const int ForwardHoldMilliseconds = 2500;
    /// <summary>每一步之后的稳定等待：实机基础 0.2 秒，再留 0.5 秒冷却给界面切动画。</summary>
    public const int StepWaitMilliseconds = 700;

    /// <summary>一轮的完整序列；顺序即执行顺序。</summary>
    public static IReadOnlyList<KiboFarmStep> Round(int assigned = KiboFarmPlan.GroupSize)
    {
        if (assigned is < 1 or > KiboFarmPlan.GroupSize) throw new ArgumentOutOfRangeException(nameof(assigned));
        var steps = new List<KiboFarmStep>
        {
            new(KiboFarmStepKind.HoldForward, 0, ForwardHoldMilliseconds),
            new(KiboFarmStepKind.Skill, StepWaitMilliseconds)
        };
        for (var slot = 2; slot <= assigned; slot++)
        {
            steps.Add(new(KiboFarmStepKind.Switch, StepWaitMilliseconds, Slot: slot));
            steps.Add(new(KiboFarmStepKind.Skill, StepWaitMilliseconds));
        }
        return steps;
    }

    /// <summary>把若干轮拼接成一串动作。</summary>
    public static IReadOnlyList<KiboFarmStep> Sequence(int rounds)
    {
        if (rounds < KiboFarmPlan.MinRounds || rounds > KiboFarmPlan.MaxRounds)
            throw new ArgumentOutOfRangeException(nameof(rounds),
                $"轮次应在 {KiboFarmPlan.MinRounds} 至 {KiboFarmPlan.MaxRounds}。");
        var round = Round();
        var steps = new List<KiboFarmStep>(round.Count * rounds);
        for (var i = 0; i < rounds; i++) steps.AddRange(round);
        return steps;
    }

    /// <summary>一轮内固定动作的累计耗时（含各步稳定等待，不含重开后的关卡重载），用于估算循环开销。</summary>
    public static int RoundMilliseconds() => Round().Sum(step => step.WaitMilliseconds + step.HoldMilliseconds);
}
