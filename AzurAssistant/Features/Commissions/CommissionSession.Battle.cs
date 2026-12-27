using AzurAssistant.Contracts;
using static AzurAssistant.Features.Commissions.CommissionPage;

namespace AzurAssistant.Features.Commissions;

/// <summary>Tracks uninterrupted objective evidence for one challenge, including two fresh checks after the grace period.</summary>
internal sealed class DungeonEntryGate(TimeSpan window)
{
    private FrameSnapshot? _last;
    private DungeonGoal _goal;
    private TimeSpan _start;
    private int _generation;
    public bool Ready { get; private set; }

    public void Reset() { _last = null; Ready = false; }

    internal void Observe(CommissionFrame current, TimeSpan elapsed, int generation)
    {
        var hud = current.Ui.Dungeon;
        var frame = current.Frame;
        if (current.Ui.Page is not (Investigation or DungeonCombat) || current.Ui.AutoRunning
            || hud is not { Native: NativeBattle.Absent, Goal: DungeonGoal.Investigate or DungeonGoal.Fight })
        { Reset(); return; }
        if (_last is null || _generation != generation || _goal != hud.Goal || !_last.SameViewport(frame)
            || frame.Id <= _last.Id || frame.SystemTimestamp <= _last.SystemTimestamp
            || frame.SystemTimestamp - _last.SystemTimestamp > TimeSpan.FromSeconds(1))
            _start = elapsed;
        _last = frame;
        _goal = hud.Goal;
        _generation = generation;
        // WaitAsync still needs another matching frame before it can accept the first eligible one.
        Ready = elapsed - _start >= window;
    }
}

internal sealed partial class CommissionSession
{
    internal async Task<CommissionFrame> RunSoloBattleAsync(Func<CommissionObservation, bool> finish,
        CommissionActionTiming actions, TimeSpan loading, TimeSpan entryWindow, TimeSpan budget,
        CancellationToken token, bool allowFallback = true, bool allowLeaveParty = true)
    {
        var mode = allowFallback ? CommissionRead.SoloBattle : CommissionRead.Details;
        bool Inside(CommissionObservation u) => finish(u) || u.Page is Battle or Investigation or DungeonCombat;
        var battle = await WaitAsync("等待副本加载与自动战斗按钮",
            u => Inside(u) || allowLeaveParty && u.Page == LeaveParty, token, mode, loading);
        if (battle.Ui.Page == LeaveParty)
        {
            await ClickAsync(battle, "confirm", "确认退出当前队伍并进入所选关卡", token);
            battle = await WaitAsync("等待单人副本加载", Inside, token, mode, loading);
        }
        if (finish(battle.Ui) || battle.Ui.Page == Battle)
            return await RunAutoBattleAsync(battle, finish, actions, budget, token);

        var vision = allowFallback ? (recognizer as ISoloDungeonReader)?.Vision : null;
        var gate = new DungeonEntryGate(entryWindow);
        var started = context.Execution.Elapsed;
        gate.Observe(battle, started, context.Execution.Generation);
        var goal = battle.Ui.Page == Investigation ? "前往调查" : "击败敌人波次";
        Log($"进入副本，目标为「{goal}」，优先等待游戏托管入口");
        async Task Check(CommissionFrame current, CancellationToken ct)
        {
            gate.Observe(current, context.Execution.Elapsed, context.Execution.Generation);
            if (gate.Ready && (vision is null || !await vision.KeyAbsentAsync(current.Frame, ct))) gate.Reset();
        }

        try
        {
            battle = await WaitAsync("复核副本目标和托管入口",
                u => finish(u) || u.Page == Battle || gate.Ready, token, mode,
                vision is null ? entryWindow : entryWindow + timing.StepTimeout, FrameSnapshot.NavigationInputMaxAge,
                observeEntry: Check, interrupted: gate.Reset);
        }
        catch (CommissionStepException ex)
        {
            throw new CommissionStepException($"「{goal}」未连续确认可接管的单人副本，已停止。{ex.Message}", false);
        }
        if (finish(battle.Ui) || battle.Ui.Page == Battle)
            return await RunAutoBattleAsync(battle, finish, actions, budget, token);
        if (vision is null || !gate.Ready) throw new CommissionStepException("未确认单人副本接管条件", false);

        var remaining = budget - (context.Execution.Elapsed - started);
        if (remaining <= TimeSpan.Zero) throw new CommissionStepException("副本等待已超时", false);
        Log($"连续确认「{goal}」且无游戏托管入口，助手接管本场");
        var player = new DungeonBattle(context, recognizer, vision);
        var result = await player.RunAsync(battle, finish, remaining, token);
        _after = result.Frame.SystemTimestamp;
        _lastId = result.Frame.Id;
        remaining = budget - (context.Execution.Elapsed - started);
        if (remaining <= TimeSpan.Zero) throw new CommissionStepException("副本战斗已超时", false);
        return await RunAutoBattleAsync(result, finish, actions, remaining, token);
    }
}
