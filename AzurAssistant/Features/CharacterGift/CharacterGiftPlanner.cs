namespace AzurAssistant.Features.CharacterGift;

/// <summary>单个可见礼物卡片的识别快照。</summary>
public sealed record GiftCardObservation(
    int SlotIndex,
    bool IsFavorite,
    double HeartScore,
    int HeartRedPixels,
    int? Stock,
    string StockText,
    Contracts.ClientPoint Center)
{
    public bool HasReadableStock => Stock is > 0;
}

public enum GiftSelectionOutcome
{
    /// <summary>选中了可赠送的卡片与准确数量。</summary>
    SendCard,
    /// <summary>背包中没有任何礼物，整轮送礼应直接结束。</summary>
    BagEmptyStopAll,
    /// <summary>当前屏没有符合策略或高于保留线的礼物，需要向右滚动礼物栏再检查。</summary>
    NeedScrollRight,
    /// <summary>已扫描到底仍无符合当前角色条件的礼物，应跳过当前角色。</summary>
    NoEligibleForCharacter
}

/// <summary>单步送礼决策计划。</summary>
public sealed record GiftSelectionPlan(
    GiftSelectionOutcome Outcome,
    GiftCardObservation? Card,
    int SendCount,
    int MaxAllowedByStock,
    string Reason);

/// <summary>数量条操作方案（点击 MAX 还是点击 + / -，并核对期望数量）。</summary>
public sealed record QuantityAdjustmentPlan(
    bool ClickMax,
    int PlusClicks,
    int MinusClicks,
    int TargetCount);

/// <summary>纯函数决策规划器：负责礼物筛选、全局保留线计算与数量条调整计算。</summary>
public static class CharacterGiftPlanner
{
    private const int MinClicksForMaxShortcut = 3;

    /// <summary>
    /// 按用户策略与全局保留线从当前可见礼物卡片中选出最优一张并计算本次应送数量。
    /// 绝不越过每日剩余上限、角色目标剩余数或全局库存保留线。
    /// </summary>
    public static GiftSelectionPlan SelectNextGift(
        IReadOnlyList<GiftCardObservation> visibleCards,
        GiftPreferenceMode preference,
        int reserveCount,
        int characterTargetRemaining,
        int dailyRemaining,
        bool canScrollMore,
        bool hasSeenAnyGiftInBag)
    {
        var reserve = Math.Max(0, reserveCount);
        var cap = Math.Min(characterTargetRemaining, dailyRemaining);
        if (cap <= 0)
            return new(GiftSelectionOutcome.NoEligibleForCharacter, null, 0, 0, "当前角色已达到本次目标或今日上限");

        if (visibleCards.Count == 0)
        {
            if (!hasSeenAnyGiftInBag)
                return new(GiftSelectionOutcome.BagEmptyStopAll, null, 0, 0, "背包内没有任何礼物，结束整个送礼阶段");
            return canScrollMore
                ? new(GiftSelectionOutcome.NeedScrollRight, null, 0, 0, "当前页无可识别卡片，尝试向右滚动继续确认")
                : new(GiftSelectionOutcome.NoEligibleForCharacter, null, 0, 0, "礼物栏已扫描完毕且无可用卡片");
        }

        // 先尝试按策略顺序在当前屏找满足库存 > 保留线的卡片
        GiftCardObservation? chosen = preference switch
        {
            GiftPreferenceMode.FavoriteOnly => FindFirstEligible(visibleCards, favorite: true, reserve),
            GiftPreferenceMode.NormalOnly => FindFirstEligible(visibleCards, favorite: false, reserve),
            GiftPreferenceMode.FavoriteThenNormal =>
                FindFirstEligible(visibleCards, favorite: true, reserve)
                ?? (canScrollMore && HasOnlyFavoritesAtEnd(visibleCards)
                    ? null // 当前屏全是喜爱礼物（但都 <= 保留线），可能右侧还有喜爱礼物
                    : FindFirstEligible(visibleCards, favorite: false, reserve)),
            _ => FindFirstEligible(visibleCards, favorite: true, reserve)
        };

        if (chosen is not null)
        {
            var available = chosen.Stock!.Value - reserve;
            var sendCount = Math.Min(cap, available);
            return new(
                GiftSelectionOutcome.SendCard,
                chosen,
                sendCount,
                available,
                $"选中槽位 {chosen.SlotIndex + 1}（{(chosen.IsFavorite ? "喜爱" : "普通")}，库存 {chosen.Stock.Value}，保留线 {reserve}，计划赠送 {sendCount}）");
        }

        // 仅喜爱策略下，由于喜爱礼物排在最前，一旦当前屏已经出现普通礼物则后面不会再有喜爱礼物
        if (preference == GiftPreferenceMode.FavoriteOnly && visibleCards.Any(c => !c.IsFavorite))
        {
            return new(
                GiftSelectionOutcome.NoEligibleForCharacter,
                null,
                0,
                0,
                "所有喜爱礼物均不存在或库存不高于保留线，跳过当前角色");
        }

        if (canScrollMore)
        {
            return new(
                GiftSelectionOutcome.NeedScrollRight,
                null,
                0,
                0,
                "当前可见礼物不满足策略或保留线，向右滚动继续查找");
        }

        return new(
            GiftSelectionOutcome.NoEligibleForCharacter,
            null,
            0,
            0,
            "已扫描全部可见礼物，无符合当前角色策略且高于保留线的礼物，跳过当前角色");
    }

