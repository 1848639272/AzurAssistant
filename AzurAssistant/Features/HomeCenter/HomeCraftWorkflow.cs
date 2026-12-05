using System.Diagnostics;
using System.IO;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Ui;
using AzurAssistant.Runtime;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.HomeCenter;

internal sealed class HomeCraftWorkflow(UiNavigator navigator, PpOcrReader ocr, HomeProductionOptions options, TaskContext context,
    string? diagnosticDirectory = null)
{
    private readonly List<string> _outcomes = [];
    public string Summary => _outcomes.Count == 0 ? "未制作" : string.Join("；", _outcomes);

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
                context.Log($"两轮按名称查找后仍缺：{DescribeRemaining(pending, remaining)}；开始尝试打开读不到名称的完整卡片，并以页内标题核对");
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
        // Down to the bottom, then back to the top. Skip any building still unfound at the top.
        for (var pass = 0; pass < 2 && remaining.Count > 0; pass++)
        {
            var down = pass != 1;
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
                else if (probeUnnamed && await TryFindUnnamedCompleteCardAsync(buildings, probedUnnamed, token) is int unnamed)
                {
                    probedUnnamed.Add(unnamed);
                    context.Log($"尝试打开读不到名称的 NO.{unnamed}，以页内标题核对");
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
                        ? $"本轮已到列表边界，准备进入第 2/2 轮向上查找；{DescribeRemaining(pending, remaining)}"
                        : $"已两轮找完；{DescribeRemaining(pending, remaining)}");
                    break;
                }
                if (++drags > 60) throw new UiStepException("生产建筑列表在限定次数内未到达边界");
                var labels = Numbered(buildings, "building-no:");
                var dragStart = new ClientPoint(stationary == 0 ? 1120 : 790, down ? 785 : 445);
                var dragEnd = dragStart with { Y = dragStart.Y + (down ? -distance : distance) };
                context.Log(DescribeSearchIntent(pending, remaining, pass, down, afterClose: false));
                buildings = await DragCraftSearchListAsync(buildings, dragStart, dragEnd,
                    down ? "向下查找生产建筑" : "向上查找生产建筑", "shelf", DailyPage.Buildings,
                    "建筑列表", "生产建筑列表", token);
                if (!buildings.Ui.Has("shelf"))
                    buildings = await navigator.WaitAsync("确认翻页后的生产建筑编号", token, "shelf", DailyPage.Buildings);
                var after = Numbered(buildings, "building-no:");
                stationary = labels.Count == after.Count && labels.All(pair => after.TryGetValue(pair.Key, out var other)
                    && Math.Abs(pair.Value.Y - other.Y) <= 3) ? stationary + 1 : 0;
            }
        }
        return buildings;
    }

    private static Dictionary<int, ClientPoint> Numbered(ObservedUi page, string prefix) =>
        page.Ui.Targets.Where(pair => pair.Key.StartsWith(prefix, StringComparison.Ordinal))
            .ToDictionary(pair => int.Parse(pair.Key.AsSpan(prefix.Length)), pair => pair.Value);

    private static int Count(ObservedUi page, string prefix)
        => page.Ui.Targets.Keys.Count(key => key.StartsWith(prefix, StringComparison.Ordinal));

    private static IEnumerable<int> VisibleOpenNumbers(ObservedUi page)
        => Numbered(page, "building-open:").Keys.Order();

    private static bool IsPileCard(ObservedUi page, int number)
        => page.Ui.Has("pile-ready:" + number) || page.Ui.Has("pile-idle:" + number)
            || page.Ui.Has("pile-working:" + number) || page.Ui.Has("pile-unknown:" + number);

    private static HomeBuilding? MatchRemaining(string? observed, IReadOnlyList<HomeBuilding> pending, HashSet<string> remaining)
    {
        if (string.IsNullOrEmpty(observed)) return null;
        return pending.FirstOrDefault(building => remaining.Contains(building.Name)
            && HomeCraftCatalog.CanonicalName(observed) == building.Name);
    }

    private async Task<(HomeBuilding Building, int Number)?> TryFindNamedPendingAsync(ObservedUi buildings,
        IReadOnlyList<HomeBuilding> pending, HashSet<string> remaining, HashSet<int> triedNamed, CancellationToken token)
    {
        foreach (var number in VisibleOpenNumbers(buildings))
        {
            if (triedNamed.Contains(number) || IsPileCard(buildings, number)) continue;
            var name = await ReadCardNameAsync(buildings, number, token);
            if (name is null) continue;
            if (MatchRemaining(name, pending, remaining) is { } matched)
                return (matched, number);
        }
        return null;
    }

    private async Task<int?> TryFindUnnamedCompleteCardAsync(ObservedUi buildings, HashSet<int> probedUnnamed,
        CancellationToken token)
    {
        foreach (var number in VisibleOpenNumbers(buildings))
        {
            if (probedUnnamed.Contains(number) || IsPileCard(buildings, number)) continue;
            if (await ReadCardNameAsync(buildings, number, token) is null)
                return number;
        }
        return null;
    }

    private async Task<string?> ReadCardNameAsync(ObservedUi page, int number, CancellationToken token)
    {
        if (!page.Ui.Targets.TryGetValue("building-no:" + number, out var label)) return null;
        var region = BuildingNumberReader.CardTitleRegion(label);
        string? fallback = null;
        foreach (var (scale, preprocessing) in new (int, OcrPreprocessing)[]
        {
            (3, OcrPreprocessing.Original),
            (2, OcrPreprocessing.Original),
            (3, OcrPreprocessing.WhiteText)
        })
        {
            var blocks = await ocr.ReadAsync(page.Frame, token, region, scale, preprocessing);
            var text = string.Concat(blocks.OrderBy(block => block.Y).ThenBy(block => block.X).Select(block => block.Text));
            var canonical = HomeCraftCatalog.CanonicalName(text);
            if (HomeCraftCatalog.FindBuilding(canonical) is { } known) return known.Name;
            if (IsPlausibleCardName(canonical)) fallback ??= canonical;
        }
        return fallback;
    }

    private static bool IsPlausibleCardName(string text)
        => text.Length is >= 2 and <= 8 && text.All(character => character is >= '\u4e00' and <= '\u9fff');

    private async Task<string> ReadPageTitleAsync(ObservedUi page, CancellationToken token)
    {
        var last = "";
        foreach (var (scale, preprocessing) in new (int, OcrPreprocessing)[]
        {
            (2, OcrPreprocessing.Original),
            (3, OcrPreprocessing.Original),
            (2, OcrPreprocessing.WhiteText),
            (3, OcrPreprocessing.WhiteText)
        })
        {
            var blocks = await ocr.ReadAsync(page.Frame, token, HomeCraftCatalog.TitleRegion, scale, preprocessing);
            var text = string.Concat(blocks.OrderBy(block => block.Y).ThenBy(block => block.X).Select(block => block.Text));
            if (string.IsNullOrEmpty(text)) continue;
            var canonical = HomeCraftCatalog.CanonicalName(text);
            if (HomeCraftCatalog.FindBuilding(canonical) is { } known) return known.Name;
            if (last.Length == 0 && IsPlausibleCardName(canonical)) last = canonical;
        }
        return HomeCraftCatalog.CanonicalName(last);
    }

    private async Task<bool> AcceptOpenedFacilityAsync(ObservedUi current, CancellationToken token)
    {
        if (current.Ui.Page is DailyPage.HomeProduction or DailyPage.Hatchery or DailyPage.HatchedPet)
            return true;
        if (current.Ui.Page != DailyPage.Unknown) return false;
        var title = await ReadPageTitleAsync(current, token);
        return title.Length >= 2;
    }

    internal async Task<ObservedUi> OpenFacilityAsync(int listNumber, string label, CancellationToken token)
    {
        var key = "building-open:" + listNumber;
        var list = await navigator.WaitAsync("打开前确认生产建筑列表已显示", token, key, DailyPage.Buildings);
        SaveCraftOpenShot(list, listNumber, label, "open-click", $"打开 NO.{listNumber} {label}");
        return await navigator.TransitionAsync(list, key, $"打开 NO.{listNumber} {label}", token,
            accept: AcceptOpenedFacilityAsync,
            pages: [DailyPage.HomeProduction, DailyPage.Unknown, DailyPage.Hatchery, DailyPage.HatchedPet]);
    }

    private async Task<ObservedUi> OpenAndMaybeProcessAsync(ObservedUi buildings, int listNumber, HomeBuilding? intended,
        IReadOnlyList<HomeBuilding> pending, HashSet<string> remaining, CancellationToken token)
    {
        var label = intended?.Name ?? "未读到名称的设施";
        var step = $"打开 NO.{listNumber} {label}";
        context.SetSubLog(intended is null ? "制作" : "制作-" + intended.Name);
        navigator.ForgetFailedActions(DailyPage.HomeProduction);
        ObservedUi opened;
        try
        {
            opened = await OpenFacilityAsync(listNumber, label, token);
        }
        catch (UiStepException error)
        {
            context.Log($"{step}未确认结果：{error.Message}；尝试关闭后继续查找");
            navigator.ForgetFailedAction(DailyPage.Buildings, "building-open:" + listNumber);
            return await CloseUnexpectedOrRethrowAsync(label, token, error);
        }

        navigator.ForgetFailedAction(DailyPage.Buildings, "building-open:" + listNumber);
        if (opened.Ui.Page == DailyPage.Buildings)
        {
            context.Log($"{step}后仍在建筑列表，未进入设施，继续查找");
            context.SetSubLog("制作");
            return opened;
        }

        var title = await ReadPageTitleAsync(opened, token);
        var matched = MatchRemaining(title, pending, remaining);
        if (opened.Ui.Page == DailyPage.HomeProduction && matched is not null)
        {
            if (intended is not null && matched.Name != intended.Name)
                context.Log($"列表名称是{intended.Name}，页内标题是{matched.Name}，按{matched.Name}处理");
            return await ProcessOpenedProductionAsync(opened, matched, remaining, token);
        }

        if (string.IsNullOrEmpty(title))
            context.Log($"NO.{listNumber} 打开后当前页为{opened.Ui.Page}，未读到页内标题，已关闭并继续查找");
        else if (matched is null)
            context.Log($"NO.{listNumber} 页内标题「{title}」不是待制作建筑，已关闭并继续查找");
        else
            context.Log($"NO.{listNumber} 页内标题像「{matched.Name}」，但当前页不是制作页（{opened.Ui.Page}），已关闭并继续查找");
        context.SetSubLog("制作");
        return await CloseOpenedFacilityAsync(opened, label, token);
    }

    private async Task<ObservedUi> ProcessOpenedProductionAsync(ObservedUi production, HomeBuilding building,
        HashSet<string> remaining, CancellationToken token)
    {
        context.SetSubLog("制作-" + building.Name);
        navigator.ForgetFailedActions(DailyPage.HomeProduction);
        try
        {
            production = await navigator.WaitAsync("标题识别后取新鲜制作页", token, "close", DailyPage.HomeProduction);
            production = await ClaimFinishedAsync(production, token);
            var started = 0;
            var skipped = new List<string>();
            var recorded = false;
            try
            {
            var categoryReady = true;
            (production, categoryReady) = await SelectCategoryAsync(production, building, token);
            if (!categoryReady)
            {
                skipped.Add($"未确认{building.CategoryTab}分类，未查找配方");
                context.Log($"未确认分类「{building.CategoryTab}」，未查找配方");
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
                    context.Log($"跳过「{recipe}」：配方变暗，当前不可制作，不点击；{dimmed.Describe()}；{SaveProductionShot(production, building.Name, recipe, "dimmed")}");
                    continue;
                }
                var skippedBefore = skipped.Count;
                production = await SelectRecipeOnFreshFrameAsync(production, building, recipe, skipped, token);
                if (skipped.Count > skippedBefore)
                    continue;
                (production, var began) = await TryStartRecipeAsync(production, building, recipe, skipped, token);
                if (began) started++;
            }
            var detail = started > 0 ? $"已开始 {started} 项" : "没有开始新的制作";
            if (skipped.Count > 0) detail += "，跳过：" + string.Join("、", skipped);
            _outcomes.Add($"{building.Name}：{detail}");
            recorded = true;
            remaining.Remove(building.Name);
            context.SetSubLog("制作");
            // FindRecipe / category OCR can age the opening frame past Fresh(<1s). SendAsync
            // would then throw 「识别帧已过期」 on close and mark the whole building unfinished.
            production = await navigator.WaitAsync("配方处理完后取新鲜制作页再关闭", token, "close", DailyPage.HomeProduction);
            return await navigator.TransitionAsync(production, "close", $"关闭 {building.Name}", token, "shelf", pages: [DailyPage.Buildings]);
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
            context.Log($"{building.Name}未完成：{error.Message}；关闭后继续查找其他生产建筑");
            if (!_outcomes.Exists(entry => entry.StartsWith(building.Name + "：", StringComparison.Ordinal)))
                _outcomes.Add($"{building.Name}：未完成（{error.Message}）");
            remaining.Remove(building.Name);
            context.SetSubLog("制作");
            return await CloseUnexpectedOrRethrowAsync(building.Name, token, error);
        }
    }

    private async Task<ObservedUi> CloseOpenedFacilityAsync(ObservedUi opened, string label, CancellationToken token)
    {
        try
        {
            if (opened.Ui.Page == DailyPage.Buildings) return opened;
            if (opened.Ui.Page == DailyPage.HatchedPet && opened.Ui.Has("pet-close"))
                opened = await navigator.TransitionAsync(opened, "pet-close", "关闭奇波展示", token, pages: [DailyPage.Hatchery]);
            if (opened.Ui.Page == DailyPage.Buildings) return opened;
            if (opened.Ui.Has("close"))
                return await navigator.TransitionAsync(opened, "close", $"关闭 {label}", token, "shelf", pages: [DailyPage.Buildings]);
        }
        catch (UiStepException closeError)
        {
            return await CloseUnexpectedOrRethrowAsync(label, token, closeError);
        }
        return await CloseUnexpectedOrRethrowAsync(label, token);
    }

    private async Task<ObservedUi> CloseUnexpectedOrRethrowAsync(string label, CancellationToken token, UiStepException? error = null)
    {
        try
        {
            var current = await navigator.WaitAsync("确认制作页、建筑列表或可关闭页面", token, null,
                DailyPage.HomeProduction, DailyPage.Buildings, DailyPage.Unknown, DailyPage.Hatchery, DailyPage.HatchedPet);
            if (current.Ui.Page == DailyPage.Buildings) return current;
            if (current.Ui.Page == DailyPage.HatchedPet && current.Ui.Has("pet-close"))
                current = await navigator.TransitionAsync(current, "pet-close", "关闭奇波展示", token, pages: [DailyPage.Hatchery]);
            if (current.Ui.Page == DailyPage.Buildings) return current;
            if (current.Ui.Has("close"))
                return await navigator.TransitionAsync(current, "close", $"关闭 {label}", token, "shelf", pages: [DailyPage.Buildings]);
        }
        catch (UiStepException closeError)
        {
            throw new UiStepException(error is null
                ? $"关闭后未回到建筑列表：{closeError.Message}"
                : $"{error.Message}；关闭后未回到建筑列表：{closeError.Message}");
        }
        throw error ?? new UiStepException("关闭后未回到建筑列表：未识别到关闭键或建筑列表");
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
                context.Log($"跳过「{recipe}」：配方变暗，当前不可制作，不点击；{relocatedDimmed.Describe()}；{SaveProductionShot(production, building.Name, recipe, "dimmed")}");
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
            string EndNote(string result, ObservedUi page)
                => $"确认配方「{recipe}」结束，已耗时 {Elapsed()}，结果={result}；{navigator.DescribeLastSend()}；详情 OCR={DetailText()}；{SaveProductionShot(page, building.Name, recipe, "select-failed")}";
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
                context.Log("选择配方时识别帧已过期，重新取帧后再试一次；" + EndNote("识别帧已过期，将重试", navigator.LastObservedUi ?? withTarget));
                last = ex;
            }
            catch (UiStepException ex)
            {
                skipped.Add(recipe + "选择未能确认");
                context.Log($"选择配方「{recipe}」未能确认，跳过该配方：{ex.Message}；" + EndNote("未能确认", navigator.LastObservedUi ?? withTarget));
                return await navigator.WaitAsync("确认仍在制作界面", token, "close", DailyPage.HomeProduction);
            }
        }
        skipped.Add(recipe + "选择未能确认");
        context.Log($"选择配方「{recipe}」在重新取帧后仍失败，跳过该配方：{last?.Message}；确认结束，已无更多重试；{navigator.DescribeLastSend()}；详情 OCR=无详情 OCR；{SaveProductionShot(navigator.LastObservedUi ?? production, building.Name, recipe, "select-failed")}");
        return await navigator.WaitAsync("确认仍在制作界面", token, "close", DailyPage.HomeProduction);
    }

    private async Task<ObservedUi> ClaimFinishedAsync(ObservedUi production, CancellationToken token)
    {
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
        }
        return production;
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
            context.Log($"未能识别「{recipe}」的拥有数量，本轮不按上限跳过");

        // Owned-count OCR ages the incoming frame. Click MAX / 开始生产 on a fresh
        // observation of those already-recognized buttons, not the OCR frame.
        production = await navigator.WaitAsync("持有数量识别后取新鲜制作页再设数量", token, "close", DailyPage.HomeProduction);
        if (production.Ui.Has("max"))
            production = await navigator.TransitionAsync(production, "max", "将数量设为 MAX", token, pages: [DailyPage.HomeProduction]);

        var quantity = await ReadCraftQuantityAsync(production, token);
        if (quantity is null)
            context.Log($"未能识别「{recipe}」点击 MAX 后的可制作数量，本轮不按该数字做上限判断");
        else
            context.Log($"「{recipe}」点击 MAX 后可制作数量 {quantity}");

        if (owned is int have && quantity is int make)
        {
            if (have + make > limit)
                context.Log($"「{recipe}」持有 {have} + 本次可制作 {make} 将超过上限 {limit}，点一次开始生产后跳过该配方");
            else
                context.Log($"「{recipe}」持有 {have} + 本次可制作 {make}，上限 {limit}，本轮只点一次开始生产");
        }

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
        try
        {
            production = await navigator.TransitionAsync(production, "start", "开始生产「" + recipe + "」", token, allowRetry: false,
                accept: (current, _) => Task.FromResult(current.Ui.Page == DailyPage.HomeProduction && Count(current, "idle-") == idle - 1),
                pages: [DailyPage.HomeProduction]);
            return (production, true);
        }
        catch (UiStepException error)
        {
            if (navigator.LastSendClickIssued)
            {
                skipped.Add(recipe + "已点击开始生产，但队列未增加");
                context.Log($"跳过「{recipe}」：已点击开始生产，但队列未增加");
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

    private async Task<int?> ReadOwnedCountAsync(ObservedUi page, string recipe, CancellationToken token)
    {
        string? lastRaw = null;
        foreach (var scale in new[] { 2, 3 })
        {
            var blocks = await ocr.ReadAsync(page.Frame, token, HomeCraftCatalog.OwnedCountRegion, scale);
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

    private async Task<int?> ReadCraftQuantityAsync(ObservedUi page, CancellationToken token)
    {
        var region = page.Ui.Targets.TryGetValue("max", out var maxPoint)
            ? HomeCraftCatalog.CraftQtyRegionAtMax(maxPoint)
            : HomeCraftCatalog.CraftQtyRegion;
        return await ReadNumberAsync(page, region, HomeCraftCatalog.ParseCraftQuantity, token);
    }

    private async Task<int?> ReadNumberAsync(ObservedUi page, PixelRegion region, Func<string, int?> parse, CancellationToken token)
    {
        foreach (var scale in new[] { 2, 3 })
        {
            var blocks = await ocr.ReadAsync(page.Frame, token, region, scale);
            var text = string.Concat(blocks.OrderBy(b => b.Y).ThenBy(b => b.X).Select(b => b.Text));
            if (parse(text) is int value) return value;
        }
        return null;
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
            && IsAgeOnlyObservationFailure(error))
        {
            context.Log($"{step}：仅帧龄超限，取新鲜观察后再拖一次");
            page = await RefreshObservationBeforeListDragAsync(step, ready, expectedPage, fallbackLogName, waitName, token);
            try
            {
                return await navigator.DragRowAsync(page, from, to, step, token);
            }
            catch (Exception retryError) when (retryError is InterruptedDragException or InputUnavailableException
                && IsAgeOnlyObservationFailure(retryError))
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
            if (ClientGeometryChanged(previous.Frame, fresh.Frame))
            {
                context.Log($"{step}：等待合格观察时窗口客户区几何已变化，按原样中止");
                throw new InputUnavailableException(DescribeClientGeometryChange(previous.Frame, fresh.Frame));
            }
            if (IsQualifiedObservationAge(fresh.Frame) && fresh.Ui.Page == expectedPage)
            {
                context.Log($"{step}：已取到年龄在 0–1.000 秒以内的观察，立刻再拖最后一次");
                return fresh;
            }
            if (!IsQualifiedObservationAge(fresh.Frame))
                context.Log($"{step}：等待中取到的观察年龄仍大于 1.000 秒，窗口几何未变，继续等待合格观察");
        }
    }

    private static bool IsQualifiedObservationAge(FrameSnapshot frame)
    {
        var age = Stopwatch.GetElapsedTime(0) - frame.SystemTimestamp;
        return age >= TimeSpan.Zero && age <= TimeSpan.FromSeconds(1);
    }

    private static bool ClientGeometryChanged(FrameSnapshot before, FrameSnapshot after)
        => after.ClientLeft != before.ClientLeft || after.ClientTop != before.ClientTop
            || after.ContentWidth != before.ContentWidth || after.ContentHeight != before.ContentHeight;

    private static string DescribeClientGeometryChange(FrameSnapshot before, FrameSnapshot after)
        => "输入前观察帧或游戏前台已失效，请重新开始。"
            + $"；窗口客户区几何已变化（旧 X={before.ClientLeft} Y={before.ClientTop} 宽={before.ContentWidth} 高={before.ContentHeight}"
            + $"；新 X={after.ClientLeft} Y={after.ClientTop} 宽={after.ContentWidth} 高={after.ContentHeight}）";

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

    private static bool IsAgeOnlyObservationFailure(Exception error)
    {
        var text = error.Message ?? "";
        if (error.InnerException is { Message: { Length: > 0 } inner }
            && !text.Contains(inner, StringComparison.Ordinal))
            text += "；" + inner;
        return text.Contains("观察帧年龄不在 0–1 秒", StringComparison.Ordinal)
            && !text.Contains("窗口客户区几何已变化", StringComparison.Ordinal);
    }

    private string SaveProductionShot(ObservedUi page, string building, string recipe, string reason)
    {
        if (string.IsNullOrWhiteSpace(diagnosticDirectory))
            return "未配置日志目录，未保存制作页截图";
        var path = DiagnosticScreenshotStore.TrySave(diagnosticDirectory, page.Frame, building, recipe, reason, out var error);
        return path is null ? $"制作页截图保存失败：{error}" : $"制作页截图 {path}";
    }

    private void SaveCraftOpenShot(ObservedUi page, int number, string name, string step, string description)
    {
        if (string.IsNullOrWhiteSpace(diagnosticDirectory))
        {
            context.Log($"{description}：未配置日志目录，未保存诊断截图");
            return;
        }
        var path = DiagnosticScreenshotStore.TrySave(diagnosticDirectory, page.Frame, "craft", $"NO-{number}-{name}", step, out var error);
        context.Log(path is null ? $"{description}：诊断截图保存失败：{error}" : $"{description}：诊断截图 {path}");
    }
}
