using AzurAssistant.Contracts;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.Gacha;

/// <summary>抽卡记录 OCR 引擎抽象（真实实现用助手的 PP-OCRv5；测试可注入假实现）。</summary>
public interface IGachaOcrEngine : IDisposable
{
    GachaOcrVocabulary Vocabulary => GachaOcrVocabulary.Default;

    Task<IReadOnlyList<GachaOcrItem>> ReadAsync(FrameSnapshot frame, PixelRegion region, int scale,
        OcrPreprocessing preprocessing, CancellationToken token);

    Task<string> ReadLineAsync(FrameSnapshot frame, PixelRegion region, int scale,
        OcrPreprocessing preprocessing, CancellationToken token);
}

/// <summary>基于助手内置 PP-OCRv5（RapidOcrNet）的抽卡记录识别适配器。</summary>
public sealed class GachaPpOcrEngine : IGachaOcrEngine
{
    private readonly PpOcrReader _reader = new();
    private bool _disposed;
    public GachaOcrVocabulary Vocabulary { get; }

    public GachaPpOcrEngine(GachaOcrVocabulary? vocabulary = null) => Vocabulary = vocabulary ?? GachaOcrVocabulary.Default;

    public async Task<IReadOnlyList<GachaOcrItem>> ReadAsync(FrameSnapshot frame, PixelRegion region, int scale,
        OcrPreprocessing preprocessing, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var regions = await _reader.ReadAsync(frame, token, region, scale, preprocessing).ConfigureAwait(false);
        var result = new List<GachaOcrItem>(regions.Count);
        foreach (var item in regions)
        {
            if (string.IsNullOrWhiteSpace(item.Text)) continue;
            result.Add(new GachaOcrItem(
                new GachaOcrBox(item.X, item.Y, item.X + item.Width, item.Y + item.Height),
                item.Text, item.Confidence));
        }
        return result;
    }

    /// <summary>单行重读：只对异常字段的小区域识别，拼成一行文本（近似 AP-Url 的 read_line）。</summary>
    public async Task<string> ReadLineAsync(FrameSnapshot frame, PixelRegion region, int scale,
        OcrPreprocessing preprocessing, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var items = await ReadAsync(frame, region, scale, preprocessing, token).ConfigureAwait(false);
        if (items.Count == 0) return "";
        return items.OrderBy(i => i.Cy).ThenBy(i => i.Box.X0).Select(i => i.Text)
            .Aggregate("", GachaOcrText.JoinFragments).Trim();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _reader.Dispose();
    }
}

/// <summary>一页的解析结果。</summary>
public sealed class GachaParsedPage
{
    public int PageNo { get; set; }
    public List<GachaRecord> Rows { get; set; } = [];
    public bool Empty { get; set; }
    public bool RowCountVerified { get; set; }
    public bool HeaderFallback { get; set; }
    public int? PositionCurrent { get; set; }
    public int? PositionTotal { get; set; }
    public int FieldRetries { get; set; }
    public string? Error { get; set; }

    public (int Current, int Total)? Position =>
        PositionCurrent is { } current && PositionTotal is { } total ? (current, total) : null;
}

/// <summary>
/// 观测记录截图 → 抽卡记录（移植自 AP-Url parser.py）。
/// 流程：面板内 OCR 表格区 → 表头定位列/兜底比例 → 按行聚类 → 独立笔画投影补漏行 →
/// 异常字段单行重读（原图/放大/对比度）→ 词典保守纠错 + 金底/目录星级校正 → 页码与五星保护。
/// </summary>
public static class GachaPageParser
{
    private static readonly char[] AsciiDigits = ['0', '1', '2', '3', '4', '5', '6', '7', '8', '9'];

