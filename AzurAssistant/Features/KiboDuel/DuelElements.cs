using System.IO;
using AzurAssistant.Contracts;
using OpenCvSharp;

namespace AzurAssistant.Features.KiboDuel;

public enum DuelElement
{
    Unknown,
    Fire,
    Water,
    Wood,
    Thunder,
    Ground,
    Wind,
    Ice,
    Light,
    Dark,
    None
}

public static class DuelElementExtensions
{
    public static string ToChineseName(this DuelElement element) => element switch
    {
        DuelElement.Fire => "火",
        DuelElement.Water => "水",
        DuelElement.Wood => "木",
        DuelElement.Thunder => "雷",
        DuelElement.Ground => "地",
        DuelElement.Wind => "风",
        DuelElement.Ice => "冰",
        DuelElement.Light => "光",
        DuelElement.Dark => "暗",
        DuelElement.None => "无",
        _ => "未知"
    };
}

public sealed record DuelElementMatchup(
    double AttackMultiplier,
    double DefenseTakenMultiplier,
    int NetAdvantageScore);

public sealed record DuelRosterMatchupSummary(
    double AverageNetAdvantage,
    int EffectiveTargets,
    int CounteredByTargets,
    int NeutralTargets);

/// <summary>
/// 《蓝色星原：旅谣》官方元素克制表：
/// - 自然七元素（火/水/木/雷/地/风/冰）各有 2 个克制目标与 2 个被克来源（±25%）；
/// - 光与暗互相克制（+25%），但不被彼此或其余七元素克制；
/// - 无属性不参与克制计算（1.0）。
/// </summary>
public static class DuelElementChart
{
    public static bool IsEffective(DuelElement attack, DuelElement defend) => (attack, defend) switch
    {
        (DuelElement.Fire, DuelElement.Ice or DuelElement.Wood) => true,
        (DuelElement.Ice, DuelElement.Wood or DuelElement.Thunder) => true,
        (DuelElement.Wood, DuelElement.Wind or DuelElement.Water) => true,
        (DuelElement.Wind, DuelElement.Ground or DuelElement.Ice) => true,
        (DuelElement.Ground, DuelElement.Thunder or DuelElement.Fire) => true,
        (DuelElement.Thunder, DuelElement.Water or DuelElement.Wind) => true,
        (DuelElement.Water, DuelElement.Fire or DuelElement.Ground) => true,
        (DuelElement.Light, DuelElement.Dark) => true,
        (DuelElement.Dark, DuelElement.Light) => true,
        _ => false
    };

    public static bool IsResisted(DuelElement attack, DuelElement defend) =>
        attack is not (DuelElement.Light or DuelElement.Dark or DuelElement.None or DuelElement.Unknown)
        && defend is not (DuelElement.Light or DuelElement.Dark or DuelElement.None or DuelElement.Unknown)
        && IsEffective(defend, attack);

    public static double EvaluateSingle(DuelElement attack, DuelElement defend)
    {
        if (IsEffective(attack, defend)) return 1.25;
        if (IsResisted(attack, defend)) return 0.75;
        return 1.0;
    }

    public static double EvaluateAttackMultiplier(IReadOnlyList<DuelElement>? attackerElements, IReadOnlyList<DuelElement>? defenderElements)
    {
        if (attackerElements is null || attackerElements.Count == 0
            || defenderElements is null || defenderElements.Count == 0)
            return 1.0;

        var hasValidAtk = false;
        var hasValidDef = false;
        foreach (var d in defenderElements)
        {
            if (d is not (DuelElement.Unknown or DuelElement.None))
            {
                hasValidDef = true;
                break;
            }
        }
        if (!hasValidDef) return 1.0;

        var best = double.NegativeInfinity;
        foreach (var a in attackerElements)
        {
            if (a is DuelElement.Unknown or DuelElement.None) continue;
            hasValidAtk = true;
            var delta = 0.0;
            foreach (var d in defenderElements)
            {
                if (IsEffective(a, d)) delta += 0.25;
                else if (IsResisted(a, d)) delta -= 0.25;
            }
            var mult = Math.Clamp(1.0 + delta, 0.5, 1.5);
            if (mult > best) best = mult;
        }
        return hasValidAtk ? best : 1.0;
    }

