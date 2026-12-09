using AzurAssistant.Contracts;

namespace AzurAssistant.Features.KiboFarm;

/// <summary>奇波网格的滚动状态。</summary>
public enum KiboGridState
{
    /// <summary>既不是顶部也不是沉底，需要手动上下调整。</summary>
    Unknown,
    /// <summary>停在顶部：4 个完整行，对应 1–20 号栏位。</summary>
    Top,
    /// <summary>已沉底：5 个完整行，对应 6–30 号栏位。</summary>
    Bottom,
}

/// <summary>一行的名字条中心点；<see cref="Y"/> 是名字条中心，格子中心在其上方 <see cref="CellOffsetY"/>。</summary>
public sealed record KiboGridRow(int Y);

/// <summary>
/// 用格子下方的深色名字条判断奇波网格滚到了哪里。
/// 奇波本体颜色千变万化，名字条则是大小形状固定的深色小条，判断更稳。
/// </summary>
public static class KiboFarmGridReader
{
    /// <summary>名字条中心到格子中心的垂直偏移（图标在名字条上方）。</summary>
    public const int CellOffsetY = 24;
    /// <summary>名字条尺寸范围。</summary>
    public const int MinLabelWidth = 40, MaxLabelWidth = 130, MinLabelHeight = 8, MaxLabelHeight = 34;
    /// <summary>一条完整的行至少要有这么多个名字条。</summary>
    public const int MinLabelsPerRow = 4;

    /// <summary>顶部的第一条名字条中心 y；来自 09 实机截图。</summary>
    public const int TopFirstLabelY = 354;
    /// <summary>沉底时的第一条名字条中心 y；来自 9.5 实机截图。</summary>
    public const int BottomFirstLabelY = 263;
    /// <summary>判断状态时允许的误差。</summary>
    public const int StateTolerance = 20;

    /// <summary>滚到顶部极端时能点到的最大栏位（4 个完整行）。</summary>
    public const int TopAnchorMaxCell = 20;

    /// <summary>滚到底部极端时最后一条名字条的中心 y；来自 9.5 实机截图。</summary>
    public const int BottomLastLabelY = 843;

    /// <summary>当前是否就在顶部极端（第一条完整名字条在顶部位置）。</summary>
    public static bool IsAtTopEdge(IReadOnlyList<KiboGridRow> rows) =>
        rows.Count > 0 && Math.Abs(rows[0].Y - TopFirstLabelY) <= StateTolerance;

    /// <summary>当前是否就在底部极端（最后一条完整名字条在底部位置）。</summary>
    public static bool IsAtBottomEdge(IReadOnlyList<KiboGridRow> rows) =>
        rows.Count > 0 && Math.Abs(rows[^1].Y - BottomLastLabelY) <= StateTolerance;

    /// <summary>
    /// 以「顶部极端」为锚点换算：滚到最顶上时，第一条完整名字条就是 1–5 号栏位。
    /// </summary>
    public static (int X, int Y)? TryMapFromTop(IReadOnlyList<KiboGridRow> rows, KiboFarmGrid grid, int cell)
    {
        if (rows.Count == 0 || cell < 1) return null;
        var row = (cell - 1) / KiboFarmPlan.Columns;
        if (row >= rows.Count) return null;
        var column = (cell - 1) % KiboFarmPlan.Columns;
        return (grid.FirstCellX + column * grid.ColumnStep, rows[row].Y - CellOffsetY);
    }

    /// <summary>
    /// 以「底部极端」为锚点换算：滚到最底下时，最后一条完整名字条就是 26–30 号栏位。
    /// </summary>
    public static (int X, int Y)? TryMapFromBottom(IReadOnlyList<KiboGridRow> rows, KiboFarmGrid grid, int cell)
    {
        if (rows.Count == 0 || cell < 1 || cell > KiboFarmPlan.SlotsPerPage) return null;
        var fromBottom = (KiboFarmPlan.SlotsPerPage - cell) / KiboFarmPlan.Columns;
        var index = rows.Count - 1 - fromBottom;
        if (index < 0) return null;
        var column = (cell - 1) % KiboFarmPlan.Columns;
        return (grid.FirstCellX + column * grid.ColumnStep, rows[index].Y - CellOffsetY);
    }

