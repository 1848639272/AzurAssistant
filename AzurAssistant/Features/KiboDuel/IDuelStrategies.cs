namespace AzurAssistant.Features.KiboDuel;

/// <summary>编队阶段策略（大厅直接开打 / 进编辑补齐或优化）。</summary>
public interface ILineupStrategy
{
    LineupDecision Decide(DuelState state, KiboDuelRequest request);
}

/// <summary>首发选择策略。</summary>
public interface IStarterStrategy
{
    StarterDecision Decide(DuelState state, KiboDuelRequest request);
}

/// <summary>战斗出牌 / 投放 / 替换策略。</summary>
public interface IBattleStrategy
{
    BattleDecision Decide(DuelState state, KiboDuelRequest request);
}

/// <summary>结算后再战 / 退出策略。</summary>
public interface IPostMatchStrategy
{
    PostMatchDecision Decide(DuelState state, KiboDuelRequest request);
}

public sealed record KiboDuelStrategySet(
    ILineupStrategy Lineup,
    IStarterStrategy Starter,
    IBattleStrategy Battle,
    IPostMatchStrategy PostMatch)
{
    public static KiboDuelStrategySet CreateDefault(KiboDuelLayout layout) => new(
        new SequentialBoxLineupStrategy(layout),
        new HighestLevelStarterStrategy(),
        new LevelPriorityBattleStrategy(),
        new DefaultPostMatchStrategy());
}
