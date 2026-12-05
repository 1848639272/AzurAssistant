using AzurAssistant.Contracts;
using OpenCvSharp;

namespace AzurAssistant.Features.Rhythm;

/// <summary>
/// Detects coloured tap and hold notes inside the normalised 1920×1080 note lane using a zero-copy ROI crop,
/// HSV colour masks, opaque-head saturation checks, self-learned white music-note glyph templates and
/// rounded-tail/occluded-body reconstruction.
/// </summary>
public sealed class RhythmRecognizer : IRhythmRecognizer, IDisposable
{
    private const int RoiLeft = 515;
    private const int RoiTop = 475;
    private const int RoiRight = 1900;
    private const int RoiBottom = 600;
    private const int RoiWidth = RoiRight - RoiLeft;
    private const int RoiHeight = RoiBottom - RoiTop;
    private const double NoteRadius = 33.5;

    private static readonly (RhythmNoteColor Color, Scalar Lower, Scalar Upper, int SaturationQuantile90)[] ColorConfigs =
    [
        (RhythmNoteColor.Blue, new Scalar(85, 45, 150), new Scalar(112, 220, 255), 125),
        (RhythmNoteColor.Pink, new Scalar(155, 45, 150), new Scalar(179, 220, 255), 95),
        (RhythmNoteColor.Purple, new Scalar(113, 45, 150), new Scalar(145, 220, 255), 105)
    ];

    private static readonly Scalar White230Lower = new(0, 0, 230);
    private static readonly Scalar White230Upper = new(179, 45, 255);
    private static readonly Scalar White240Lower = new(0, 0, 240);
    private static readonly Scalar White240Upper = new(179, 30, 255);
    private static readonly Scalar White245Lower = new(0, 0, 245);
    private static readonly Scalar White245Upper = new(179, 30, 255);

