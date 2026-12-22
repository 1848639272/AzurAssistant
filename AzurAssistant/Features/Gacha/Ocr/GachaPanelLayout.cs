using AzurAssistant.Contracts;
using AzurAssistant.Vision;
using OpenCvSharp;

namespace AzurAssistant.Features.Gacha;

/// <summary>OCR 识别到的一个文本块（坐标为所在画面/面板的像素坐标）。</summary>
public readonly record struct GachaOcrBox(double X0, double Y0, double X1, double Y1)
{
    public double Cx => (X0 + X1) / 2;
    public double Cy => (Y0 + Y1) / 2;
    public double Width => X1 - X0;
    public double Height => Y1 - Y0;
}

public readonly record struct GachaOcrItem(GachaOcrBox Box, string Text, double Score)
{
    public double Cx => Box.Cx;
    public double Cy => Box.Cy;
}

/// <summary>聚成的一行（4 列：类型 / 名称 / 卡池 / 时间；坐标为面板内相对像素）。</summary>
public sealed class GachaRowGroup
{
    public string[] Cells { get; set; } = ["", "", "", ""];
    public double[] Scores { get; set; } = [0, 0, 0, 0];
    public GachaOcrBox?[] CellBoxes { get; set; } = new GachaOcrBox?[4];
    public GachaOcrBox Bbox { get; set; }
    public double Cy { get; set; }
}

/// <summary>
/// 观测记录面板与表格的视觉定位（移植自 AP-Url layout.py）：
/// 面板 = 高亮度低饱和的大连通域；按表头反推列中心（缺表头用实测兜底比例）；按行中心聚类；独立笔画投影数行。
/// </summary>
public static class GachaPanelLayout
{
    public const double SidebarX = 0.19;
    public static readonly double[] FallbackCols = [0.230, 0.528, 0.700, 0.847];

    private static readonly (string Keyword, int Index)[] HeaderRules =
    [
        ("类型", 0), ("卡池", 2), ("抽卡时间", 3), ("时间", 3), ("名称", 1),
    ];

    /// <summary>BGRA 帧 → BGR Mat（调用方负责 Dispose）。</summary>
    public static unsafe Mat ToBgrMat(FrameSnapshot frame)
    {
        var bgr = new Mat();
        fixed (byte* pointer = frame.Pixels.Span)
        {
            using var bgra = Mat.FromPixelData(frame.Height, frame.Width, MatType.CV_8UC4, (nint)pointer);
            Cv2.CvtColor(bgra, bgr, ColorConversionCodes.BGRA2BGR);
        }
        return bgr;
    }

    /// <summary>在一帧里找游戏观测记录面板（弹窗）：高亮度 + 低饱和的大连通域。返回帧像素坐标。</summary>
    public static PixelRegion? FindPanel(FrameSnapshot frame)
    {
        using var bgr = ToBgrMat(frame);
        return FindPanel(bgr);
    }

