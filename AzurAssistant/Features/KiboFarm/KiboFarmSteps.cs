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
    /// <summary>按 ESC 打开菜单。</summary>
    Escape,
    /// <summary>点击「重开」。</summary>
    Restart,
}

/// <summary>
/// 一步动作：<paramref name="WaitMilliseconds"/> 是动作之后的稳定等待，
/// <paramref name="HoldMilliseconds"/> 仅按住类动作使用，<paramref name="Slot"/> 仅切换角色使用。
/// </summary>
public sealed record KiboFarmStep(KiboFarmStepKind Kind, int WaitMilliseconds, int HoldMilliseconds = 0, int Slot = 0);

/// <summary>
/// 深渊内一轮的动作序列：前进 3 秒 → 奇波技 → 换 2 号位放技 → 换 3 号位放技 → ESC → 重开。
/// 每轮结束后由调用方等待关卡重载，再开始下一轮。
/// </summary>
public static class KiboFarmSteps
{
    /// <summary>开局前进时长；用于把角色带离入场位置，避免技能空放。</summary>
    public const int ForwardHoldMilliseconds = 3000;
    /// <summary>释放奇波技后的稳定等待。</summary>
    public const int SkillWaitMilliseconds = 800;
    /// <summary>切换角色后的稳定等待。</summary>
    public const int SwitchWaitMilliseconds = 500;
    /// <summary>打开菜单与点击重开之间的稳定等待。</summary>
    public const int MenuWaitMilliseconds = 800;

    /// <summary>一轮的完整序列；顺序即执行顺序。</summary>
    public static IReadOnlyList<KiboFarmStep> Round() =>
    [
        new(KiboFarmStepKind.HoldForward, 0, ForwardHoldMilliseconds),
        new(KiboFarmStepKind.Skill, SkillWaitMilliseconds),
        new(KiboFarmStepKind.Switch, SwitchWaitMilliseconds, Slot: 2),
        new(KiboFarmStepKind.Skill, SkillWaitMilliseconds),
        new(KiboFarmStepKind.Switch, SwitchWaitMilliseconds, Slot: 3),
        new(KiboFarmStepKind.Skill, SkillWaitMilliseconds),
        new(KiboFarmStepKind.Escape, MenuWaitMilliseconds),
        new(KiboFarmStepKind.Restart, MenuWaitMilliseconds),
    ];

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
