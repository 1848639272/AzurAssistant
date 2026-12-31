namespace AzurAssistant.Features.KiboDuel;

/// <summary>默认编队策略：大厅满 8 只直接开打；未满则进编辑页从默认「01 奇波小屋」顺序补齐。</summary>
public sealed class SequentialBoxLineupStrategy(KiboDuelLayout layout) : ILineupStrategy
{
    public LineupDecision Decide(DuelState state, KiboDuelRequest request)
    {
        if (state.InActionCooldown) return new LineupDecision(LineupActionKind.Wait, Reason: "动作冷却中");

        if (state.Page == DuelPage.Lobby)
        {
            var lobby = state.Lobby;
            if (lobby is null) return new LineupDecision(LineupActionKind.Wait, Reason: "等待大厅识别");
            if (lobby.ReadyToStart && request.LineupMode != DuelLineupMode.AlwaysOptimize)
                return new LineupDecision(LineupActionKind.StartDirectly, lobby.StartDuelButton, Reason: "阵容可用，直接开始对决");
            return new LineupDecision(LineupActionKind.OpenEditor, lobby.EditLineupButton, Reason: "阵容未就绪，进入阵容编辑");
        }

        if (state.Page == DuelPage.LineupEditor)
            return DuelLineupPlanner.PlanEditor(state, request, layout);

        return new LineupDecision(LineupActionKind.Wait, Reason: "非编队阶段");
    }
}

/// <summary>默认首发策略：选等级最高的奇波（同级优先近攻 > 生存 > 远程 > 辅助）。</summary>
public sealed class HighestLevelStarterStrategy : IStarterStrategy
{
    public StarterDecision Decide(DuelState state, KiboDuelRequest request)
    {
        if (state.InActionCooldown) return new StarterDecision(StarterActionKind.Wait, Reason: "动作冷却中");
        var starter = state.Starter;
        if (starter is null || starter.Cards.Count == 0)
            return new StarterDecision(StarterActionKind.Wait, Reason: "等待首发卡牌识别");

        var best = starter.Cards
            .OrderByDescending(c => c.Card.EffectiveLevel)
            .ThenByDescending(c => RolePriority(c.Card.Role))
            .ThenByDescending(c => c.Card.IsTrial ? 0 : 1)
            .First();

        return new StarterDecision(
            StarterActionKind.SelectStarter,
            SlotIndex: best.SlotIndex,
            TargetPoint: best.Center,
            Card: best.Card,
            Reason: $"选择最高战力首发：{best.Card.Name ?? $"#{best.SlotIndex + 1}"}（Lv.{best.Card.EffectiveLevel}）");
    }

    internal static int RolePriority(DuelRoleTag role) => role switch
    {
        DuelRoleTag.MeleeDps => 4,
        DuelRoleTag.Tank => 3,
        DuelRoleTag.RangedDps => 2,
        DuelRoleTag.Support => 1,
        _ => 0
    };
}

/// <summary>
/// 第一版战斗策略（纯 2D HUD + 8 卡台账驱动）：
/// 1. 场上空位 (<3) 且有资源时，优先部署等级最高（其次「推荐」标、再次输出定位）的奇波；
/// 2. 近攻/生存放蓝区前沿，远程/辅助放蓝区后排；
/// 3. 场上满 3 只时仅在「手牌主力等级领先最弱 >=15」或「资源 >=2 且场上最弱残血 <20% 且手牌不弱于它」时触发替换；
/// 4. 替换界面若目标仍存活则按数字键 1/2/3 确认替换，否则发 ESC 取消。
/// </summary>
public sealed class LevelPriorityBattleStrategy : IBattleStrategy
{
    public const int ReplaceLevelAdvantage = 15;
    public const double CriticalHpThreshold = 0.22;