    public static DuelElementMatchup EvaluateMatchup(IReadOnlyList<DuelElement>? attacker, IReadOnlyList<DuelElement>? defender)
    {
        var atk = EvaluateAttackMultiplier(attacker, defender);
        var defTaken = EvaluateAttackMultiplier(defender, attacker);
        var net = (int)Math.Round((atk - defTaken) * 4.0);
        return new DuelElementMatchup(atk, defTaken, net);
    }

    public static DuelRosterMatchupSummary EvaluateAgainstRoster(
        IReadOnlyList<DuelElement>? cardElements,
        IReadOnlyList<DuelCardDescriptor>? enemyRoster)
    {
        if (cardElements is null || cardElements.Count == 0 || enemyRoster is null || enemyRoster.Count == 0)
            return new DuelRosterMatchupSummary(0.0, 0, 0, 0);

        var totalNet = 0.0;
        var counted = 0;
        var eff = 0;
        var countered = 0;
        var neutral = 0;

        foreach (var enemy in enemyRoster)
        {
            if (enemy.Elements is not { Count: > 0 } eElems) continue;
            var m = EvaluateMatchup(cardElements, eElems);
            totalNet += m.NetAdvantageScore;
            counted++;
            if (m.NetAdvantageScore > 0) eff++;
            else if (m.NetAdvantageScore < 0) countered++;
            else neutral++;
        }

        return counted == 0
            ? new DuelRosterMatchupSummary(0.0, 0, 0, 0)
            : new DuelRosterMatchupSummary(totalNet / counted, eff, countered, neutral);
    }
}

/// <summary>
/// 奇波属性角标分类器：使用 24×24 内圆掩码的亮度归一化形状 + 高亮符号主色 RGB 双特征匹配，
/// 对主属性与暗底次属性图标均稳健。无模板目录时优雅返回 null。
/// </summary>
public sealed class DuelElementClassifier
{
    private const int CanonicalSize = 24;
    private const double InnerRadiusSq = 8.5 * 8.5;

    private static readonly (int X, int Y)[] MaskCoords = BuildMaskCoords();
    private readonly List<ElementTemplate> _templates;

    private sealed record ElementTemplate(DuelElement Element, double[] ShapeVec, double R, double G, double B, double RgbNorm);

    private DuelElementClassifier(List<ElementTemplate> templates) => _templates = templates;

    public static DuelElementClassifier? TryLoad(string? assetDirectory)
    {
        if (string.IsNullOrWhiteSpace(assetDirectory)) return null;
        var dir = Path.Combine(assetDirectory, "elements");
        if (!Directory.Exists(dir)) return null;

        (string File, DuelElement Element)[] specs =
        [
            ("fire.png", DuelElement.Fire),
            ("water.png", DuelElement.Water),
            ("wood.png", DuelElement.Wood),
            ("thunder.png", DuelElement.Thunder),
            ("ground.png", DuelElement.Ground),
            ("wind.png", DuelElement.Wind),
            ("ice.png", DuelElement.Ice),
            ("light.png", DuelElement.Light),
            ("light-sec.png", DuelElement.Light),
            ("dark.png", DuelElement.Dark)
        ];

        var list = new List<ElementTemplate>(specs.Length);
        foreach (var (file, element) in specs)
        {
            var path = Path.Combine(dir, file);
            if (!File.Exists(path)) continue;
            using var mat = Cv2.ImRead(path, ImreadModes.Color);
            if (mat.Empty()) continue;
            using var resized = mat.Width == CanonicalSize && mat.Height == CanonicalSize
                ? mat.Clone()
                : mat.Resize(new Size(CanonicalSize, CanonicalSize), interpolation: InterpolationFlags.Linear);

            var rgb = new double[MaskCoords.Length * 3];
            for (var i = 0; i < MaskCoords.Length; i++)
            {
                var (x, y) = MaskCoords[i];
                var px = resized.At<Vec3b>(y, x);
                rgb[i * 3] = px.Item2;     // R
                rgb[i * 3 + 1] = px.Item1; // G
                rgb[i * 3 + 2] = px.Item0; // B
            }
            var (shape, mr, mg, mb, _, _) = ExtractFeatures(rgb);
            var norm = Math.Sqrt(mr * mr + mg * mg + mb * mb);
            list.Add(new ElementTemplate(element, shape, mr, mg, mb, norm));
        }

        return list.Count == 0 ? null : new DuelElementClassifier(list);
    }

