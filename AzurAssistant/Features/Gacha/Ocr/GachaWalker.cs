using AzurAssistant.Contracts;
using AzurAssistant.Platform;
using AzurAssistant.Runtime;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.Gacha;

/// <summary>OCR 采集时的游戏会话：截帧、切前台、模拟点击与按键（测试可替换为假实现）。</summary>
public interface IGachaGameSession : IDisposable
{
    bool IsForeground { get; }
    Task<FrameSnapshot> CaptureAsync(CancellationToken token);
    Task ActivateAsync(CancellationToken token);
    Task ClickAsync(FrameSnapshot frame, ClientPoint point, CancellationToken token);
    /// <summary>向游戏窗口发送一次按键（如 Escape 返回 / F3 打开观测），用于自动导航到观测记录。</summary>
    Task PressKeyAsync(FrameSnapshot frame, GameKey key, CancellationToken token);
    /// <summary>把光标移动到窗口内指定点（不点击）。假会话可忽略。</summary>
    Task MovePointerAsync(FrameSnapshot frame, ClientPoint point, CancellationToken token) => Task.CompletedTask;
    /// <summary>在弹窗内按住左键从 from 拖到 to（查看详情页翻页手势，图志翻页同款）。假会话可忽略。</summary>
    Task DragAsync(FrameSnapshot frame, ClientPoint from, ClientPoint to, CancellationToken token) => Task.CompletedTask;
}

/// <summary>Shares the task runner's capture feed and exclusive input lease.</summary>
public sealed class GachaGameSession(TaskContext context) : IGachaGameSession
{
    private FrameSnapshot? _lastFrame;

    public bool IsForeground => _lastFrame is { } frame
        && NativeMethods.GetForegroundWindow() == frame.WindowHandle;

    public async Task<FrameSnapshot> CaptureAsync(CancellationToken token)
    {
        _lastFrame = await context.Frames.ReadAfterAsync(_lastFrame?.SystemTimestamp ?? TimeSpan.MinValue, token)
            .ConfigureAwait(false);
        return _lastFrame;
    }

    public Task ActivateAsync(CancellationToken token) => context.Input.PrepareForObservationAsync(token);
    public Task ClickAsync(FrameSnapshot frame, ClientPoint point, CancellationToken token) =>
        context.Input.ClickAsync(frame, point, token);
    public Task PressKeyAsync(FrameSnapshot frame, GameKey key, CancellationToken token) =>
        context.Input.PressKeyAsync(frame, key, token);
    public Task MovePointerAsync(FrameSnapshot frame, ClientPoint point, CancellationToken token) =>
        context.Input.MovePointerAsync(frame, point, token);
    public Task DragAsync(FrameSnapshot frame, ClientPoint from, ClientPoint to, CancellationToken token) =>
        context.Input.DragAsync(frame, from, to, token);

    // TaskRunner owns release and capture lifetime.
    public void Dispose() { }
}

public sealed class GachaWalkerOptions
{
    public TimeSpan PageDelay { get; set; } = TimeSpan.FromSeconds(1.1);
    public TimeSpan SwitchDelay { get; set; } = TimeSpan.FromSeconds(1.3);
    public TimeSpan PanelTimeout { get; set; } = TimeSpan.FromSeconds(2.0);
    public int MaxPages { get; set; } = 500;
    public double ArrowMinScore { get; set; } = 150;
    public double SidebarX { get; set; } = 0.090;
    public double SidebarY0 { get; set; } = 0.256;
    public double SidebarDy { get; set; } = 0.099;
    public double NextX { get; set; } = 0.930;
    public double NextY { get; set; } = 0.841;
    public double ArrowHalf { get; set; } = 0.028;
}

public sealed class GachaPoolScan
{
    public string Category { get; init; } = "";
    public List<GachaRecord> Rows { get; set; } = [];
    public bool FullScan { get; set; }
    public string Reason { get; set; } = "";
    public int? RejectedPage { get; set; }
}

/// <summary>
/// 观测历史自动翻页采集（移植自 AP-Url walker.py）：
/// 用左侧菜单 OCR 定位分类 → 点击分类 → 逐页识别 → 第 1 页起向后翻页 → 页码到末页/箭头置灰/页码不连续/页面未变化时停止。
/// 不把过渡帧、重复帧、漏检行当成真实记录；识别失败的页保留位置，不把后续行前移。
/// </summary>
public sealed class GachaWalker
{
    private readonly GachaMappings _mappings;
    private readonly IGachaOcrEngine _ocr;
    private readonly IGachaGameSession _session;
    private readonly GachaWalkerOptions _options;
    private readonly Action<string>? _log;

