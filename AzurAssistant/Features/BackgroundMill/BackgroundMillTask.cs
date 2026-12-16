using System.Diagnostics;
using AzurAssistant.Contracts;
using AzurAssistant.Features.HomeCenter;
using AzurAssistant.Game.Ui;
using AzurAssistant.Runtime;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.BackgroundMill;

/// <summary>
/// 自动磨坊实用工具：自动进入磨坊（或接管已打开的磨坊界面），定期领取已完成的磨粉，
/// 并在低品级原料耗尽或不足一份消耗时通过品级弹窗逐级切换（1★→5★）补满队列。
/// </summary>
public sealed class BackgroundMillTask(
    IDailyUiRecognizer recognizer,
    BuildingNumberReader buildingReader,
    PpOcrReader ocr,
    DailyUiTiming timing,
    CombatMenuRecovery? combat,
    BackgroundMillOptions options) : IGameTask
{
    public string Id => "background-mill";
    public string Name => "自动磨坊";

    public async Task<TaskResult> ExecuteAsync(TaskContext context, CancellationToken token)
    {
        if (MillLayout.Validate(options.Recipes, options.PollIntervalSeconds) is { } error)
            return new(false, error);

        var recipes = MillLayout.NormalizeRecipes(options.Recipes);
        var pollDelay = TimeSpan.FromSeconds(options.PollIntervalSeconds);
        var navigator = new UiNavigator(context, recognizer, timing, combat);
        var session = new HomeBuildingSession(navigator, buildingReader, ocr, context);
        var exhausted = new HashSet<string>(StringComparer.Ordinal);
        var starAligned = new HashSet<string>(StringComparer.Ordinal);
        var unitCosts = new Dictionary<string, int>(StringComparer.Ordinal);
        var totalClaims = 0;
        var totalBatches = 0;

        context.Log($"自动磨坊已启动：配方={string.Join("、", recipes)}，检查间隔 {options.PollIntervalSeconds} 秒");

        var production = await EnsureMillOpenAsync(context, navigator, session, token);

        while (!token.IsCancellationRequested)
        {
            if (production.Ui.Page != DailyPage.HomeProduction)
                production = await EnsureMillOpenAsync(context, navigator, session, token);

            var (afterClaim, claimedNow) = await ClaimFinishedAsync(navigator, production, token);
            production = afterClaim;
            totalClaims += claimedNow;

            if (exhausted.Count < recipes.Count && Count(production, "idle-") > 0)
            {
                var (afterFill, batchesNow) = await FillIdleSlotsAsync(
                    context, navigator, production, recipes, exhausted, starAligned, unitCosts, token);
                production = afterFill;
                totalBatches += batchesNow;
            }

            production = await navigator.WaitAsync("复核磨坊队列状态", token, "close", DailyPage.HomeProduction);
            var doneCount = Count(production, "done-");
            if (doneCount > 0)
                continue;

            var idleCount = Count(production, "idle-");
            if (exhausted.Count >= recipes.Count)
            {
                if (idleCount >= HomeCraftCatalog.QueueSlots)
                {
                    var message = $"自动磨坊完成：共领取 {totalClaims} 轮，提交 {totalBatches} 批制作，所有选中配方原料均已耗尽。";
                    context.Log(message);
                    return new(true, message);
                }
                context.Log($"所有选中配方已无可补充原料，等待剩余 {HomeCraftCatalog.QueueSlots - idleCount} 项队列完成后自动领取（{options.PollIntervalSeconds} 秒后复查）");
            }
            else
            {
                context.Log($"本轮检查完毕（空闲槽 {idleCount}/{HomeCraftCatalog.QueueSlots}，已领 {totalClaims} 轮，已提交 {totalBatches} 批），{options.PollIntervalSeconds} 秒后复查");
            }

            await context.Execution.DelayAsync(pollDelay, token);
            production = await ObserveProductionOrRecoverAsync(context, navigator, session, token);
        }

        return new(false, "功能已取消") { Stopped = true };
    }

    private async Task<ObservedUi> ObserveProductionOrRecoverAsync(
        TaskContext context, UiNavigator navigator, HomeBuildingSession session, CancellationToken token)
    {
        try
        {
            var fresh = await navigator.ObserveFreshAsync("定时唤醒复查磨坊页面", token);
            if (fresh.Ui.Page == DailyPage.HomeProduction)
                return fresh;
        }
        catch (UiStepException) { }
        return await EnsureMillOpenAsync(context, navigator, session, token);
    }

    private async Task<ObservedUi> EnsureMillOpenAsync(
        TaskContext context, UiNavigator navigator, HomeBuildingSession session, CancellationToken token)
    {
        for (var step = 0; step < 12; step++)
        {
            token.ThrowIfCancellationRequested();
            var current = await navigator.WaitAsync("确认当前所在界面以进入磨坊", token, null,
                DailyPage.HomeProduction, DailyPage.Buildings, DailyPage.HomeCenter,
                DailyPage.Menu, DailyPage.World, DailyPage.HomeReward, DailyPage.HomeLevelUp, DailyPage.Unknown);

            switch (current.Ui.Page)
            {
                case DailyPage.HomeLevelUp:
                    await navigator.DismissHomeLevelUpAsync(current, token,
                        DailyPage.HomeProduction, DailyPage.HomeReward, DailyPage.Buildings, DailyPage.HomeCenter);
                    continue;
                case DailyPage.HomeReward:
                    await navigator.TransitionAsync(current, "home-reward-close", "关闭制作收获弹窗", token,
                        pages: [DailyPage.HomeProduction, DailyPage.HomeLevelUp, DailyPage.Buildings]);
                    continue;
                case DailyPage.HomeProduction:
                {
                    var title = await session.ReadDetailTitleAsync(current, token);
                    if (HomeCraftCatalog.CanonicalName(title) == MillLayout.MillBuildingName)
                        return await navigator.WaitAsync("确认磨坊界面就绪", token, "close", DailyPage.HomeProduction);
                    context.Log($"当前打开的是「{(string.IsNullOrEmpty(title) ? "未知设施" : title)}」，关闭后前往磨坊");
                    await session.CloseFacilityAsync(current, string.IsNullOrEmpty(title) ? "当前设施" : title, token);
                    continue;
                }
                case DailyPage.Buildings:
                    return await OpenMillFromBuildingsAsync(context, navigator, session, current, token);
                case DailyPage.HomeCenter:
                    await navigator.TransitionAsync(current, "home-buildings", "打开建筑管理", token,
                        "buildings-claim-label", pages: [DailyPage.Buildings]);
                    continue;
                case DailyPage.Menu:
                case DailyPage.World:
                    await navigator.EnterFromMenuAsync("menu-home", "进入家园中枢", token,
                        "home-dining", pages: [DailyPage.HomeCenter]);
                    continue;
                default:
                    if (await IsStarPopupOpenAsync(current.Frame, token))
                    {
                        await ClickPointAsync(context, navigator, "关闭残留的原料品级弹窗", MillLayout.StarPopupClosePoint, token);
                        await context.Execution.DelayAsync(timing.ActionSettle, token);
                        continue;
                    }
                    var recovery = new MenuRecovery(recognizer, timing with { StepTimeout = TimeSpan.FromSeconds(5) });
                    var recovered = await recovery.EnsureAsync(context, token, acceptHomeCenter: true);
                    if (!recovered.Success)
                        throw new UiStepException(recovered.Message);
                    continue;
            }
        }
        throw new UiStepException("未能在限定步骤内进入磨坊界面。");
    }

    private async Task<ObservedUi> OpenMillFromBuildingsAsync(
        TaskContext context, UiNavigator navigator, HomeBuildingSession session, ObservedUi buildings, CancellationToken token)
    {
        var probedUnnamed = new HashSet<int>();
        foreach (var probeUnnamed in new[] { false, true })
        {
            var preferUp = ShouldStartUpward(buildings, session);
            for (var pass = 0; pass < 2; pass++)
            {
                var down = preferUp ? pass == 1 : pass == 0;
                var distance = pass == 0 ? 255 : 130;
                var triedNamed = new HashSet<int>();
                var stationary = 0;
                var drags = 0;
                while (true)
                {
                    if (!buildings.Ui.Has("shelf"))
                        buildings = await navigator.WaitAsync("确认生产建筑列表已显示", token, "shelf", DailyPage.Buildings);

                    int? candidate = null;
                    string? intended = null;
                    foreach (var number in HomeBuildingSession.VisibleOpenNumbers(buildings))
                    {
                        if (triedNamed.Contains(number)) continue;
                        var identity = await session.TryIdentifyVisibleAsync(buildings, number, token);
                        if (identity is null || identity.IsHatchery) continue;
                        if (HomeCraftCatalog.CanonicalName(identity.Name) == MillLayout.MillBuildingName)
                        {
                            candidate = number;
                            intended = MillLayout.MillBuildingName;
                            break;
                        }
                    }

                    if (candidate is null && probeUnnamed)
                    {
                        foreach (var number in HomeBuildingSession.VisibleOpenNumbers(buildings))
                        {
                            if (probedUnnamed.Contains(number) || session.TryGetCached(number, out _)) continue;
                            candidate = number;
                            probedUnnamed.Add(number);
                            break;
                        }
                    }

                    if (candidate is int targetNumber)
                    {
                        triedNamed.Add(targetNumber);
                        var label = intended ?? "未读到名称的设施";
                        OpenedFacility opened;
                        try
                        {
                            opened = await session.OpenAndIdentifyAsync(targetNumber, label, token);
                        }
                        catch (UiStepException error)
                        {
                            context.Log($"打开 NO.{targetNumber} {label} 未确认：{error.Message}");
                            navigator.ForgetFailedAction(DailyPage.Buildings, "building-open:" + targetNumber);
                            buildings = await session.CloseUnexpectedOrRethrowAsync(label, token, error);
                            stationary = 0;
                            continue;
                        }

                        if (opened.Page.Ui.Page == DailyPage.HomeProduction
                            && HomeCraftCatalog.CanonicalName(opened.Identity?.Name ?? "") == MillLayout.MillBuildingName)
                        {
                            return await navigator.WaitAsync("确认磨坊制作页已显示", token, "close", DailyPage.HomeProduction);
                        }

                        buildings = await session.CloseFacilityAsync(opened.Page, opened.Identity?.Name ?? label, token);
                        stationary = 0;
                        continue;
                    }

                    if (stationary >= 2) break;
                    if (++drags > 60) throw new UiStepException("建筑列表翻页超过上限，仍未找到磨坊。");

                    var before = HomeBuildingSession.NumberedTargets(buildings, "building-no:");
                    var dragStart = new ClientPoint(stationary == 0 ? 1120 : 790, down ? 785 : 445);
                    var dragEnd = dragStart with { Y = dragStart.Y + (down ? -distance : distance) };
                    (buildings, _) = await session.DragBuildingsListAsync(buildings, dragStart, dragEnd,
                        down ? "向下查找磨坊" : "向上查找磨坊", token);
                    if (!buildings.Ui.Has("shelf"))
                        buildings = await navigator.WaitAsync("确认翻页后的建筑列表", token, "shelf", DailyPage.Buildings);
                    var after = HomeBuildingSession.NumberedTargets(buildings, "building-no:");
                    stationary = before.Count == after.Count && before.All(p => after.TryGetValue(p.Key, out var o)
                        && Math.Abs(p.Value.Y - o.Y) <= 3) ? stationary + 1 : 0;
                }
            }
        }
        throw new UiStepException("未在建筑列表中找到磨坊。");
    }

    private static bool ShouldStartUpward(ObservedUi buildings, HomeBuildingSession session)
    {
        var cached = session.Identities
            .Where(p => !p.Value.IsHatchery && HomeCraftCatalog.CanonicalName(p.Value.Name) == MillLayout.MillBuildingName)
            .Select(p => p.Key)
            .ToArray();
        if (cached.Length == 0) return false;
        var visible = HomeBuildingSession.NumberedTargets(buildings, "building-no:").Keys;
        return visible.Any() && cached.All(number => number < visible.Min());
    }

    private async Task<(ObservedUi Page, int Claimed)> ClaimFinishedAsync(
        UiNavigator navigator, ObservedUi production, CancellationToken token)
    {
        var claimed = 0;
        for (var attempt = 0; attempt < 8 && Count(production, "done-") > 0; attempt++)
        {
            var key = production.Ui.Targets.Keys.First(k => k.StartsWith("done-", StringComparison.Ordinal));
            var remaining = Count(production, "done-");
            production = await navigator.TransitionAsync(production, key, "领取磨坊完成的产物", token, allowRetry: false,
                accept: (current, _) => Task.FromResult(current.Ui.Page == DailyPage.HomeReward
                    || current.Ui.Page == DailyPage.HomeLevelUp
                    || current.Ui.Page == DailyPage.HomeProduction && Count(current, "done-") < remaining),
                pages: [DailyPage.HomeProduction, DailyPage.HomeReward, DailyPage.HomeLevelUp]);
            claimed++;
            if (production.Ui.Page == DailyPage.HomeLevelUp)
                production = await navigator.DismissHomeLevelUpAsync(production, token, DailyPage.HomeReward, DailyPage.HomeProduction);
            if (production.Ui.Page == DailyPage.HomeReward)
                production = await navigator.TransitionAsync(production, "home-reward-close", "关闭制作收获弹窗", token,
                    pages: [DailyPage.HomeProduction, DailyPage.HomeLevelUp]);
            if (production.Ui.Page == DailyPage.HomeLevelUp)
                production = await navigator.DismissHomeLevelUpAsync(production, token, DailyPage.HomeProduction);
        }
        return (production, claimed);
    }

    private async Task<(ObservedUi Page, int Batches)> FillIdleSlotsAsync(
        TaskContext context,
        UiNavigator navigator,
        ObservedUi production,
        IReadOnlyList<string> recipes,
        HashSet<string> exhausted,
        HashSet<string> starAligned,
        Dictionary<string, int> unitCosts,
        CancellationToken token)
    {
        var batches = 0;
        foreach (var recipe in recipes)
        {
            if (exhausted.Contains(recipe)) continue;
            if (Count(production, "idle-") == 0) break;

            var label = await FindRecipeLabelAsync(production, HomeCraftCatalog.MaterialListRegion, recipe, token);
            if (label is null)
            {
                context.Log($"磨坊列表中未找到「{recipe}」，标记为跳过");
                exhausted.Add(recipe);
                continue;
            }

            if (HomeCraftCatalog.InspectRecipeDimmed(production.Frame, label.Value).Dimmed)
            {
                context.Log($"「{recipe}」卡片已变暗，所有品级原料均不足");
                exhausted.Add(recipe);
                continue;
            }

            var (selectedPage, selected) = await SelectRecipeAsync(context, navigator, production, recipe, token);
            production = selectedPage;
            if (!selected) continue;

            for (var round = 0; round < HomeCraftCatalog.QueueSlots + 6 && Count(production, "idle-") > 0; round++)
            {
                production = await navigator.WaitAsync($"核对「{recipe}」原料与数量", token, "close", DailyPage.HomeProduction);
                var ratio = await TryReadMaterialRatioAsync(production.Frame, token);
                var isRed = MillLayout.HasRedOwnedCount(production.Frame);
                var qty = await ReadCraftQuantityAsync(production, token);

                if (ratio is { } r && qty is int q && q > 0 && r.Required >= q && r.Required % q == 0)
                    unitCosts[recipe] = Math.Max(1, r.Required / q);

                var unitCost = unitCosts.GetValueOrDefault(recipe, 1);
                var insufficient = isRed || (ratio is { } cur && cur.Owned < cur.Required);

                if (!starAligned.Contains(recipe) || insufficient)
                {
                    var (afterStar, usable) = await TrySelectLowestUsableStarAsync(
                        context, navigator, production, recipe, unitCost, token);
                    production = afterStar;
                    if (!usable)
                    {
                        exhausted.Add(recipe);
                        break;
                    }
                    starAligned.Add(recipe);
                }

                production = await navigator.WaitAsync($"准备设置「{recipe}」MAX 数量", token, "close", DailyPage.HomeProduction);
                if (production.Ui.Has("max"))
                    production = await navigator.TransitionAsync(production, "max", $"将「{recipe}」数量设为 MAX", token,
                        pages: [DailyPage.HomeProduction]);

                production = await navigator.WaitAsync($"准备提交「{recipe}」生产", token, "close", DailyPage.HomeProduction);
                if (!production.Ui.Has("start"))
                {
                    context.Log($"「{recipe}」当前未识别到开始生产按钮，重新校准品级");
                    starAligned.Remove(recipe);
                    continue;
                }

                navigator.ForgetFailedAction(DailyPage.HomeProduction, "start");
                var idleBefore = Count(production, "idle-");
                try
                {
                    production = await navigator.TransitionAsync(production, "start", $"开始生产「{recipe}」", token,
                        allowRetry: false,
                        accept: (current, _) => Task.FromResult(current.Ui.Page == DailyPage.HomeProduction
                            && Count(current, "idle-") == idleBefore - 1),
                        pages: [DailyPage.HomeProduction]);
                    batches++;
                }
                catch (UiStepException ex)
                {
                    context.Log($"提交「{recipe}」未增加队列（{ex.Message}），重新检查原料品级");
                    starAligned.Remove(recipe);
                    production = await navigator.WaitAsync("确认仍在磨坊制作页", token, "close", DailyPage.HomeProduction);
                }
            }
        }
        return (production, batches);
    }

    private async Task<(ObservedUi Page, bool Usable)> TrySelectLowestUsableStarAsync(
        TaskContext context,
        UiNavigator navigator,
        ObservedUi production,
        string recipe,
        int unitCost,
        CancellationToken token)
    {
        var triedCardXs = new List<int>();
        for (var attempt = 0; attempt < 5; attempt++)
        {
            await ClickPointAsync(context, navigator, $"打开「{recipe}」原料品级选择弹窗", MillLayout.MaterialIconPoint, token);
            var popupFrame = await WaitForStarPopupAsync(context, navigator, token);
            if (popupFrame is null)
            {
                context.Log($"未能确认「{recipe}」原料品级弹窗已打开");
                var page = await navigator.WaitAsync("确认回到磨坊界面", token, "close", DailyPage.HomeProduction);
                return (page, false);
            }

            var cards = await ReadStarCardsAsync(popupFrame, token);
            context.Log($"「{recipe}」品级弹窗识别到 {cards.Count} 个星级（单份消耗={unitCost}）："
                + (cards.Count == 0 ? "无" : string.Join("、", cards.Select((c, idx) => $"{idx + 1}档={c.Stock}"))));

            var chosen = cards.FirstOrDefault(c =>
                c.Stock >= unitCost && !triedCardXs.Any(usedX => Math.Abs(usedX - c.CenterX) <= 25));
            if (chosen == default)
            {
                context.Log($"「{recipe}」所有可用星级库存均不足（需要 ≥ {unitCost}），标记耗尽");
                await ClickPointAsync(context, navigator, "关闭原料品级弹窗", MillLayout.StarPopupClosePoint, token);
                var back = await navigator.WaitAsync("关闭品级弹窗后确认磨坊界面", token, "close", DailyPage.HomeProduction);
                return (back, false);
            }

            triedCardXs.Add(chosen.CenterX);
            await ClickPointAsync(context, navigator, $"选择库存 {chosen.Stock} 的原料品级",
                new ClientPoint(chosen.CenterX, MillLayout.StarPopupCardCenterY), token);
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(350), token);
            await ClickPointAsync(context, navigator, "点击「使用」切换原料品级", MillLayout.StarPopupUsePoint, token);

            production = await navigator.WaitAsync("切换品级后确认返回磨坊界面", token, "close", DailyPage.HomeProduction);
            var afterRatio = await TryReadMaterialRatioAsync(production.Frame, token);
            var stillRed = MillLayout.HasRedOwnedCount(production.Frame);
            if (!stillRed && (afterRatio is null || afterRatio.Value.Owned >= afterRatio.Value.Required))
                return (production, true);

            context.Log($"切换后「{recipe}」原料仍不足（{afterRatio?.Owned}/{afterRatio?.Required}），尝试更高星级");
        }
        return (production, false);
    }

    private async Task<FrameSnapshot?> WaitForStarPopupAsync(TaskContext context, UiNavigator navigator, CancellationToken token)
    {
        var deadline = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(deadline) < TimeSpan.FromSeconds(4))
        {
            var observed = await navigator.ObserveFreshAsync("等待原料品级弹窗", token);
            if (await IsStarPopupOpenAsync(observed.Frame, token))
                return observed.Frame;
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(120), token);
        }
        return null;
    }

    private async Task<bool> IsStarPopupOpenAsync(FrameSnapshot frame, CancellationToken token)
    {
        foreach (var scale in new[] { 2 })
        {
            var titleBlocks = await ocr.ReadAsync(frame, token, MillLayout.StarPopupTitleRegion, scale);
            var title = string.Concat(titleBlocks.Select(b => b.Text));
            if (MillLayout.IsStarPopupTitle(title)) return true;
        }
        var btnBlocks = await ocr.ReadAsync(frame, token, MillLayout.StarPopupUseButtonRegion, 2, OcrPreprocessing.WhiteText);
        return MillLayout.IsStarPopupUseButton(string.Concat(btnBlocks.Select(b => b.Text)));
    }

    private async Task<IReadOnlyList<MillLayout.StarCardStock>> ReadStarCardsAsync(FrameSnapshot frame, CancellationToken token)
    {
        IReadOnlyList<MillLayout.StarCardStock> best = [];
        foreach (var (scale, prep) in new (int, OcrPreprocessing)[]
        {
            (2, OcrPreprocessing.WhiteText),
            (3, OcrPreprocessing.WhiteText),
            (2, OcrPreprocessing.Original),
            (3, OcrPreprocessing.Original)
        })
        {
            var blocks = await ocr.ReadAsync(frame, token, MillLayout.StarPopupCardsCountStrip, scale, prep);
            var parsed = MillLayout.ParseStarCards(blocks);
            if (parsed.Count > best.Count) best = parsed;
            if (best.Count >= 5) break;
        }
        return best;
    }

    private async Task<(ObservedUi Page, bool Selected)> SelectRecipeAsync(
        TaskContext context, UiNavigator navigator, ObservedUi production, string recipe, CancellationToken token)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            production = await navigator.WaitAsync("确认磨坊页后再选择配方", token, "close", DailyPage.HomeProduction);
            if (await DetailTitleMatchesAsync(production, recipe, token))
                return (await navigator.WaitAsync("复核已选配方详情", token, "close", DailyPage.HomeProduction), true);

            var search = production;
            var found = await FindRecipeLabelAsync(search, HomeCraftCatalog.MaterialListRegion, recipe, token);
            if (found is null)
                return (production, false);

            production = await navigator.WaitAsync("取新鲜磨坊页点击配方", token, "close", DailyPage.HomeProduction);
            var label = found.Value;
            if (HomeCraftCatalog.InspectRecipeDimmed(production.Frame, label).Dimmed)
                return (production, false);

            var targets = new Dictionary<string, ClientPoint>(production.Ui.Targets)
            {
                ["recipe:" + recipe] = label.Point
            };
            var withTarget = production with { Ui = production.Ui with { Targets = targets } };
            try
            {
                var confirmed = await navigator.TransitionAsync(withTarget, "recipe:" + recipe, $"选择配方「{recipe}」", token,
                    accept: async (current, ct) =>
                        current.Ui.Page == DailyPage.HomeProduction && await DetailTitleMatchesAsync(current, recipe, ct),
                    timeout: TimeSpan.FromSeconds(10),
                    pages: [DailyPage.HomeProduction]);
                return (confirmed, true);
            }
            catch (UiStepException ex) when (ex.Message.Contains("识别帧已过期", StringComparison.Ordinal) && attempt == 0)
            {
                context.Log($"选择「{recipe}」时识别帧已过期，重试一次");
            }
            catch (UiStepException ex)
            {
                context.Log($"选择配方「{recipe}」未确认：{ex.Message}");
                return (await navigator.WaitAsync("确认仍在磨坊页", token, "close", DailyPage.HomeProduction), false);
            }
        }
        return (production, false);
    }

    private async Task<(int Owned, int Required)?> TryReadMaterialRatioAsync(FrameSnapshot frame, CancellationToken token)
    {
        foreach (var (scale, prep) in new (int, OcrPreprocessing)[]
        {
            (2, OcrPreprocessing.Original),
            (3, OcrPreprocessing.Original),
            (3, OcrPreprocessing.LocalContrast)
        })
        {
            var blocks = await ocr.ReadAsync(frame, token, MillLayout.MaterialCountRegion, scale, prep);
            if (MillLayout.TryParseMaterialRatio(blocks, out var owned, out var required))
                return (owned, required);
        }
        return null;
    }

    private async Task<int?> ReadCraftQuantityAsync(ObservedUi page, CancellationToken token)
    {
        var region = page.Ui.Targets.TryGetValue("max", out var maxPoint)
            ? HomeCraftCatalog.CraftQtyRegionAtMax(maxPoint)
            : HomeCraftCatalog.CraftQtyRegion;
        foreach (var scale in new[] { 2, 3 })
        {
            var blocks = await ocr.ReadAsync(page.Frame, token, region, scale);
            var text = string.Concat(blocks.OrderBy(b => b.Y).ThenBy(b => b.X).Select(b => b.Text));
            if (HomeCraftCatalog.ParseCraftQuantity(text) is int value) return value;
        }
        return null;
    }

    private async Task<bool> DetailTitleMatchesAsync(ObservedUi page, string expected, CancellationToken token)
    {
        foreach (var (scale, prep) in new (int, OcrPreprocessing)[]
        {
            (2, OcrPreprocessing.Original),
            (3, OcrPreprocessing.Original),
            (2, OcrPreprocessing.WhiteText),
            (3, OcrPreprocessing.WhiteText),
            (3, OcrPreprocessing.LocalContrast)
        })
        {
            var blocks = await ocr.ReadAsync(page.Frame, token, HomeCraftCatalog.DetailTitleRegion, scale, prep);
            var text = string.Concat(blocks.OrderBy(b => b.Y).ThenBy(b => b.X).Select(b => b.Text));
            if (!string.IsNullOrEmpty(text) && HomeCraftCatalog.NamesMatch(text, expected))
                return true;
        }
        return false;
    }

    private async Task<RecipeLabel?> FindRecipeLabelAsync(
        ObservedUi page, PixelRegion region, string expected, CancellationToken token)
    {
        var blocks = (await ocr.ReadAsync(page.Frame, token, region, 2)).ToList();
        if (blocks.Count == 0)
            blocks.AddRange(await ocr.ReadAsync(page.Frame, token, region, 2, OcrPreprocessing.WhiteText));
        if (region.Height >= 600)
        {
            var lowerTop = region.Y + region.Height * 11 / 20;
            var lower = new PixelRegion(region.X, lowerTop, region.Width, region.Y + region.Height - lowerTop);
            var extra = await ocr.ReadAsync(page.Frame, token, lower, 2);
            if (extra.Count == 0)
                extra = await ocr.ReadAsync(page.Frame, token, lower, 2, OcrPreprocessing.WhiteText);
            blocks.AddRange(extra);
        }
        return HomeCraftCatalog.LocateRecipeLabel(blocks, expected);
    }

    private async Task ClickPointAsync(
        TaskContext context, UiNavigator navigator, string step, ClientPoint point, CancellationToken token)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var fresh = await navigator.ObserveFreshAsync(step + "前取新鲜画面", token);
            try
            {
                context.Log(step);
                await context.Input.ClickAsync(fresh.Frame, point, token);
                return;
            }
            catch (ObservationInvalidatedException) when (attempt < 2) { }
            catch (InputUnavailableException) when (attempt < 2)
            {
                await context.Execution.DelayAsync(timing.PollInterval, token);
            }
        }
        throw new UiStepException($"{step}：画面连续失效，未能发出点击");
    }

    private static int Count(ObservedUi page, string prefix)
        => page.Ui.Targets.Keys.Count(k => k.StartsWith(prefix, StringComparison.Ordinal));
}
