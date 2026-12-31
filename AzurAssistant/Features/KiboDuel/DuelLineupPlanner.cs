namespace AzurAssistant.Features.KiboDuel;

/// <summary>
/// 默认编队规划纯逻辑：
/// - 禁止同名/相同奇波；
/// - 尊重总费用上限并为剩余空位保留最低 1 费预算，避免花死费用；
/// - 若当前页/滚动到底仍无法填满且存在未锁定非试用高费卡，则尝试移除最高费非试用卡腾预算；
/// - 永远跳过已标记为固定不可修改的槽位。
/// </summary>
public static class DuelLineupPlanner
{
    public const int MinCardCost = 1;

    public static LineupDecision PlanEditor(DuelState state, KiboDuelRequest request, KiboDuelLayout layout)
    {
        var editor = state.Editor;
        if (editor is null) return new LineupDecision(LineupActionKind.Wait, Reason: "等待编队页识别结果");

        var occupied = editor.RightSlots.Where(s => s.Occupied).ToList();
        var emptyCount = KiboDuelLayout.DeckSize - occupied.Count;
        var maxCost = editor.MaxCost ?? 30;
        var usedCost = editor.UsedCost ?? occupied.Sum(s => s.Cost ?? 0);
        var isOverBudget = editor.IsCostOverLimit
            || (editor.UsedCost is { } u && editor.MaxCost is { } m && u > m)
            || (emptyCount <= 0 && state.ConsecutiveSaveFailures >= 2);

        if (isOverBudget)
        {
            var removable = occupied
                .Where(s => !s.IsTrial && !state.LockedEditorSlots.Contains(s.SlotIndex))
                .OrderByDescending(s => s.Cost ?? 0)
                .ThenBy(s => s.Level ?? 0)
                .ThenByDescending(s => s.SlotIndex)
                .FirstOrDefault();
            if (removable is not null)
            {
                var removedDesc = new DuelCardDescriptor(removable.Name, removable.Level, removable.Cost, removable.IsTrial);
                return new LineupDecision(
                    LineupActionKind.RemoveRightSlot,
                    TargetPoint: removable.RemovePoint,
                    SlotIndex: removable.SlotIndex,
                    Card: removedDesc,
                    Reason: $"费用超出上限（{usedCost}/{maxCost}），移除 {removable.SlotIndex + 1} 号位 {removable.Name ?? "奇波"}（{removable.Cost ?? 0}费 Lv.{removable.Level ?? 0}）腾出预算");
            }
            return new LineupDecision(LineupActionKind.Wait, Reason: $"费用超出上限（{usedCost}/{maxCost}）但未找到可移除的非试用奇波");
        }

        if (emptyCount <= 0)
            return new LineupDecision(LineupActionKind.SaveLineup, layout.Editor.SaveButton.ToClientPoint(), Reason: "阵容已满 8 只，保存修改");

        // 游戏编辑页点击左侧奇波是写入当前高亮焦点的右侧槽位；默认常停在固定 1 号试用位。
        // 必须先将焦点切到空槽位（+ 框），避免弹出「本场对决无法修改此奇波」提示。
        var hasFocusedEmpty = editor.RightSlots.Any(s => !s.Occupied && s.IsFocused)
            || (state.AssumedFocusedEmptySlot is { } assumedIdx
                && assumedIdx >= 0 && assumedIdx < editor.RightSlots.Count
                && !editor.RightSlots[assumedIdx].Occupied);
        if (!hasFocusedEmpty)
        {
            var firstEmpty = editor.RightSlots.FirstOrDefault(s => !s.Occupied);
            if (firstEmpty is not null)
            {
                var target = firstEmpty.Center != default
                    ? firstEmpty.Center
                    : layout.Editor.RightSlots[firstEmpty.SlotIndex].Center.ToClientPoint();
                return new LineupDecision(
                    LineupActionKind.SelectRightSlot,
                    TargetPoint: target,
                    SlotIndex: firstEmpty.SlotIndex,
                    Reason: $"先选中右侧空槽位 {firstEmpty.SlotIndex + 1}");
            }
        }

        var usedNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var slot in occupied)
        {
            var norm = DuelCardDescriptor.NormalizeName(slot.Name);
            if (norm.Length > 0) usedNames.Add(norm);
        }