    public GachaWalker(GachaMappings mappings, IGachaOcrEngine ocr, IGachaGameSession session,
        GachaWalkerOptions? options = null, Action<string>? log = null)
    {
        _mappings = mappings;
        _ocr = ocr;
        _session = session;
        _options = options ?? new GachaWalkerOptions();
        _log = log;
    }

    public async Task<Dictionary<string, GachaPoolScan>> ScanAllAsync(FrameSnapshot initialFrame, PixelRegion initialPanel,
        IReadOnlyList<string>? pools, IProgress<string>? progress, CancellationToken token,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? oldFingerprintsByPool = null)
    {
        pools ??= GachaCategories.All;
        if (!await GachaPageParser.LooksLikeHistoryAsync(initialFrame, initialPanel, _ocr, token).ConfigureAwait(false))
            throw new InvalidOperationException("未确认历史记录表格，已停止五池定位。");
        var catPositions = await LocateCategoriesAsync(initialFrame, initialPanel, token).ConfigureAwait(false);
        var results = new Dictionary<string, GachaPoolScan>(StringComparer.Ordinal);
        foreach (var category in pools)
        {
            token.ThrowIfCancellationRequested();
            progress?.Report($"扫描「{category}」…");
            IReadOnlyList<string>? oldFingerprints = null;
            oldFingerprintsByPool?.TryGetValue(category, out oldFingerprints);
            results[category] = await ScanPoolAsync(category, initialFrame, initialPanel, catPositions, progress, token, oldFingerprints)
                .ConfigureAwait(false);
        }
        return results;
    }