    /// <summary>名字条位置的签名，用来判断是否已经滚到头（没再变化）。</summary>
    public static string RowSignature(IReadOnlyList<KiboGridRow> rows) =>
        string.Join(",", rows.Select(row => row.Y / 5));

    /// <summary>按 y 排序的「完整行」名字条中心；残缺行（不满 5 个）会被丢掉。</summary>
    public static IReadOnlyList<KiboGridRow> LabelRows(FrameSnapshot frame, KiboFarmRegion band)
    {
        // 先按「深色名字条」找；玩家关掉「显示名字」后标签会变成彩色属性条，
        // 这时回退到与颜色无关的「窄条」检测。
        var rows = Group(frame, band, names: true);
        return rows.Count >= 3 ? rows : Group(frame, band, names: false);
    }

    private static List<KiboGridRow> Group(FrameSnapshot frame, KiboFarmRegion band, bool names)
    {
        var pills = PillCenters(frame, band, names);
        var rows = new List<KiboGridRow>();
        if (pills.Count == 0) return rows;
        // 标签条高度只有十几像素，同一行的中心 y 差不超过几个像素，按 y 聚簇即可。
        foreach (var cluster in pills.GroupBy(pill => pill.Y / 10).OrderBy(cluster => cluster.Key))
        {
            if (cluster.Count() < MinLabelsPerRow) continue;
            rows.Add(new KiboGridRow(cluster.Select(pill => pill.Y).Order().ElementAt(cluster.Count() / 2)));
        }
        return rows;
    }

    /// <summary>数一数有几个名字条在某个 y 附近的整行里。</summary>
    public static int LabelsNear(IReadOnlyList<(int X, int Y)> pills, int y, int tolerance = 10) =>
        pills.Count(pill => Math.Abs(pill.Y - y) <= tolerance);

    /// <summary>判断当前滚动状态。</summary>
    public static KiboGridState DetectState(FrameSnapshot frame, KiboFarmRegion band)
    {
        var rows = LabelRows(frame, band);
        if (rows.Count == 0) return KiboGridState.Unknown;
        var first = rows[0].Y;
        if (Math.Abs(first - TopFirstLabelY) <= StateTolerance) return KiboGridState.Top;
        if (Math.Abs(first - BottomFirstLabelY) <= StateTolerance) return KiboGridState.Bottom;
        return KiboGridState.Unknown;
    }

    /// <summary>该状态下这一行对应的格子中心 y；行索引从 0 开始。</summary>
    public static int CellCenterY(KiboGridState state, int row) => state switch
    {
        KiboGridState.Top => TopFirstLabelY - CellOffsetY + row * KiboFarmPlan.RowStepY,
        KiboGridState.Bottom => BottomFirstLabelY - CellOffsetY + row * KiboFarmPlan.RowStepY,
        _ => throw new ArgumentOutOfRangeException(nameof(state), "未知的网格状态。"),
    };

    /// <summary>该状态下完整行覆盖的第一个栏位编号。</summary>
    public static int FirstCell(KiboGridState state) => state switch
    {
        KiboGridState.Top => 1,
        KiboGridState.Bottom => 6,
        _ => throw new ArgumentOutOfRangeException(nameof(state), "未知的网格状态。"),
    };

    /// <summary>该状态下能点到的栏位数量。</summary>
    public static int VisibleCells(KiboGridState state) => state switch
    {
        KiboGridState.Top => 20,
        KiboGridState.Bottom => 25,
        _ => 0,
    };

    /// <summary>某个栏位在当前状态下是否可点。</summary>
    public static bool Covers(KiboGridState state, int cell) =>
        state != KiboGridState.Unknown
        && cell >= FirstCell(state) && cell < FirstCell(state) + VisibleCells(state);

