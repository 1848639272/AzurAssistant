using System.Diagnostics;
using System.IO;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Ui;
using AzurAssistant.Runtime;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.HomeCenter;

internal sealed class HomeCraftWorkflow(UiNavigator navigator, HomeBuildingSession session, PpOcrReader ocr, HomeProductionOptions options, TaskContext context,
    string? diagnosticDirectory = null)
{
    private readonly Func<FrameSnapshot, CancellationToken, PixelRegion?, int, OcrPreprocessing, Task<IReadOnlyList<TextRegion>>>? _ocrReadOverride;

    internal HomeCraftWorkflow(UiNavigator navigator, HomeBuildingSession session, PpOcrReader ocr, HomeProductionOptions options, TaskContext context,
        string? diagnosticDirectory, Func<FrameSnapshot, CancellationToken, PixelRegion?, int, OcrPreprocessing, Task<IReadOnlyList<TextRegion>>> ocrRead)
        : this(navigator, session, ocr, options, context, diagnosticDirectory)
    {
        _ocrReadOverride = ocrRead;
    }

    private readonly List<string> _outcomes = [];
    public string Summary => _outcomes.Count == 0 ? "未制作" : string.Join("；", _outcomes);

    private Task<IReadOnlyList<TextRegion>> OcrReadAsync(FrameSnapshot frame, CancellationToken token,
        PixelRegion? region = null, int scale = 1, OcrPreprocessing preprocessing = OcrPreprocessing.Original)
        => _ocrReadOverride is { } read
            ? read(frame, token, region, scale, preprocessing)
            : ocr.ReadAsync(frame, token, region, scale, preprocessing);

    public async Task<ObservedUi> RunAsync(ObservedUi buildings, CancellationToken token)
    {
        var pending = HomeCraftCatalog.Buildings.Where(options.BuildingEnabled).ToList();
        if (pending.Count == 0) return buildings;
        context.SetSubLog("制作");
        var remaining = pending.Select(building => building.Name).ToHashSet(StringComparer.Ordinal);
        var probedUnnamed = new HashSet<int>();
        try
        {
            buildings = await ScanListForBuildingsAsync(buildings, pending, remaining, probedUnnamed, probeUnnamed: false, token);
            if (remaining.Count > 0)
            {
                context.Log($"两轮按名称查找后仍缺：{DescribeRemaining(pending, remaining)}；开始尝试打开未识别的完整卡片，并以页内标题核对");
                buildings = await ScanListForBuildingsAsync(buildings, pending, remaining, probedUnnamed, probeUnnamed: true, token);
            }
            foreach (var building in pending.Where(item => remaining.Contains(item.Name)))
            {
                var message = $"未在建筑列表中确认{building.Name}，已跳过";
                _outcomes.Add(message);
                context.Log(message);
            }
            return buildings;
        }
        finally
        {
            context.Log("制作小结：" + Summary);
        }
    }

    private async Task<ObservedUi> ScanListForBuildingsAsync(ObservedUi buildings, IReadOnlyList<HomeBuilding> pending,
        HashSet<string> remaining, HashSet<int> probedUnnamed, bool probeUnnamed, CancellationToken token)
    {
        var preferUp = ShouldStartUpward(buildings, remaining);
        // Down/up across the list, then reverse on the second pass. Skip any building still unfound.
        for (var pass = 0; pass < 2 && remaining.Count > 0; pass++)
        {
            var down = preferUp ? pass == 1 : pass == 0;
            var distance = pass == 0 ? 255 : 130;
            var triedNamed = new HashSet<int>();
            var stationary = 0;
            var drags = 0;
            while (remaining.Count > 0)
            {
                if (!buildings.Ui.Has("shelf"))
                    buildings = await navigator.WaitAsync("确认生产建筑列表已显示", token, "shelf", DailyPage.Buildings);
                var openedNow = false;
                if (await TryFindNamedPendingAsync(buildings, pending, remaining, triedNamed, token) is { } named)
                {
                    triedNamed.Add(named.Number);
                    buildings = await OpenAndMaybeProcessAsync(buildings, named.Number, named.Building, pending, remaining, token);
                    openedNow = true;
                }
                else if (probeUnnamed && TryFindUncachedCompleteCard(buildings, probedUnnamed) is int unnamed)
                {
                    probedUnnamed.Add(unnamed);
                    context.Log($"尝试打开未确认身份的 NO.{unnamed}，以页内标题核对");
                    buildings = await OpenAndMaybeProcessAsync(buildings, unnamed, null, pending, remaining, token);
                    openedNow = true;
                }
                if (openedNow)
                {
                    stationary = 0;
                    if (remaining.Count == 0) context.Log("关闭生产建筑后已无待查找的设施");
                    else context.Log(DescribeSearchIntent(pending, remaining, pass, down, afterClose: true));
                    continue;
                }
                if (stationary >= 2)
                {
                    context.Log(pass == 0
                        ? $"本轮已到列表边界，准备进入第 2/2 轮{(down ? "向上" : "向下")}查找；{DescribeRemaining(pending, remaining)}"
                        : $"已两轮找完；{DescribeRemaining(pending, remaining)}");
                    break;
                }
                if (++drags > 60) throw new UiStepException("生产建筑列表在限定次数内未到达边界");
                var labels = HomeBuildingSession.NumberedTargets(buildings, "building-no:");
                var dragStart = new ClientPoint(stationary == 0 ? 1120 : 790, down ? 785 : 445);
                var dragEnd = dragStart with { Y = dragStart.Y + (down ? -distance : distance) };
                context.Log(DescribeSearchIntent(pending, remaining, pass, down, afterClose: false));
                (buildings, _) = await session.DragBuildingsListAsync(buildings, dragStart, dragEnd,
                    down ? "向下查找生产建筑" : "向上查找生产建筑", token);
                if (!buildings.Ui.Has("shelf"))
                    buildings = await navigator.WaitAsync("确认翻页后的生产建筑编号", token, "shelf", DailyPage.Buildings);
                var after = HomeBuildingSession.NumberedTargets(buildings, "building-no:");
                stationary = labels.Count == after.Count && labels.All(pair => after.TryGetValue(pair.Key, out var other)
                    && Math.Abs(pair.Value.Y - other.Y) <= 3) ? stationary + 1 : 0;
            }
        }
        return buildings;
    }

    private bool ShouldStartUpward(ObservedUi buildings, HashSet<string> remaining)
    {
        var cachedTargets = session.Identities
            .Where(pair => !pair.Value.IsHatchery && remaining.Contains(pair.Value.Name))
            .Select(pair => pair.Key)
            .ToArray();
        if (cachedTargets.Length == 0) return false;
        var visible = HomeBuildingSession.NumberedTargets(buildings, "building-no:").Keys;
        if (!visible.Any()) return false;
        var minVisible = visible.Min();
        return cachedTargets.All(number => number < minVisible);
    }

    private static int Count(ObservedUi page, string prefix)
        => page.Ui.Targets.Keys.Count(key => key.StartsWith(prefix, StringComparison.Ordinal));

    private static HomeBuilding? MatchRemaining(string? observed, IReadOnlyList<HomeBuilding> pending, HashSet<string> remaining)
    {
        if (string.IsNullOrEmpty(observed)) return null;
        return pending.FirstOrDefault(building => remaining.Contains(building.Name)
            && HomeCraftCatalog.CanonicalName(observed) == building.Name);
    }

    private async Task<(HomeBuilding Building, int Number)?> TryFindNamedPendingAsync(ObservedUi buildings,
        IReadOnlyList<HomeBuilding> pending, HashSet<string> remaining, HashSet<int> triedNamed, CancellationToken token)
    {
        foreach (var number in HomeBuildingSession.VisibleOpenNumbers(buildings))
        {
            if (triedNamed.Contains(number)) continue;
            var identity = await session.TryIdentifyVisibleAsync(buildings, number, token);
            if (identity is null || identity.IsHatchery) continue;
            if (MatchRemaining(identity.Name, pending, remaining) is { } matched)
                return (matched, number);
        }
        return null;
    }

    private int? TryFindUncachedCompleteCard(ObservedUi buildings, HashSet<int> probedUnnamed)
    {
        foreach (var number in HomeBuildingSession.VisibleOpenNumbers(buildings))
        {
            if (probedUnnamed.Contains(number) || session.TryGetCached(number, out _)) continue;
            return number;
        }
        return null;
    }

    private async Task<ObservedUi> OpenAndMaybeProcessAsync(ObservedUi buildings, int listNumber, HomeBuilding? intended,
        IReadOnlyList<HomeBuilding> pending, HashSet<string> remaining, CancellationToken token)
    {
        var label = intended?.Name ?? "未读到名称的设施";
        var step = $"打开 NO.{listNumber} {label}";
        context.SetSubLog(intended is null ? "制作" : "制作-" + intended.Name);
        navigator.ForgetFailedActions(DailyPage.HomeProduction);
        OpenedFacility opened;
        try
        {
            opened = await session.OpenAndIdentifyAsync(listNumber, label, token);
        }
        catch (UiStepException error)
        {
            var failure = navigator.LastObservedUi ?? buildings;
            context.Log($"{step}未确认结果：{error.Message}；当前页面 {failure.Ui.Page}；"
                + SaveProductionShot(failure, label, $"NO-{listNumber}", "open-failed") + "；尝试关闭后继续查找");
            navigator.ForgetFailedAction(DailyPage.Buildings, "building-open:" + listNumber);
            return await session.CloseUnexpectedOrRethrowAsync(label, token, error);
        }

        if (opened.Page.Ui.Page == DailyPage.Buildings)
        {
            context.Log($"{step}后仍在建筑列表，未进入设施，继续查找；"
                + SaveProductionShot(opened.Page, label, $"NO-{listNumber}", "open-failed"));
            context.SetSubLog("制作");
            return opened.Page;
        }

        var title = opened.Identity?.Name ?? "";
        var matched = MatchRemaining(title, pending, remaining);
        if (opened.Page.Ui.Page == DailyPage.HomeProduction && matched is not null)
        {
            if (intended is not null && matched.Name != intended.Name)
                context.Log($"列表名称是{intended.Name}，页内标题是{matched.Name}，按{matched.Name}处理");
            return await ProcessOpenedProductionAsync(opened.Page, matched, remaining, token);
        }

        if (string.IsNullOrEmpty(title))
            context.Log($"NO.{listNumber} 打开后当前页为{opened.Page.Ui.Page}，未读到页内标题；"
                + SaveProductionShot(opened.Page, label, $"NO-{listNumber}", "title-unreadable"));
        else if (matched is null)
            context.Log($"NO.{listNumber} 页内标题「{title}」不是待制作建筑，已关闭并继续查找");
        else
            context.Log($"NO.{listNumber} 页内标题像「{matched.Name}」，但当前页不是制作页（{opened.Page.Ui.Page}）；"
                + SaveProductionShot(opened.Page, matched.Name, $"NO-{listNumber}", "unexpected-page"));
        context.SetSubLog("制作");
        return await session.CloseFacilityAsync(opened.Page, label, token);
    }

    private async Task<ObservedUi> ProcessOpenedProductionAsync(ObservedUi production, HomeBuilding building,
        HashSet<string> remaining, CancellationToken token)
    {
        context.SetSubLog("制作-" + building.Name);
        navigator.ForgetFailedActions(DailyPage.HomeProduction);
        try
        {
            production = await navigator.WaitAsync("标题识别后取新鲜制作页", token, "close", DailyPage.HomeProduction);
            (production, var claimed) = await ClaimFinishedAsync(production, token);
            var started = 0;
            var skipped = new List<string>();
            var recorded = false;
            var isMill = building.Name == MillLayout.MillBuildingName;
            var millResults = new List<(string Recipe, MillRecipeOutcome Outcome)>();
            if (isMill)
                MillLog(building, $"进入磨坊：领取完成产物 {claimed} 个；"
                    + $"每配方上限默认 {HomeProductionOptions.DefaultMillRecipeLimit}（未单独设置时）；规则=判定 X≥Y / X≥U，"
                    + "X≥U 点 MAX→重读 Q/X/Y 确认→点开始生产→回同配方重读；X<U 点(1249,532)切档→等约 0.6s 重读配方名+比例+Q（名变才算成功，连续 2 次名未变=切不过去）");
            try
            {
            var categoryReady = true;
            (production, categoryReady) = await SelectCategoryAsync(production, building, token);
            if (!categoryReady)
            {
                skipped.Add($"未确认{building.CategoryTab}分类，未查找配方");
                context.Log($"未确认分类「{building.CategoryTab}」，未查找配方；"
                    + SaveProductionShot(production, building.Name, building.CategoryTab!, "category-unconfirmed"));
            }
            else foreach (var recipe in building.Recipes)
            {
                if (!options.RecipeEnabled(building, recipe))
                {
                    skipped.Add(recipe + "未勾选");
                    context.Log($"跳过「{recipe}」：未勾选");
                    continue;
                }
                if (Count(production, "idle-") == 0)
                {
                    skipped.Add("队列已满，停止本建筑后续配方");
                    context.Log("队列已满，停止本建筑后续配方");
                    break;
                }
                (production, var found) = await FindRecipeAsync(production, building, recipe, token);
                if (found is null)
                {
                    skipped.Add("未找到" + recipe);
                    context.Log($"未找到「{recipe}」；{SaveProductionShot(production, building.Name, recipe, "not-found")}");
                    continue;
                }
                var dimmed = HomeCraftCatalog.InspectRecipeDimmed(production.Frame, found.Value);
                if (dimmed.Dimmed)
                {
                    skipped.Add(recipe + "变暗，当前不可制作");
                    context.Log($"跳过「{recipe}」：配方变暗，当前不可制作，不点击；{dimmed.Describe()}");
                    continue;
                }
                var skippedBefore = skipped.Count;
                production = await SelectRecipeOnFreshFrameAsync(production, building, recipe, skipped, token);
                if (skipped.Count > skippedBefore)
                    continue;
                if (isMill)
                {
                    (production, var outcome) = await ProcessMillRecipeAsync(production, building, recipe, token);
                    started += outcome.Produced;
                    millResults.Add((recipe, outcome));
                    MillLog(building, $"配方「{recipe}」单配方汇总：新生产 {outcome.Produced} 次；切档尝试 {outcome.SwitchAttempts} 次"
                        + $"（成功 {outcome.SwitchSuccesses}/失败 {outcome.SwitchFailures}）；结束原因={outcome.EndReason}");
                    if (outcome.MillStageComplete)
                    {
                        skipped.Add("磨坊队列已满，停止后续配方");
                        break;
                    }
                }
                else
                {
                    (production, var began) = await TryStartRecipeAsync(production, building, recipe, skipped, token);
                    if (began) started++;
                }
            }
            if (isMill) LogMillSummary(building, millResults, claimed, started);
            var detail = started > 0 ? $"已开始 {started} 项" : "没有开始新的制作";
            if (skipped.Count > 0) detail += "，跳过：" + string.Join("、", skipped);
            _outcomes.Add($"{building.Name}：{detail}");
            recorded = true;
            remaining.Remove(building.Name);
            context.SetSubLog("制作");
            return await session.CloseFacilityAsync(production, building.Name, token);
            }
            finally
            {
                if (!recorded)
                {
                    var detail = started > 0 ? $"已开始 {started} 项" : "没有开始新的制作";
                    if (skipped.Count > 0) detail += "，跳过：" + string.Join("、", skipped);
                    _outcomes.Add($"{building.Name}：中断（{detail}）");
                }
            }
        }
        catch (UiStepException error)
        {
            var failure = navigator.LastObservedUi ?? production;
            context.Log($"{building.Name}未完成：{error.Message}；"
                + SaveProductionShot(failure, building.Name, failure.Ui.Page.ToString(), "production-failed")
                + "；关闭后继续查找其他生产建筑");
            if (!_outcomes.Exists(entry => entry.StartsWith(building.Name + "：", StringComparison.Ordinal)))
                _outcomes.Add($"{building.Name}：未完成（{error.Message}）");
            remaining.Remove(building.Name);
            context.SetSubLog("制作");
            return await session.CloseUnexpectedOrRethrowAsync(building.Name, token, error);
        }
    }

    private async Task<(ObservedUi Page, bool Confirmed)> SelectCategoryAsync(ObservedUi production, HomeBuilding building,
        CancellationToken token)
    {
        if (building.CategoryTab is null) return (production, true);
        var tab = building.CategoryTab;
        var tabs = await ReadCategoryTabsAsync(production, tab, token);
        // 工作室 always has 「生产」; cooking / kitchen show 「近期」 once anything was crafted.
        // In both cases the selected-tab template can land on the unselected target glyph,
        // so "hit overlaps the target label" is not evidence that the target is already selected.
        var mustClick = tab == "商品" || tabs.Confused is not null;
        if (!mustClick && DescribeTargetCategorySelected(production, tab, tabs) is { } already)
        {
            context.Log(already);
            production = await navigator.WaitAsync("已确认分类后取新鲜制作页", token, "close", DailyPage.HomeProduction);
            return (production, true);
        }
        if (mustClick)
            context.Log(tab == "商品"
                ? "工作室分类栏会有「生产」，必须点击「商品」再用标签选中色确认，不把选中模板命中当作已选中" + DescribeCategoryHits(production, tab, tabs)
                : "分类栏可见「近期」，必须点击「全部」再用标签选中色确认，不把选中模板命中当作已选中" + DescribeCategoryHits(production, tab, tabs));
        else if (production.Ui.Has(SelectedTabTemplate(tab)))
            context.Log($"分类「{tab}」的选中模板有命中，但位置对不上「{tab}」标签，将点击「{tab}」后再确认" + DescribeCategoryHits(production, tab, tabs));

        var point = tabs.Target?.Point
            ?? await FindLabelAsync(production, HomeCraftCatalog.TabRegion, tab, token)
            ?? (tab == "商品" ? HomeCraftCatalog.GoodsTabPoint : (ClientPoint?)null);
        if (point is null)
        {
            context.Log($"在分类栏未识别到「{tab}」，不在列表中查找该分类配方");
            return (production, false);
        }
        if (tabs.Target is null && tab == "商品")
            context.Log("改为点击固定商品页签位置，再按标签选中色确认");

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var step = tabs.Target is null && tab == "商品"
                ? "选择分类「商品」（固定页签位置）"
                : "选择分类「" + tab + "」";
            production = await ClickCategoryAsync(production, tab, point.Value, step, token);
            tabs = await ReadCategoryTabsAsync(production, tab, token);
            if (DescribeTargetCategoryOrangeSelected(production, tab, tabs, point.Value) is { } confirmed)
            {
                context.Log(confirmed);
                production = await navigator.WaitAsync("已确认分类后取新鲜制作页", token, "close", DailyPage.HomeProduction);
                return (production, true);
            }
            var color = DescribeTabColor(production, tab, tabs, point.Value);
            if (ConfusedCategorySelected(production, tab, tabs) is { } stillConfused)
                context.Log($"点击分类「{tab}」后{stillConfused}；{color}" + (attempt == 0 ? "，再试一次" : ""));
            else
                context.Log($"点击分类「{tab}」后标签自身仍不是选中橙色；{color}" + (attempt == 0 ? "，再试一次" : ""));
            if (tabs.Target is not null) point = tabs.Target.Value.Point;
        }

        context.Log($"未确认分类「{tab}」，不在列表中查找该分类配方");
        return (production, false);
    }


    private async Task<ObservedUi> SelectRecipeOnFreshFrameAsync(ObservedUi production, HomeBuilding building, string recipe,
        List<string> skipped, CancellationToken token)
    {
        var list = HomeCraftCatalog.ListRegion(building);
        UiStepException? last = null;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var step = attempt == 0 ? "重新观察制作页后再选择配方" : "识别帧已过期，再次观察制作页后重试选择配方";
            production = await navigator.WaitAsync(step, token, "close", DailyPage.HomeProduction);
            if (await DetailTitleMatchesAsync(production, recipe, token))
            {
                context.Log($"右侧详情已是「{recipe}」，不再点击配方卡，取新帧复核详情");
                return await navigator.WaitAsync("复核已选配方详情", token, "close", DailyPage.HomeProduction);
            }
            var search = production;
            var found = await FindRecipeLabelAsync(search, list, recipe, token);
            if (found is null)
            {
                skipped.Add("未找到" + recipe);
                context.Log($"未找到「{recipe}」；{SaveProductionShot(production, building.Name, recipe, "not-found")}");
                return production;
            }
            // Locating uses OCR and ages the search frame past Fresh(<1s). Take a new
            // click frame and re-establish the label on it without a second list OCR.
            // Do not click coordinates from the search frame unless that fresh page
            // still has the same list or the name patch is found again.
            production = await navigator.WaitAsync("取新鲜制作页后点击配方", token, "close", DailyPage.HomeProduction);
            var located = RelocateLabelOnFreshFrame(search, production, found.Value, list);
            if (located is null)
            {
                context.Log($"新鲜画面上未能重新确认「{recipe}」的位置，不再沿用上一帧坐标");
                if (attempt == 0) continue;
                skipped.Add("未找到" + recipe);
                context.Log($"未找到「{recipe}」；{SaveProductionShot(production, building.Name, recipe, "not-found")}");
                return production;
            }
            var relocatedDimmed = HomeCraftCatalog.InspectRecipeDimmed(production.Frame, located.Value);
            if (relocatedDimmed.Dimmed)
            {
                skipped.Add(recipe + "变暗，当前不可制作");
                context.Log($"跳过「{recipe}」：配方变暗，当前不可制作，不点击；{relocatedDimmed.Describe()}");
                return production;
            }
            var recipeTarget = "recipe:" + building.RecipeKey(recipe);
            var withTarget = WithTarget(production, recipeTarget, located.Value.Point);
            var confirmTimeout = TimeSpan.FromSeconds(10);
            string? lastDetail = null;
            var sawDetailOcr = false;
            var confirmStarted = Stopwatch.GetTimestamp();
            context.Log($"开始确认配方「{recipe}」，超时 {confirmTimeout.TotalSeconds:0.#} 秒");
            string Elapsed() => $"{Stopwatch.GetElapsedTime(confirmStarted).TotalSeconds:0.00} 秒";
            string DetailText() => !sawDetailOcr ? "无详情 OCR" : string.IsNullOrEmpty(lastDetail) ? "（空）" : lastDetail;
            string EndNote(string result)
                => $"确认配方「{recipe}」结束，已耗时 {Elapsed()}，结果={result}；{navigator.DescribeLastSend()}；详情 OCR={DetailText()}";
            try
            {
                var confirmed = await navigator.TransitionAsync(withTarget, recipeTarget, "选择配方「" + recipe + "」", token,
                    accept: async (current, ct) =>
                    {
                        if (current.Ui.Page != DailyPage.HomeProduction) return false;
                        var (ok, text) = await ReadDetailTitleAsync(current, recipe, ct);
                        sawDetailOcr = true;
                        if (!ok && text != lastDetail)
                        {
                            lastDetail = text;
                            context.Log($"详情标题未确认「{recipe}」，识别为「{(string.IsNullOrEmpty(text) ? "（空）" : text)}」；已耗时 {Elapsed()}");
                        }
                        else lastDetail = text;
                        return ok;
                    },
                    timeout: confirmTimeout,
                    pages: [DailyPage.HomeProduction]);
                context.Log($"确认配方「{recipe}」结束，已耗时 {Elapsed()}，结果=成功；{navigator.DescribeLastSend()}；详情 OCR={DetailText()}");
                return confirmed;
            }
            catch (UiStepException ex) when (ex.Message.Contains("识别帧已过期", StringComparison.Ordinal) && attempt == 0)
            {
                context.Log("选择配方时识别帧已过期，重新取帧后再试一次；" + EndNote("识别帧已过期，将重试"));
                last = ex;
            }
            catch (UiStepException ex)
            {
                skipped.Add(recipe + "选择未能确认");
                context.Log($"选择配方「{recipe}」未能确认，跳过该配方：{ex.Message}；" + EndNote("未能确认") + "；"
                    + SaveProductionShot(navigator.LastObservedUi ?? withTarget, building.Name, recipe, "select-failed"));
                return await navigator.WaitAsync("确认仍在制作界面", token, "close", DailyPage.HomeProduction);
            }
        }
        skipped.Add(recipe + "选择未能确认");
        context.Log($"选择配方「{recipe}」在重新取帧后仍失败，跳过该配方：{last?.Message}；确认结束，已无更多重试；{navigator.DescribeLastSend()}；详情 OCR=无详情 OCR；{SaveProductionShot(navigator.LastObservedUi ?? production, building.Name, recipe, "select-failed")}");
        return await navigator.WaitAsync("确认仍在制作界面", token, "close", DailyPage.HomeProduction);
    }

    private async Task<(ObservedUi Page, int Claimed)> ClaimFinishedAsync(ObservedUi production, CancellationToken token)
    {
        var claimed = 0;
        for (var attempt = 0; attempt < 8 && Count(production, "done-") > 0; attempt++)
        {
            var key = production.Ui.Targets.Keys.First(k => k.StartsWith("done-", StringComparison.Ordinal));
            var remaining = Count(production, "done-");
            production = await navigator.TransitionAsync(production, key, "领取制作完成的产物", token, allowRetry: false,
                accept: (current, _) => Task.FromResult(current.Ui.Page == DailyPage.HomeReward
                    || current.Ui.Page == DailyPage.HomeLevelUp
                    || current.Ui.Page == DailyPage.HomeProduction && Count(current, "done-") < remaining),
                pages: [DailyPage.HomeProduction, DailyPage.HomeReward, DailyPage.HomeLevelUp]);
            if (production.Ui.Page == DailyPage.HomeLevelUp)
                production = await navigator.DismissHomeLevelUpAsync(production, token, DailyPage.HomeReward, DailyPage.HomeProduction);
            if (production.Ui.Page == DailyPage.HomeReward)
                production = await navigator.TransitionAsync(production, "home-reward-close", "关闭制作收获结果", token,
                    pages: [DailyPage.HomeProduction, DailyPage.HomeLevelUp]);
            if (production.Ui.Page == DailyPage.HomeLevelUp)
                production = await navigator.DismissHomeLevelUpAsync(production, token, DailyPage.HomeProduction);
            claimed++;
        }
        return (production, claimed);
    }

    private async Task<ObservedUi> ClickCategoryAsync(ObservedUi production, string tab, ClientPoint point, string step,
        CancellationToken token)
    {
        production = await navigator.WaitAsync("分类识别后取新鲜制作页", token, "close", DailyPage.HomeProduction);
        var withTarget = WithTarget(production, "category-tab", point);
        try
        {
            // Do not wait for tab-*-selected: those templates also match the orange state of 「近期」/「生产」.
            production = await navigator.TransitionAsync(withTarget, "category-tab", step, token,
                pages: [DailyPage.HomeProduction]);
        }
        catch (UiStepException error)
        {
            context.Log($"选择分类「{tab}」未能确认：{error.Message}");
            production = await navigator.WaitAsync("确认制作界面分类", token, "close", DailyPage.HomeProduction);
        }
        return production;
    }

    private async Task<CategoryBar> ReadCategoryTabsAsync(ObservedUi page, string tab, CancellationToken token)
    {
        var names = tab == "商品" ? new[] { "生产", "装饰", "商品", "冒险" } : new[] { "近期", "全部" };
        var confusedName = tab == "全部" ? "近期" : tab == "商品" ? "生产" : null;
        var blocks = (await ocr.ReadAsync(page.Frame, token, HomeCraftCatalog.TabRegion, 2)).ToList();
        if (blocks.Count == 0)
            blocks.AddRange(await ocr.ReadAsync(page.Frame, token, HomeCraftCatalog.TabRegion, 2, OcrPreprocessing.WhiteText));
        RecipeLabel? target = null;
        RecipeLabel? confused = null;
        var found = new List<(string Name, RecipeLabel Label)>();
        foreach (var name in names)
        {
            if (HomeCraftCatalog.LocateRecipeLabel(blocks, name) is not { } label) continue;
            found.Add((name, label));
            if (name == tab) target = label;
            if (name == confusedName) confused = label;
        }
        var seen = found.Count == 0 ? "未能识别分类文字" : "可见 " + string.Join("、", found.Select(item => item.Name));
        var labels = found.Count == 0 ? "" : "；" + string.Join("、", found.Select(item =>
            $"「{item.Name}」({item.Label.Left},{item.Label.Top},{item.Label.Width}x{item.Label.Height}，中心 {item.Label.Point.X},{item.Label.Point.Y})"));
        context.Log("分类栏" + seen + labels + DescribeSelectedTemplateHit(page, tab));
        return new(target, confused, confused is null ? null : confusedName);
    }

    private static string SelectedTabTemplate(string tab) => tab == "全部" ? "tab-all-selected" : "tab-goods-selected";

    // Only used when 「近期」 is not visible and the target is 「全部」.
    // Do not use this after a click, and never use it for the workshop 「商品」 tab.
    private static string? DescribeTargetCategorySelected(ObservedUi page, string tab, CategoryBar tabs)
    {
        var selected = SelectedTabTemplate(tab);
        if (!page.Ui.Has(selected)) return null;
        var hit = page.Ui.Targets[selected];
        if (tabs.Confused is { } wrong && TabHitOverlaps(hit, wrong)) return null;
        if (tabs.Target is { } target && TabHitOverlaps(hit, target))
            return tabs.Confused is null && tab == "全部"
                ? $"已确认分类「全部」处于选中状态（未见「近期」，选中位置与「全部」标签重合；{selected} 命中 ({hit.X},{hit.Y})，标签中心 {target.Point.X},{target.Point.Y}）"
                : $"已确认分类「{tab}」处于选中状态（选中位置与「{tab}」标签重合；{selected} 命中 ({hit.X},{hit.Y})，标签中心 {target.Point.X},{target.Point.Y}）";
        if (tabs.Target is null && tab == "全部" && tabs.Confused is null
            && TabHitNear(hit, HomeCraftCatalog.AllTabDefaultPoint))
            return $"已确认分类「全部」处于选中状态（未见「近期」，选中位置与默认「全部」位置一致；{selected} 命中 ({hit.X},{hit.Y})，默认位置 {HomeCraftCatalog.AllTabDefaultPoint.X},{HomeCraftCatalog.AllTabDefaultPoint.Y}）";
        return null;
    }

    private static string? DescribeTargetCategoryOrangeSelected(ObservedUi page, string tab, CategoryBar tabs,
        ClientPoint clicked)
    {
        var label = tabs.Target ?? HomeCraftCatalog.TabFallbackLabel(clicked);
        var inspection = HomeCraftCatalog.InspectTabSelected(page.Frame, label);
        if (!inspection.Selected) return null;
        var where = tabs.Target is { } target
            ? $"「{tab}」标签 ({target.Left},{target.Top},{target.Width}x{target.Height}，中心 {target.Point.X},{target.Point.Y})"
            : $"点击位置 ({clicked.X},{clicked.Y}) 附近";
        return $"已确认分类「{tab}」处于选中状态（{where} 自身为选中橙色；{inspection.Describe()}{DescribeSelectedTemplateHit(page, tab)}）";
    }

    private static string DescribeTabColor(ObservedUi page, string tab, CategoryBar tabs, ClientPoint clicked)
    {
        var label = tabs.Target ?? HomeCraftCatalog.TabFallbackLabel(clicked);
        return HomeCraftCatalog.InspectTabSelected(page.Frame, label).Describe() + DescribeSelectedTemplateHit(page, tab)
            + (tabs.Target is { } target
                ? $"；「{tab}」标签 ({target.Left},{target.Top},{target.Width}x{target.Height}，中心 {target.Point.X},{target.Point.Y})"
                : $"；点击位置 ({clicked.X},{clicked.Y})");
    }

    private static string DescribeCategoryHits(ObservedUi page, string tab, CategoryBar tabs)
    {
        var parts = new List<string>();
        if (tabs.Confused is { } wrong && tabs.ConfusedName is not null)
            parts.Add($"「{tabs.ConfusedName}」({wrong.Left},{wrong.Top},{wrong.Width}x{wrong.Height}，中心 {wrong.Point.X},{wrong.Point.Y})");
        if (tabs.Target is { } target)
            parts.Add($"「{tab}」({target.Left},{target.Top},{target.Width}x{target.Height}，中心 {target.Point.X},{target.Point.Y})");
        var labels = parts.Count == 0 ? "" : "；" + string.Join("、", parts);
        return labels + DescribeSelectedTemplateHit(page, tab);
    }

    private static string DescribeSelectedTemplateHit(ObservedUi page, string tab)
    {
        var selected = SelectedTabTemplate(tab);
        if (!page.Ui.Has(selected)) return $"；{selected} 未命中";
        var hit = page.Ui.Targets[selected];
        return $"；{selected} 命中 ({hit.X},{hit.Y})";
    }

    private static string? ConfusedCategorySelected(ObservedUi page, string tab, CategoryBar tabs)
    {
        if (tabs.Confused is not { } wrong || tabs.ConfusedName is null) return null;
        var selected = SelectedTabTemplate(tab);
        if (!page.Ui.Has(selected) || !TabHitOverlaps(page.Ui.Targets[selected], wrong)) return null;
        return $"当前选中的是「{tabs.ConfusedName}」，不是「{tab}」";
    }

    // Selected highlight is a little larger than the OCR box. Keep the pad smaller than
    // the typical gap between adjacent tabs so 「近期」 and 「全部」 cannot both claim one hit.
    private static bool TabHitOverlaps(ClientPoint hit, RecipeLabel label)
        => hit.X >= label.Left - 28 && hit.X <= label.Left + label.Width + 28
        && hit.Y >= label.Top - 28 && hit.Y <= label.Top + label.Height + 28;

    private static bool TabHitNear(ClientPoint hit, ClientPoint expected)
        => Math.Abs(hit.X - expected.X) <= 36 && Math.Abs(hit.Y - expected.Y) <= 28;

    private readonly record struct CategoryBar(RecipeLabel? Target, RecipeLabel? Confused, string? ConfusedName);

    private async Task<(ObservedUi Page, RecipeLabel? Label)> FindRecipeAsync(ObservedUi production, HomeBuilding building,
        string recipe, CancellationToken token)
    {
        var list = HomeCraftCatalog.ListRegion(building);
        if (await FindRecipeLabelAsync(production, list, recipe, token) is { } visible) return (production, visible);
        if (!building.Scrolls) return (production, null);
        foreach (var down in new[] { true, false, true })
        {
            var stationary = 0;
            for (var drag = 0; drag < 10; drag++)
            {
                var previous = production;
                var from = new ClientPoint(850, down ? 800 : 380);
                var to = new ClientPoint(850, down ? 380 : 800);
                production = await DragCraftSearchListAsync(production, from, to,
                    down ? "向下查找配方" : "向上查找配方", "close", DailyPage.HomeProduction,
                    "制作页", "制作页", token);
                if (await FindRecipeLabelAsync(production, list, recipe, token) is { } found) return (production, found);
                if (SameList(previous, production, list) && ++stationary >= 2) break;
                if (!SameList(previous, production, list)) stationary = 0;
            }
        }
        return (production, null);
    }

    private static bool SameList(ObservedUi left, ObservedUi right, PixelRegion region)
    {
        if (!left.Frame.SameClientSurface(right.Frame) || left.Frame.Width != 1920 || left.Frame.Height != 1080) return false;
        var a = left.Frame.Pixels.Span;
        var b = right.Frame.Pixels.Span;
        var changed = 0;
        var total = 0;
        for (var y = region.Y; y < region.Y + region.Height; y += 6)
        for (var x = region.X; x < region.X + region.Width; x += 6)
        {
            var i = y * left.Frame.Stride + x * 4;
            if (Math.Abs(a[i] - b[i]) + Math.Abs(a[i + 1] - b[i + 1]) + Math.Abs(a[i + 2] - b[i + 2]) > 60) changed++;
            total++;
        }
        return changed < total * .04;
    }

    private async Task<(ObservedUi Page, bool Started)> TryStartRecipeAsync(ObservedUi production, HomeBuilding building,
        string recipe, List<string> skipped, CancellationToken token)
    {
        var limit = options.RecipeLimit(building, recipe);
        var owned = await ReadOwnedCountAsync(production, recipe, token);
        if (owned is int count && count >= limit)
        {
            skipped.Add($"{recipe}已达上限（持有 {count}/{limit}）");
            context.Log($"跳过「{recipe}」：当前持有 {count}，已达上限 {limit}，不点开始生产");
            return (production, false);
        }
        if (owned is null)
            context.Log($"未能识别「{recipe}」的拥有数量，本轮不按上限跳过；"
                + SaveProductionShot(production, building.Name, recipe, "inventory-unreadable"));

        // Owned-count OCR ages the incoming frame. Click MAX / 开始生产 on a fresh
        // observation of those already-recognized buttons, not the OCR frame.
        production = await navigator.WaitAsync("持有数量识别后取新鲜制作页再设数量", token, "close", DailyPage.HomeProduction);
        if (production.Ui.Has("max"))
        {
            var maxPoint = production.Ui.Targets["max"];
            context.Log($"「{recipe}」点击 MAX：坐标=({maxPoint.X},{maxPoint.Y})，目标点位来源=模板目标 max（页面={production.Ui.Page}）");
            production = await navigator.TransitionAsync(production, "max", "将数量设为 MAX", token, pages: [DailyPage.HomeProduction]);
            var sentMax = navigator.LastSendPoint ?? maxPoint;
            context.Log($"「{recipe}」MAX 点击已发出：坐标=({sentMax.X},{sentMax.Y})，目标点位来源=模板目标 {navigator.LastSendTarget ?? "max"}；{navigator.DescribeLastSend()}");
        }
        else
            context.Log($"「{recipe}」页面无 MAX 目标，未点击数量设为 MAX");

        var quantityRead = await ReadCraftQuantityDetailedAsync(production, token);
        var quantity = quantityRead.Value;
        if (quantity is null)
            context.Log($"未能识别「{recipe}」点击 MAX 后的可制作数量（quantity-unreadable），本轮不按该数字做上限判断；数量框诊断={DescribeQuantity(quantityRead)}；"
                + SaveProductionShot(production, building.Name, recipe, "quantity-unreadable"));
        else
            context.Log($"「{recipe}」点击 MAX 后可制作数量 {quantity}；数量框诊断={DescribeQuantity(quantityRead)}");

        if (owned is int have && quantity is int make)
        {
            if (have + make > limit)
                context.Log($"「{recipe}」持有 {have} + 本次可制作 {make} 将超过上限 {limit}，点一次开始生产后跳过该配方");
            else
                context.Log($"「{recipe}」持有 {have} + 本次可制作 {make}，上限 {limit}，本轮只点一次开始生产");
        }

        // Record the queue display before the start click on the post-MAX/post-quantity frame;
        // WaitAsync below still takes a fresh frame for the click itself.
        var queueBefore = await ReadQueueDisplayAsync(production, token);
        context.Log($"「{recipe}」开始生产点击前队列显示值：{queueBefore.Describe()}");

        production = await navigator.WaitAsync("可制作数量识别后取新鲜制作页再开始生产", token, "close", DailyPage.HomeProduction);
        if (!production.Ui.Has("start"))
        {
            skipped.Add(recipe + "无法开始生产");
            return (production, false);
        }
        // A failed start in this building must not block the next recipe. Clear only the
        // start record so a later recipe can still click 「开始生产」; other failures stay.
        navigator.ForgetFailedAction(DailyPage.HomeProduction, "start");
        var idle = Count(production, "idle-");
        var startIdleItems = DescribeIdleTargets(production);
        var startPoint = production.Ui.Targets["start"];
        var startSource = production;
        context.Log($"「{recipe}」点击开始生产：坐标=({startPoint.X},{startPoint.Y})，目标点位来源=模板目标 start（页面={production.Ui.Page}）；点击前idle={idle}，空闲识别项=[{startIdleItems}]");
        var afterIdle = idle;
        QueueRead? lastQueueAfter = null;
        var confirmSignal = "";
        try
        {
            production = await navigator.TransitionAsync(production, "start", "开始生产「" + recipe + "」", token, allowRetry: false,
                accept: async (current, ct) =>
                {
                    if (current.Ui.Page != DailyPage.HomeProduction) return false;
                    var currentIdle = Count(current, "idle-");
                    afterIdle = currentIdle;
                    if (currentIdle == idle - 1)
                    {
                        confirmSignal = $"空闲槽计数减少（idle {idle}→{currentIdle}）";
                        return true;
                    }
                    if (queueBefore.Value is not null)
                    {
                        var currentQueue = await ReadQueueDisplayAsync(current, ct);
                        lastQueueAfter = currentQueue;
                        if (HomeCraftCatalog.QueueDisplayIncreasedByOne(queueBefore.Value, currentQueue.Value))
                        {
                            confirmSignal = $"队列显示值增加（{queueBefore.Describe()} → {currentQueue.Describe()}；idle {idle}→{currentIdle}）";
                            return true;
                        }
                    }
                    return false;
                },
                pages: [DailyPage.HomeProduction]);
            var sentStart = navigator.LastSendPoint ?? startPoint;
            context.Log($"开始生产「{recipe}」已确认：信号={confirmSignal}；点击坐标=({sentStart.X},{sentStart.Y})，目标点位来源=模板目标 {navigator.LastSendTarget ?? "start"}；点击已发出={(navigator.LastSendClickIssued ? "是" : "否")}；idle {idle}→{afterIdle}；点击前空闲识别项=[{startIdleItems}]；点击前队列显示值={queueBefore.Describe()}"
                + (lastQueueAfter is null ? "" : $"；确认时队列显示值={lastQueueAfter.Describe()}"));
            return (production, true);
        }
        catch (UiStepException error)
        {
            var failureUi = navigator.LastObservedUi ?? production;
            var failureIdle = Count(failureUi, "idle-");
            var failureIdleItems = DescribeIdleTargets(failureUi);
            QueueRead? failureQueue = lastQueueAfter;
            if (failureUi.Ui.Page == DailyPage.HomeProduction)
                failureQueue = await ReadQueueDisplayAsync(failureUi, token);
            var preFrame = navigator.LastSendFrame ?? startSource.Frame;
            var beforeShot = SaveProductionFrameShot(preFrame, building.Name, recipe, "start-before");
            var failureShot = SaveProductionShot(failureUi, building.Name, recipe, "start-unconfirmed");
            var clickedPoint = navigator.LastSendPoint ?? startPoint;
            var clickedTarget = navigator.LastSendTarget ?? "start";
            context.Log($"开始生产「{recipe}」未确认：{error.Message}；点击已发出={(navigator.LastSendClickIssued ? "是" : "否")}，点击坐标=({clickedPoint.X},{clickedPoint.Y})，目标点位来源=模板目标 {clickedTarget}（页面={DailyPage.HomeProduction}）；点击前idle={idle}，空闲识别项=[{startIdleItems}]；超时idle={failureIdle}，空闲识别项=[{failureIdleItems}]；点击前队列显示值={queueBefore.Describe()}，超时队列显示值={DescribeQueue(failureQueue)}；{navigator.DescribeLastSend()}；点击前帧={beforeShot}；超时帧={failureShot}");
            if (navigator.LastSendClickIssued)
            {
                skipped.Add(recipe + "开始生产未确认（15 秒内未观察到确认信号）");
                context.Log($"跳过「{recipe}」：开始生产未确认（15 秒内未观察到确认信号）；点击已发出=是；idle {idle}→{failureIdle}；队列显示值 {queueBefore.Describe()}→{DescribeQueue(failureQueue)}");
            }
            else
            {
                skipped.Add(recipe + "未发出开始生产点击");
                context.Log($"跳过「{recipe}」：未发出开始生产点击（{error.Message}）");
            }
            production = await navigator.WaitAsync("确认仍在制作界面", token, "close", DailyPage.HomeProduction);
            return (production, false);
        }
    }

    private sealed record QueueRead(HomeCraftCatalog.QueueDisplay? Value, string Raw, PixelRegion Region)
    {
        public string Describe()
            => (Value is { } value ? $"{value.Current}/{value.Capacity}" : "未识别")
                + $"（OCR原文=[{Raw}]，区域=({Region.X},{Region.Y},{Region.Width}x{Region.Height})）";
    }

    private static string DescribeQueue(QueueRead? reading) => reading?.Describe() ?? "未读取";

    private static string DescribeIdleTargets(ObservedUi page)
        => string.Join(",", page.Ui.Targets.Keys
            .Where(key => key.StartsWith("idle-", StringComparison.Ordinal))
            .OrderBy(key => key, StringComparer.Ordinal));

    private sealed record QuantityRead(int? Value, PixelRegion Region, string Raw);

    private static string DescribeQuantity(QuantityRead reading)
        => $"区域=({reading.Region.X},{reading.Region.Y},{reading.Region.Width}x{reading.Region.Height})，OCR原文=[{reading.Raw}]，解析={(reading.Value is int value ? value.ToString() : "未识别")}";

    private void MillLog(HomeBuilding building, string message)
        => context.Log($"[磨坊] {DateTimeOffset.Now:HH:mm:ss.fff} 阶段=制作-{building.Name} {message}");

    private void LogMillSummary(HomeBuilding building, List<(string Recipe, MillRecipeOutcome Outcome)> results, int claimed, int totalProduced)
    {
        if (results.Count == 0)
        {
            MillLog(building, $"磨坊汇总：本轮无配方进入制造循环；领取数={claimed}；各配方生产次数=无；"
                + "切档=0（成功 0/失败 0）；结束原因=无（全部配方未进入循环或被跳过）");
            return;
        }
        var produced = string.Join("、", results.Select(item => $"{item.Recipe}×{item.Outcome.Produced}"));
        var attempts = results.Sum(item => item.Outcome.SwitchAttempts);
        var successes = results.Sum(item => item.Outcome.SwitchSuccesses);
        var failures = results.Sum(item => item.Outcome.SwitchFailures);
        var queueFull = results.Any(item => item.Outcome.MillStageComplete);
        var abnormal = results.Any(item => item.Outcome.EndReason.StartsWith("异常", StringComparison.Ordinal));
        var overall = queueFull ? "队列满（磨坊阶段完成）"
            : abnormal ? "异常"
            : results.All(item => item.Outcome.EndReason.StartsWith("材料不足", StringComparison.Ordinal)) ? "材料全不足"
            : string.Join("/", results.Select(item => item.Outcome.EndReason).Distinct(StringComparer.Ordinal));
        MillLog(building, $"磨坊汇总：本轮各配方生产次数=[{produced}]（合计 {totalProduced} 次）；领取数={claimed}；"
            + $"切档 {attempts} 次（成功 {successes}/失败 {failures}）；结束原因={overall}；明细=[{string.Join("；", results.Select(item => $"{item.Recipe}={item.Outcome.EndReason}"))}]");
    }

    /// <summary>
    /// W993：一条龙磨坊单配方「能造就一直造」循环（只磨坊走这里；其它建筑仍走 TryStartRecipeAsync，自动磨坊不碰）。
    /// 返回的 page 供后续配方/关闭使用；任何单配方异常都在引擎内收口为该配方结束，不吞掉致命页面异常以外的流程。
    /// </summary>
    private async Task<(ObservedUi Page, MillRecipeOutcome Outcome)> ProcessMillRecipeAsync(ObservedUi production, HomeBuilding building,
        string recipe, CancellationToken token)
    {
        var limit = options.RecipeLimit(building, recipe);
        var page = production;
        void Log(string message) => context.Log($"[磨坊][{recipe}] {DateTimeOffset.Now:HH:mm:ss.fff} 阶段=制作-磨坊 {message}");
        string Shot(string reason) => SaveProductionShot(page, building.Name, recipe, reason);

        async Task<MillCraftReading?> ReadStateAsync(string stage, CancellationToken ct)
        {
            try
            {
                var fresh = await navigator.ObserveFreshAsync($"磨坊「{recipe}」{stage}前取新鲜画面", ct);
                if (fresh.Ui.Page != DailyPage.HomeProduction)
                {
                    Log($"{stage}：当前页面 {fresh.Ui.Page}，不是制作页，无法读取状态");
                    return null;
                }
                page = fresh;
                return await ReadMillReadingAsync(page, recipe, Log, ct);
            }
            catch (UiStepException error)
            {
                Log($"{stage}：读取新鲜制作状态失败：{error.Message}");
                return null;
            }
        }

        async Task<MillCraftReading?> SwitchAsync(CancellationToken ct)
        {
            var step = "切档（点击 1249,532 优先低品质/高品质食材）";
            var point = MillLayout.TierSwitchPoint;
            var started = Stopwatch.GetTimestamp();
            try
            {
                page = await ClickMillPointAsync(point, step, Log, ct);
            }
            catch (UiStepException error)
            {
                Log($"{step}：点击失败：{error.Message}；{Shot("mill-switch-click-failed")}");
                return null;
            }
            await context.Execution.DelayAsync(MillLayout.TierSwitchSettleDelay, ct);
            var waited = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            Log($"{step}：点击坐标=({point.X},{point.Y})，等待 {waited:0}ms（期望约 600ms）后重读配方名+比例+数量；预期=配方名变化（普通→卓越→完美）；实际=见切档前后配方名");
            return await ReadStateAsync("切档后", ct);
        }

        async Task<MillCraftReading?> MaxAsync(MillCraftReading before, CancellationToken ct)
        {
            var step = "点 MAX";
            var started = Stopwatch.GetTimestamp();
            try
            {
                var fresh = await navigator.ObserveFreshAsync($"磨坊「{recipe}」点 MAX 前取新鲜画面", ct);
                if (fresh.Ui.Page != DailyPage.HomeProduction)
                {
                    Log($"{step}：当前页面 {fresh.Ui.Page}，不是制作页，未点击");
                    return null;
                }
                page = fresh;
                if (!fresh.Ui.Has("max"))
                {
                    Log($"{step}：页面无「MAX」按钮，未点击；{Shot("mill-max-missing")}");
                    return null;
                }
                var point = fresh.Ui.Targets["max"];
                Log($"{step}：点击前配方名(游戏内)=[{before.Title}] id={before.BaseRecipe}；Q={before.Quantity} Y={before.Required} X={before.Owned}");
                page = await navigator.TransitionAsync(fresh, "max", $"磨坊「{recipe}」将数量设为 MAX", ct, pages: [DailyPage.HomeProduction]);
                Log($"{step}：点击坐标=({point.X},{point.Y})，等待 {Stopwatch.GetElapsedTime(started).TotalMilliseconds:0}ms；"
                    + "预期=Y 自动调整为最大可制作数量所需（X≥Y 恒成立）；实际=页面仍为制作页；随后重读 Q/X/Y 确认");
            }
            catch (UiStepException error)
            {
                Log($"{step}：未能确认：{error.Message}；{navigator.DescribeLastSend()}；{Shot("mill-max-failed")}");
                return null;
            }
            var after = await ReadStateAsync("MAX 后", ct);
            Log($"{step} 完成：MAX 前后 Q {before.Quantity}→{(after is null ? "?" : after.Quantity)}，"
                + $"Y {before.Required}→{(after is null ? "?" : after.Required)}，X {before.Owned}→{(after is null ? "?" : after.Owned)}");
            return after;
        }

        async Task<MillCraftStartOutcome> StartAsync(MillCraftReading before, CancellationToken ct)
        {
            var step = "点「开始生产」";
            ObservedUi fresh;
            try
            {
                fresh = await navigator.ObserveFreshAsync($"磨坊「{recipe}」点开始生产前取新鲜画面", ct);
            }
            catch (UiStepException error)
            {
                Log($"{step}：取新鲜画面失败：{error.Message}");
                return new MillCraftStartOutcome(false, false, "取新鲜画面失败");
            }
            if (fresh.Ui.Page != DailyPage.HomeProduction)
            {
                Log($"{step}：当前页面 {fresh.Ui.Page}，不是制作页，未点击");
                return new MillCraftStartOutcome(false, false, "页面不是制作页");
            }
            page = fresh;
            if (!fresh.Ui.Has("start"))
            {
                Log($"{step}：页面无「开始生产」按钮，未点击；{Shot("mill-start-missing")}");
                return new MillCraftStartOutcome(false, false, "未识别到开始生产按钮");
            }
            var point = fresh.Ui.Targets["start"];
            var beforeIdle = Count(fresh, "idle-");
            var beforeDone = Count(fresh, "done-");
            var beforeFrame = fresh.Frame;
            navigator.ForgetFailedAction(DailyPage.HomeProduction, "start");
            var started = Stopwatch.GetTimestamp();
            string changedDetail = "";
            try
            {
                page = await navigator.TransitionAsync(fresh, "start", $"磨坊「{recipe}」开始生产", ct, allowRetry: false,
                    timeout: MillCraftRules.StartConfirmTimeout,
                    accept: (current, _) =>
                    {
                        if (current.Ui.Page != DailyPage.HomeProduction) return Task.FromResult(false);
                        var queueChanged = Count(current, "idle-") != beforeIdle || Count(current, "done-") != beforeDone;
                        var ratioChanged = RegionChanged(beforeFrame, current.Frame, MillLayout.MaterialCountRegion);
                        var ownedChanged = RegionChanged(beforeFrame, current.Frame, HomeCraftCatalog.OwnedCountRegion);
                        if (queueChanged || ratioChanged || ownedChanged)
                        {
                            changedDetail = $"队列={(queueChanged ? "变" : "未变")}（空闲 {beforeIdle}→{Count(current, "idle-")}，完成 {beforeDone}→{Count(current, "done-")}） "
                                + $"比例={(ratioChanged ? "变" : "未变")} 拥有数量={(ownedChanged ? "变" : "未变")}";
                            return Task.FromResult(true);
                        }
                        return Task.FromResult(false);
                    },
                    pages: [DailyPage.HomeProduction]);
                Log($"{step}：点击坐标=({point.X},{point.Y})，等待 {Stopwatch.GetElapsedTime(started).TotalMilliseconds:0}ms；"
                    + $"预期=画面有变化（队列数/比例/拥有数量至少一项变动）；实际={changedDetail}；帧龄确认 {navigator.DescribeLastSend()}");
                return new MillCraftStartOutcome(true, true, "");
            }
            catch (UiStepException error)
            {
                var clicked = navigator.LastSendClickIssued;
                Log($"{step}：点击坐标=({point.X},{point.Y})，等待 {Stopwatch.GetElapsedTime(started).TotalMilliseconds:0}ms 后未观察到变化"
                    + $"（队列数 {beforeIdle}/{beforeDone}→{Count(page, "idle-")}/{Count(page, "done-")} 与比例/拥有数量都不动）：{error.Message}；"
                    + $"{navigator.DescribeLastSend()}；预期=画面有变化；实际=无变化");
                return new MillCraftStartOutcome(clicked, false, error.Message);
            }
        }

        var io = new MillCraftIo(
            ct => ReadStateAsync("读取制作状态", ct),
            MaxAsync,
            StartAsync,
            SwitchAsync,
            Shot,
            Log);
        var engine = new MillCraftEngine(io, recipe, limit);
        var outcome = await engine.RunAsync(token);
        if (page.Ui.Page != DailyPage.HomeProduction)
        {
            Log($"配方循环结束时页面为 {page.Ui.Page}，尝试回到制作页");
            try
            {
                page = await navigator.WaitAsync($"确认磨坊「{recipe}」循环后仍在制作界面", token, "close", DailyPage.HomeProduction);
            }
            catch (UiStepException error)
            {
                Log($"未能回到制作页：{error.Message}");
            }
        }
        return (page, outcome);
    }

    /// <summary>W993：点选固定坐标（制作页）— 取新鲜帧、发出点击、失效重试；不沿用旧帧坐标。</summary>
    private async Task<ObservedUi> ClickMillPointAsync(ClientPoint point, string step, Action<string> log, CancellationToken token)
    {
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var fresh = await navigator.ObserveFreshAsync($"磨坊{step}前取新鲜画面", token);
            if (fresh.Ui.Page != DailyPage.HomeProduction)
                throw new UiStepException($"磨坊{step}：当前页面为 {fresh.Ui.Page}，不是制作页");
            try
            {
                await context.Input.ClickAsync(fresh.Frame, point, token);
                log($"{step}：点击坐标=({point.X},{point.Y})（第 {attempt}/3 次）");
                return fresh;
            }
            catch (ObservationInvalidatedException)
            {
                log($"{step}：点击前画面已失效，重新取帧后重试（第 {attempt}/3 次）");
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(120), token);
            }
            catch (InputUnavailableException error)
            {
                throw new UiStepException($"磨坊{step}：点击未发出（{error.Message}）");
            }
        }
        throw new UiStepException($"磨坊{step}：连续 3 次未能在有效画面上点击");
    }

    /// <summary>W993：磨坊单次状态读取（标题+比例 X/Y+数量 Q+产物拥有数量+4 槽队列）；失败返回 null 并写清 OCR 原文与原因。</summary>
    private async Task<MillCraftReading?> ReadMillReadingAsync(ObservedUi page, string recipe, Action<string> log, CancellationToken token)
    {
        var title = await ReadMillTitleAsync(page, log, token);
        if (title is null) return null;
        var ratio = await ReadMillRatioAsync(page, log, token);
        if (ratio is null) return null;
        var quantity = await ReadMillQuantityAsync(page, log, token);
        if (quantity is null) return null;
        var productOwned = await ReadOwnedCountAsync(page, recipe, token);
        var slots = new string[HomeCraftCatalog.QueueSlots];
        for (var i = 0; i < slots.Length; i++)
        {
            var region = MillLayout.QueueSlot(i);
            slots[i] = page.Ui.Has("idle-" + i) ? "idle" : page.Ui.Has("done-" + i) ? "done" : "busy/unknown";
        }
        var idle = Count(page, "idle-");
        var done = Count(page, "done-");
        var regions = string.Join(" ", Enumerable.Range(0, slots.Length).Select(i =>
        {
            var region = MillLayout.QueueSlot(i);
            return $"槽{i + 1}({region.X},{region.Y},{region.Width},{region.Height})={slots[i]}";
        }));
        log($"队列 4 槽（OCR/模板）：{regions}；空闲={idle} 完成={done}");
        return new MillCraftReading(title.Value.Text, MillCraftRules.BaseRecipeOf(title.Value.Text), ratio.Value.Owned,
            ratio.Value.Required, quantity.Value.Value, productOwned ?? -1, idle, done, slots, ratio.Value.Raw,
            ratio.Value.Confidence, quantity.Value.Raw, quantity.Value.Confidence, title.Value.Confidence);
    }

    private async Task<(string Text, double Confidence)?> ReadMillTitleAsync(ObservedUi page, Action<string> log, CancellationToken token)
    {
        var region = HomeCraftCatalog.DetailTitleRegion;
        var lastText = "";
        var lastConf = 0d;
        foreach (var (scale, prep) in new (int, OcrPreprocessing)[]
        {
            (2, OcrPreprocessing.Original), (3, OcrPreprocessing.Original), (2, OcrPreprocessing.WhiteText),
            (3, OcrPreprocessing.WhiteText), (3, OcrPreprocessing.LocalContrast)
        })
        {
            var blocks = await ocr.ReadAsync(page.Frame, token, region, scale, prep);
            if (blocks.Count == 0) continue;
            var text = string.Concat(blocks.OrderBy(b => b.Y).ThenBy(b => b.X).Select(b => b.Text));
            var compact = MillCraftRules.Compact(text);
            var conf = blocks.Min(b => b.Confidence);
            lastText = compact;
            lastConf = conf;
            if (conf < 0.80)
            {
                log($"OCR 标题：区域({region.X},{region.Y},{region.Width},{region.Height}) scale={scale} prep={prep} 原文=[{text}] 置信={conf:F2} → 置信不足，换下一档");
                continue;
            }
            if (compact.Length < 2) continue;
            var tier = MillCraftRules.TierOf(compact);
            log($"OCR 标题：区域({region.X},{region.Y},{region.Width},{region.Height}) scale={scale} prep={prep} 原文=[{text}] 置信={conf:F2} "
                + $"解析=游戏内名[{compact}] 内部ID[{MillCraftRules.BaseRecipeOf(compact)}] 选中档位[{(tier.Length > 0 ? tier : "无")}]");
            return (compact, conf);
        }
        log($"OCR 标题：5 档均未读到可信结果（区域({region.X},{region.Y},{region.Width},{region.Height}) 最后原文=[{lastText}] 置信={lastConf:F2}）→ 按未识别处理");
        return null;
    }

    private async Task<(int Owned, int Required, string Raw, double Confidence)?> ReadMillRatioAsync(ObservedUi page, Action<string> log, CancellationToken token)
    {
        var region = MillLayout.MaterialCountRegion;
        (int Owned, int Required, string Raw, double Confidence)? found = null;
        foreach (var (scale, prep) in new (int, OcrPreprocessing)[]
        {
            (2, OcrPreprocessing.Original), (3, OcrPreprocessing.Original), (3, OcrPreprocessing.LocalContrast)
        })
        {
            var blocks = await ocr.ReadAsync(page.Frame, token, region, scale, prep);
            var raw = string.Concat(blocks.OrderBy(b => b.X).Select(b => b.Text.Trim()));
            var conf = blocks.Count == 0 ? 0 : blocks.Min(b => b.Confidence);
            var parsed = blocks.Count == 0 ? null : MillLayout.ReadRatio(page.Frame, raw);
            log($"OCR 比例：区域({region.X},{region.Y},{region.Width},{region.Height}) scale={scale} prep={prep} 原文=[{raw}] 置信={conf:F2} "
                + $"解析={(parsed is { } r ? $"{r.Owned}/{r.Required}（X={r.Owned}，Y={r.Required}）" : "失败")}");
            if (blocks.Count == 0 || conf < 0.80 || parsed is null) continue;
            if (found is { } prior && (prior.Owned != parsed.Value.Owned || prior.Required != parsed.Value.Required))
            {
                log($"OCR 比例：scale {scale} 解析 {parsed.Value.Owned}/{parsed.Value.Required} 与已读 {prior.Owned}/{prior.Required} 不一致 → 不猜，按未识别处理");
                return null;
            }
            found ??= (parsed.Value.Owned, parsed.Value.Required, raw, conf);
        }
        return found;
    }

    private async Task<(int Value, string Raw, double Confidence)?> ReadMillQuantityAsync(ObservedUi page, Action<string> log, CancellationToken token)
    {
        var region = page.Ui.Targets.TryGetValue("max", out var maxPoint)
            ? HomeCraftCatalog.CraftQtyRegionAtMax(maxPoint)
            : HomeCraftCatalog.CraftQtyRegion;
        (int Value, string Raw, double Confidence)? found = null;
        foreach (var scale in new[] { 2, 3 })
        {
            var blocks = await ocr.ReadAsync(page.Frame, token, region, scale);
            var raw = string.Concat(blocks.OrderBy(b => b.Y).ThenBy(b => b.X).Select(b => b.Text));
            var conf = blocks.Count == 0 ? 0 : blocks.Min(b => b.Confidence);
            var parsed = blocks.Count == 0 ? null : HomeCraftCatalog.ParseCraftQuantity(raw);
            if (parsed is <= 0) parsed = null;
            log($"OCR 数量：区域({region.X},{region.Y},{region.Width},{region.Height}) scale={scale} 原文=[{raw}] 置信={conf:F2} "
                + $"解析={(parsed is int q ? $"Q={q}" : "失败")}");
            if (blocks.Count == 0 || conf < 0.80 || parsed is null) continue;
            if (found is { } prior && prior.Value != parsed.Value)
            {
                log($"OCR 数量：scale {scale} 解析 {parsed.Value} 与已读 {prior.Value} 不一致 → 不猜，按未识别处理");
                return null;
            }
            found ??= (parsed.Value, raw, conf);
        }
        if (found is not null) return found;
        var center = MillLayout.CenterQuantityRegion;
        var centerBlocks = await ocr.ReadAsync(page.Frame, token, center, 3);
        var centerRaw = string.Concat(centerBlocks.OrderBy(b => b.Y).ThenBy(b => b.X).Select(b => b.Text));
        var centerConf = centerBlocks.Count == 0 ? 0 : centerBlocks.Min(b => b.Confidence);
        var centerParsed = centerBlocks.Count == 0 ? null : HomeCraftCatalog.ParseCraftQuantity(centerRaw);
        if (centerParsed is <= 0) centerParsed = null;
        log($"OCR 数量（中心兜底）：区域({center.X},{center.Y},{center.Width},{center.Height}) scale=3 原文=[{centerRaw}] 置信={centerConf:F2} "
            + $"解析={(centerParsed is int cq ? $"Q={cq}" : "失败")}");
        return centerParsed is int value && centerConf >= 0.80 ? (value, centerRaw, centerConf) : null;
    }

    /// <summary>两帧在指定区域内是否有明显像素变化（用于「开始生产」后队列数/比例/拥有数量是否动的判定）。</summary>
    private static bool RegionChanged(FrameSnapshot before, FrameSnapshot after, PixelRegion region)
    {
        if (!before.SameClientSurface(after) || before.Width != 1920 || before.Height != 1080) return true;
        var a = before.Pixels.Span;
        var b = after.Pixels.Span;
        for (var y = region.Y; y < region.Y + region.Height; y += 4)
        for (var x = region.X; x < region.X + region.Width; x += 4)
        {
            var i = y * before.Stride + x * 4;
            if (Math.Abs(a[i] - b[i]) + Math.Abs(a[i + 1] - b[i + 1]) + Math.Abs(a[i + 2] - b[i + 2]) > 60) return true;
        }
        return false;
    }

    private async Task<int?> ReadOwnedCountAsync(ObservedUi page, string recipe, CancellationToken token)
    {
        string? lastRaw = null;
        foreach (var scale in new[] { 2, 3 })
        {
            var blocks = await OcrReadAsync(page.Frame, token, HomeCraftCatalog.OwnedCountRegion, scale);
            var raw = HomeCraftCatalog.DescribeOcrBlocks(blocks);
            lastRaw = raw;
            var value = HomeCraftCatalog.ParseOwnedCount(blocks);
            if (value is int count)
            {
                context.Log($"「{recipe}」拥有数量原文（scale {scale}）：{raw}，解析为 {count}");
                return count;
            }
            context.Log($"「{recipe}」拥有数量原文（scale {scale}）：{raw}，未能按「拥有数量：」后的单个数字解析");
        }
        if (lastRaw is not null)
            context.Log($"「{recipe}」拥有数量未能识别，最后原文：{lastRaw}");
        return null;
    }

    private async Task<QuantityRead> ReadCraftQuantityDetailedAsync(ObservedUi page, CancellationToken token)
    {
        var region = page.Ui.Targets.TryGetValue("max", out var maxPoint)
            ? HomeCraftCatalog.CraftQtyRegionAtMax(maxPoint)
            : HomeCraftCatalog.CraftQtyRegion;
        var raws = new List<string>();
        foreach (var scale in new[] { 2, 3 })
        {
            var blocks = await OcrReadAsync(page.Frame, token, region, scale);
            var text = string.Concat(blocks.OrderBy(b => b.Y).ThenBy(b => b.X).Select(b => b.Text));
            raws.Add($"scale {scale}=[{text}]");
            if (HomeCraftCatalog.ParseCraftQuantity(text) is int value)
                return new QuantityRead(value, region, string.Join("；", raws));
        }
        return new QuantityRead(null, region, string.Join("；", raws));
    }

    private async Task<QueueRead> ReadQueueDisplayAsync(ObservedUi page, CancellationToken token)
    {
        var region = HomeCraftCatalog.QueueDisplayRegion;
        var raws = new List<string>();
        HomeCraftCatalog.QueueDisplay? found = null;
        foreach (var scale in new[] { 2, 3 })
        {
            var blocks = await OcrReadAsync(page.Frame, token, region, scale);
            var text = string.Concat(blocks.OrderBy(b => b.Y).ThenBy(b => b.X).Select(b => b.Text));
            raws.Add($"scale {scale}=[{text}]");
            var parsed = HomeCraftCatalog.ParseQueueDisplay(text);
            if (parsed is null) continue;
            if (found is { } prior && prior != parsed)
                return new QueueRead(null, string.Join("；", raws), region);
            found = parsed;
        }
        return new QueueRead(found, string.Join("；", raws), region);
    }

    private async Task<bool> DetailTitleMatchesAsync(ObservedUi page, string expected, CancellationToken token)
        => (await ReadDetailTitleAsync(page, expected, token)).Matched;

    private async Task<(bool Matched, string Text)> ReadDetailTitleAsync(ObservedUi page, string expected, CancellationToken token)
    {
        string last = "";
        foreach (var (scale, preprocessing) in new (int, OcrPreprocessing)[]
        {
            (2, OcrPreprocessing.Original),
            (3, OcrPreprocessing.Original),
            (2, OcrPreprocessing.WhiteText),
            (3, OcrPreprocessing.WhiteText),
            (3, OcrPreprocessing.LocalContrast)
        })
        {
            var blocks = await ocr.ReadAsync(page.Frame, token, HomeCraftCatalog.DetailTitleRegion, scale, preprocessing);
            var text = string.Concat(blocks.OrderBy(b => b.Y).ThenBy(b => b.X).Select(b => b.Text));
            if (string.IsNullOrEmpty(text)) continue;
            last = text;
            if (HomeCraftCatalog.NamesMatch(text, expected)) return (true, text);
        }
        if (last.Length == 0)
            last = await ReadTextAsync(page, HomeCraftCatalog.DetailTitleRegion, token);
        return (HomeCraftCatalog.NamesMatch(last, expected), last);
    }

    private async Task<string> ReadTextAsync(ObservedUi page, PixelRegion region, CancellationToken token)
    {
        var blocks = await ocr.ReadAsync(page.Frame, token, region, 2);
        if (blocks.Count == 0) blocks = await ocr.ReadAsync(page.Frame, token, region, 2, OcrPreprocessing.WhiteText);
        return string.Concat(blocks.OrderBy(b => b.Y).ThenBy(b => b.X).Select(b => b.Text));
    }

    private async Task<ClientPoint?> FindLabelAsync(ObservedUi page, PixelRegion region, string expected, CancellationToken token)
        => (await FindRecipeLabelAsync(page, region, expected, token))?.Point;

    private async Task<RecipeLabel?> FindRecipeLabelAsync(ObservedUi page, PixelRegion region, string expected, CancellationToken token)
    {
        var blocks = (await ocr.ReadAsync(page.Frame, token, region, 2)).ToList();
        if (blocks.Count == 0)
            blocks.AddRange(await ocr.ReadAsync(page.Frame, token, region, 2, OcrPreprocessing.WhiteText));
        // A tall single-page list can drop the bottom row in one pass. Re-read the lower
        // half so first-page wrapped names such as 「旋转小马音乐盒」 are still collected.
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

    private static RecipeLabel? RelocateLabelOnFreshFrame(ObservedUi search, ObservedUi fresh, RecipeLabel label, PixelRegion list)
    {
        if (SameList(search, fresh, list) || NamePatchSimilar(search.Frame, fresh.Frame, label))
            return label;
        return MatchNamePatch(search.Frame, fresh.Frame, label);
    }

    private static bool NamePatchSimilar(FrameSnapshot left, FrameSnapshot right, RecipeLabel label)
    {
        if (!left.SameClientSurface(right) || left.Width != 1920 || left.Height != 1080) return false;
        var a = left.Pixels.Span;
        var b = right.Pixels.Span;
        var leftBound = Math.Max(0, label.Left - 4);
        var top = Math.Max(0, label.Top - 4);
        var rightBound = Math.Min(left.Width, label.Left + label.Width + 4);
        var bottom = Math.Min(left.Height, label.Top + label.Height + 4);
        if (rightBound - leftBound < 4 || bottom - top < 4) return false;
        var changed = 0;
        var total = 0;
        for (var y = top; y < bottom; y += 2)
        for (var x = leftBound; x < rightBound; x += 2)
        {
            var i = y * left.Stride + x * 4;
            if (Math.Abs(a[i] - b[i]) + Math.Abs(a[i + 1] - b[i + 1]) + Math.Abs(a[i + 2] - b[i + 2]) > 60) changed++;
            total++;
        }
        return total > 0 && changed < total * .08;
    }

    private static RecipeLabel? MatchNamePatch(FrameSnapshot search, FrameSnapshot fresh, RecipeLabel label)
    {
        if (!search.SameClientSurface(fresh) || search.Width != 1920 || search.Height != 1080) return null;
        var templateLeft = Math.Max(0, label.Left);
        var templateTop = Math.Max(0, label.Top);
        var templateWidth = Math.Clamp(label.Width, 8, 160);
        var templateHeight = Math.Clamp(label.Height, 8, 64);
        if (templateLeft + templateWidth > search.Width || templateTop + templateHeight > search.Height) return null;
        var source = search.Pixels.Span;
        var dest = fresh.Pixels.Span;
        var window = 80;
        var minX = Math.Max(0, templateLeft - window);
        var minY = Math.Max(0, templateTop - window);
        var maxX = Math.Min(fresh.Width - templateWidth, templateLeft + window);
        var maxY = Math.Min(fresh.Height - templateHeight, templateTop + window);
        if (maxX < minX || maxY < minY) return null;
        var bestScore = long.MaxValue;
        var bestX = templateLeft;
        var bestY = templateTop;
        var pixels = (long)templateWidth * templateHeight;
        for (var y = minY; y <= maxY; y += 2)
        for (var x = minX; x <= maxX; x += 2)
        {
            long score = 0;
            for (var py = 0; py < templateHeight; py += 2)
            for (var px = 0; px < templateWidth; px += 2)
            {
                var si = (templateTop + py) * search.Stride + (templateLeft + px) * 4;
                var di = (y + py) * fresh.Stride + (x + px) * 4;
                score += Math.Abs(source[si] - dest[di]) + Math.Abs(source[si + 1] - dest[di + 1])
                    + Math.Abs(source[si + 2] - dest[di + 2]);
            }
            if (score < bestScore)
            {
                bestScore = score;
                bestX = x;
                bestY = y;
            }
        }
        var samples = Math.Max(1, ((templateWidth + 1) / 2) * ((templateHeight + 1) / 2));
        if (bestScore / samples > 45) return null;
        return label.Shift(bestX - templateLeft, bestY - templateTop);
    }

    private static ObservedUi WithTarget(ObservedUi page, string key, ClientPoint point)
    {
        var targets = new Dictionary<string, ClientPoint>(page.Ui.Targets) { [key] = point };
        return page with { Ui = page.Ui with { Targets = targets, EvidenceKey = page.Ui.EvidenceKey, Diagnostic = page.Ui.Diagnostic } };
    }

    private static string DescribeRemaining(IReadOnlyList<HomeBuilding> pending, HashSet<string> remaining)
    {
        var names = pending.Where(building => remaining.Contains(building.Name))
            .Select(building => building.Name)
            .ToArray();
        return names.Length == 0 ? "已无待打开的生产建筑" : "尚未打开 " + string.Join("、", names);
    }

    private static string DescribeSearchIntent(IReadOnlyList<HomeBuilding> pending, HashSet<string> remaining, int pass, bool down, bool afterClose)
    {
        var when = afterClose ? "关闭生产建筑后准备继续查找" : "准备拖动查找生产建筑";
        var direction = down ? "向下" : "向上";
        return $"{when}：第 {pass + 1}/2 轮，方向{direction}；{DescribeRemaining(pending, remaining)}";
    }

    private async Task<ObservedUi> DragCraftSearchListAsync(ObservedUi page, ClientPoint from, ClientPoint to,
        string step, string ready, DailyPage expectedPage, string fallbackLogName, string waitName, CancellationToken token)
    {
        page = await RefreshObservationBeforeListDragAsync(step, ready, expectedPage, fallbackLogName, waitName, token);
        try
        {
            return await navigator.DragRowAsync(page, from, to, step, token);
        }
        catch (Exception error) when (error is InterruptedDragException or InputUnavailableException
            && HomeBuildingSession.IsAgeOnlyObservationFailure(error))
        {
            context.Log($"{step}：仅帧龄超限，取新鲜观察后再拖一次");
            page = await RefreshObservationBeforeListDragAsync(step, ready, expectedPage, fallbackLogName, waitName, token);
            try
            {
                return await navigator.DragRowAsync(page, from, to, step, token);
            }
            catch (Exception retryError) when (retryError is InterruptedDragException or InputUnavailableException
                && HomeBuildingSession.IsAgeOnlyObservationFailure(retryError))
            {
                var qualified = await TryWaitForQualifiedObservationBeforeLastDragAsync(step, expectedPage, page, token);
                if (qualified is null) throw;
                return await navigator.DragRowAsync(qualified, from, to, step, token);
            }
        }
    }

    private async Task<ObservedUi?> TryWaitForQualifiedObservationBeforeLastDragAsync(string step, DailyPage expectedPage,
        ObservedUi previous, CancellationToken token)
    {
        context.Log($"{step}：第二次拖动仍仅帧龄超限，最多再等 2 秒取年龄在 0–1.000 秒以内的观察后再拖最后一次（2 秒是等待上限，不是帧龄上限）");
        var started = Stopwatch.GetTimestamp();
        var limit = TimeSpan.FromSeconds(2);
        while (true)
        {
            var remaining = limit - Stopwatch.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero)
            {
                context.Log($"{step}：2 秒内未取到年龄在 0–1.000 秒以内的观察，按原样中止");
                return null;
            }
            ObservedUi fresh;
            try
            {
                fresh = await navigator.ObserveFreshAsync($"{step}等待年龄在 0–1.000 秒以内的观察", token, remaining);
            }
            catch (UiStepException)
            {
                context.Log($"{step}：2 秒内未取到年龄在 0–1.000 秒以内的观察，按原样中止");
                return null;
            }
            if (HomeBuildingSession.ClientGeometryChanged(previous.Frame, fresh.Frame))
            {
                context.Log($"{step}：等待合格观察时窗口客户区几何已变化，按原样中止");
                throw new InputUnavailableException(HomeBuildingSession.DescribeClientGeometryChange(previous.Frame, fresh.Frame));
            }
            if (HomeBuildingSession.IsQualifiedObservationAge(fresh.Frame) && fresh.Ui.Page == expectedPage)
            {
                context.Log($"{step}：已取到年龄在 0–1.000 秒以内的观察，立刻再拖最后一次");
                return fresh;
            }
            if (!HomeBuildingSession.IsQualifiedObservationAge(fresh.Frame))
                context.Log($"{step}：等待中取到的观察年龄仍大于 1.000 秒，窗口几何未变，继续等待合格观察");
        }
    }

    private async Task<ObservedUi> RefreshObservationBeforeListDragAsync(string step, string ready, DailyPage expectedPage,
        string fallbackLogName, string waitName, CancellationToken token)
    {
        try
        {
            var fresh = await navigator.ObserveFreshAsync($"{step}前取新鲜观察", token);
            if (fresh.Ui.Page == expectedPage) return fresh;
        }
        catch (UiStepException refreshError)
        {
            context.Log($"{step}前取新鲜观察未完成：{refreshError.Message}；改用确认{fallbackLogName}后再拖");
        }
        return await navigator.WaitAsync($"{step}前确认{waitName}已显示", token, ready, expectedPage);
    }

    private string SaveProductionShot(ObservedUi page, string building, string recipe, string reason)
        => SaveProductionFrameShot(page.Frame, building, recipe, reason);

    private string SaveProductionFrameShot(FrameSnapshot frame, string building, string recipe, string reason)
    {
        if (string.IsNullOrWhiteSpace(diagnosticDirectory))
            return "未配置日志目录，未保存制作页截图";
        var path = DiagnosticScreenshotStore.TrySave(diagnosticDirectory, frame, building, recipe, reason, out var error);
        return path is null ? $"制作页截图保存失败：{error}" : $"制作页截图 {path}";
    }
}