    /// <summary>读屏幕左下角 UID；读不到返回空串。</summary>
    public static async Task<string> ReadUidAsync(FrameSnapshot frame, IGachaOcrEngine ocr, CancellationToken token)
    {
        var region = new PixelRegion(0, (int)(frame.Height * 0.83), Math.Min(frame.Width, (int)(frame.Width * 0.42)),
            frame.Height - (int)(frame.Height * 0.83));
        if (region.Width <= 0 || region.Height <= 0) return "";
        try
        {
            var items = await ocr.ReadAsync(frame, region, 1, OcrPreprocessing.Original, token).ConfigureAwait(false);
            foreach (var item in items)
            {
                var uid = GachaOcrText.ReadUid(item.Text);
                if (uid.Length > 0) return uid;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { }
        return "";
    }

    /// <summary>
    /// 判断亮色面板当前显示的是不是「历史记录」页（而不是同一弹窗的「概率说明」页签）：
    /// 历史记录页有表头（类型/名称/卡池/时间）、右侧列的时间文本、页码 x/y 或「暂无记录」提示；
    /// 概率说明页只有概率说明文字，这些特征都不存在。
    /// </summary>
    public static async Task<bool> LooksLikeHistoryAsync(FrameSnapshot frame, PixelRegion panel, IGachaOcrEngine ocr,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(ocr);
        var pw = panel.Width;
        var ph = panel.Height;
        var x0 = panel.X + (int)(pw * 0.18);
        var x1 = Math.Min(frame.Width, panel.X + (int)(pw * 0.96));
        var y0 = panel.Y + (int)(ph * 0.27);
        var y1 = Math.Min(frame.Height, panel.Y + (int)(ph * 0.91));
        if (x1 <= x0 || y1 <= y0) return false;
        IReadOnlyList<GachaOcrItem> raw;
        try
        {
            raw = await ocr.ReadAsync(frame, new PixelRegion(x0, y0, x1 - x0, y1 - y0), 1, OcrPreprocessing.Original, token)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return false; }
        if (raw.Count == 0) return false;
        var items = raw.Select(item => item with
        {
            Box = new GachaOcrBox(item.Box.X0 - panel.X, item.Box.Y0 - panel.Y, item.Box.X1 - panel.X, item.Box.Y1 - panel.Y),
        }).ToList();
        if (items.Any(item => ocr.Vocabulary.Contains(item.Text, "empty"))) return true;
        // 时间列在面板最右侧：至少两行右列时间文本才算表格（概率说明里即便有单行「活动时间」也不算）。
        var timeCells = items.Count(item => item.Cx / pw >= 0.70 && GachaOcrText.NormalizeTime(item.Text).Length > 0);
        if (timeCells >= 2) return true;
        if (timeCells >= 1 && PagePosition(items, pw, ph) is not null
            && items.Any(item => GachaOcrText.SplitStars(item.Text).Stars is 3 or 4 or 5)) return true;
        return GachaPanelLayout.DetectHeader(items, pw, ocr.Vocabulary).Cols is not null;
    }

    public static async Task<GachaParsedPage> ParseAsync(FrameSnapshot frame, PixelRegion panel, GachaMappings mappings,
        IGachaOcrEngine ocr, int pageNo, string hintCategory, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(mappings);
        ArgumentNullException.ThrowIfNull(ocr);
        var pw = panel.Width;
        var ph = panel.Height;
        var page = new GachaParsedPage { PageNo = pageNo };

        using var full = GachaPanelLayout.ToBgrMat(frame);
        using var panelMat = new OpenCvSharp.Mat(full, new OpenCvSharp.Rect(panel.X, panel.Y, pw, ph));

        var x0 = panel.X + (int)(pw * 0.18);
        var x1 = Math.Min(frame.Width, panel.X + (int)(pw * 0.96));
        var y0 = panel.Y + (int)(ph * 0.27);
        var y1 = Math.Min(frame.Height, panel.Y + (int)(ph * 0.91));
        if (x1 <= x0 || y1 <= y0)
        {
            page.Error = "panel_not_found";
            return page;
        }
        var raw = await ocr.ReadAsync(frame, new PixelRegion(x0, y0, x1 - x0, y1 - y0), 1,
            OcrPreprocessing.Original, token).ConfigureAwait(false);
        var items = raw.Select(item => item with
        {
            Box = new GachaOcrBox(item.Box.X0 - panel.X, item.Box.Y0 - panel.Y, item.Box.X1 - panel.X, item.Box.Y1 - panel.Y),
        }).ToList();

        var position = PagePosition(items, pw, ph);
        if (position is null)
        {
            // 大字号当前页与小字号总页数分别读，避免斜线被读成字母或整块漏检（“1/8”可能被读成“18”）。
            var current = DigitsOnly(await ReadLineAsync(ocr, frame, panel, 0.495, 0.785, 0.568, 0.885, token).ConfigureAwait(false));
            var total = DigitsOnly(await ReadLineAsync(ocr, frame, panel, 0.565, 0.820, 0.600, 0.880, token).ConfigureAwait(false));
            if (current.Length > 0 && total.Length > 0)
                position = GachaOcrText.ParsePageFraction($"{current}/{total}");
        }
        page.PositionCurrent = position?.Current;
        page.PositionTotal = position?.Total;

        if (items.Any(item => ocr.Vocabulary.Contains(item.Text, "empty")))
        {
            page.Empty = true;
            return page;
        }

        var (cols, headerY) = GachaPanelLayout.DetectHeader(items, pw, ocr.Vocabulary);
        if (cols is null)
        {
            cols = GachaPanelLayout.FallbackCols;
            headerY = ph * 0.27;
            page.HeaderFallback = true;
        }

        var bodyItems = items.Where(item => item.Cy < ph * 0.77).ToList();
        var rows = GachaPanelLayout.GroupRows(bodyItems, pw, cols, headerY);
        foreach (var row in rows) GachaPanelLayout.EnsureCellBoxes(row, cols, pw);

        var preserveNames = ocr.Vocabulary.PreserveNames(items.Select(item => item.Text));
        var (recovered, visualCount) = await RecoverVisualRowsAsync(frame, panel, panelMat, ocr, mappings, rows, cols, headerY, preserveNames, token)
            .ConfigureAwait(false);
        rows = recovered;
        page.RowCountVerified = rows.Count == 5 || visualCount;

        var output = new List<GachaRecord>();
        foreach (var (row, index) in rows.Select((row, index) => (row, index)))
        {
            token.ThrowIfCancellationRequested();
            var typeRaw = row.Cells[0];
            var nameRaw = row.Cells[1];
            var poolRaw = row.Cells[2];
            var timeRaw = row.Cells[3];
            var retries = 0;
            var (name, stars) = GachaOcrText.SplitStars(nameRaw);

            // 只有异常字段才做同图单行重读，不点击、不翻页。
            var timeFixed = GachaOcrText.NormalizeTime(timeRaw);
            if (timeFixed.Length == 0)
            {
                var alternate = await RereadCellAsync(frame, panel, ocr, row, 3,
                    value => GachaOcrText.NormalizeTime(value).Length > 0, token).ConfigureAwait(false);
                retries++;
                var alternateTime = GachaOcrText.NormalizeTime(alternate);
                if (alternateTime.Length > 0)
                {
                    timeFixed = alternateTime;
                    timeRaw = alternate;
                }
            }
            if (name.Length == 0 || stars is not (3 or 4 or 5))
            {
                var alternateName = await RereadCellAsync(frame, panel, ocr, row, 1, value =>
                {
                    var (candidateName, candidateStars) = GachaOcrText.SplitStars(value);
                    if (candidateStars is 3 or 4 or 5) return true;
                    var (fixedName, _) = mappings.FixItemName(candidateName, preserveNames);
                    return mappings.ItemStars(fixedName) is 3 or 4 or 5;
                }, token).ConfigureAwait(false);
                retries++;
                if (alternateName.Length > 0)
                {
                    var (alternateText, alternateStars) = GachaOcrText.SplitStars(alternateName);
                    if (name.Length == 0 && alternateText.Length > 0) name = alternateText;
                    if (stars is not (3 or 4 or 5)) stars = alternateStars;
                }
            }

            var (nameFixed, nameSuspect) = mappings.FixItemName(name, preserveNames);
            var catalogStars = mappings.ItemStars(nameFixed);
            var colorStars = GachaPanelLayout.GuessStarsByColor(GachaPanelLayout.RowBgColor(frame, panel, row.Bbox));
            var boundaryConflict = stars is 3 or 4 or 5 && catalogStars is 3 or 4 or 5 && (stars == 5) != (catalogStars == 5);
            if (boundaryConflict && colorStars != 5)
            {
                // 五星边界有分歧时不能只凭目录覆盖文字；重读同一单元格复核。
                var alternate = await RereadCellAsync(frame, panel, ocr, row, 1, null, token).ConfigureAwait(false);
                retries++;
                var (alternateName, alternateStars) = GachaOcrText.SplitStars(alternate);
                var (alternateFixed, _) = mappings.FixItemName(alternateName, preserveNames);
                if (alternateFixed == nameFixed && alternateStars == catalogStars)
                {
                    stars = alternateStars;
                    boundaryConflict = false;
                }
            }
            var textStars = stars;
            var missingStars = stars is not (3 or 4 or 5);
            var goldConflict = boundaryConflict;
            var rarityUnverified = false;

            // 目录星级可纠正普通 OCR 错误；金色背景与目录/文字仍冲突时必须复核。
            if (colorStars == 5 && (textStars is 3 or 4 || catalogStars is 3 or 4))
                goldConflict = catalogStars != 5;
            if (catalogStars is 3 or 4 or 5 && !goldConflict)
            {
                if (stars != 0 && stars != catalogStars) nameSuspect = true;
                stars = catalogStars;
            }
            else if (colorStars == 5)
            {
                stars = goldConflict ? stars : 5;
            }
            if (stars is not (3 or 4 or 5))
            {
                // 无文字、无金色、无目录时不能证明它不是五星：保留待核验标记并拒绝确定顺序。
                rarityUnverified = true;
                stars = 0;
            }

            var poolFixed = mappings.FixPoolName(GachaOcrText.NormalizeName(poolRaw), preserveNames);
            // 分类优先用卡池名称反推（分类与池 1:1），比读左侧高亮稳。
            var category = mappings.CategoryForPoolName(poolFixed) ?? "";
            if (category.Length == 0) category = mappings.FixCategory(hintCategory);

            var suspect = nameSuspect || timeFixed.Length == 0 || missingStars || goldConflict || rarityUnverified;
            var scores = row.Scores.Where(score => score > 0).ToList();
            output.Add(new GachaRecord
            {
                PoolCategory = category,
                Time = timeFixed,
                Name = nameFixed,
                Type = typeRaw.Trim(),
                Stars = stars,
                PoolName = poolFixed,
                Page = position?.Current ?? pageNo,
                Row = index + 1,
                RawName = nameRaw.Trim(),
                Suspect = suspect,
                Source = "ocr",
                GoldConflict = goldConflict,
                RarityUnverified = rarityUnverified,
                OcrConfidence = scores.Count > 0 ? scores.Min() : 0,
                OcrRetries = retries,
            });
        }

        if (position is { } pos && pos.Current < pos.Total && output.Count != 5)
        {
            // 非末页的五个位置由游戏页码证明。无法映射漏检行时保留五个未知槽位，不把剩余四行前移。
            var category = hintCategory.Length > 0 ? hintCategory : output.FirstOrDefault()?.PoolCategory ?? "";
            output = Enumerable.Range(1, 5).Select(i => new GachaRecord
            {
                PoolCategory = category,
                Time = "",
                Name = "未识别条目",
                Stars = 0,
                Page = pos.Current,
                Row = i,
                Suspect = true,
                RarityUnverified = true,
                Source = "ocr",
                OcrConfidence = 0,
            }).ToList();
            page.RowCountVerified = true;
        }

        page.Rows = output;
        page.PageNo = position?.Current ?? pageNo;
        page.FieldRetries = output.Sum(row => row.OcrRetries);
        return page;
    }

    private static (int Current, int Total)? PagePosition(IReadOnlyList<GachaOcrItem> items, double panelW, double panelH)
    {
        var tokens = items
            .Where(item => item.Cx / panelW > 0.50 && item.Cx / panelW < 0.64 && item.Box.Y0 > panelH * 0.77)
            .OrderBy(item => item.Box.X0)
            .Select(item => GachaOcrText.Normalize(item.Text).Replace("/", "/"));
        return GachaOcrText.ParsePageFraction(string.Concat(tokens));
    }

    private static string DigitsOnly(string? text) =>
        new((text ?? "").Where(c => c is >= '0' and <= '9').ToArray());

    private static async Task<string> ReadLineAsync(IGachaOcrEngine ocr, FrameSnapshot frame, PixelRegion panel,
        double left, double top, double right, double bottom, CancellationToken token)
    {
        var x0 = Math.Clamp(panel.X + (int)(panel.Width * left), 0, frame.Width - 1);
        var x1 = Math.Clamp(panel.X + (int)(panel.Width * right), x0 + 1, frame.Width);
        var y0 = Math.Clamp(panel.Y + (int)(panel.Height * top), 0, frame.Height - 1);
        var y1 = Math.Clamp(panel.Y + (int)(panel.Height * bottom), y0 + 1, frame.Height);
        try
        {
            return await ocr.ReadLineAsync(frame, new PixelRegion(x0, y0, x1 - x0, y1 - y0), 2,
                OcrPreprocessing.Original, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return ""; }
    }

    private static async Task<string> RereadCellAsync(FrameSnapshot frame, PixelRegion panel, IGachaOcrEngine ocr,
        GachaRowGroup row, int column, Func<string, bool>? validator, CancellationToken token)
    {
        if (column >= row.CellBoxes.Length || row.CellBoxes[column] is not { } box) return "";
        const int pad = 4;
        var x0 = Math.Clamp(panel.X + (int)box.X0 - pad, 0, frame.Width - 1);
        var x1 = Math.Clamp(panel.X + (int)Math.Ceiling(box.X1) + pad, x0 + 1, frame.Width);
        var y0 = Math.Clamp(panel.Y + (int)box.Y0 - pad, 0, frame.Height - 1);
        var y1 = Math.Clamp(panel.Y + (int)Math.Ceiling(box.Y1) + pad, y0 + 1, frame.Height);
        var region = new PixelRegion(x0, y0, x1 - x0, y1 - y0);
        foreach (var (scale, preprocessing) in new[]
                 {
                     (1, OcrPreprocessing.Original), (2, OcrPreprocessing.Original), (2, OcrPreprocessing.LocalContrast),
                 })
        {
            try
            {
                var value = (await ocr.ReadLineAsync(frame, region, scale, preprocessing, token).ConfigureAwait(false)).Trim();
                if (value.Length > 0 && (validator is null || validator(value))) return value;
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { }
        }
        return "";
    }

    private static async Task<(List<GachaRowGroup> Rows, bool Recovered)> RecoverVisualRowsAsync(
        FrameSnapshot frame, PixelRegion panel, OpenCvSharp.Mat panelMat, IGachaOcrEngine ocr, GachaMappings mappings,
        List<GachaRowGroup> rows, double[] cols, double? headerY, bool preserveNames, CancellationToken token)
    {
        var ph = panel.Height;
        var pw = panel.Width;
        var centers = GachaPanelLayout.TextRowCenters(panelMat, headerY);
        if (centers.Count is < 1 or > 5) return (rows, false);
        var tolerance = Math.Max(8, ph * 0.022);
        if (rows.Any(row => centers.Min(center => Math.Abs(row.Cy - center)) > tolerance)) return (rows, false);
        var result = new List<GachaRowGroup>();
        foreach (var center in centers)
        {
            var matched = rows.Where(row => Math.Abs(row.Cy - center) <= tolerance).ToList();
            if (matched.Count > 1) return (rows, false);
            if (matched.Count == 1)
            {
                result.Add(matched[0]);
                continue;
            }
            var row = new GachaRowGroup
            {
                Cells = ["", "", "", ""],
                Scores = [0, 0, 0, 0],
                Bbox = new GachaOcrBox(pw * 0.19, center - ph * 0.022, pw * 0.95, center + ph * 0.022),
                Cy = center,
            };
            GachaPanelLayout.EnsureCellBoxes(row, cols, pw);
            row.Cells[1] = await RereadCellAsync(frame, panel, ocr, row, 1, value =>
            {
                var (candidateName, candidateStars) = GachaOcrText.SplitStars(value);
                if (candidateStars is 3 or 4 or 5) return true;
                var (fixedName, _) = mappings.FixItemName(candidateName, preserveNames);
                return mappings.ItemStars(fixedName) is 3 or 4 or 5;
            }, token).ConfigureAwait(false);
            row.Cells[3] = await RereadCellAsync(frame, panel, ocr, row, 3,
                value => GachaOcrText.NormalizeTime(value).Length > 0, token).ConfigureAwait(false);
            // 光标、分隔线或噪声不能变成一条抽卡记录。
            if (row.Cells[1].Length == 0 || GachaOcrText.NormalizeTime(row.Cells[3]).Length == 0) return (rows, false);
            result.Add(row);
        }
        return (result, true);
    }
}