        var remainingBudget = Math.Max(0, maxCost - usedCost);
        var reserveForOthers = Math.Max(0, emptyCount - 1) * MinCardCost;
        var maxAllowedForNext = remainingBudget - reserveForOthers;

        // 按「从上到下、从左到右」扫描默认小屋可见卡牌。
        var candidates = editor.VisibleLeftCards
            .Where(c => !c.AlreadySelected)
            .OrderBy(c => c.RowIndex)
            .ThenBy(c => c.ColIndex);

        foreach (var card in candidates)
        {
            var normName = DuelCardDescriptor.NormalizeName(card.Name);
            var cardKey = BuildCardKey(editor.BoxPageNumber ?? 1, state.EditorScrollCount, card);
            if (state.FailedEditorCardKeys.Contains(cardKey)) continue;
            if (state.AddedEditorCardKeys?.Contains(cardKey) == true) continue;
            if (normName.Length > 0 && state.RemovedEditorNames?.Contains(normName) == true) continue;

            // 规则 2：禁止同名/相同奇波
            if (normName.Length > 0 && usedNames.Contains(normName)) continue;

            var cost = card.Cost ?? (maxAllowedForNext < 5 ? 5 : 3);
            // 若能精确读到费用，确保不超上限且给剩余空位留保底 1 费。
            if (cost > maxAllowedForNext) continue;

            var descriptor = new DuelCardDescriptor(card.Name, card.Level, cost, card.IsTrial, PortraitSignature: card.PortraitSignature);
            return new LineupDecision(
                LineupActionKind.AddLeftCard,
                TargetPoint: card.Center,
                CardKey: cardKey,
                Card: descriptor,
                Reason: $"添加 {card.Name ?? "奇波"}（{cost}费 Lv.{card.Level ?? 0}，剩余预算 {remainingBudget}，空位 {emptyCount}）");
        }

        // 当前可见页没有满足条件的新卡：先向下滚，滚到上限再翻到下一页小屋。
        if (state.EditorScrollCount < request.MaxEditorScrollsPerBox)
            return new LineupDecision(LineupActionKind.ScrollLeftDown, Reason: $"当前视图无可用低费/不重复奇波，向下滚动（{state.EditorScrollCount + 1}/{request.MaxEditorScrollsPerBox}）");

        if (state.EditorBoxTurnCount < request.MaxEditorBoxTurns)
            return new LineupDecision(LineupActionKind.NextBoxPage, layout.Editor.NextBoxArrow.ToClientPoint(), Reason: $"当前小屋已扫完，翻到下一页（{state.EditorBoxTurnCount + 1}/{request.MaxEditorBoxTurns}）");

        // 费用紧绷导致所有小屋都凑不够时，尝试移除一只未锁定、非试用的最高费奇波腾出预算。
        if (maxAllowedForNext < 5)
        {
            var removable = occupied
                .Where(s => !s.IsTrial && !state.LockedEditorSlots.Contains(s.SlotIndex))
                .OrderByDescending(s => s.Cost ?? 0)
                .ThenBy(s => s.Level ?? 0)
                .FirstOrDefault();
            if (removable is not null)
            {
                return new LineupDecision(
                    LineupActionKind.RemoveRightSlot,
                    TargetPoint: removable.RemovePoint,
                    SlotIndex: removable.SlotIndex,
                    Card: new DuelCardDescriptor(removable.Name, removable.Level, removable.Cost, removable.IsTrial),
                    Reason: $"预算不足（余 {remainingBudget} 缺 {emptyCount} 位），移除 {removable.SlotIndex + 1} 号位 {removable.Name ?? "奇波"}（{removable.Cost ?? 0}费）");
            }
        }

        return new LineupDecision(LineupActionKind.Wait, Reason: "暂未找到可填补的奇波（可能可用数量不足或全被费用/锁定限制）");
    }

    public static string BuildCardKey(int boxPage, int scrollCount, RawEditorLeftCard card)
    {
        var norm = DuelCardDescriptor.NormalizeName(card.Name);
        return norm.Length > 0
            ? $"p{boxPage}:{norm}:c{card.Cost ?? -1}:l{card.Level ?? -1}:r{card.RowIndex}x{card.ColIndex}"
            : $"p{boxPage}:s{scrollCount}:r{card.RowIndex}x{card.ColIndex}";
    }
}
