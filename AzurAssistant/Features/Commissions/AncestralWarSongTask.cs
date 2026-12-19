using AzurAssistant.Contracts;
using AzurAssistant.Game.Ui;
using static AzurAssistant.Features.Commissions.CommissionPage;

namespace AzurAssistant.Features.Commissions;

/// <summary>One run owns this state across reconnects. Only a verified settlement clears a pending claim.</summary>
internal sealed class AncestralWarSongProgress
{
    public int Claimed { get; private set; }
    public int Rounds { get; private set; }
    public bool ClaimPending { get; private set; }

    public void BeginClaim() => ClaimPending = true;

    public void ConfirmClaim(int portions)
    {
        Claimed += portions;
        Rounds++;
        ClaimPending = false;
    }
}

/// <summary>Only a confirmed return to the same chapter can authorize the next round.</summary>
internal sealed class AncestralWarSongTask(ICommissionRecognizer recognizer, CommissionLayout layout,
    DailyUiTiming timing, CommissionActionTiming actions, TimeSpan loadingTimeout, TimeSpan battleTimeout,
    bool keepMenuOpen, CombatMenuRecovery? combat = null, int? claimLimit = 1,
    string chapter = CommissionOptions.DefaultAncestralChapter, Func<AncestralWarSongProgress?>? resume = null) : IGameTask
{
    public string Id => "ancestral-war-song";
    public string Name => "祖灵战歌【限时】";

    public async Task<TaskResult> ExecuteAsync(TaskContext context, CancellationToken token)
    {
        if (!CommissionOptions.AncestralChapters.Contains(chapter)) return new(false, "祖灵战歌章节无效");
        if (claimLimit is < 1 or > 999) return new(false, "祖灵战歌领取次数应为 1 至 999 的整数");
        var progress = resume?.Invoke() ?? new AncestralWarSongProgress();
        if (progress.ClaimPending)
            return new(false, $"{Name}中断前已尝试领取，结果不确定，请核对体力和奖励后再运行。") { AllowPageRecovery = false };
        if (progress.Claimed >= claimLimit || progress.Rounds >= CommissionResourcePlan.MaxRuns)
            return new(true, $"{Name}已领取 {progress.Claimed} 份，达到本次上限，跳过");
        var s = new CommissionSession(context, recognizer, layout, timing);
        if (progress.Claimed > 0) s.Log($"恢复祖灵战歌，已确认领取 {progress.Claimed} 份，继续计入本次上限");
        var submission = "";
        async Task<CommissionFrame> Enter()
        {
            var current = await s.PageAsync("确认活动入口", token, World, Menu);
            if (current.Ui.Page == World)
                current = await s.OpenEntryAsync(current, null, "打开主菜单", "确认主菜单", Menu, combat, token);
            return await s.OpenEntryAsync(current, "activity", "打开活动", "确认活动列表", AncestralList, combat, token);
        }

        try
        {
            var list = combat is null ? await Enter() : await combat.EnterAsync(context, Enter, token);
            var selected = await FindAsync(s, list, token);
            if (!selected.Ui.Has("view"))
                return await FinishAsync(s, selected, "活动列表已查完，未找到祖灵战歌，跳过", token);

            await s.ClickAsync(selected, "view", "前往祖灵战歌", token);
            var stage = await SelectChapterAsync(s, token);
            s.Log(claimLimit is int limit ? $"本次最多领取 {limit} 份，首次免费计 1 份" : "按剩余体力领取，不补充体力");
            for (var run = progress.Rounds + 1; run <= CommissionResourcePlan.MaxRuns; run++)
            {
                var unit = stage.Ui.Cost;
                if (unit is int price && stage.Ui.Stamina < price)
                    return await FinishAsync(s, stage, $"{chapter}体力不足，跳过", token);

                var fee = unit is null ? "首次免费" : $"单价 {unit}，体力 {stage.Ui.Stamina}";
                await s.ClickAsync(stage, "challenge", $"第 {run} 场，挑战「{chapter}」（{fee}）", token);
                var team = await s.WaitAsync($"确认预设队伍已收起且配队章节为「{chapter}」",
                    u => u.Page == Prepare && u.Name == chapter && u.Has("start"), token);

                submission = $"{chapter}第 {run} 场已发起挑战（{fee}）";
                await s.ClickAsync(team, "start", submission, token);
                var battle = await s.WaitAsync("等待祖灵战歌加载", u => u.Page is Battle or Investigation || Chest(u),
                    token, timeout: loadingTimeout);
                if (battle.Ui.Page == Investigation)
                    battle = await s.WaitAsync("等待可确认的 F1 托管入口，未解锁时请手动继续",
                        u => u.Page == Battle || Chest(u), token);
                await s.RunAutoBattleAsync(battle, Chest, actions, battleTimeout, token);

                var chest = await PrepareClaimAsync(s, unit, progress.Claimed, token);
                var before = chest.Ui.Stamina ?? stage.Ui.Stamina;
                var portions = chest.Ui.Multiplier ?? 1;
                var charge = chest.Ui.Cost;
                var detail = charge is null ? "首次免费" : $"{portions} 倍，消耗 {charge} 体力";
                submission = $"{chapter}第 {run} 场已发起领取（{detail}，开箱体力 {before?.ToString() ?? "未知"}）";
                progress.BeginClaim();
                await s.ClickAsync(chest, "claim", submission, token);
                var result = await s.WaitAsync("等待结算标题和返回按钮", u => u.Page == Result && u.Has("return"),
                    token, timeout: loadingTimeout);
                await s.ClickAsync(result, "return", "返回章节核对本场领取", token);

                // Each paid round needs its own confirmed debit. A free round cannot authorize another free round.
                var atLimit = progress.Claimed + portions >= claimLimit;
                stage = await s.WaitAsync($"等待返回「{chapter}」并核对体力", u => u.Page == AncestralStage
                    && u.Name == chapter && u.Stamina >= 0 && BalanceMatches(before, u.Stamina.Value, charge)
                    && (u.Resource == RewardResource.Stamina && u.Cost > 0 && (unit is null || u.Cost == unit)
                        || unit is null && atLimit && u.Resource == RewardResource.Free && u.Cost is null)
                    && (atLimit || u.Stamina < u.Cost || u.Has("challenge")),
                    token, timeout: loadingTimeout);

                submission = "";
                progress.ConfirmClaim(portions);
                var summary = $"{chapter}已领取 {progress.Claimed} 份，剩余体力 {stage.Ui.Stamina}";
                s.Log($"第 {run} 场确认{detail}，{summary}");
                if (atLimit || stage.Ui.Stamina < stage.Ui.Cost)
                    return await FinishAsync(s, stage, summary + (atLimit ? "，达到领取上限" : "，体力不足"), token);
            }
            return await FinishAsync(s, stage, $"达到单项 {CommissionResourcePlan.MaxRuns} 场上限，已领取 {progress.Claimed} 份", token);
        }
        catch (Exception ex) when (ex is CommissionStepException or InputUnavailableException or UiStepException)
        {
            var status = submission.Length == 0 ? "未能安全交接，页面状态不确定" : submission + "，结果不确定";
            return new(false, $"{Name}{status}，停止本轮。{ex.Message}") { AllowPageRecovery = false };
        }
    }

    private async Task<CommissionFrame> SelectChapterAsync(CommissionSession s, CancellationToken token)
    {
        var stage = await CommissionListSearch.FindNameAsync(s, AncestralStage, chapter, token)
            ?? throw new CommissionStepException($"滑动后仍未找到「{chapter}」");
        if (stage.Ui.Name != chapter)
            await s.ClickAsync(stage, chapter, $"选择「{chapter}」", token);

        return await s.WaitAsync($"确认「{chapter}」已选中、计费和挑战入口",
            u => u.Name == chapter && ReadyStage(u), token);
    }

    private static bool ReadyStage(CommissionObservation u) => u.Page == AncestralStage && u.Name.Length > 0
        && (u.Resource == RewardResource.Free && u.Cost is null && u.Has("challenge")
            || u.Resource == RewardResource.Stamina && u.Cost > 0 && u.Stamina >= 0
                && (u.Stamina < u.Cost || u.Has("challenge")));

    private static bool Chest(CommissionObservation u) => u.Page is Reward or Multiplier;

    internal static bool BalanceMatches(int? before, int after, int? charge)
    {
        if (charge is null) return before is null || after >= before;
        // One natural recovery tick is possible while leaving the dungeon. A charge must still be visible.
        return before is not null && after < before && after - (before - charge) is 0 or 1;
    }

    private async Task<CommissionFrame> PrepareClaimAsync(CommissionSession s, int? unit, int claims, CancellationToken token)
    {
        if (unit is not int price)
            return await s.DelayAndObserveAsync("确认首次免费正文及领取按钮", actions.ResultDelay,
                u => u.Page == Reward && u.Resource == RewardResource.Free && u.Multiplier is null
                    && u.Cost is null && !u.Has("multiplier") && u.Has("claim"), token);

        bool Consistent(CommissionObservation u) => u.Resource == RewardResource.Stamina && u.Stamina >= price
            && u.Multiplier is >= 1 and <= 3 && u.Cost == price * u.Multiplier;
        int Plan(CommissionObservation u) =>
            CommissionResourcePlan.PlannedMultiplier(u.Stamina!.Value, price, claimLimit, claims);
        bool Open(CommissionObservation u) => u.Page == Multiplier && Consistent(u) && u.Has($"multiplier-{Plan(u)}");
        bool Ready(CommissionObservation u) => Open(u) || u.Page == Reward && Consistent(u) && u.Has("multiplier")
            && (u.Multiplier != Plan(u) || u.Has("claim"));

        var chest = await s.DelayAndObserveAsync("复核开箱单价、实扣、倍率和余量", actions.ResultDelay, Ready, token);
        if (chest.Ui.Page == Reward)
        {
            if (chest.Ui.Multiplier == Plan(chest.Ui)) return chest;
            await s.ClickAsync(chest, "multiplier", "展开领取倍率", token);
            chest = await s.WaitAsync("确认三档倍率选项", Open, token);
        }
        var target = Plan(chest.Ui);
        await s.ClickAsync(chest, $"multiplier-{target}", $"选择 {target} 倍领取", token);
        return await s.WaitAsync($"确认列表已收起、{target} 倍实扣和体力",
            u => u.Page == Reward && Consistent(u) && u.Has("multiplier") && u.Has("claim")
                && u.Multiplier == target && u.Stamina >= u.Cost && target <= Plan(u), token);
    }

    private static async Task<CommissionFrame> FindAsync(CommissionSession s, CommissionFrame list, CancellationToken token)
    {
        async Task<CommissionFrame> SelectAsync()
        {
            if (list.Ui.Has("event")) await s.ClickAsync(list, "event", "选中祖灵战歌", token);
            return await s.WaitAsync("确认祖灵战歌选中行、题字和前往按钮",
                u => u.Page == AncestralList && u.Name == "祖灵战歌" && u.Has("view"), token);
        }

        // Seek the top first, then scan to the bottom. Consecutive lists must overlap and move in the requested direction.
        var moved = false;
        foreach (var path in new[] { "ancestral-down", "ancestral-up" })
        {
            var unchanged = 0;
            for (var i = 0; i < 12 && unchanged < 2; ++i)
            {
                if (list.Ui.Has("event") || list.Ui.Name == "祖灵战歌") return await SelectAsync();
                var rows = list.Ui.Targets.Where(t => t.Key.StartsWith("row:")).ToArray();
                if (rows.Length < 2) throw new CommissionStepException("活动列表内容不明确");
                await s.DragAsync(list, path, "查找祖灵战歌", token);
                list = await s.PageAsync("确认滑动后的活动列表", token, AncestralList);
                if (list.Ui.Has("event") || list.Ui.Name == "祖灵战歌") return await SelectAsync();
                var shifts = rows.Where(t => list.Ui.Has(t.Key)).Select(t => list.Ui.Targets[t.Key].Y - t.Value.Y).ToArray();
                if (shifts.Length == rows.Length && shifts.Length == list.Ui.Targets.Count && shifts.All(y => Math.Abs(y) <= 6))
                    ++unchanged;
                else if (shifts.Length > 0 && shifts.All(y => path == "ancestral-up" ? y < -6 : y > 6))
                {
                    moved = true;
                    unchanged = 0;
                }
                else throw new CommissionStepException("活动列表滑动方向或相邻内容无法核实");
            }
            if (unchanged < 2) throw new CommissionStepException("未能在滑动上限内确认活动列表边界");
        }
        if (!moved) throw new CommissionStepException("活动列表未移动，无法确认已查完");
        return list;
    }

    private async Task<TaskResult> FinishAsync(CommissionSession s, CommissionFrame current, string message, CancellationToken token)
    {
        if (current.Ui.Page == AncestralStage)
        {
            await s.KeyAsync(current, GameKey.Escape, "退出祖灵战歌章节", token);
            current = await s.PageAsync("确认退出活动章节", token, AncestralList, Menu, World);
        }
        if (current.Ui.Page == AncestralList)
        {
            await s.KeyAsync(current, GameKey.Escape, "关闭活动列表", token);
            current = await s.PageAsync("确认已退出活动", token, Menu, World);
        }
        if (current.Ui.Page == Menu && !keepMenuOpen)
        {
            await s.KeyAsync(current, GameKey.Escape, "关闭主菜单", token);
            current = await s.PageAsync("确认大世界", token, World);
        }
        return new(true, message + (current.Ui.Page == Menu ? "，已保留主菜单" : "，已返回大世界"));
    }
}
