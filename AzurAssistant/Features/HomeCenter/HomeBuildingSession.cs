using System.Diagnostics;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Ui;
using AzurAssistant.Runtime;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.HomeCenter;

internal sealed record OpenedFacility(ObservedUi Page, BuildingIdentity? Identity);

/// <summary>
/// 单次家园中枢会话内共享的建筑目录与详情页进出底座。
/// 仅缓存「编号 -> 静态建筑身份」，绝不缓存动态状态；离开家园中枢后失效。
/// </summary>
internal sealed class HomeBuildingSession(
    UiNavigator navigator,
    IBuildingCardReader? reader,
    PpOcrReader? ocr,
    TaskContext context,
    string? diagnosticDirectory = null)
{
    private readonly Dictionary<int, BuildingIdentity> _identities = [];

    public IReadOnlyDictionary<int, BuildingIdentity> Identities => _identities;

    public bool TryGetCached(int number, out BuildingIdentity identity)
        => _identities.TryGetValue(number, out identity!);

    public void Remember(int number, BuildingIdentity identity)
    {
        if (_identities.TryGetValue(number, out var existing)
            && existing.Source == BuildingIdentitySource.DetailPage
            && identity.Source != BuildingIdentitySource.DetailPage)
            return;
        _identities[number] = identity;
    }

    public void Clear() => _identities.Clear();

    public static Dictionary<int, ClientPoint> NumberedTargets(ObservedUi page, string prefix)
        => page.Ui.Targets
            .Where(pair => pair.Key.StartsWith(prefix, StringComparison.Ordinal))
            .ToDictionary(pair => int.Parse(pair.Key.AsSpan(prefix.Length)), pair => pair.Value);

    public static IEnumerable<int> VisibleOpenNumbers(ObservedUi page)
        => NumberedTargets(page, "building-open:").Keys.Order();

    public BuildingCardState ReadCardState(ObservedUi buildings, int number)
    {
        if (reader is null || !buildings.Ui.Targets.TryGetValue("building-no:" + number, out var label))
            return BuildingCardState.Unknown;
        return reader.ReadCardState(buildings.Frame, label);
    }

    /// <summary>按「缓存 -> 模板 -> 列表文字 OCR」无点击识别当前可见完整建筑的静态身份。</summary>
    public async Task<BuildingIdentity?> TryIdentifyVisibleAsync(ObservedUi buildings, int number, CancellationToken token)
    {
        if (_identities.TryGetValue(number, out var cached)) return cached;
        if (!buildings.Ui.Targets.TryGetValue("building-no:" + number, out var label)
            || !buildings.Ui.Has("building-open:" + number))
            return null;

        if (reader?.TryIdentifyByTemplate(buildings.Frame, label) is { } byTemplate)
        {
            Remember(number, byTemplate);
            return byTemplate;
        }

        BuildingIdentity? byOcr = null;
        if (reader is not null)
            byOcr = await reader.TryIdentifyByListOcrAsync(buildings.Frame, label, token);
        else if (ocr is not null)
            byOcr = await BuildingNumberReader.ReadCardIdentityByOcrAsync(ocr, buildings.Frame, label, token);

        if (byOcr is not null) Remember(number, byOcr);
        return byOcr;
    }

    /// <summary>打开指定编号的建筑详情页，通过页面类型或两段式标题 OCR 权威确认身份并写入缓存。</summary>
    public async Task<OpenedFacility> OpenAndIdentifyAsync(int number, string label, CancellationToken token,
        bool saveDiagnosticShot = false)
    {
        var key = "building-open:" + number;
        var list = await navigator.WaitAsync("打开前确认生产建筑列表已显示", token, key, DailyPage.Buildings);
        if (saveDiagnosticShot)
            SaveOpenShot(list, number, label, $"打开 NO.{number} {label}");

        var opened = await navigator.TransitionAsync(list, key, $"打开 NO.{number} {label}", token,
            accept: AcceptOpenedFacilityAsync,
            pages: [DailyPage.HomeProduction, DailyPage.Hatchery, DailyPage.HatchedPet, DailyPage.Unknown]);
        navigator.ForgetFailedAction(DailyPage.Buildings, key);

        if (opened.Ui.Page == DailyPage.Buildings)
            return new(opened, null);

        BuildingIdentity? identity;
        if (opened.Ui.Page is DailyPage.Hatchery or DailyPage.HatchedPet)
        {
            identity = new("孵化桩", true, BuildingIdentitySource.DetailPage);
        }
        else
        {
            var title = await ReadDetailTitleAsync(opened, token);
            identity = title.Length >= 2
                ? new(title, title == "孵化桩", BuildingIdentitySource.DetailPage)
                : null;
        }
        if (identity is not null) Remember(number, identity);
        return new(opened, identity);
    }

    public async Task<string> ReadDetailTitleAsync(ObservedUi page, CancellationToken token)
    {
        if (ocr is null) return "";
        var primary = await ReadTitleInRegionAsync(page.Frame, HomeCraftCatalog.TitleRegion, token);
        if (primary.Length >= 2) return primary;
        return await ReadTitleInRegionAsync(page.Frame, HomeCraftCatalog.SecondaryTitleRegion, token);
    }

    /// <summary>安全退出任意建筑详情页：自动刷新帧，优先点击右上角 X，未命中则走 Esc 兜底。</summary>
    public async Task<ObservedUi> CloseFacilityAsync(ObservedUi opened, string label, CancellationToken token)
    {
        try
        {
            if (opened.Ui.Page == DailyPage.Buildings) return opened;
            if (opened.Ui.Page == DailyPage.HatchedPet && opened.Ui.Has("pet-close"))
                opened = await navigator.TransitionAsync(opened, "pet-close", "关闭奇波展示", token, pages: [DailyPage.Hatchery]);
            if (opened.Ui.Page == DailyPage.Buildings) return opened;

            opened = await RefreshDetailFrameAsync(opened, token);
            if (opened.Ui.Page == DailyPage.Buildings) return opened;

            if (opened.Ui.Has("close"))
                return await navigator.TransitionAsync(opened, "close", $"关闭 {label}", token, pages: [DailyPage.Buildings]);

            if (opened.Ui.Page is DailyPage.HomeProduction or DailyPage.Hatchery or DailyPage.Unknown)
                return await navigator.TransitionAsync(opened, null, $"按 Esc 关闭 {label}", token, pages: [DailyPage.Buildings]);
        }
        catch (UiStepException closeError)
        {
            return await CloseUnexpectedOrRethrowAsync(label, token, closeError);
        }
        return await CloseUnexpectedOrRethrowAsync(label, token);
    }

    public async Task<ObservedUi> CloseUnexpectedOrRethrowAsync(string label, CancellationToken token, UiStepException? error = null)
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
                return await navigator.TransitionAsync(current, "close", $"关闭 {label}", token, pages: [DailyPage.Buildings]);
            if (current.Ui.Page is DailyPage.HomeProduction or DailyPage.Hatchery or DailyPage.Unknown)
                return await navigator.TransitionAsync(current, null, $"按 Esc 关闭 {label}", token, pages: [DailyPage.Buildings]);
        }
        catch (UiStepException closeError)
        {
            throw new UiStepException(error is null
                ? $"关闭后未回到建筑列表：{closeError.Message}"
                : $"{error.Message}；关闭后未回到建筑列表：{closeError.Message}");
        }
        throw error ?? new UiStepException("关闭后未回到建筑列表：未识别到关闭键或建筑列表");
    }

    public async Task<(ObservedUi Page, bool Interrupted)> DragBuildingsListAsync(ObservedUi page, ClientPoint from, ClientPoint to,
        string step, CancellationToken token)
    {
        page = await RefreshBuildingsBeforeDragAsync(step, token);
        try
        {
            return (await navigator.DragRowAsync(page, from, to, step, token), false);
        }
        catch (InterruptedDragException ex) when (ex.InnerException?.GetType() == typeof(InputUnavailableException)
            && !IsAgeOnlyObservationFailure(ex))
        {
            context.Log("建筑列表翻页中断，重新确认可见编号");
            var recovered = await navigator.WaitAsync("重新读取翻页后的建筑列表", token, null, DailyPage.Buildings);
            return (recovered, true);
        }
        catch (Exception error) when (error is InterruptedDragException or InputUnavailableException
            && IsAgeOnlyObservationFailure(error))
        {
            context.Log($"{step}：仅帧龄超限，取新鲜观察后再拖一次");
            page = await RefreshBuildingsBeforeDragAsync(step, token);
            try
            {
                return (await navigator.DragRowAsync(page, from, to, step, token), false);
            }
            catch (Exception retryError) when (retryError is InterruptedDragException or InputUnavailableException
                && IsAgeOnlyObservationFailure(retryError))
            {
                var qualified = await TryWaitForQualifiedObservationAsync(step, page, token);
                if (qualified is null) throw;
                return (await navigator.DragRowAsync(qualified, from, to, step, token), false);
            }
        }
    }

    private async Task<ObservedUi> RefreshDetailFrameAsync(ObservedUi opened, CancellationToken token)
    {
        if (IsQualifiedObservationAge(opened.Frame) && context.Execution.IsObservationCurrent(opened.Frame))
            return opened;
        try
        {
            var fresh = await navigator.ObserveFreshAsync("关闭详情页前取新鲜画面", token);
            if (fresh.Ui.Page is DailyPage.Buildings or DailyPage.HomeProduction or DailyPage.Hatchery or DailyPage.Unknown)
                return fresh;
        }
        catch (UiStepException) { }
        return await navigator.WaitAsync("关闭详情页前确认页面", token, null,
            DailyPage.HomeProduction, DailyPage.Hatchery, DailyPage.Unknown, DailyPage.Buildings);
    }

    private async Task<bool> AcceptOpenedFacilityAsync(ObservedUi current, CancellationToken token)
    {
        if (current.Ui.Page is DailyPage.HomeProduction or DailyPage.Hatchery or DailyPage.HatchedPet)
            return true;
        if (current.Ui.Page != DailyPage.Unknown) return false;
        if (!current.Ui.Has("close")) return false;
        var title = await ReadDetailTitleAsync(current, token);
        return title.Length >= 2;
    }

    private async Task<string> ReadTitleInRegionAsync(FrameSnapshot frame, PixelRegion region, CancellationToken token)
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
            var blocks = await ocr!.ReadAsync(frame, token, region, scale, preprocessing);
            var text = string.Concat(blocks.OrderBy(block => block.Y).ThenBy(block => block.X).Select(block => block.Text));
            if (string.IsNullOrEmpty(text)) continue;
            var canonical = HomeCraftCatalog.CanonicalName(text);
            if (canonical == "孵化桩" || HomeCraftCatalog.FindBuilding(canonical) is not null)
                return canonical;
            if (last.Length == 0 && BuildingNumberReader.IsPlausibleBuildingName(canonical))
                last = canonical;
        }
        return HomeCraftCatalog.CanonicalName(last);
    }

    private async Task<ObservedUi> RefreshBuildingsBeforeDragAsync(string step, CancellationToken token)
    {
        try
        {
            var fresh = await navigator.ObserveFreshAsync($"{step}前取新鲜观察", token);
            if (fresh.Ui.Page == DailyPage.Buildings) return fresh;
        }
        catch (UiStepException refreshError)
        {
            context.Log($"{step}前取新鲜观察未完成：{refreshError.Message}；改用确认建筑列表后再拖");
        }
        return await navigator.WaitAsync($"{step}前确认生产建筑列表已显示", token, null, DailyPage.Buildings);
    }

    private async Task<ObservedUi?> TryWaitForQualifiedObservationAsync(string step, ObservedUi previous, CancellationToken token)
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
            if (IsQualifiedObservationAge(fresh.Frame) && fresh.Ui.Page == DailyPage.Buildings)
            {
                context.Log($"{step}：已取到年龄在 0–1.000 秒以内的观察，立刻再拖最后一次");
                return fresh;
            }
        }
    }

    private void SaveOpenShot(ObservedUi page, int number, string name, string description)
    {
        if (string.IsNullOrWhiteSpace(diagnosticDirectory))
        {
            context.Log($"{description}：未配置日志目录，未保存诊断截图");
            return;
        }
        var path = DiagnosticScreenshotStore.TrySave(diagnosticDirectory, page.Frame, "craft", $"NO-{number}-{name}", "open-click", out var error);
        context.Log(path is null ? $"{description}：诊断截图保存失败：{error}" : $"{description}：诊断截图 {path}");
    }

    internal static bool IsQualifiedObservationAge(FrameSnapshot frame)
    {
        var age = Stopwatch.GetElapsedTime(0) - frame.SystemTimestamp;
        return age >= TimeSpan.Zero && age <= TimeSpan.FromSeconds(1);
    }

    internal static bool ClientGeometryChanged(FrameSnapshot before, FrameSnapshot after)
        => after.ClientLeft != before.ClientLeft || after.ClientTop != before.ClientTop
            || after.ContentWidth != before.ContentWidth || after.ContentHeight != before.ContentHeight;

    internal static string DescribeClientGeometryChange(FrameSnapshot before, FrameSnapshot after)
        => "输入前观察帧或游戏前台已失效，请重新开始。"
            + $"；窗口客户区几何已变化（旧 X={before.ClientLeft} Y={before.ClientTop} 宽={before.ContentWidth} 高={before.ContentHeight}"
            + $"；新 X={after.ClientLeft} Y={after.ClientTop} 宽={after.ContentWidth} 高={after.ContentHeight}）";

    internal static bool IsAgeOnlyObservationFailure(Exception error)
    {
        var text = error.Message ?? "";
        if (error.InnerException is { Message: { Length: > 0 } inner }
            && !text.Contains(inner, StringComparison.Ordinal))
            text += "；" + inner;
        return text.Contains("观察帧年龄不在 0–1 秒", StringComparison.Ordinal)
            && !text.Contains("窗口客户区几何已变化", StringComparison.Ordinal);
    }
}
