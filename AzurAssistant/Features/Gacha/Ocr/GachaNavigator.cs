using AzurAssistant.Contracts;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.Gacha;

public sealed class GachaNavigatorOptions
{
    /// <summary>点击「观测详情」/ 发送 ESC 后的最短等待。</summary>
    public TimeSpan StepDelay { get; set; } = TimeSpan.FromMilliseconds(700);
    /// <summary>按 F3 后的最短等待（之后还会轮询等待观测界面出现）。</summary>
    public TimeSpan KeyDelay { get; set; } = TimeSpan.FromMilliseconds(400);
    /// <summary>点击「观测详情」/ 按 F3 后，轮询等待目标界面出现的上限（游戏转场/加载可能超过 1 秒）。</summary>
    public TimeSpan ScreenWait { get; set; } = TimeSpan.FromSeconds(8);
    /// <summary>点击「历史记录」后，轮询等待历史记录面板出现的上限。</summary>
    public TimeSpan PanelWait { get; set; } = TimeSpan.FromSeconds(8);
    /// <summary>轮询间隔。</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromMilliseconds(400);
    public int MaxSteps { get; set; } = 12;
    /// <summary>「Esc + F3」最多尝试次数：识别失败时不能反复关闭/重新打开观测界面。</summary>
    public int MaxKeyAttempts { get; set; } = 3;
    /// <summary>底部「观测详情」按钮兜底坐标（参考帧比例，1920×1080 实测文本中心约 0.129×0.936）。</summary>
    public double DetailFallbackX { get; set; } = 0.11;
    public double DetailFallbackY { get; set; } = 0.93;
    /// <summary>观测详情页「历史记录」页签兜底坐标（参考帧比例）。</summary>
    public double HistoryFallbackX { get; set; } = 0.57;
    public double HistoryFallbackY { get; set; } = 0.29;
    /// <summary>只走到观测详情的「查看详情（概率说明）」页就返回，不点「历史记录」（切卡池读 UP 用）。</summary>
    public bool StopAtDetail { get; set; }
    /// <summary>新卡池提取完成后是否切到灵子卡池再读一次（自动化测试可关闭）。</summary>
    public bool ScanSecondBanner { get; set; } = true;
}

public sealed record GachaNavigationResult(
    bool Reached, FrameSnapshot? Frame, PixelRegion? Panel, string Screen, string Trail, string Detail, GachaBannerReading? Banner);

/// <summary>
/// 从游戏任意界面自动导航到「观测 → 观测详情 → 历史记录」：
/// 识别当前画面（历史记录面板 / 观测详情页 / 观测主界面 / 其他界面）→
/// 观测主界面点「观测详情」（顺带读取当前卡池名）→ 出现页签后点「历史记录」→ 等到历史面板出现；
/// 其他界面先按 ESC 关闭弹窗/菜单，再按 F3 打开观测（路径与社区工具 lsxy-gacha-export-tool 实机验证的一致）。
/// 每次动作后轮询等待目标界面出现（转场/加载可能超过 1 秒）；「Esc + F3」有次数上限，不会反复开关观测界面。
/// </summary>
public sealed class GachaNavigator
{
    private enum ScreenKind { Unknown, History, HistoryTab, GachaHome, DetailPage, GachaHomeFallback }

    private sealed record Probe(
        ScreenKind Kind,
        PixelRegion? Panel = null,
        GachaOcrItem? Tab = null,
        GachaOcrItem? Detail = null,
        GachaBannerReading? Banner = null);

    private readonly IGachaGameSession _session;
    private readonly IGachaOcrEngine _ocr;
    private readonly GachaNavigatorOptions _options;
    private readonly Action<string>? _log;
    private readonly Func<FrameSnapshot, CancellationToken, Task<bool>>? _onProbabilityPage;
    private bool _loggedPanelMismatch;
    private bool _probabilityCaptured;