    public static PixelRegion? FindPanel(Mat bgr)
    {
        var originalH = bgr.Rows;
        var originalW = bgr.Cols;
        if (originalW <= 0 || originalH <= 0) return null;
        var scale = Math.Min(1.0, 960.0 / originalW);
        Mat work;
        Mat? resized = null;
        if (scale < 1)
        {
            resized = new Mat();
            Cv2.Resize(bgr, resized, new OpenCvSharp.Size(960, Math.Max(1, (int)Math.Round(originalH * scale))), 0, 0, InterpolationFlags.Area);
            work = resized;
        }
        else work = bgr;
        try
        {
            var h = work.Rows;
            var w = work.Cols;
            using var hsv = new Mat();
            Cv2.CvtColor(work, hsv, ColorConversionCodes.BGR2HSV);
            using var mask = new Mat();
            Cv2.InRange(hsv, new Scalar(0, 0, 185), new Scalar(180, 48, 255), mask);

            var k = Math.Max(9, (int)(Math.Min(h, w) * 0.02));
            if (k % 2 == 0) k++;
            using var closeKernel = Cv2.GetStructuringElement(MorphShapes.Rect, new OpenCvSharp.Size(k, k));
            using var closed = new Mat();
            Cv2.MorphologyEx(mask, closed, MorphTypes.Close, closeKernel);
            var openSize = Math.Max(5, k / 2);
            using var openKernel = Cv2.GetStructuringElement(MorphShapes.Rect, new OpenCvSharp.Size(openSize, openSize));
            using var opened = new Mat();
            Cv2.MorphologyEx(closed, opened, MorphTypes.Open, openKernel);

            Cv2.FindContours(opened, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
            if (contours.Length == 0) return null;
            var contour = contours[0];
            var maxArea = Cv2.ContourArea(contour);
            foreach (var candidate in contours)
            {
                var area = Cv2.ContourArea(candidate);
                if (area <= maxArea) continue;
                contour = candidate;
                maxArea = area;
            }
            var rect = Cv2.BoundingRect(contour);
            if (rect.Width < w * 0.4 || rect.Height < h * 0.3) return null;
            var ratio = rect.Width / (double)rect.Height;
            if (ratio is < 1.6 or > 3.2) return null;
            if (Cv2.ContourArea(contour) / (rect.Width * (double)rect.Height) < 0.85) return null;

            var x = (int)Math.Round(rect.X / scale);
            var y = (int)Math.Round(rect.Y / scale);
            var pw = Math.Min(originalW - x, (int)Math.Round(rect.Width / scale));
            var ph = Math.Min(originalH - y, (int)Math.Round(rect.Height / scale));
            if (x < 0 || y < 0 || pw <= 0 || ph <= 0) return null;
            return new PixelRegion(x, y, pw, ph);
        }
        finally
        {
            resized?.Dispose();
        }
    }

    /// <summary>用表头四个词反推列中心与表头 y；找不到返回 null（上层走兜底比例）。</summary>
    public static (double[]? Cols, double? HeaderY) DetectHeader(IReadOnlyList<GachaOcrItem> items, double panelW)
    {
        var found = new Dictionary<int, (double CenterX, double Y0)>();
        foreach (var item in items)
        {
            var text = item.Text.Replace(" ", "").Replace("\u3000", "");
            if (text.Length == 0 || text.Length > 6) continue;
            foreach (var (keyword, index) in HeaderRules)
            {
                if (!text.Contains(keyword, StringComparison.Ordinal) || found.ContainsKey(index)) continue;
                found[index] = (item.Cx / panelW, item.Box.Y0);
                break;
            }
        }
        if (found.Count < 3 || !found.ContainsKey(1)) return (null, null);
        var cols = new double[4];
        for (var i = 0; i < 4; i++)
            cols[i] = found.TryGetValue(i, out var value) ? value.CenterX : FallbackCols[i];
        return (cols, found.Values.Min(v => v.Y0));
    }

    /// <summary>把 OCR 文本块聚成「行 × 4 列」。</summary>
    public static List<GachaRowGroup> GroupRows(IReadOnlyList<GachaOcrItem> items, double panelW, double[] colCenters, double? headerY)
    {
        var colPx = colCenters.Select(c => c * panelW).ToArray();
        var bounds = new double[colPx.Length + 1];
        bounds[0] = 0;
        for (var i = 1; i < colPx.Length; i++) bounds[i] = (colPx[i] + colPx[i - 1]) / 2;
        bounds[^1] = panelW;

        var cells = new List<(int Col, double Cy, GachaOcrItem Item)>();
        foreach (var item in items)
        {
            if (item.Cx / panelW < SidebarX) continue;                    // 左侧分类菜单
            if (headerY is { } header && item.Cy < header + 34) continue; // 表头与上方说明
            var col = 0;
            for (var i = 0; i < colPx.Length; i++)
            {
                if (bounds[i] <= item.Cx && item.Cx < bounds[i + 1]) { col = i; break; }
            }
            cells.Add((col, item.Cy, item));
        }
        if (cells.Count == 0) return [];
        cells.Sort((a, b) => a.Cy.CompareTo(b.Cy));
        var gaps = new List<double>();
        for (var i = 1; i < cells.Count; i++)
        {
            var gap = cells[i].Cy - cells[i - 1].Cy;
            if (gap > 2) gaps.Add(gap);
        }
        gaps.Sort();
        var tolerance = gaps.Count > 0 ? Median(gaps) * 0.45 : 20.0;
        tolerance = Math.Max(tolerance, 10.0);

        var clusters = new List<List<(int Col, double Cy, GachaOcrItem Item)>>();
        var current = new List<(int Col, double Cy, GachaOcrItem Item)>();
        foreach (var cell in cells)
        {
            if (current.Count > 0 && cell.Cy - current[^1].Cy > tolerance)
            {
                clusters.Add(current);
                current = [];
            }
            current.Add(cell);
        }
        if (current.Count > 0) clusters.Add(current);

        var output = new List<GachaRowGroup>();
        foreach (var group in clusters)
        {
            var joined = new string[colPx.Length];
            Array.Fill(joined, "");
            var scores = new List<double>[colPx.Length];
            var boxes = new List<GachaOcrBox>[colPx.Length];
            for (var i = 0; i < colPx.Length; i++)
            {
                scores[i] = [];
                boxes[i] = [];
            }
            foreach (var (col, _, item) in group)
            {
                joined[col] = (joined[col].Length > 0 ? joined[col] : "") + item.Text;
                scores[col].Add(item.Score);
                boxes[col].Add(item.Box);
            }
            if (!joined.Any(v => v.Length > 0)) continue;
            var x0 = group.Min(c => c.Item.Box.X0);
            var y0 = group.Min(c => c.Item.Box.Y0);
            var x1 = group.Max(c => c.Item.Box.X1);
            var y1 = group.Max(c => c.Item.Box.Y1);
            var cellBoxes = new GachaOcrBox?[colPx.Length];
            for (var i = 0; i < colPx.Length; i++)
            {
                if (boxes[i].Count == 0) continue;
                cellBoxes[i] = new GachaOcrBox(
                    boxes[i].Min(b => b.X0), boxes[i].Min(b => b.Y0), boxes[i].Max(b => b.X1), boxes[i].Max(b => b.Y1));
            }
            output.Add(new GachaRowGroup
            {
                Cells = joined,
                Scores = scores.Select(list => list.Count > 0 ? list.Min() : 0.0).ToArray(),
                CellBoxes = cellBoxes,
                Bbox = new GachaOcrBox(x0, y0, x1, y1),
                Cy = (y0 + y1) / 2,
            });
        }
        return output
            .Where(r => (r.Cells[1].Trim().Length > 0 || r.Cells[3].Trim().Length > 0)
                && r.Cells[2].Trim() != "卡池名称" && r.Cells[3].Trim() != "抽卡时间")
            .ToList();
    }

    /// <summary>补齐一行的 4 个单元格框（漏检列按列边界生成）。</summary>
    public static void EnsureCellBoxes(GachaRowGroup row, double[] colCenters, double panelW)
    {
        var bounds = new double[5];
        bounds[0] = panelW * 0.19;
        for (var i = 1; i <= 3; i++) bounds[i] = panelW * (colCenters[i - 1] + colCenters[i]) / 2;
        bounds[4] = panelW * 0.95;
        for (var col = 0; col < 4; col++)
            if (row.CellBoxes[col] is null)
                row.CellBoxes[col] = new GachaOcrBox(bounds[col], row.Bbox.Y0, bounds[col + 1], row.Bbox.Y1);
    }

    /// <summary>
    /// 只看名称列与时间列的笔画独立数行（移植 AP-Url text_row_centers），
    /// 避免 OCR 漏检一整个文字块时把四行当成五行或把末页行数算错。
    /// 返回各行的面板内 y 中心。
    /// </summary>
    public static List<double> TextRowCenters(Mat panelBgr, double? headerY)
    {
        var h = panelBgr.Rows;
        var w = panelBgr.Cols;
        var y0 = Math.Max((int)(h * 0.32), (int)((headerY ?? 0) + h * 0.045));
        var y1 = (int)(h * 0.765);
        if (y1 <= y0 || w < 100) return [];
        var rows = y1 - y0;
        using var crop = new Mat(panelBgr, new OpenCvSharp.Rect(0, y0, w, rows));
        using var gray = new Mat();
        Cv2.CvtColor(crop, gray, ColorConversionCodes.BGR2GRAY);
        var block = Math.Max(15, ((int)(h * 0.045)) | 1);
        using var ink = new Mat();
        Cv2.AdaptiveThreshold(gray, ink, 255, AdaptiveThresholdTypes.GaussianC, ThresholdTypes.BinaryInv, block, 9);

        var cA0 = (int)(w * 0.36);
        var cA1 = (int)(w * 0.60);
        var cB0 = (int)(w * 0.78);
        var cB1 = (int)(w * 0.93);
        var active = new bool[rows];
        var minimum = Math.Max(8, (int)(w * 0.008));
        var maximum = w * 0.39 * 0.7;
        unsafe
        {
            var step = (int)ink.Step();
            var data = (byte*)ink.Data;
            for (var r = 0; r < rows; r++)
            {
                var row = data + r * step;
                var count = 0;
                for (var c = cA0; c < cA1 && c < w; c++) if (row[c] != 0) count++;
                for (var c = cB0; c < cB1 && c < w; c++) if (row[c] != 0) count++;
                active[r] = count >= minimum && count < maximum;
            }
        }
        // 竖向闭运算：先膨胀再腐蚀，把笔画间的短横缝连起来。
        var kernel = Math.Max(3, (int)(h * 0.007));
        var dilate = new bool[rows];
        var close = new bool[rows];
        for (var r = 0; r < rows; r++)
        {
            if (!active[r]) continue;
            var from = Math.Max(0, r - kernel / 2);
            var to = Math.Min(rows - 1, r + kernel / 2);
            for (var i = from; i <= to; i++) dilate[i] = true;
        }
        for (var r = 0; r < rows; r++)
        {
            if (!dilate[r]) continue;
            var from = Math.Max(0, r - kernel / 2);
            var to = Math.Min(rows - 1, r + kernel / 2);
            var all = true;
            for (var i = from; i <= to && all; i++) all = dilate[i];
            close[r] = all;
        }
        var centers = new List<double>();
        var minGap = Math.Max(6.0, h * 0.009);
        var maxGap = h * 0.065;
        var start = -1;
        for (var r = 0; r <= rows; r++)
        {
            var value = r < rows && close[r];
            if (value && start < 0) start = r;
            else if (!value && start >= 0)
            {
                var length = r - start;
                if (length >= minGap && length <= maxGap) centers.Add(y0 + (start + r) / 2.0);
                start = -1;
            }
        }
        return centers;
    }

    /// <summary>取一行左右留白的背景色中位数（BGR），用于 5 星金底 / 4 星浅紫底校验。</summary>
    public static (int B, int G, int R) RowBgColor(FrameSnapshot frame, PixelRegion panel, GachaOcrBox bbox, int pad = 6)
    {
        var h = panel.Height;
        var w = panel.Width;
        var x0 = (int)bbox.X0;
        var y0 = (int)bbox.Y0;
        var x1 = (int)bbox.X1;
        var y1 = (int)bbox.Y1;
        y0 = Math.Max(0, y0 - pad);
        y1 = Math.Min(h, y1 + pad);
        const int strip = 10;
        var left0 = Math.Max(0, x0 - strip - 4);
        var left1 = Math.Max(1, x0 - 4);
        var right0 = Math.Min(w - 1, x1 + 4);
        var right1 = Math.Min(w, x1 + strip + 4);
        var blue = new List<int>();
        var green = new List<int>();
        var red = new List<int>();
        var pixels = frame.Pixels.Span;
        foreach (var (cx0, cx1) in new[] { (left0, left1), (right0, right1) })
        {
            if (cx1 <= cx0) continue;
            for (var y = y0; y < y1; y++)
            {
                if (y < 0 || y >= h) continue;
                for (var x = cx0; x < cx1; x++)
                {
                    if (x < 0 || x >= w) continue;
                    var ax = panel.X + x;
                    var ay = panel.Y + y;
                    if (ax < 0 || ay < 0 || ax >= frame.Width || ay >= frame.Height) continue;
                    var i = (ay * frame.Width + ax) * 4;
                    blue.Add(pixels[i]);
                    green.Add(pixels[i + 1]);
                    red.Add(pixels[i + 2]);
                }
            }
        }
        if (blue.Count == 0) return (255, 255, 255);
        blue.Sort(); green.Sort(); red.Sort();
        return (MedianInt(blue), MedianInt(green), MedianInt(red));
    }

    /// <summary>5 星行整行是金黄底（AP-Url 实测）；4/3 星不靠颜色。</summary>
    public static int GuessStarsByColor((int B, int G, int R) bgr)
    {
        var (b, g, r) = bgr;
        return r >= 205 && g >= 175 && b <= 195 && r - b >= 25 ? 5 : 0;
    }

    /// <summary>箭头区域最亮的 V 值（92 分位）：可用箭头是白的（~240+），禁用是灰的。</summary>
    public static double ArrowScore(FrameSnapshot frame, PixelRegion panel, double xRel, double yRel, double half = 0.028)
    {
        var x0 = Math.Max(0, (int)((xRel - half) * panel.Width));
        var x1 = Math.Min(panel.Width, (int)((xRel + half) * panel.Width));
        var y0 = Math.Max(0, (int)((yRel - half) * panel.Height));
        var y1 = Math.Min(panel.Height, (int)((yRel + half) * panel.Height));
        var values = new List<byte>();
        var pixels = frame.Pixels.Span;
        for (var y = y0; y < y1; y++)
        {
            var ay = panel.Y + y;
            if (ay < 0 || ay >= frame.Height) continue;
            for (var x = x0; x < x1; x++)
            {
                var ax = panel.X + x;
                if (ax < 0 || ax >= frame.Width) continue;
                var i = (ay * frame.Width + ax) * 4;
                values.Add(Math.Max(pixels[i], Math.Max(pixels[i + 1], pixels[i + 2])));
            }
        }
        if (values.Count == 0) return 0;
        values.Sort();
        var position = 0.92 * (values.Count - 1);
        var lower = (int)Math.Floor(position);
        var upper = Math.Min(values.Count - 1, lower + 1);
        var fraction = position - lower;
        return values[lower] + (values[upper] - values[lower]) * fraction;
    }

    private static double Median(IReadOnlyList<double> sorted)
    {
        var n = sorted.Count;
        if (n == 0) return 0;
        return n % 2 == 1 ? sorted[n / 2] : (sorted[n / 2 - 1] + sorted[n / 2]) / 2.0;
    }

    private static int MedianInt(IReadOnlyList<int> sorted)
    {
        var n = sorted.Count;
        if (n == 0) return 255;
        return n % 2 == 1 ? sorted[n / 2] : (int)((sorted[n / 2 - 1] + sorted[n / 2]) / 2.0);
    }
}