    /// <summary>求出某个栏位在当前状态下的点击坐标。</summary>
    public static (int X, int Y) CellCenter(KiboGridState state, KiboFarmGrid grid, int cell)
    {
        if (!Covers(state, cell)) throw new ArgumentOutOfRangeException(nameof(cell), $"当前网格状态下看不到 {cell} 号栏位。");
        var index = cell - FirstCell(state);
        var row = index / KiboFarmPlan.Columns;
        var column = index % KiboFarmPlan.Columns;
        return (grid.FirstCellX + column * grid.ColumnStep, CellCenterY(state, row));
    }

    /// <summary>找标签条中心点。names=true 只认深色名字条；false 时认所有「非背景窄条」，与颜色无关。</summary>
    public static IReadOnlyList<(int X, int Y)> PillCenters(FrameSnapshot frame, KiboFarmRegion band, bool names)
    {
        var width = Math.Min(band.Width, frame.Width - band.X);
        var height = Math.Min(band.Height, frame.Height - band.Y);
        if (width <= 0 || height <= 0) return [];

        var mask = new bool[width * height];
        var pixels = frame.Pixels.Span;
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var index = ((band.Y + y) * frame.Width + band.X + x) * 4;
                int b = pixels[index], g = pixels[index + 1], r = pixels[index + 2];
                var luminance = (r * 299 + g * 587 + b * 114) / 1000;
                if (names)
                {
                    if (luminance < 105) mask[y * width + x] = true;
                }
                else
                {
                    // 关掉名字后标签是彩色属性条：只要明显偏离浅灰背景就算前景。
                    var max = Math.Max(r, Math.Max(g, b));
                    var min = Math.Min(r, Math.Min(g, b));
                    if (luminance < 170 || max - min > 38) mask[y * width + x] = true;
                }
            }

        var seen = new bool[mask.Length];
        var found = new List<(int X, int Y)>();
        var stack = new Stack<int>();
        for (var start = 0; start < mask.Length; start++)
        {
            if (!mask[start] || seen[start]) continue;
            int minX = width, minY = height, maxX = -1, maxY = -1, count = 0;
            stack.Push(start);
            seen[start] = true;
            while (stack.Count > 0)
            {
                var index = stack.Pop();
                var x = index % width;
                var y = index / width;
                count++;
                if (x < minX) minX = x;
                if (y < minY) minY = y;
                if (x > maxX) maxX = x;
                if (y > maxY) maxY = y;
                if (x > 0 && mask[index - 1] && !seen[index - 1]) { seen[index - 1] = true; stack.Push(index - 1); }
                if (x < width - 1 && mask[index + 1] && !seen[index + 1]) { seen[index + 1] = true; stack.Push(index + 1); }
                if (y > 0 && mask[index - width] && !seen[index - width]) { seen[index - width] = true; stack.Push(index - width); }
                if (y < height - 1 && mask[index + width] && !seen[index + width]) { seen[index + width] = true; stack.Push(index + width); }
            }
            var boxWidth = maxX - minX + 1;
            var boxHeight = maxY - minY + 1;
            // 名字条：扁而长，且只有边框和文字是深色，实心度不高。
            if (boxWidth is >= MinLabelWidth and <= MaxLabelWidth
                && boxHeight is >= MinLabelHeight and <= MaxLabelHeight
                && count > boxWidth * 2)
                found.Add((band.X + minX + boxWidth / 2, band.Y + minY + boxHeight / 2));
        }
        found.Sort((left, right) => left.Y != right.Y ? left.Y.CompareTo(right.Y) : left.X.CompareTo(right.X));
        return found;
    }

    /// <summary>兼容旧调用：默认按深色名字条找。</summary>
    public static IReadOnlyList<(int X, int Y)> LabelCenters(FrameSnapshot frame, KiboFarmRegion band) =>
        PillCenters(frame, band, names: true);
}