    public BattleDecision Decide(DuelState state, KiboDuelRequest request)
    {
        // 0) 误触出现的「是否放弃对决？」弹窗：立即点击取消返回战斗。
        if (state.Page == DuelPage.BattleAbandon)
        {
            if (state.InActionCooldown) return new BattleDecision(BattleActionKind.Wait, Reason: "放弃弹窗关闭冷却中");
            return new BattleDecision(BattleActionKind.DismissAbandonModal, Reason: "检测到放弃对决确认弹窗，点击取消返回战斗");
        }

        // 1) 正在替换弹窗中：先等待入场/确认冷却，再根据当前存活槽位决定确认或取消。
        if (state.Page == DuelPage.BattleReplace)
        {
            if (state.InActionCooldown)
                return new BattleDecision(BattleActionKind.Wait, Reason: "替换界面动画或确认冷却中");
            return DecideReplace(state);
        }

        // 2) 正在半场投放态：立刻点击安全投放区。
        if (state.Page == DuelPage.BattlePlacing)
        {
            if (state.InActionCooldown || state.PendingDeployZone is not { } zone)
                return new BattleDecision(BattleActionKind.Wait, Reason: "等待本次召唤进入可投放状态");
            return new BattleDecision(BattleActionKind.ClickDeployPoint, Zone: zone, Card: state.PendingDeployCard,
                Reason: $"完成投放 → {(zone == DuelDeployZone.Frontline ? "前排" : "后排")}");
        }

        if (state.Page != DuelPage.Battle)
            return new BattleDecision(BattleActionKind.Wait, Reason: "非战斗状态");

        if (state.InActionCooldown || state.PendingDeployInProgress)
            return new BattleDecision(BattleActionKind.Wait, Reason: "动作冷却或部署动画中");

        // 放大的手牌会挤开整排头像。只移开一次指针，等后续画面恢复后重新按等级排序。
        var unreadable = state.HandCards.Count > 1 && state.HandCards.All(c => c.Card is null)
            && state.DeckRoster.Any(c => c.PortraitSignature is not null);
        if (state.HandTooltipVisible || unreadable || state.HandRecheckPending)
        {
            if (state.HandRecheckPending || state.LeftHudOccluded)
                return new BattleDecision(BattleActionKind.Wait, Reason: "等待手牌恢复并重新识别");
            return new BattleDecision(BattleActionKind.DismissHoverTooltip, Reason: "手牌放大或整排未识别，移开鼠标重新确认", ParkHandOnly: true);
        }

        if (state.EnergyTooltipOccluded)
            return new BattleDecision(BattleActionKind.DismissHoverTooltip, Reason: "手牌悬浮窗遮挡能量区，移开鼠标至安全区");

        if (state.Energy < 1)
            return new BattleDecision(BattleActionKind.Wait, Reason: "资源不足（0/3）");

        if (state.HandCards.Count == 0)
            return new BattleDecision(BattleActionKind.Wait, Reason: "当前无可用手牌");

        var bestCard = PickBestHandCard(state.HandCards);
        var activeCount = state.ActiveAllies.Count;
        var zoneToUse = ChooseZone(bestCard.Card);

        // 场上 < 3（含 0 只紧急救场）：立刻出牌。
        if (activeCount < KiboDuelLayout.MaxActiveOnField)
        {
            var urgency = activeCount == 0 ? "场上空虚紧急部署" : $"补位（当前场上 {activeCount}/3 → {activeCount + 1}/3）";
            return new BattleDecision(
                BattleActionKind.DeployCard,
                HandIndex: bestCard.HandIndex,
                HandPoint: bestCard.Center,
                Zone: zoneToUse,
                Card: bestCard.Card,
                Reason: $"{urgency}：{DescribeCard(bestCard.Card)} → {(zoneToUse == DuelDeployZone.Frontline ? "前排" : "后排")}");
        }

        // 场上满 3 只：评估是否值得主动替换最弱/残血奇波。
        var weakest = state.ActiveAllies
            .OrderBy(a => AllyScore(a))
            .FirstOrDefault();
        if (weakest is not null && ShouldReplace(bestCard.Card, weakest.Card, weakest.HpRatio, state.Energy))
        {
            return new BattleDecision(
                BattleActionKind.DeployCard,
                HandIndex: bestCard.HandIndex,
                HandPoint: bestCard.Center,
                Zone: zoneToUse,
                Card: bestCard.Card,
                Reason: $"发起替换：{DescribeCard(bestCard.Card)} 替换弱势/残血槽（Lv.{weakest.Card?.EffectiveLevel ?? 0}, HP={weakest.HpRatio:P0}）");
        }

        return new BattleDecision(BattleActionKind.Wait, Reason: $"场上已满 3 只且无明显升级替换收益（能量 {state.Energy}/3）");
    }

