using AzurAssistant.Contracts;
using AzurAssistant.Game.Ui;

namespace AzurAssistant.Features.HomeCenter;

internal sealed class HatcheryWorkflow(UiNavigator navigator, bool collect, bool incubate,
    Func<ObservedUi, Task<ObservedUi>>? collectObscuringOutput = null)
{
    public int Piles { get; private set; }
    public int Collected { get; private set; }
    public int Started { get; private set; }
    private bool _cardDepleted;
    private bool CanIncubate => incubate && !_cardDepleted;

    public async Task<ObservedUi> RunAsync(ObservedUi buildings, CancellationToken token)
    {
        if (!collect && !incubate) return buildings;
        var inspected = new HashSet<int>();
        var processedPiles = new HashSet<int>();
        var seenNumbers = new HashSet<int>();
        var retriedCollection = false;
        var highestSeen = 0;
        int? lastNumberAtBottom = null;
        // The list can reopen at any offset. Shorter passes recover cards clipped at a
        // boundary, or skipped when a drag scrolls farther than the requested distance.
        for (var pass = 0; pass < 3; pass++)
        {
            var down = pass != 1;
            var distance = pass == 0 ? 255 : 130;
            var stationary = 0;
            var drags = 0;
            var interruptedWithoutMovement = 0;
            while (true)
            {
                if (!buildings.Ui.Has("shelf"))
                    buildings = await navigator.WaitAsync("确认生产建筑列表已显示", token, "shelf", DailyPage.Buildings);
                var labels = NumberedTargets(buildings, "building-no:");
                if (labels.Count == 0) throw new UiStepException("未能确认生产建筑编号");
                highestSeen = Math.Max(highestSeen, labels.Keys.Max());
                seenNumbers.UnionWith(labels.Where(p => p.Value.Y + 204 <= 932).Select(p => p.Key));

                var checkedCards = NumberedTargets(buildings, "building-checked:");
                var obscuredCard = labels.Any(entry =>
                {
                    // A later card in the same row also establishes the first card's number when
                    // the banner covers its printed header. A clipped row is checked after scrolling.
                    var number = entry.Key - (entry.Key - 1) % 4;
                    var y = entry.Value.Y;
                    return y + 204 <= 932 && !inspected.Contains(number) && !checkedCards.ContainsKey(number)
                        && buildings.Frame.DeferIfObscured(207, y - 12, 206, 216);
                });
                if (obscuredCard)
                {
                    buildings = await navigator.WaitAsync("重新确认被遮挡的建筑", token, "shelf", DailyPage.Buildings);
                    continue;
                }
                var piles = buildings.Ui.Targets.Keys.Where(k => k.StartsWith("pile-", StringComparison.Ordinal))
                    .ToDictionary(k => int.Parse(k.AsSpan(k.IndexOf(':') + 1)), k => k);
                int? next = null;
                foreach (var number in checkedCards.Keys.Order())
                {
                    if (!labels.ContainsKey(number)) continue;
                    if (!piles.TryGetValue(number, out var pileKey) || processedPiles.Contains(number)
                        || !CanIncubate && pileKey.StartsWith("pile-idle:", StringComparison.Ordinal))
                        inspected.Add(number);
                    else if (!pileKey.StartsWith("pile-unknown:", StringComparison.Ordinal))
                        next ??= number;
                }

                if (next is int target)
                {
                    var pile = await navigator.TransitionAsync(buildings, piles[target], $"打开 NO.{target} 孵化桩", token, "close",
                        accept: (current, _) => Task.FromResult(SlotsKnown(current)), pages: [DailyPage.Hatchery]);
                    pile = await ProcessPileAsync(pile, token);
                    buildings = await navigator.TransitionAsync(pile, "close", $"关闭 NO.{target} 孵化桩", token, "shelf", pages: [DailyPage.Buildings]);
                    processedPiles.Add(target);
                    inspected.Add(target);
                    Piles++;
                    if (_cardDepleted && !collect) return buildings;
                    stationary = 0;
                    continue;
                }

                if (stationary >= 2)
                {
                    var unbound = buildings.Ui.Has("building-unbound");
                    if (down) lastNumberAtBottom = unbound ? null : labels.Keys.Max();
                    if (!unbound && lastNumberAtBottom == highestSeen && inspected.Count == highestSeen) return buildings;
                    // A complete card remained unreadable when we reached an edge. Clear new
                    // yield bubbles once before the next pass, retaining confirmed IDs.
                    if (!retriedCollection && collectObscuringOutput != null && pass < 2 && seenNumbers.Any(n => !inspected.Contains(n)))
                    {
                        retriedCollection = true;
                        buildings = await collectObscuringOutput(buildings);
                    }
                    break;
                }
                if (++drags > 60) throw new UiStepException("生产建筑列表在限定次数内未到达边界");
                var dragStart = new ClientPoint(stationary == 0 ? 1120 : 790, down ? 785 : 445);
                var dragEnd = dragStart with { Y = dragStart.Y + (down ? -distance : distance) };
                var interrupted = false;
                try
                {
                    buildings = await navigator.DragRowAsync(buildings, dragStart, dragEnd,
                        down ? "向下查找孵化桩" : "向上查找孵化桩", token);
                }
                catch (InterruptedDragException ex) when (ex.InnerException?.GetType() == typeof(InputUnavailableException))
                {
                    // The mouse was released; the list may already have scrolled.
                    interrupted = true;
                    navigator.Log("建筑列表翻页中断，重新确认可见编号");
                    buildings = await navigator.WaitAsync("重新读取翻页后的建筑列表", token, "shelf", DailyPage.Buildings);
                }
                if (!buildings.Ui.Has("shelf"))
                    buildings = await navigator.WaitAsync("确认翻页后的生产建筑编号", token, "shelf", DailyPage.Buildings);
                var after = NumberedTargets(buildings, "building-no:");
                var unchanged = labels.Count == after.Count && labels.All(p => after.TryGetValue(p.Key, out var other)
                    && Math.Abs(p.Value.Y - other.Y) <= 3);
                interruptedWithoutMovement = interrupted && unchanged ? interruptedWithoutMovement + 1 : 0;
                if (interruptedWithoutMovement >= 2)
                    throw new UiStepException("建筑列表连续两次翻页中断且编号未移动");
                stationary = !interrupted && unchanged ? stationary + 1 : 0;
            }
        }
        var missing = Enumerable.Range(1, highestSeen).Where(n => !inspected.Contains(n)).Take(8).ToArray();
        if (missing.Length == 0)
            throw new UiStepException(buildings.Ui.Has("building-unbound")
                ? "复查后仍有可见建筑无法确认编号" : "复查后仍未确认生产建筑列表末尾");
        throw new UiStepException("复查后仍未确认生产建筑：" + string.Join("、", missing.Select(n => $"NO.{n}")));
    }

    private static Dictionary<int, ClientPoint> NumberedTargets(ObservedUi page, string prefix) =>
        page.Ui.Targets.Where(p => p.Key.StartsWith(prefix, StringComparison.Ordinal))
            .ToDictionary(p => int.Parse(p.Key.AsSpan(prefix.Length)), p => p.Value);

    private async Task<ObservedUi> ProcessPileAsync(ObservedUi pile, CancellationToken token)
    {
        while (collect)
        {
            var ready = Count(pile, "slot-ready-");
            if (ready == 0) break;
            if (!pile.Ui.Has("finish"))
            {
                var target = First(pile, "ready-egg-") ?? pile.Ui.Targets.Keys.First(k => k.StartsWith("slot-ready-"));
                pile = await navigator.TransitionAsync(pile, target, "选择孵化完成的奇波蛋", token,
                    accept: (current, _) => Task.FromResult(current.Ui.Page == DailyPage.HatchedPet || current.Ui.Has("finish")),
                    allowRetry: false, pages: [DailyPage.Hatchery, DailyPage.HatchedPet]);
            }
            if (pile.Ui.Page == DailyPage.Hatchery)
                pile = await navigator.TransitionAsync(pile, "finish", "收取孵化完成的奇波", token, "pet-close",
                    allowRetry: false, pages: [DailyPage.HatchedPet]);
            pile = await navigator.TransitionAsync(pile, "pet-close", "关闭奇波展示并确认收取", token,
                accept: (current, _) => Task.FromResult(SlotsKnown(current) && Count(current,"slot-ready-") == ready - 1),
                pages: [DailyPage.Hatchery]);
            Collected++;
        }
        var nextEggIndex = 0;
        while (CanIncubate)
        {
            var idle = Count(pile, "slot-idle-");
            if (idle == 0) break;
            var candidate = FirstEgg(pile, nextEggIndex);
            if (candidate is null)
            {
                if (pile.Ui.Has("egg-list-end") || nextEggIndex > 0) break;
                throw new UiStepException("有空闲孵化位，未能确认靠前的可用蛋或蛋列表末尾");
            }
            var (eggIndex, egg) = candidate.Value;
            var start = "start-" + egg;
            if (!pile.Ui.Has(start))
            {
                pile = await navigator.TransitionAsync(pile, egg, "选择靠前的可用奇波蛋", token,
                    allowRetry: false,
                    accept: (current, _) => Task.FromResult(current.Ui.Has(start) || current.Ui.Has("busy-" + egg)),
                    pages: [DailyPage.Hatchery]);
                if (!pile.Ui.Has(start))
                {
                    nextEggIndex = eggIndex + 1;
                    continue;
                }
            }
            var occupied = Count(pile, "slot-occupied-");
            bool Confirmed(ObservedUi current) => current.Ui.Page == DailyPage.Hatchery && SlotsKnown(current)
                && Count(current, "slot-idle-") == idle - 1 && Count(current, "slot-occupied-") == occupied + 1;
            pile = await navigator.TransitionAsync(pile, start, "开始孵化奇波蛋", token, allowRetry: false,
                accept: (current, _) => Task.FromResult(current.Ui.Page is DailyPage.HatchConfirmation or DailyPage.HatchCardDepleted || Confirmed(current)),
                pages: [DailyPage.Hatchery, DailyPage.HatchConfirmation, DailyPage.HatchCardDepleted]);
            if (pile.Ui.Page == DailyPage.HatchConfirmation)
                pile = await navigator.TransitionAsync(pile, "confirm", "确认本次孵化并检查孵化队列", token, allowRetry: false,
                    accept: (current, _) => Task.FromResult(current.Ui.Page == DailyPage.HatchCardDepleted || Confirmed(current)),
                    pages: [DailyPage.Hatchery, DailyPage.HatchCardDepleted]);
            if (pile.Ui.Page == DailyPage.HatchCardDepleted)
            {
                _cardDepleted = true;
                return await navigator.TransitionAsync(pile, "confirm-card-cancel", "默认星结卡不足，请自行补充或切换默认星结卡。", token,
                    "close", pages: [DailyPage.Hatchery]);
            }
            Started++;
            nextEggIndex = eggIndex + 1;
        }
        return pile;
    }

    private static string? First(ObservedUi pile, string prefix) => pile.Ui.Targets.Keys.FirstOrDefault(k =>
        k.StartsWith(prefix, StringComparison.Ordinal) && int.TryParse(k.AsSpan(prefix.Length), out _));
    private static (int Index, string Key)? FirstEgg(ObservedUi pile, int minIndex)
    {
        int? best = null;
        string? key = null;
        foreach (var candidate in pile.Ui.Targets.Keys)
        {
            if (!candidate.StartsWith("egg-", StringComparison.Ordinal) || !int.TryParse(candidate.AsSpan(4), out var index) || index < minIndex)
                continue;
            if (best is null || index < best) { best = index; key = candidate; }
        }
        return best is int found ? (found, key!) : null;
    }
    private static int Count(ObservedUi page, string prefix) => page.Ui.Targets.Keys.Count(k => k.StartsWith(prefix, StringComparison.Ordinal));
    private static bool SlotsKnown(ObservedUi page)
    {
        if (page.Ui.Page != DailyPage.Hatchery) return false;
        for (var row = 0; row < 4; row++)
        {
            if (new[] { "slot-idle-", "slot-ready-", "slot-occupied-" }.Count(key => page.Ui.Has(key + row)) == 1) continue;
            page.Frame.DeferIfObscured(286, 550 + row * 99, 143, 92);
            return false;
        }
        return true;
    }
}