    /// <summary>OCR 左侧分类菜单：分类名 → 面板内 y 比例；识别不到返回空表（用默认间距兜底）。</summary>
    public async Task<Dictionary<string, double>> LocateCategoriesAsync(FrameSnapshot frame, PixelRegion panel,
        CancellationToken token)
    {
        var positions = new Dictionary<string, double>(StringComparer.Ordinal);
        var width = Math.Min(frame.Width - panel.X, (int)(panel.Width * 0.22));
        if (width <= 0) return positions;
        try
        {
            var items = await _ocr.ReadAsync(frame, new PixelRegion(panel.X, panel.Y, width, panel.Height), 1,
                Vision.OcrPreprocessing.Original, token).ConfigureAwait(false);
            foreach (var item in items)
            {
                var text = item.Text.Replace(" ", "").Replace("\u3000", "").Replace("：", "").Replace(":", "");
                if (text.Length == 0) continue;
                if (_ocr.Vocabulary.Category(text) is { } mapped)
                {
                    positions.TryAdd(mapped, (item.Cy - panel.Y) / panel.Height);
                    continue;
                }
                if (_ocr.Vocabulary.PreserveNames([text])) continue;
                foreach (var category in GachaCategories.All)
                {
                    if (!text.Contains(category, StringComparison.Ordinal)
                        && !(text.Length >= 2 && category.Contains(text, StringComparison.Ordinal))) continue;
                    var y = (item.Cy - panel.Y) / panel.Height;
                    positions.TryAdd(category, y);
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log?.Invoke($"左侧分类识别失败：{ex.Message}");
        }
        return positions;
    }

    public async Task<GachaPoolScan> ScanPoolAsync(string category, FrameSnapshot frame, PixelRegion panel,
        IReadOnlyDictionary<string, double> categoryPositions, IProgress<string>? progress, CancellationToken token,
        IReadOnlyList<string>? oldFingerprints = null)
    {
        var outcome = new GachaPoolScan { Category = category };
        var index = GachaCategories.All.ToList().IndexOf(category);
        if (index < 0) index = 0;
        var yRel = categoryPositions.TryGetValue(category, out var located)
            ? located
            : _options.SidebarY0 + index * _options.SidebarDy;

        var switched = await ClickRelativeAsync(panel, _options.SidebarX, yRel, _options.SwitchDelay, token).ConfigureAwait(false);
        if (switched.Panel is null)
        {
            outcome.Reason = "panel_not_found";
            return outcome;
        }
        frame = switched.Frame!;
        panel = switched.Panel.Value;

        List<string>? previousFingerprints = null;
        (int Current, int Total)? previousPosition = null;
        var unchangedReads = 0;
        var validationReads = 0;
        var visited = new HashSet<int>();
        int? expectedTotal = null;
        var completeRows = true;
        var hadRejected = false;
        var fullScan = false;
        var reason = "max_pages";

        for (var pageAttempt = 1; pageAttempt <= _options.MaxPages; pageAttempt++)
        {
            token.ThrowIfCancellationRequested();
            var parsed = await GachaPageParser.ParseAsync(frame, panel, _mappings, _ocr, pageAttempt, category, token)
                .ConfigureAwait(false);
            var position = parsed.Position;
            if (parsed.Empty)
            {
                // 该池没有抽卡记录（游戏显示「暂无记录」）：正常结束，不是扫描失败。
                reason = "empty";
                break;
            }
            // 末页只要求 1..5 行（ValidatePage 还会逐行验证时间/星级/顺序）；非末页必须满 5 行且通过视觉行数验证。
            // 末页行数不足 5 时视觉补行检测常因版式/分页控件失败，不能因此把整页有效记录判成 incomplete_scan。
            var validPositions = position is { } p0
                && (p0.Current == p0.Total
                    ? parsed.Rows.Count is >= 1 and <= 5
                    : parsed.Rows.Count == 5 && parsed.RowCountVerified);
            var validationReason = ValidatePage(parsed, validPositions);
            if (validationReason is not null && validationReads < 2)
            {
                validationReads++;
                _log?.Invoke($"{category} 第 {pageAttempt} 页校验：{validationReason}，原地重读 {validationReads}/2");
                await Task.Delay(250, token).ConfigureAwait(false);
                var reread = await CaptureAndFindPanelAsync(token).ConfigureAwait(false);
                if (reread.Panel is null) { reason = "panel_not_found"; break; }
                frame = reread.Frame!;
                panel = reread.Panel.Value;
                pageAttempt--;
                continue;
            }
            if (validationReason is not null)
            {
                // 增量边界页：指纹已与旧档案重叠（翻到了旧记录头部）。行字段校验都已通过，
                // 只是页码/行数位置没验证（incomplete_scan 或页码没读出来）时，仍接受该页并按 overlap 收尾，
                // 不把整池打回 incomplete_scan（线上「扫完仍待校准」的根因之一）。
                if (validationReason == "incomplete_scan" && HasOverlap(outcome.Rows, parsed.Rows, oldFingerprints))
                {
                    for (var i = 0; i < parsed.Rows.Count; i++)
                    {
                        parsed.Rows[i].Page = position?.Current ?? parsed.PageNo;
                        parsed.Rows[i].Row = i + 1;
                        parsed.Rows[i].PositionVerified = validPositions;
                    }
                    outcome.Rows.AddRange(parsed.Rows);
                    reason = "overlap";
                    fullScan = false;
                    break;
                }
                hadRejected = true;
                outcome.RejectedPage = position?.Current ?? 0;
                if (position is null)
                {
                    reason = validationReason;
                    break;
                }
                if (validationReason == "time_order_changed")
                {
                    foreach (var record in parsed.Rows)
                    {
                        record.Time = "";
                        record.Suspect = true;
                    }
                }
            }
            validationReads = 0;

            if (previousPosition is { } before && position == before)
            {
                if (unchangedReads < 2)
                {
                    unchangedReads++;
                    await Task.Delay(Max(_options.PageDelay, TimeSpan.FromMilliseconds(250)), token).ConfigureAwait(false);
                    var reread = await CaptureAndFindPanelAsync(token).ConfigureAwait(false);
                    if (reread.Panel is null) { reason = "panel_not_found"; break; }
                    frame = reread.Frame!;
                    panel = reread.Panel.Value;
                    pageAttempt--;
                    continue;
                }
                reason = "page_not_changed";
                break;
            }
            if (previousPosition is { } previous && position is { } next
                && (next.Total != previous.Total || next.Current != previous.Current + 1))
            {
                reason = "page_gap";
                break;
            }

            var fingerprints = parsed.Rows.Select(row => row.Fingerprint).ToList();
            if (previousFingerprints is not null && position is null && previousPosition is null
                && previousFingerprints.SequenceEqual(fingerprints))
            {
                if (unchangedReads < 2)
                {
                    unchangedReads++;
                    await Task.Delay(Max(_options.PageDelay, TimeSpan.FromMilliseconds(250)), token).ConfigureAwait(false);
                    var reread = await CaptureAndFindPanelAsync(token).ConfigureAwait(false);
                    if (reread.Panel is null) { reason = "panel_not_found"; break; }
                    frame = reread.Frame!;
                    panel = reread.Panel.Value;
                    pageAttempt--;
                    continue;
                }
                reason = "page_not_changed";
                break;
            }

            for (var i = 0; i < parsed.Rows.Count; i++)
            {
                parsed.Rows[i].Page = position?.Current ?? parsed.PageNo;
                parsed.Rows[i].Row = i + 1;
                parsed.Rows[i].PositionVerified = validPositions;
            }
            var lastTime = "";
            for (var i = outcome.Rows.Count - 1; i >= 0; i--)
                if (outcome.Rows[i].Time.Length > 0) { lastTime = outcome.Rows[i].Time; break; }
            if (lastTime.Length > 0)
            {
                foreach (var record in parsed.Rows)
                {
                    if (record.Time.Length > 0 && string.CompareOrdinal(record.Time, lastTime) > 0)
                    {
                        record.Time = "";
                        record.Suspect = true;
                    }
                }
            }
            var overlap = HasOverlap(outcome.Rows, parsed.Rows, oldFingerprints);
            if (overlap && !validPositions)
            {
                reason = "incomplete_scan";
                break;
            }
            outcome.Rows.AddRange(parsed.Rows);
            progress?.Report($"「{category}」第 {position?.Current ?? pageAttempt} 页 · {parsed.Rows.Count} 行");

            if (position is { } currentPosition)
            {
                visited.Add(currentPosition.Current);
                expectedTotal ??= currentPosition.Total;
                completeRows &= validPositions;
            }
            else
            {
                completeRows = false;
            }
            previousFingerprints = fingerprints;
            previousPosition = position;
            unchangedReads = 0;

            // 已翻到档案里已有的记录头部（增量边界）：不再继续翻旧页，直接结束该池本次扫描。
            if (overlap)
            {
                reason = "overlap";
                break;
            }

            var arrowScore = GachaPanelLayout.ArrowScore(frame, panel, _options.NextX, _options.NextY, _options.ArrowHalf);
            _log?.Invoke($"{category} 第 {pageAttempt} 页：页码 {(position is { } shown ? $"{shown.Current}/{shown.Total}" : "未读到")}，行 {parsed.Rows.Count}，箭头亮度 {arrowScore:0}");

            if (position is { } last && last.Current == last.Total)
            {
                var total = last.Total;
                fullScan = completeRows && !hadRejected && expectedTotal == total
                    && visited.Count == total && visited.All(page => page >= 1 && page <= total);
                reason = fullScan ? "last_page" : "incomplete_scan";
                break;
            }
            if (reason == "max_pages" && pageAttempt >= _options.MaxPages) break;

            if (arrowScore < _options.ArrowMinScore)
            {
                if (position is { } stoppedAt)
                {
                    // 页码总页数可能被 OCR 读错（例如把 6 读成 8）；右箭头已置灰说明确实没有下一页。
                    // 只要已连续访问 1..当前页且各页校验通过，就按末页收尾，避免无意义点到置灰箭头。
                    var reached = stoppedAt.Current >= 1 && visited.Count == stoppedAt.Current
                        && visited.All(page => page >= 1 && page <= stoppedAt.Current);
                    fullScan = completeRows && !hadRejected && reached;
                    reason = fullScan ? "last_page" : "incomplete_scan";
                    _log?.Invoke($"{category} 第 {pageAttempt} 页右箭头已置灰（亮度 {arrowScore:0} < {_options.ArrowMinScore:0}），按末页结束：已访问 {visited.Count} 页，完整={fullScan}");
                }
                else
                {
                    fullScan = false;
                    reason = "arrow_disabled";
                }
                break;
            }

            var clicked = await ClickRelativeAsync(panel, _options.NextX, _options.NextY, _options.PageDelay, token)
                .ConfigureAwait(false);
            if (clicked.Panel is null)
            {
                reason = "panel_not_found";
                break;
            }
            frame = clicked.Frame!;
            panel = clicked.Panel.Value;
        }
        outcome.FullScan = fullScan;
        outcome.Reason = reason;
        return outcome;
    }

    /// <summary>Only stop after a known record strictly older than the archive's newest minute.
    /// Same-minute draws can repeat the same item or entire sequence, so they are not a boundary.</summary>
    private static bool HasOverlap(IReadOnlyList<GachaRecord> rows, IReadOnlyList<GachaRecord> page,
        IReadOnlyList<string>? oldFingerprints)
    {
        if (oldFingerprints is null || oldFingerprints.Count == 0) return false;
        var newestTime = oldFingerprints[0].Split('|')[0];
        if (newestTime.Length == 0) return false;
        var known = new HashSet<string>(oldFingerprints, StringComparer.Ordinal);
        return page.Any(record => record.Time.Length > 0
            && string.CompareOrdinal(record.Time, newestTime) < 0
            && known.Contains(record.Fingerprint));
    }

    private static string? ValidatePage(GachaParsedPage parsed, bool validPositions)
    {
        if (parsed.Rows.Count == 0) return "no_rows";
        if (parsed.Rows.Any(record => record.GoldConflict)) return "gold_conflict";
        if (parsed.Rows.Any(record => record.Stars is not (3 or 4 or 5) || record.RarityUnverified)) return "rarity_unverified";
        if (parsed.Rows.Any(record => record.Time.Length == 0)) return "time_unverified";
        for (var i = 1; i < parsed.Rows.Count; i++)
            if (string.CompareOrdinal(parsed.Rows[i - 1].Time, parsed.Rows[i].Time) < 0) return "time_order_changed";
        if (parsed.Position is null || !validPositions) return "incomplete_scan";
        return null;
    }

    private async Task<(FrameSnapshot? Frame, PixelRegion? Panel)> CaptureAndFindPanelAsync(CancellationToken token)
    {
        var frame = await _session.CaptureAsync(token).ConfigureAwait(false);
        var panel = GachaPanelLayout.FindPanel(frame);
        return (frame, panel ?? default);
    }

    private async Task<(FrameSnapshot? Frame, PixelRegion? Panel)> ClickRelativeAsync(PixelRegion panel,
        double xRel, double yRel, TimeSpan delay, CancellationToken token)
    {
        await _session.ActivateAsync(token).ConfigureAwait(false);
        var fresh = await _session.CaptureAsync(token).ConfigureAwait(false);
        var freshPanel = GachaPanelLayout.FindPanel(fresh);
        if (freshPanel is null) return (null, null);
        var point = ToClientPoint(freshPanel.Value, xRel, yRel);
        try
        {
            await _session.ClickAsync(fresh, point, token).ConfigureAwait(false);
        }
        catch (InputUnavailableException) when (!token.IsCancellationRequested)
        {
            // 点击前窗口被遮挡 / 失去焦点：重新切前台、重新取帧再试一次。
            await _session.ActivateAsync(token).ConfigureAwait(false);
            fresh = await _session.CaptureAsync(token).ConfigureAwait(false);
            freshPanel = GachaPanelLayout.FindPanel(fresh);
            if (freshPanel is null) return (null, null);
            point = ToClientPoint(freshPanel.Value, xRel, yRel);
            await _session.ClickAsync(fresh, point, token).ConfigureAwait(false);
        }
        await Task.Delay(delay, token).ConfigureAwait(false);
        return await WaitForPanelAsync(token).ConfigureAwait(false);
    }

    private static ClientPoint ToClientPoint(PixelRegion panel, double xRel, double yRel) =>
        new((int)Math.Round(panel.X + xRel * panel.Width), (int)Math.Round(panel.Y + yRel * panel.Height));

    private async Task<(FrameSnapshot? Frame, PixelRegion? Panel)> WaitForPanelAsync(CancellationToken token)
    {
        var deadline = DateTime.UtcNow + _options.PanelTimeout;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var frame = await _session.CaptureAsync(token).ConfigureAwait(false);
            var panel = GachaPanelLayout.FindPanel(frame);
            if (panel is not null) return (frame, panel);
            if (DateTime.UtcNow >= deadline) return (null, null);
            await Task.Delay(100, token).ConfigureAwait(false);
        }
    }

    private static TimeSpan Max(TimeSpan left, TimeSpan right) => left >= right ? left : right;
}