    /// <param name="onProbabilityPage">
    /// 弹窗停在「概率说明」页签（观测详情页）时的回调：用于读取「概率提升对象」UP 名单与卡片图。
    /// 返回 true 表示已读取到（含「已有数据跳过」）；false 表示当前帧读不到（可能还在转场），下一步继续尝试。
    /// </param>
    public GachaNavigator(IGachaGameSession session, IGachaOcrEngine ocr, GachaNavigatorOptions? options = null,
        Action<string>? log = null, Func<FrameSnapshot, CancellationToken, Task<bool>>? onProbabilityPage = null)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _ocr = ocr ?? throw new ArgumentNullException(nameof(ocr));
        _options = options ?? new GachaNavigatorOptions();
        _log = log;
        _onProbabilityPage = onProbabilityPage;
    }

    /// <summary>模态弹窗的页签/标题区（「概率说明」「历史记录」等）。</summary>
    public static PixelRegion ModalRegion(FrameSnapshot frame) =>
        new((int)(frame.Width * 0.33), (int)(frame.Height * 0.10), (int)(frame.Width * 0.55), (int)(frame.Height * 0.35));

    /// <summary>左下角操作区（「观测详情」按钮、UID、兑换入口等）。</summary>
    public static PixelRegion FooterRegion(FrameSnapshot frame) =>
        new(0, (int)(frame.Height * 0.82), (int)(frame.Width * 0.42), frame.Height - (int)(frame.Height * 0.82));

    public async Task<GachaNavigationResult> NavigateAsync(IProgress<string>? progress, CancellationToken token, FrameSnapshot? initialFrame = null)
    {
        var trail = new List<string>();
        GachaBannerReading? banner = null;
        var bannerLogged = false;
        var screen = "unknown";
        var keyAttempts = 0;
        var detailAttempts = 0;
        var historyAttempts = 0;
        var frame = initialFrame ?? await CaptureAsync(token).ConfigureAwait(false);

        for (var step = 0; step < Math.Max(1, _options.MaxSteps); step++)
        {
            token.ThrowIfCancellationRequested();
            var probe = await ProbeAsync(frame, token).ConfigureAwait(false);
            screen = probe.Kind switch
            {
                ScreenKind.History => "history",
                ScreenKind.HistoryTab => "detail",
                ScreenKind.GachaHome or ScreenKind.GachaHomeFallback => "gacha",
                ScreenKind.DetailPage => "detail",
                _ => "unknown",
            };

            // 0) 已在历史记录面板 → 完成。
            if (probe.Kind == ScreenKind.History)
                return Reached(frame, probe.Panel!.Value, "history", trail, banner);

            // 1) 观测详情模态页：出现「历史记录」页签 → 点击进入历史记录。
            if (probe.Kind == ScreenKind.HistoryTab)
            {
                // 弹窗当前停在「概率说明」（查看详情）页签：先读「概率提升对象」（新卡池自动同步 UP 名单与卡片图），再切历史记录。
                await CaptureProbabilityAsync(frame, token).ConfigureAwait(false);
                if (_options.StopAtDetail)
                    return new GachaNavigationResult(true, frame, null, "detail",
                        string.Join(" → ", trail.Append("查看详情")), "", banner);
                var tab = probe.Tab!.Value;
                var point = ToPoint(tab.Box.Cx, tab.Box.Cy, frame);
                trail.Add("历史记录");
                progress?.Report("自动导航：打开「历史记录」…");
                _log?.Invoke($"[抽卡 OCR] 自动导航：点击「历史记录」({point.X},{point.Y})");
                await ClickAsync(frame, point, token).ConfigureAwait(false);
                var waited = await WaitUntilAsync(token, p => p.Kind == ScreenKind.History, _options.PanelWait).ConfigureAwait(false);
                if (waited.Probe.Kind == ScreenKind.History)
                    return Reached(waited.Frame, waited.Probe.Panel!.Value, "history", trail, banner);
                frame = waited.Frame;
                if (++historyAttempts >= 3)
                    return Failure(frame, screen, trail, banner, "多次点击「历史记录」页签后仍未出现历史记录面板");
                continue;
            }

            // 2) 观测主界面：左下角有「观测详情」按钮 → 先读当前卡池名/图标，再点开概率说明（观测详情页）。
            if (probe.Kind == ScreenKind.GachaHome)
            {
                if (!bannerLogged)
                {
                    banner ??= await GachaBannerReader.ReadAsync(frame, _ocr, token).ConfigureAwait(false);
                    if (banner is not null)
                    {
                        trail.Add($"卡池={banner.Name}/{banner.Category}");
                        bannerLogged = true;
                    }
                }
                if (++detailAttempts > 3)
                    return Failure(frame, screen, trail, banner, "多次点击「观测详情」后仍未打开详情页");
                progress?.Report("自动导航：打开「观测详情」…");
                var button = probe.Detail!.Value;
                var point = ToPoint(button.Box.Cx, button.Box.Cy, frame);
                trail.Add("观测详情");
                _log?.Invoke($"[抽卡 OCR] 自动导航：点击「观测详情」({point.X},{point.Y})");
                await ClickAsync(frame, point, token).ConfigureAwait(false);
                // 轮询等待画面离开观测主界面（转场中不要立刻判定失败，更不要按 ESC 把刚打开的界面关掉）
                var waited = await WaitUntilAsync(token, p => p.Kind is not ScreenKind.GachaHome, _options.ScreenWait).ConfigureAwait(false);
                frame = waited.Frame;
                continue;
            }

            // 3) 观测详情页没有直接读到「历史记录」页签，但读到了「概率说明」→ 点历史记录页签兜底位置。
            if (probe.Kind == ScreenKind.DetailPage)
            {
                await CaptureProbabilityAsync(frame, token).ConfigureAwait(false);
                if (_options.StopAtDetail)
                    return new GachaNavigationResult(true, frame, null, "detail",
                        string.Join(" → ", trail.Append("查看详情")), "", banner);
                if (++historyAttempts >= 3)
                    return Failure(frame, screen, trail, banner, "概率说明页上未能打开「历史记录」页签");
                progress?.Report("自动导航：切到「历史记录」页签…");
                trail.Add("概率说明页→历史记录");
                var point = FallbackPoint(frame, _options.HistoryFallbackX, _options.HistoryFallbackY);
                _log?.Invoke($"[抽卡 OCR] 自动导航：点击兜底历史记录位置 ({point.X},{point.Y})");
                await ClickAsync(frame, point, token).ConfigureAwait(false);
                var waited = await WaitUntilAsync(token, p => p.Kind == ScreenKind.History, _options.PanelWait).ConfigureAwait(false);
                if (waited.Probe.Kind == ScreenKind.History)
                    return Reached(waited.Frame, waited.Probe.Panel!.Value, "history", trail, banner);
                frame = waited.Frame;
                continue;
            }

            // 4) 画面还有其他 UI 文本但没有读到「观测详情」：试右侧卡池信息栏（类别徽标「羁点观测」等），
            //    读到说明正在观测主界面，只是按钮 OCR 失败 → 用兜底坐标点「观测详情」。
            if (probe.Kind == ScreenKind.GachaHomeFallback)
            {
                banner ??= probe.Banner;
                if (banner is not null && !bannerLogged)
                {
                    trail.Add($"卡池={banner.Name}/{banner.Category}");
                    bannerLogged = true;
                }
                if (++detailAttempts > 3)
                    return Failure(frame, screen, trail, banner, "多次按兜底坐标点击「观测详情」后仍未打开详情页");
                progress?.Report("自动导航：打开「观测详情」…");
                var point = FallbackPoint(frame, _options.DetailFallbackX, _options.DetailFallbackY);
                trail.Add("观测详情(兜底)");
                _log?.Invoke($"[抽卡 OCR] 自动导航：按右侧卡池徽标「{banner?.Category}」判定在观测界面，点击兜底观测详情 ({point.X},{point.Y})");
                await ClickAsync(frame, point, token).ConfigureAwait(false);
                var waited = await WaitUntilAsync(token, p => p.Kind is not (ScreenKind.GachaHomeFallback or ScreenKind.GachaHome), _options.ScreenWait).ConfigureAwait(false);
                frame = waited.Frame;
                continue;
            }

            // 5) 其他任意界面（大世界 / 菜单 / 弹窗 / 转场画面）：先重抓一帧确认不是过渡帧，
            //    确认仍无法识别才按 ESC 关闭当前层 + F3 打开观测；最多尝试 MaxKeyAttempts 次。
            var confirmFrame = await CaptureAsync(token).ConfigureAwait(false);
            var confirm = await ProbeAsync(confirmFrame, token).ConfigureAwait(false);
            if (confirm.Kind != ScreenKind.Unknown)
            {
                frame = confirmFrame;
                continue;
            }
            if (keyAttempts >= Math.Max(1, _options.MaxKeyAttempts))
                return Failure(confirmFrame, screen, trail, banner, $"已尝试 {keyAttempts} 次「Esc + F3」仍未识别到观测界面");
            keyAttempts++;
            progress?.Report(keyAttempts == 1 ? "自动导航：切到游戏主界面并打开观测…" : $"自动导航：重试打开观测界面（第 {keyAttempts} 次）…");
            trail.Add("Esc+F3");
            _log?.Invoke($"[抽卡 OCR] 自动导航：未识别当前界面，发送 Esc + F3（第 {keyAttempts} 次）");
            await PressKeyAsync(GameKey.Escape, token).ConfigureAwait(false);
            await DelayAsync(_options.StepDelay, token).ConfigureAwait(false);
            await PressKeyAsync(GameKey.Gacha, token).ConfigureAwait(false);
            await DelayAsync(_options.KeyDelay, token).ConfigureAwait(false);
            // 轮询等待观测界面出现（转场/加载可能超过 1 秒）；等到后不会再重复按 Esc+F3。
            var landed = await WaitUntilAsync(token, p => p.Kind != ScreenKind.Unknown, _options.ScreenWait).ConfigureAwait(false);
            frame = landed.Frame;
        }
        return Failure(frame, screen, trail, banner, $"尝试 {_options.MaxSteps} 步后仍未打开历史记录");
    }

    /// <summary>
    /// 从任意界面回到观测主界面（复用本类同款画面识别与输入流程，不另写一套）：
    /// 已在观测主界面直接返回；观测详情弹窗（概率说明 / 历史记录）按 ESC 关闭 → 回到观测主界面；
    /// 大世界 / 菜单 / 转场等其他界面按原生 ESC + F3 打开观测（按键次数上限 MaxKeyAttempts，不会反复开关）。
    /// </summary>
    public async Task<(FrameSnapshot Frame, bool Reached)> GoHomeAsync(IProgress<string>? progress, CancellationToken token, FrameSnapshot? initialFrame = null)
    {
        var frame = initialFrame ?? await CaptureAsync(token).ConfigureAwait(false);
        var keyAttempts = 0;
        for (var step = 0; step < Math.Max(1, _options.MaxSteps); step++)
        {
            token.ThrowIfCancellationRequested();
            var probe = await ProbeAsync(frame, token).ConfigureAwait(false);
            if (probe.Kind is ScreenKind.GachaHome or ScreenKind.GachaHomeFallback)
                return (frame, true);
            if (probe.Kind is ScreenKind.History or ScreenKind.HistoryTab or ScreenKind.DetailPage)
            {
                // 观测详情弹窗（概率说明 / 历史记录）打开时：ESC 关闭弹窗回到观测主界面。
                _log?.Invoke("[抽卡 OCR] 自动导航：按 Esc 关闭观测详情弹窗，回到观测主界面");
                await PressKeyAsync(GameKey.Escape, token).ConfigureAwait(false);
                await DelayAsync(_options.StepDelay, token).ConfigureAwait(false);
                var waited = await WaitUntilAsync(token,
                    p => p.Kind is ScreenKind.GachaHome or ScreenKind.GachaHomeFallback, _options.ScreenWait).ConfigureAwait(false);
                frame = waited.Frame;
                continue;
            }
            // 其他界面（大世界 / 菜单 / 弹窗 / 转场）：与 NavigateAsync 同款原生路径 ESC + F3 打开观测。
            if (keyAttempts >= Math.Max(1, _options.MaxKeyAttempts))
                return (frame, false);
            keyAttempts++;
            progress?.Report(keyAttempts == 1 ? "自动导航：切到游戏主界面并打开观测…" : $"自动导航：重试打开观测界面（第 {keyAttempts} 次）…");
            _log?.Invoke($"[抽卡 OCR] 自动导航：未识别当前界面，发送 Esc + F3（第 {keyAttempts} 次）");
            await PressKeyAsync(GameKey.Escape, token).ConfigureAwait(false);
            await DelayAsync(_options.StepDelay, token).ConfigureAwait(false);
            await PressKeyAsync(GameKey.Gacha, token).ConfigureAwait(false);
            await DelayAsync(_options.KeyDelay, token).ConfigureAwait(false);
            var landed = await WaitUntilAsync(token, p => p.Kind != ScreenKind.Unknown, _options.ScreenWait).ConfigureAwait(false);
            frame = landed.Frame;
        }
        return (frame, false);
    }

    private async Task<Probe> ProbeAsync(FrameSnapshot frame, CancellationToken token)
    {
        if (GachaPanelLayout.FindPanel(frame) is { } panel)
        {
            // 同一个「观测详情」弹窗的「概率说明」页签也有亮色大面板：必须验证内容是历史记录表格，
            // 否则继续找「历史记录」页签点击，绝不能把概率说明文字当成抽卡记录去解析。
            if (await GachaPageParser.LooksLikeHistoryAsync(frame, panel, _ocr, token).ConfigureAwait(false))
                return new Probe(ScreenKind.History, Panel: panel);
            if (!_loggedPanelMismatch)
            {
                _loggedPanelMismatch = true;
                _log?.Invoke("[抽卡 OCR] 自动导航：检测到弹窗面板但内容不是历史记录表格（可能是「概率说明」页签），继续切到「历史记录」");
            }
            var panelModal = await ReadAsync(frame, ModalRegion(frame), token).ConfigureAwait(false);
            var panelTab = FindKeyword(panelModal, "历史记录", vocabulary: _ocr.Vocabulary);
            if (panelTab is not null)
                return new Probe(ScreenKind.HistoryTab, Tab: panelTab);
            // 万一观测主界面也被 FindPanel 命中：底栏有「观测详情」按钮 → 仍按观测主界面处理。
            var panelFooter = await ReadAsync(frame, FooterRegion(frame), token).ConfigureAwait(false);
            var panelDetail = FindKeyword(panelFooter, "观测详情", vocabulary: _ocr.Vocabulary);
            if (panelDetail is not null)
                return new Probe(ScreenKind.GachaHome, Detail: panelDetail);
            return new Probe(ScreenKind.DetailPage);
        }

        // 1) 观测详情模态页：出现「历史记录」页签 → 点击进入历史记录。
        var modal = await ReadAsync(frame, ModalRegion(frame), token).ConfigureAwait(false);
        var historyTab = FindKeyword(modal, "历史记录", vocabulary: _ocr.Vocabulary);
        if (historyTab is not null)
            return new Probe(ScreenKind.HistoryTab, Tab: historyTab);

        // 2) 观测主界面：左下角有「观测详情」按钮。
        var footer = await ReadAsync(frame, FooterRegion(frame), token).ConfigureAwait(false);
        var detailButton = FindKeyword(footer, "观测详情", vocabulary: _ocr.Vocabulary);
        if (detailButton is not null)
            return new Probe(ScreenKind.GachaHome, Detail: detailButton);

        // 3) 观测详情页没有直接读到「历史记录」页签，但读到了「概率说明」。
        if (FindKeyword(modal, "概率说明", vocabulary: _ocr.Vocabulary) is not null)
            return new Probe(ScreenKind.DetailPage);

        // 4) 画面还有其他 UI 文本但没有读到「观测详情」：试右侧卡池信息栏（类别徽标「羁点观测」等）。
        if (modal.Count > 0 || footer.Count > 0)
        {
            var reading = await GachaBannerReader.ReadAsync(frame, _ocr, token).ConfigureAwait(false);
            if (reading is not null && reading.Category.Length > 0)
                return new Probe(ScreenKind.GachaHomeFallback, Banner: reading);
        }
        return new Probe(ScreenKind.Unknown);
    }

    /// <summary>反复截帧+探测，直到满足条件或超时；返回最后一次的帧与探测结果。</summary>
    private async Task<(FrameSnapshot Frame, Probe Probe)> WaitUntilAsync(CancellationToken token, Func<Probe, bool> stop, TimeSpan maxWait)
    {
        var deadline = DateTime.UtcNow + maxWait;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var frame = await CaptureAsync(token).ConfigureAwait(false);
            var probe = await ProbeAsync(frame, token).ConfigureAwait(false);
            if (stop(probe) || DateTime.UtcNow >= deadline) return (frame, probe);
            if (_options.PollInterval > TimeSpan.Zero)
                await Task.Delay(_options.PollInterval, token).ConfigureAwait(false);
        }
    }

    /// <summary>弹窗停在「概率说明」页时回调读取 UP 名单与卡片图；读不到 / 出错则下一步继续尝试。</summary>
    private async Task CaptureProbabilityAsync(FrameSnapshot frame, CancellationToken token)
    {
        if (_probabilityCaptured || _onProbabilityPage is null) return;
        try
        {
            if (await _onProbabilityPage(frame, token).ConfigureAwait(false)) _probabilityCaptured = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 失败不能标记「已处理」：否则本次采集会跳过新池提取直接去历史记录。
            // 导航器有 MaxSteps 上限，下一步在概率说明页会重新尝试（比如帧过期后重抓帧就能成功）。
            _log?.Invoke($"[抽卡 OCR] 概率说明：读取 UP 数据失败（{ex.Message}），下一步重试");
        }
    }

    private GachaNavigationResult Reached(FrameSnapshot frame, PixelRegion panel, string screen, List<string> trail, GachaBannerReading? banner) =>
        new(true, frame, panel, screen, string.Join(" → ", trail.Append("历史记录页")), "", banner);

    private static GachaNavigationResult Failure(FrameSnapshot frame, string screen, List<string> trail, GachaBannerReading? banner, string detail) =>
        new(false, frame, null, screen, string.Join(" → ", trail), detail, banner);

    private async Task<IReadOnlyList<GachaOcrItem>> ReadAsync(FrameSnapshot frame, PixelRegion region, CancellationToken token)
    {
        try
        {
            return await _ocr.ReadAsync(frame, region, 2, OcrPreprocessing.Original, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log?.Invoke($"[抽卡 OCR] 自动导航：区域 OCR 失败（{ex.Message}），按未识别继续");
            return [];
        }
    }

    /// <summary>按概念别名查找关键词；外文仅忽略大小写精确包含，中文沿用前缀与相似度容错。</summary>
    public static GachaOcrItem? FindKeyword(IReadOnlyList<GachaOcrItem>? items, string keyword, double threshold = 0.65,
        GachaOcrVocabulary? vocabulary = null)
    {
        if (items is null || items.Count == 0) return null;
        vocabulary ??= GachaOcrVocabulary.Default;
        var concept = keyword switch
        {
            "历史记录" => "history",
            "观测详情" => "observationDetails",
            "概率说明" => "probability",
            _ => keyword,
        };
        var aliases = vocabulary.Aliases(concept);
        if (aliases.Count == 0) aliases = [keyword];
        GachaOcrItem? best = null;
        var bestScore = 0.0;
        foreach (var item in items)
        {
            var text = GachaOcrText.Normalize(item.Text);
            if (text.Length == 0) continue;
            foreach (var alias in aliases)
            {
                var target = GachaOcrText.Normalize(alias);
                if (target.Length == 0) continue;
                double score;
                if (text.Contains(target, StringComparison.OrdinalIgnoreCase)) score = 1.0;
                else
                {
                    // 全汉字日文别名也只精确匹配；只有既有中文关键词保留点击容错。
                    var chinese = target is "历史记录" or "观测详情" or "概率说明"
                        || (concept == keyword && target == keyword && !GachaOcrVocabulary.HasForeignScript(target)
                            && aliases.Count == 1);
                    if (!chinese || vocabulary.Language is "ja" or "en" || GachaOcrVocabulary.HasForeignScript(text)) continue;
                    if (text.Length >= 2 && target.StartsWith(text, StringComparison.Ordinal))
                        score = 0.7 + 0.2 * text.Length / target.Length;
                    else score = GachaOcrText.Similarity(text, target);
                }
                if (score >= threshold && score > bestScore)
                {
                    best = item;
                    bestScore = score;
                }
            }
        }
        return best;
    }

    private static ClientPoint ToPoint(double x, double y, FrameSnapshot frame) => new(
        Math.Clamp((int)Math.Round(x), 0, Math.Max(0, frame.Width - 1)),
        Math.Clamp((int)Math.Round(y), 0, Math.Max(0, frame.Height - 1)));

    private static ClientPoint FallbackPoint(FrameSnapshot frame, double xRatio, double yRatio) => new(
        Math.Clamp((int)Math.Round(frame.Width * xRatio), 0, Math.Max(0, frame.Width - 1)),
        Math.Clamp((int)Math.Round(frame.Height * yRatio), 0, Math.Max(0, frame.Height - 1)));

    private Task<FrameSnapshot> CaptureAsync(CancellationToken token) => _session.CaptureAsync(token);

    private Task DelayAsync(TimeSpan delay, CancellationToken token) =>
        delay > TimeSpan.Zero ? Task.Delay(delay, token) : Task.CompletedTask;

    private async Task ClickAsync(FrameSnapshot frame, ClientPoint point, CancellationToken token)
    {
        await _session.ActivateAsync(token).ConfigureAwait(false);
        var fresh = await CaptureAsync(token).ConfigureAwait(false);
        try
        {
            await _session.ClickAsync(fresh, point, token).ConfigureAwait(false);
        }
        catch (InputUnavailableException) when (!token.IsCancellationRequested)
        {
            // 点击前窗口被遮挡 / 失去焦点：重新切前台、取新帧后再试一次（与 GachaWalker 点击策略一致）。
            await _session.ActivateAsync(token).ConfigureAwait(false);
            fresh = await CaptureAsync(token).ConfigureAwait(false);
            await _session.ClickAsync(fresh, point, token).ConfigureAwait(false);
        }
    }

    private async Task PressKeyAsync(GameKey key, CancellationToken token)
    {
        await _session.ActivateAsync(token).ConfigureAwait(false);
        var fresh = await CaptureAsync(token).ConfigureAwait(false);
        try
        {
            await _session.PressKeyAsync(fresh, key, token).ConfigureAwait(false);
        }
        catch (InputUnavailableException) when (!token.IsCancellationRequested)
        {
            await _session.ActivateAsync(token).ConfigureAwait(false);
            fresh = await CaptureAsync(token).ConfigureAwait(false);
            await _session.PressKeyAsync(fresh, key, token).ConfigureAwait(false);
        }
    }
}