    /// <summary>
    /// 根据当前数量条显示值、目标发送数、卡片库存、今日剩余上限与保留线，计算最稳妥的按键序列。
    /// 当保留线 > 0 时禁止直接点击 MAX（防止击穿保留线），改用精确 +/-。
    /// </summary>
    public static QuantityAdjustmentPlan PlanQuantityAdjustment(
        int currentShownCount,
        int targetCount,
        int cardStock,
        int dailyRemaining,
        int reserveCount)
    {
        if (targetCount < 1)
            throw new ArgumentOutOfRangeException(nameof(targetCount), "目标赠送数量必须 ≥ 1。");

        var gameMax = Math.Min(cardStock, dailyRemaining);
        var safeMax = Math.Min(Math.Max(0, cardStock - Math.Max(0, reserveCount)), dailyRemaining);
        var clampedTarget = Math.Min(targetCount, safeMax);
        if (clampedTarget < 1)
            throw new InvalidOperationException("计算后的安全赠送数量不足 1，拒绝调整。");

        // 只有在「保留线为 0」且「目标数正好等于游戏 MAX 上限」且目标数 > 当前显示值时才允许点 MAX，省去多次点击
        if (reserveCount <= 0 && clampedTarget == gameMax && clampedTarget > currentShownCount && clampedTarget - currentShownCount >= MinClicksForMaxShortcut)
            return new(ClickMax: true, PlusClicks: 0, MinusClicks: 0, TargetCount: clampedTarget);

        if (clampedTarget >= currentShownCount)
            return new(ClickMax: false, PlusClicks: clampedTarget - currentShownCount, MinusClicks: 0, TargetCount: clampedTarget);

        return new(ClickMax: false, PlusClicks: 0, MinusClicks: currentShownCount - clampedTarget, TargetCount: clampedTarget);
    }

    private static GiftCardObservation? FindFirstEligible(
        IReadOnlyList<GiftCardObservation> cards, bool favorite, int reserve)
    {
        foreach (var card in cards)
        {
            if (card.IsFavorite != favorite) continue;
            if (card.Stock is int stock && stock - reserve >= 1)
                return card;
        }
        return null;
    }

    private static bool HasOnlyFavoritesAtEnd(IReadOnlyList<GiftCardObservation> cards) =>
        cards.Count > 0 && cards[^1].IsFavorite;
}