    private BattleDecision DecideReplace(DuelState state)
    {
        if (state.Energy <= 0)
            return new BattleDecision(BattleActionKind.Wait, Reason: "替换已消耗能量，等待召唤动画结束");

        if (state.ReplaceSlots.Count == 0)
        {
            if (state.ReplaceEmptyStreak < 3)
                return new BattleDecision(BattleActionKind.Wait, Reason: "替换槽位未就绪，等待确认");
            return new BattleDecision(BattleActionKind.CancelReplace, Reason: "替换界面连续未检测到存活槽位，按 ESC 取消");
        }

        var incoming = state.PendingDeployCard;
        var weakest = state.ReplaceSlots
            .OrderBy(s => ReplaceSlotScore(s))
            .First();

        // 未预期进入替换界面且不知待上场卡牌时，仅在能量充裕且存在明确残血槽位时才替换，避免盲换健康主力。
        if (incoming is null)
        {
            if (!(weakest.HpRatio > 0 && weakest.HpRatio < CriticalHpThreshold && state.Energy >= 2))
            {
                return new BattleDecision(BattleActionKind.CancelReplace,
                    Reason: $"未预期进入替换界面且无残血槽位（最弱 HP={weakest.HpRatio:P0}，能量 {state.Energy}/3），按 ESC 取消");
            }
        }
        // 替换中途如果原先的弱势卡已经阵亡（只剩更强主力），则安全取消不浪费资源。
        else if (!ShouldReplace(incoming, weakest.Card, weakest.HpRatio, Math.Max(1, state.Energy)))
        {
            return new BattleDecision(BattleActionKind.CancelReplace,
                Reason: $"剩余存活槽位价值已高于/接近手牌（最弱 Lv.{weakest.Card?.EffectiveLevel ?? 0}, HP={weakest.HpRatio:P0}），按 ESC 取消");
        }

        return new BattleDecision(
            BattleActionKind.ConfirmReplace,
            ReplaceSlotNumber: weakest.SlotNumber,
            ReplacePoint: weakest.Center,
            Card: incoming,
            Reason: $"替换 {weakest.SlotNumber} 号位（{DescribeCard(weakest.Card)}, HP={weakest.HpRatio:P0}）");
    }

    private static TrackedHandCard PickBestHandCard(IReadOnlyList<TrackedHandCard> hand) =>
        hand.OrderByDescending(c => c.Card?.EffectiveLevel ?? 0)
            .ThenByDescending(c => c.IsRecommended ? 1 : 0)
            .ThenByDescending(c => c.Card is { IsTrial: false } ? 1 : 0)
            .ThenByDescending(c => HighestLevelStarterStrategy.RolePriority(c.Card?.Role ?? DuelRoleTag.Unknown))
            .First();

    private static bool ShouldReplace(DuelCardDescriptor? incoming, DuelCardDescriptor? onField, double onFieldHp, int energy)
    {
        // 未识别出场上奇波身份时不做等级压制替换，避免用低级卡误换 Lv.90 主力；仅在能量充裕且明显残血时替换。
        if (onField is null)
            return energy >= 2 && onFieldHp > 0 && onFieldHp < CriticalHpThreshold;

        var inLevel = incoming?.EffectiveLevel ?? 0;
        var fieldLevel = onField.EffectiveLevel;
        if (incoming is { IsTrial: false } && onField.IsTrial && inLevel >= fieldLevel)
            return true;
        if (inLevel - fieldLevel >= ReplaceLevelAdvantage)
            return true;
        if (energy >= 2 && onFieldHp > 0 && onFieldHp < CriticalHpThreshold && inLevel >= fieldLevel)
            return true;
        return false;
    }