    public DuelElement[] ClassifyCardElements(
        FrameSnapshot frame,
        int priCx,
        int priCy,
        int priRadius,
        int searchRx,
        int searchRy,
        int secDyOffset,
        int secRadius)
    {
        var pri = FindBestBadge(frame, priCx, priCy, searchRx, searchRy, priRadius, isSecondary: false);
        var hasPri = pri.Element != DuelElement.Unknown && pri.Score >= 0.48;

        var secAnchorX = hasPri ? pri.X : priCx;
        var secAnchorY = (hasPri ? pri.Y : priCy) + secDyOffset;
        var sec = FindBestBadge(frame, secAnchorX, secAnchorY, 5, 5, secRadius, isSecondary: true);
        var hasSec = sec.Element != DuelElement.Unknown
            && sec.Score >= 0.61
            && sec.ShapeSim >= 0.46
            && (!hasPri || sec.Element != pri.Element);

        if (hasPri && hasSec) return [pri.Element, sec.Element];
        if (hasPri) return [pri.Element];
        if (hasSec) return [sec.Element];
        return [];
    }

    private (DuelElement Element, double Score, double ShapeSim, int X, int Y) FindBestBadge(
        FrameSnapshot frame, int cx0, int cy0, int rx, int ry, int baseRadius, bool isSecondary)
    {
        var bestElem = DuelElement.Unknown;
        var bestScore = -1.0;
        var bestShape = 0.0;
        var bestX = cx0;
        var bestY = cy0;
        var rgbBuf = new double[MaskCoords.Length * 3];

        var maxHalf = isSecondary ? baseRadius + 2 : baseRadius + 1;
        for (var half = baseRadius - 1; half <= maxHalf; half++)
        {
            if (half < 6) continue;
            var yMin = Math.Max(half, cy0 - ry);
            var yMax = Math.Min(frame.Height - half, cy0 + ry);
            var xMin = Math.Max(half, cx0 - rx);
            var xMax = Math.Min(frame.Width - half, cx0 + rx);
            for (var cy = yMin; cy <= yMax; cy += 2)
            {
                for (var cx = xMin; cx <= xMax; cx += 2)
                {
                    SamplePatchToMaskRgb(frame, cx, cy, half, rgbBuf);
                    var (elem, score, shapeSim) = ScoreMaskRgb(rgbBuf, isSecondary);
                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestShape = shapeSim;
                        bestElem = elem;
                        bestX = cx;
                        bestY = cy;
                    }
                }
            }
        }
        return (bestElem, bestScore, bestShape, bestX, bestY);
    }

    private (DuelElement Element, double Score, double ShapeSim) ScoreMaskRgb(double[] rgbBuf, bool isSecondary)
    {
        var (shape, mr, mg, mb, darkBg, contrast) = ExtractFeatures(rgbBuf);
        if (darkBg > (isSecondary ? 125.0 : 145.0) || contrast < (isSecondary ? 36.0 : 32.0))
            return (DuelElement.Unknown, -1.0, 0.0);

        var sn = Math.Sqrt(mr * mr + mg * mg + mb * mb) + 1e-5;
        var bestElem = DuelElement.Unknown;
        var bestScore = -1.0;
        var bestShape = 0.0;

        foreach (var tpl in _templates)
        {
            var shapeSim = 0.0;
            for (var i = 0; i < shape.Length; i++)
                shapeSim += shape[i] * tpl.ShapeVec[i];

            var dr = mr - tpl.R;
            var dg = mg - tpl.G;
            var db = mb - tpl.B;
            var colorDist = Math.Sqrt(dr * dr + dg * dg + db * db);
            var colorCos = (mr * tpl.R + mg * tpl.G + mb * tpl.B) / (sn * (tpl.RgbNorm + 1e-5));

            var comb = 0.55 * shapeSim + 0.45 * (1.0 - colorDist / 150.0);
            if (colorCos < 0.90) comb -= 0.25;

            if (comb > bestScore)
            {
                bestScore = comb;
                bestShape = shapeSim;
                bestElem = tpl.Element;
            }
        }
        return (bestElem, bestScore, bestShape);
    }

    private static (double[] Shape, double MeanR, double MeanG, double MeanB, double DarkBg, double Contrast) ExtractFeatures(double[] rgbBuf)
    {
        var n = MaskCoords.Length;
        var lum = new double[n];
        var sumLum = 0.0;
        for (var i = 0; i < n; i++)
        {
            var r = rgbBuf[i * 3];
            var g = rgbBuf[i * 3 + 1];
            var b = rgbBuf[i * 3 + 2];
            var l = 0.299 * r + 0.587 * g + 0.114 * b;
            lum[i] = l;
            sumLum += l;
        }
        var meanLum = sumLum / n;
        var shape = new double[n];
        var normSq = 0.0;
        for (var i = 0; i < n; i++)
        {
            var d = lum[i] - meanLum;
            shape[i] = d;
            normSq += d * d;
        }
        var norm = Math.Sqrt(normSq);
        if (norm > 1e-4)
        {
            for (var i = 0; i < n; i++) shape[i] /= norm;
        }

        var sorted = (double[])lum.Clone();
        Array.Sort(sorted);
        var p20 = Percentile(sorted, 0.20);
        var p25 = Percentile(sorted, 0.25);
        var p72 = Percentile(sorted, 0.72);
        var p92 = Percentile(sorted, 0.92);

        double sr = 0, sg = 0, sb = 0;
        var count = 0;
        for (var i = 0; i < n; i++)
        {
            if (lum[i] < p72) continue;
            sr += rgbBuf[i * 3];
            sg += rgbBuf[i * 3 + 1];
            sb += rgbBuf[i * 3 + 2];
            count++;
        }
        if (count == 0) count = 1;
        return (shape, sr / count, sg / count, sb / count, p25, p92 - p20);
    }

    private static double Percentile(double[] sorted, double p)
    {
        if (sorted.Length == 0) return 0;
        var pos = p * (sorted.Length - 1);
        var lo = (int)Math.Floor(pos);
        var hi = Math.Min(sorted.Length - 1, lo + 1);
        var frac = pos - lo;
        return sorted[lo] * (1.0 - frac) + sorted[hi] * frac;
    }

    private static void SamplePatchToMaskRgb(FrameSnapshot frame, int cx, int cy, int half, double[] dstRgb)
    {
        var src = frame.Pixels.Span;
        var stride = frame.Stride;
        var maxX = frame.Width - 1;
        var maxY = frame.Height - 1;
        var x0 = cx - half;
        var y0 = cy - half;
        var span = half * 2.0;
        var scale = span / CanonicalSize;

        for (var i = 0; i < MaskCoords.Length; i++)
        {
            var (mx, my) = MaskCoords[i];
            var fx = x0 + (mx + 0.5) * scale - 0.5;
            var fy = y0 + (my + 0.5) * scale - 0.5;
            var ix = Math.Clamp((int)Math.Floor(fx), 0, maxX);
            var iy = Math.Clamp((int)Math.Floor(fy), 0, maxY);
            var ix1 = Math.Min(maxX, ix + 1);
            var iy1 = Math.Min(maxY, iy + 1);
            var dx = Math.Clamp(fx - ix, 0.0, 1.0);
            var dy = Math.Clamp(fy - iy, 0.0, 1.0);

            var o00 = iy * stride + ix * 4;
            var o10 = iy * stride + ix1 * 4;
            var o01 = iy1 * stride + ix * 4;
            var o11 = iy1 * stride + ix1 * 4;

            var w00 = (1.0 - dx) * (1.0 - dy);
            var w10 = dx * (1.0 - dy);
            var w01 = (1.0 - dx) * dy;
            var w11 = dx * dy;

            dstRgb[i * 3] = src[o00 + 2] * w00 + src[o10 + 2] * w10 + src[o01 + 2] * w01 + src[o11 + 2] * w11;
            dstRgb[i * 3 + 1] = src[o00 + 1] * w00 + src[o10 + 1] * w10 + src[o01 + 1] * w01 + src[o11 + 1] * w11;
            dstRgb[i * 3 + 2] = src[o00] * w00 + src[o10] * w10 + src[o01] * w01 + src[o11] * w11;
        }
    }

    private static (int X, int Y)[] BuildMaskCoords()
    {
        var coords = new List<(int, int)>();
        for (var y = 0; y < CanonicalSize; y++)
        {
            for (var x = 0; x < CanonicalSize; x++)
            {
                var dx = x - 11.5;
                var dy = y - 11.5;
                if (dx * dx + dy * dy <= InnerRadiusSq)
                    coords.Add((x, y));
            }
        }
        return coords.ToArray();
    }
}