    private readonly Mat _morphKernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(5, 5));
    private readonly Dictionary<RhythmNoteColor, Mat> _glyphs = [];
    private readonly object _glyphGate = new();

    private readonly record struct Component(int X, int Y, int Width, int Height, int Area);
    private readonly record struct Circle(int X, int Y, int Width, int Height);

    public void Reset()
    {
        lock (_glyphGate)
        {
            foreach (var glyph in _glyphs.Values) glyph.Dispose();
            _glyphs.Clear();
        }
    }

    public void Dispose()
    {
        Reset();
        _morphKernel.Dispose();
    }

    public unsafe IReadOnlyList<RhythmNote> Observe(FrameSnapshot frame)
    {
        if (frame.Width != RhythmTiming.ReferenceWidth || frame.Height != RhythmTiming.ReferenceHeight
            || frame.Pixels.Length != checked(frame.Width * frame.Height * 4))
            return [];

        using var roiBgr = new Mat();
        fixed (byte* origin = frame.Pixels.Span)
        {
            using var full = Mat.FromPixelData(frame.Height, frame.Width, MatType.CV_8UC4, (nint)origin);
            using var roiBgra = new Mat(full, new Rect(RoiLeft, RoiTop, RoiWidth, RoiHeight));
            Cv2.CvtColor(roiBgra, roiBgr, ColorConversionCodes.BGRA2BGR);
        }

        using var hsv = new Mat();
        Cv2.CvtColor(roiBgr, hsv, ColorConversionCodes.BGR2HSV);
        using var gray8 = new Mat();
        Cv2.CvtColor(roiBgr, gray8, ColorConversionCodes.BGR2GRAY);
        using var gray = new Mat();
        gray8.ConvertTo(gray, MatType.CV_32FC1);
        using var blurred = new Mat();
        Cv2.GaussianBlur(gray, blurred, new Size(0, 0), 4);
        using var high = new Mat();
        Cv2.Subtract(gray, blurred, high);

        var notes = new List<RhythmNote>();
        foreach (var (color, lower, upper, satThreshold) in ColorConfigs)
        {
            using var mask = new Mat();
            Cv2.InRange(hsv, lower, upper, mask);
            Cv2.MorphologyEx(mask, mask, MorphTypes.Close, _morphKernel);
            var components = FindComponents(mask);

            // Round note heads are opaque while hold bars are translucent; bright mask splits touching notes.
            using var bright = new Mat();
            Cv2.InRange(hsv, new Scalar(lower.Val0, lower.Val1, 240), upper, bright);
            Cv2.MorphologyEx(bright, bright, MorphTypes.Close, _morphKernel);
            var brightComponents = FindComponents(bright);

            var circles = new List<Circle>();
            foreach (var c in brightComponents)
            {
                if (c.Width is < 50 or > 80 || c.Height is < 45 or > 85) continue;
                var aspect = c.Width / (double)c.Height;
                if (aspect is < 0.8 or > 1.25 || c.Area < 1200) continue;
                if (!OpaqueHead(hsv, lower, upper, satThreshold, c.X + c.Width / 2.0, c.Y + c.Height / 2.0)) continue;
                circles.Add(new(c.X, c.Y, c.Width, c.Height));
            }

            LearnGlyphIfMissing(hsv, high, color, circles);

            foreach (var glyphHead in GlyphHeads(hsv, high, color, lower, upper, satThreshold))
            {
                var gx = glyphHead.X + glyphHead.Width / 2.0;
                if (!circles.Any(c => Math.Abs(gx - (c.X + c.Width / 2.0)) < 20))
                    circles.Add(glyphHead);
            }

            foreach (var c in components)
            {
                var isLong = c.Width > 100;
                if (isLong && (c.Y <= 0 || c.Height > 105))
                {
                    var body = CoveredBody(mask, bright, circles, c.X, c.Width);
                    if (body is { } covered)
                    {
                        notes.Add(new(color, RhythmNoteKind.Hold, 548.5, covered.TailX, covered.CenterY,
                            HeadClipped: true, TailClipped: covered.Clipped, TailVisible: !covered.Clipped));
                    }
                }

                var maxH = isLong ? 105 : 85;
                if (c.Height < 45 || c.Height > maxH || c.Width < 43 || c.Area < 1200) continue;
                if (c.Y <= 0) continue;
                var fillRatio = c.Area / (double)(c.Width * c.Height);
                if (c.Y + c.Height >= RoiHeight)
                {
                    if (!isLong || c.Y > 55 || fillRatio < 0.50) continue;
                }
                else if (fillRatio < 0.38)
                {
                    continue;
                }

                var radius = isLong ? NoteRadius : c.Width / 2.0;
                var head = RoiLeft + c.X + radius;
                var tail = RoiLeft + c.X + c.Width - radius;

                if (isLong)
                {
                    var following = circles
                        .Where(circle => circle.X - c.X > 30 && circle.X + circle.Width <= c.X + c.Width + 2
                            && Math.Abs(circle.Y - c.Y) < 15)
                        .ToList();
                    foreach (var circle in following)
                    {
                        var center = RoiLeft + circle.X + circle.Width / 2.0;
                        notes.Add(new(color, RhythmNoteKind.Tap, center, center, RoiTop + circle.Y + circle.Height / 2.0));
                    }
                    if (following.Count > 0)
                    {
                        var firstCx = following.Min(circle => circle.X);
                        var fittedTail = TouchingTail(mask, bright, firstCx);
                        tail = fittedTail ?? RoiLeft + firstCx - 10.5;
                    }
                }

                var coreWidth = Math.Min(c.Width, 67);
                if (!isLong || head >= RhythmTiming.JudgeX + 220)
                {
                    if (CountInRange(hsv, new Rect(c.X, c.Y, coreWidth, c.Height), White230Lower, White230Upper) < 80)
                        continue;
                }

                if (head >= RhythmTiming.JudgeX + 220)
                {
                    if (!OpaqueHead(hsv, lower, upper, satThreshold, head - RoiLeft, c.Y + c.Height / 2.0))
                        continue;
                    if (circles.Any(circle => Math.Abs(head - RoiLeft - (circle.X + circle.Width / 2.0)) < 50))
                        continue;
                }

                var clipped = c.X + c.Width >= RoiWidth - 2;
                if (isLong)
                {
                    var cap = TailCap(hsv, high, color, lower, upper, Math.Max(head + 85, tail - 180), tail + 180);
                    if (cap is { } foundCap)
                    {
                        tail = foundCap.X;
                        clipped = false;
                    }
                    else if (tail > 1600)
                    {
                        clipped = true;
                    }
                }

                notes.Add(new(color, isLong ? RhythmNoteKind.Hold : RhythmNoteKind.Tap, head, tail,
                    RoiTop + c.Y + c.Height / 2.0, TailClipped: clipped, TailVisible: !clipped));
            }

            // Recover opaque circles and holds even when background colours merge into the base mask.
            foreach (var circle in circles)
            {
                var head = RoiLeft + circle.X + circle.Width / 2.0;
                var whiteCount = CountInRange(hsv, new Rect(circle.X, circle.Y, circle.Width, circle.Height),
                    White230Lower, White230Upper);
                if (head >= RhythmTiming.JudgeX + 220 && whiteCount >= 80)
                {
                    var hold = ColoredHold(hsv, high, color, lower, upper, circle, circles);
                    if (hold is not null)
                    {
                        notes.RemoveAll(item => item.Color == color && Math.Abs(item.HeadX - head) < 25);
                        notes.Add(hold);
                    }
                }

                if (circle.Y <= 0 || circle.Y + circle.Height >= RoiHeight
                    || notes.Any(item => item.Color == color && Math.Abs(item.HeadX - head) < 25))
                    continue;

                if (whiteCount >= 80)
                    notes.Add(new(color, RhythmNoteKind.Tap, head, head, RoiTop + circle.Y + circle.Height / 2.0));
            }

            // Recover a hold tail when the head has already been swallowed by ring hit effects.
            var trailingCap = TailCap(hsv, high, color, lower, upper, 650, 1800);
            if (trailingCap is { } trailing && !notes.Any(n => n.Color == color
                && (n.HeadX is >= 807 && n.HeadX < trailing.X - 75
                    || n.Kind == RhythmNoteKind.Hold && Math.Abs(n.TailX - trailing.X) < 45)))
            {
                notes.Add(new(color, RhythmNoteKind.Hold, 548.5, trailing.X, trailing.Y,
                    HeadClipped: true, TailClipped: false, TailVisible: true));
            }
        }

        return notes.Where(note => note.HeadX <= 1500).OrderBy(note => note.HeadX).ToList();
    }

    private void LearnGlyphIfMissing(Mat hsv, Mat high, RhythmNoteColor color, List<Circle> circles)
    {
        lock (_glyphGate)
        {
            if (_glyphs.ContainsKey(color)) return;
        }
        foreach (var circle in circles)
        {
            var cx = (int)Math.Round(circle.X + circle.Width / 2.0);
            var cy = (int)Math.Round(circle.Y + circle.Height / 2.0);
            if (cx + RoiLeft is <= 807 or >= 1400 || cy < 24 || cy + 25 > high.Rows) continue;
            if (CountInRange(hsv, new Rect(circle.X, circle.Y, circle.Width, circle.Height),
                White240Lower, White240Upper) < 80)
                continue;
            using var patch = new Mat(high, new Rect(cx - 24, cy - 24, 49, 49));
            var learned = patch.Clone();
            lock (_glyphGate)
            {
                if (!_glyphs.TryAdd(color, learned)) learned.Dispose();
            }
            return;
        }
    }

    private Mat? GetGlyph(RhythmNoteColor color)
    {
        lock (_glyphGate) return _glyphs.GetValueOrDefault(color);
    }

    private List<Circle> GlyphHeads(Mat hsv, Mat high, RhythmNoteColor color, Scalar lower, Scalar upper, int satThreshold)
    {
        var template = GetGlyph(color);
        if (template is null) return [];
        using var scores = new Mat();
        Cv2.MatchTemplate(high, template, scores, TemplateMatchModes.CCoeffNormed);
        var heads = new List<Circle>();
        var coloredLower = new Scalar(lower.Val0, lower.Val1, 180);
        for (var i = 0; i < 12; i++)
        {
            Cv2.MinMaxLoc(scores, out _, out var score, out _, out var loc);
            if (score < 0.58) break;
            var cx = loc.X + 24;
            var cy = loc.Y + 24;
            if (cx + RoiLeft is > 807 and < 1500 && cy >= 33 && cy < high.Rows - 33
                && cx >= 27 && cx + 28 <= hsv.Cols)
            {
                var patchRect = new Rect(cx - 27, cy - 27, 55, 55);
                var white = CountInRange(hsv, patchRect, White245Lower, White245Upper);
                var colored = CountInRange(hsv, patchRect, coloredLower, upper);
                if (white >= 160 && colored / (55.0 * 55.0) > 0.25
                    && OpaqueHead(hsv, lower, upper, satThreshold, cx, cy))
                {
                    heads.Add(new(cx - 33, cy - 33, 67, 67));
                }
            }
            SuppressScoreWindow(scores, loc.X, loc.Y);
        }
        return heads;
    }

    private (double X, double Y)? TailCap(Mat hsv, Mat high, RhythmNoteColor color, Scalar lower, Scalar upper,
        double left, double right)
    {
        var template = GetGlyph(color);
        if (template is null) return null;
        var start = Math.Max(0, (int)Math.Round(left - RoiLeft - 24));
        var stop = Math.Min(hsv.Cols, (int)Math.Round(right - RoiLeft + 25));
        if (stop - start < 49) return null;
        using var strip = new Mat(high, new Rect(start, 0, stop - start, high.Rows));
        using var scores = new Mat();
        Cv2.MatchTemplate(strip, template, scores, TemplateMatchModes.CCoeffNormed);
        var beamLower = new Scalar(lower.Val0, 20, 140);
        for (var i = 0; i < 8; i++)
        {
            Cv2.MinMaxLoc(scores, out _, out var score, out _, out var loc);
            if (score < 0.54) break;
            var cx = loc.X + start + 24;
            var cy = loc.Y + 24;
            var px0 = Math.Max(0, cx - 30);
            var px1 = Math.Min(hsv.Cols, cx + 31);
            var py0 = Math.Max(0, cy - 27);
            var py1 = Math.Min(hsv.Rows, cy + 28);
            var bx0 = Math.Max(0, cx - 100);
            var bx1 = Math.Max(0, cx - 38);
            var by0 = Math.Max(0, cy - 15);
            var by1 = Math.Min(hsv.Rows, cy + 16);
            if (px1 > px0 && py1 > py0 && bx1 > bx0 && by1 > by0)
            {
                var white = CountInRange(hsv, new Rect(px0, py0, px1 - px0, py1 - py0), White245Lower, White245Upper);
                if (white < 160)
                {
                    var beamRect = new Rect(bx0, by0, bx1 - bx0, by1 - by0);
                    var support = CountInRange(hsv, beamRect, beamLower, upper);
                    if (support / (double)(beamRect.Width * beamRect.Height) > 0.50)
                        return (cx + RoiLeft, cy + RoiTop);
                }
            }
            SuppressScoreWindow(scores, loc.X, loc.Y);
        }
        return null;
    }

    private unsafe RhythmNote? ColoredHold(Mat hsv, Mat high, RhythmNoteColor color, Scalar lower, Scalar upper,
        Circle circle, List<Circle> circles)
    {
        var center = circle.Y + circle.Height / 2;
        var start = circle.X + circle.Width - 5;
        var stop = Math.Min(start + 160, hsv.Cols);
        if (stop - start < 120) return null;

        using var mask = new Mat();
        Cv2.InRange(hsv, new Scalar(lower.Val0, 25, 180), upper, mask);
        Cv2.MorphologyEx(mask, mask, MorphTypes.Close, _morphKernel);

        var sy0 = Math.Max(0, center - 20);
        var sy1 = Math.Min(hsv.Rows, center + 20);
        if (sy1 <= sy0) return null;
        using var support = new Mat(mask, new Rect(start, sy0, stop - start, sy1 - sy0));
        if (Cv2.CountNonZero(support) / (double)(support.Rows * support.Cols) < 0.50) return null;

        var top = Math.Max(0, circle.Y - 5);
        var bottom = Math.Min(hsv.Rows, circle.Y + circle.Height + 5);
        using var band = new Mat(mask, new Rect(0, top, mask.Cols, bottom - top));
        using var labels = new Mat();
        using var stats = new Mat();
        using var centroids = new Mat();
        if (Cv2.ConnectedComponentsWithStats(band, labels, stats, centroids) <= 1) return null;

        var headY0 = Math.Max(0, circle.Y - top);
        var headY1 = Math.Min(band.Rows, circle.Y - top + circle.Height);
        var headX0 = Math.Max(0, circle.X);
        var headX1 = Math.Min(band.Cols, circle.X + circle.Width);
        if (headY1 <= headY0 || headX1 <= headX0) return null;

        var counts = new int[stats.Rows];
        var labelsPtr = (byte*)labels.Data;
        var labelsStep = labels.Step();
        for (var row = headY0; row < headY1; row++)
        {
            var rowPtr = (int*)(labelsPtr + row * labelsStep);
            for (var col = headX0; col < headX1; col++)
            {
                var lbl = rowPtr[col];
                if (lbl > 0 && lbl < counts.Length) counts[lbl]++;
            }
        }
        var bestLabel = 0;
        var bestCount = 0;
        for (var lbl = 1; lbl < counts.Length; lbl++)
        {
            if (counts[lbl] > bestCount) { bestCount = counts[lbl]; bestLabel = lbl; }
        }
        if (bestLabel == 0) return null;

        var bx = stats.At<int>(bestLabel, 0);
        var bw = stats.At<int>(bestLabel, 2);
        var bh = stats.At<int>(bestLabel, 3);
        var area = stats.At<int>(bestLabel, 4);
        if (bx > circle.X || bx + bw < stop || area / (double)(bw * bh) < 0.50) return null;

        var headX = RoiLeft + circle.X + circle.Width / 2.0;
        var tail = RoiLeft + bx + bw - NoteRadius;
        var cap = TailCap(hsv, high, color, lower, upper, Math.Max(headX + 85, tail - 180), tail + 180);
        if (cap is null && circles.Any(c => c.X + c.Width / 2.0 - circle.X - circle.Width / 2.0 is > 25 and < 230))
            return null;

        return new(color, RhythmNoteKind.Hold, headX, cap?.X ?? tail, RoiTop + center,
            TailClipped: cap is null, TailVisible: cap is not null);
    }

    private static (double TailX, double CenterY, bool Clipped)? CoveredBody(Mat mask, Mat bright,
        List<Circle> circles, int x, int width)
    {
        if (x > 100 || width < 220) return null;
        var start = x + Math.Min(360, width - 110);
        var sliceWidth = Math.Min(mask.Cols, x + width) - start;
        if (sliceWidth <= 0) return null;
        using var slice = new Mat(mask, new Rect(start, 0, sliceWidth, mask.Rows));
        foreach (var c in FindComponents(slice))
        {
            if (c.X > 2 || c.Width < 110 || c.Height is < 45 or > 105 || c.Y <= 0
                || c.Area / (double)(c.Width * c.Height) < 0.50)
                continue;
            var tail = RoiLeft + start + c.X + c.Width - NoteRadius;
            var following = circles
                .Where(circle => circle.X > start + 30 && circle.X + circle.Width <= x + width + 2
                    && Math.Abs(circle.Y - c.Y) < 15)
                .ToList();
            if (following.Count > 0)
            {
                var firstCx = following.Min(circle => circle.X);
                tail = TouchingTail(mask, bright, firstCx) ?? RoiLeft + firstCx - 10.5;
            }
            return (tail, RoiTop + c.Y + c.Height / 2.0, start + c.X + c.Width >= mask.Cols - 2);
        }
        return null;
    }

    private static unsafe double? TouchingTail(Mat mask, Mat bright, int left)
    {
        if (left < 80 || left >= mask.Cols) return null;
        var rows = mask.Rows;
        var cols = mask.Cols;
        var top = new int[cols];
        var brightTop = new int[cols];
        var mPtr = (byte*)mask.Data;
        var bPtr = (byte*)bright.Data;
        var mStep = mask.Step();
        var bStep = bright.Step();
        var colStart = left - 45;
        var colEnd = Math.Min(left + 13, cols);
        if (colStart >= colEnd) return null;

        for (var col = left - 80; col < colEnd; col++)
        {
            var mt = rows;
            var bt = rows;
            for (var row = 0; row < rows; row++)
            {
                if (mt == rows && mPtr[row * mStep + col] > 0) mt = row;
                if (bt == rows && bPtr[row * bStep + col] > 0) bt = row;
                if (mt < rows && bt < rows) break;
            }
            top[col] = mt;
            brightTop[col] = bt;
        }

        var baselineSamples = new int[35];
        Array.Copy(top, left - 80, baselineSamples, 0, 35);
        Array.Sort(baselineSamples);
        var baseTop = (double)baselineSamples[17];

        var bestTail = 0.0;
        var bestError = double.MaxValue;
        var columnCount = colEnd - colStart;
        for (var tail = (double)(left - 45); tail < left + 15; tail += 0.5)
        {
            double errorSum = 0;
            for (var col = colStart; col < colEnd; col++)
            {
                var dx = Math.Max(col - tail, 0.0);
                var curve = dx > NoteRadius ? (double)rows
                    : baseTop + NoteRadius - Math.Sqrt(Math.Max(NoteRadius * NoteRadius - dx * dx, 0.0));
                var prediction = Math.Min(curve, brightTop[col]);
                errorSum += Math.Min(Math.Abs(prediction - top[col]), 8.0);
            }
            var meanError = errorSum / columnCount;
            if (meanError < bestError)
            {
                bestError = meanError;
                bestTail = tail;
            }
        }
        return bestError < 2.5 ? RoiLeft + bestTail : null;
    }

    private static unsafe bool OpaqueHead(Mat hsv, Scalar lower, Scalar upper, int satThreshold, double cx, double cy)
    {
        var icx = (int)Math.Round(cx);
        var icy = (int)Math.Round(cy);
        var x0 = Math.Max(0, icx - 30);
        var y0 = Math.Max(0, icy - 30);
        var x1 = Math.Min(hsv.Cols, icx + 31);
        var y1 = Math.Min(hsv.Rows, icy + 31);
        if (x1 <= x0 || y1 <= y0) return false;

        var hsvPtr = (byte*)hsv.Data;
        var hsvStep = hsv.Step();
        var whiteCount = 0;
        var saturations = new List<byte>(512);
        var hMin = (byte)lower.Val0;
        var hMax = (byte)upper.Val0;
        var sMax = (byte)upper.Val1;
        var vMax = (byte)upper.Val2;

        for (var row = y0; row < y1; row++)
        {
            var rowPtr = hsvPtr + row * hsvStep;
            for (var col = x0; col < x1; col++)
            {
                var offset = col * 3;
                var h = rowPtr[offset];
                var s = rowPtr[offset + 1];
                var v = rowPtr[offset + 2];
                if (s <= 30 && v >= 245) whiteCount++;
                if (h >= hMin && h <= hMax && s >= 45 && s <= sMax && v >= 200 && v <= vMax)
                    saturations.Add(s);
            }
        }

        if (whiteCount < 120 || saturations.Count < 300) return false;
        saturations.Sort();
        var quantileIndex = Math.Min(saturations.Count - 1, (int)Math.Floor(0.9 * (saturations.Count - 1)));
        return saturations[quantileIndex] >= satThreshold;
    }

    private static int CountInRange(Mat hsv, Rect region, Scalar lower, Scalar upper)
    {
        var clipped = region.Intersect(new Rect(0, 0, hsv.Cols, hsv.Rows));
        if (clipped.Width <= 0 || clipped.Height <= 0) return 0;
        using var sub = new Mat(hsv, clipped);
        using var mask = new Mat();
        Cv2.InRange(sub, lower, upper, mask);
        return Cv2.CountNonZero(mask);
    }

    private static void SuppressScoreWindow(Mat scores, int x, int y)
    {
        var x0 = Math.Max(0, x - 25);
        var y0 = Math.Max(0, y - 20);
        var x1 = Math.Min(scores.Cols, x + 26);
        var y1 = Math.Min(scores.Rows, y + 21);
        if (x1 > x0 && y1 > y0)
        {
            using var window = new Mat(scores, new Rect(x0, y0, x1 - x0, y1 - y0));
            window.SetTo(Scalar.All(0));
        }
    }

    private static List<Component> FindComponents(Mat mask)
    {
        using var labels = new Mat();
        using var stats = new Mat();
        using var centroids = new Mat();
        if (Cv2.ConnectedComponentsWithStats(mask, labels, stats, centroids) <= 1) return [];
        var statRows = stats.Rows;
        var result = new List<Component>(statRows - 1);
        for (var i = 1; i < statRows; i++)
        {
            result.Add(new(stats.At<int>(i, 0), stats.At<int>(i, 1), stats.At<int>(i, 2),
                stats.At<int>(i, 3), stats.At<int>(i, 4)));
        }
        return result;
    }
}