    private static double AllyScore(TrackedActiveUnit unit)
    {
        var level = unit.Card?.EffectiveLevel ?? 30;
        var trialPenalty = unit.Card is { IsTrial: true } ? -30 : 0;
        var hpBonus = unit.HpRatio * 15;
        return level + trialPenalty + hpBonus;
    }

    private static double ReplaceSlotScore(TrackedReplaceSlot slot)
    {
        var level = slot.Card?.EffectiveLevel ?? 30;
        var trialPenalty = slot.Card is { IsTrial: true } ? -30 : 0;
        var hpBonus = slot.HpRatio * 15;
        return level + trialPenalty + hpBonus;
    }

    private static DuelDeployZone ChooseZone(DuelCardDescriptor? card) => card?.Role switch
    {
        DuelRoleTag.RangedDps or DuelRoleTag.Support => DuelDeployZone.Backline,
        _ => DuelDeployZone.Frontline
    };

    private static string DescribeCard(DuelCardDescriptor? card) =>
        card is null ? "未知奇波" : $"{card.Name ?? "奇波"}(Lv.{card.EffectiveLevel}{(card.IsTrial ? " 试用" : "")})";
}

/// <summary>默认结算策略：按目标模式（单场 / 直到胜利 / 连续 N 场）决定再次挑战或退出回大世界。</summary>
public sealed class DefaultPostMatchStrategy : IPostMatchStrategy
{
    public PostMatchDecision Decide(DuelState state, KiboDuelRequest request)
    {
        if (state.Page == DuelPage.ResultLevelUp)
        {
            if (state.InActionCooldown) return new PostMatchDecision(PostMatchActionKind.Wait, Reason: "等级提升界面冷却中");
            return new PostMatchDecision(PostMatchActionKind.DismissLevelUp,
                Reason: "检测到结算等级提升界面，点击空白处关闭");
        }

        if (state.InActionCooldown) return new PostMatchDecision(PostMatchActionKind.Wait, Reason: "结算动作冷却中");
        var result = state.Result;
        if (result?.IsVictory is null) return new PostMatchDecision(PostMatchActionKind.Wait, Reason: "等待结算按钮识别");

        var maxAttempts = Math.Clamp(request.MaxAttempts, 1, 99);
        var needMore = request.GoalKind switch
        {
            DuelMatchGoalKind.SingleMatch => false,
            DuelMatchGoalKind.UntilVictory => state.Victories == 0 && state.MatchesPlayed < maxAttempts,
            DuelMatchGoalKind.RepeatCount => state.MatchesPlayed < maxAttempts,
            _ => false
        };

        if (needMore && !result.RematchVisible)
            return new PostMatchDecision(PostMatchActionKind.Wait, Reason: "等待再次挑战按钮");
        if (!needMore && request.ExitToWorldWhenDone && !result.ExitVisible)
            return new PostMatchDecision(PostMatchActionKind.Wait, Reason: "等待退出挑战按钮");
        if (needMore)
            return new PostMatchDecision(PostMatchActionKind.Rematch, result.RematchButton,
                Reason: $"目标未完成（已打 {state.MatchesPlayed}/{maxAttempts}，胜 {state.Victories}），点击再次挑战");

        if (request.ExitToWorldWhenDone)
            return new PostMatchDecision(PostMatchActionKind.ExitToWorld, result.ExitButton,
                Reason: $"对决目标完成（已打 {state.MatchesPlayed}，胜 {state.Victories}，负 {state.Defeats}），点击退出挑战");

        return new PostMatchDecision(PostMatchActionKind.StopHere,
            Reason: $"对决目标完成（已打 {state.MatchesPlayed}，胜 {state.Victories}，负 {state.Defeats}），停留在结算页");
    }
}
