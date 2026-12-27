using AzurAssistant.Contracts;

namespace AzurAssistant.Features.KiboDuel;

public enum PaletteMaskMode
{
    Card,
    EnemyMiniHud,
    AllyMiniHud
}

/// <summary>
/// 纯像素卡牌指纹计算器：不依赖 WPF/OpenCV，可在无头仿真与实机识别间共用。
/// 使用 8×6 网格下采样平均 RGB 并做零均值单位化，以及 23-bin Bhattacharyya HSV+V 调色板直方图。
/// </summary>
public static class DuelDeckFingerprinter
{
    public const int GridW = 8;
    public const int GridH = 6;
    public const int VectorLength = GridW * GridH * 3;
    public const int HueBins = 18;
    public const int ValueBins = 5;
    public const int PaletteLength = HueBins + ValueBins;

    public static float[]? Compute(FrameSnapshot frame, KiboDuelRegion region)
    {
        if (region.Width < GridW || region.Height < GridH) return null;
        var x0 = Math.Clamp(region.X, 0, frame.Width - 1);
        var y0 = Math.Clamp(region.Y, 0, frame.Height - 1);
        var x1 = Math.Clamp(region.Right, x0 + 1, frame.Width);
        var y1 = Math.Clamp(region.Bottom, y0 + 1, frame.Height);
        var w = x1 - x0;
        var h = y1 - y0;
        if (w < GridW || h < GridH) return null;

        var pixels = frame.Pixels.Span;
        var stride = frame.Stride;
        var vec = new float[VectorLength];
        double sum = 0;
        var idx = 0;
        for (var gy = 0; gy < GridH; gy++)
        {
            var sy0 = y0 + gy * h / GridH;
            var sy1 = Math.Max(sy0 + 1, y0 + (gy + 1) * h / GridH);
            for (var gx = 0; gx < GridW; gx++)
            {
                var sx0 = x0 + gx * w / GridW;
                var sx1 = Math.Max(sx0 + 1, x0 + (gx + 1) * w / GridW);
                double sr = 0, sg = 0, sb = 0;
                var count = 0;
                for (var y = sy0; y < sy1; y++)
                {
                    var row = y * stride;
                    for (var x = sx0; x < sx1; x++)
                    {
                        var off = row + x * 4;
                        sb += pixels[off];
                        sg += pixels[off + 1];
                        sr += pixels[off + 2];
                        count++;
                    }
                }
                if (count == 0) count = 1;
                var r = (float)(sr / count);
                var g = (float)(sg / count);
                var b = (float)(sb / count);
                vec[idx++] = r;
                vec[idx++] = g;
                vec[idx++] = b;
                sum += r + g + b;
            }
        }
        var mean = (float)(sum / VectorLength);
        double normSq = 0;
        for (var i = 0; i < vec.Length; i++)
        {
            vec[i] -= mean;
            normSq += vec[i] * vec[i];
        }
        var norm = (float)Math.Sqrt(normSq);
        if (norm < 1e-4f) return null;
        for (var i = 0; i < vec.Length; i++) vec[i] /= norm;
        return vec;
    }

    public static double CosineSimilarity(float[]? a, float[]? b)
    {
        if (a is null || b is null || a.Length != b.Length || a.Length == 0) return -1;
        double dot = 0;
        for (var i = 0; i < a.Length; i++) dot += a[i] * b[i];
        return dot;
    }

    public static DuelCardDescriptor? MatchBest(float[]? signature, IReadOnlyList<DuelCardDescriptor> roster, double minSimilarity = 0.58)
    {
        if (signature is null || roster.Count == 0) return null;
        DuelCardDescriptor? best = null;
        var bestScore = minSimilarity;
        for (var i = 0; i < roster.Count; i++)
        {
            var score = CosineSimilarity(signature, roster[i].PortraitSignature);
            if (score > bestScore)
            {
                bestScore = score;
                best = roster[i];
            }
        }
        return best;
    }

    public static float[]? ComputePalette(FrameSnapshot frame, KiboDuelRegion region, PaletteMaskMode mode)
    {
        if (region.Width < 4 || region.Height < 4) return null;
        var x0 = Math.Clamp(region.X, 0, frame.Width - 1);
        var y0 = Math.Clamp(region.Y, 0, frame.Height - 1);
        var x1 = Math.Clamp(region.Right, x0 + 1, frame.Width);
        var y1 = Math.Clamp(region.Bottom, y0 + 1, frame.Height);
        var w = x1 - x0;
        var h = y1 - y0;
        if (w < 4 || h < 4) return null;

        var pixels = frame.Pixels.Span;
        var stride = frame.Stride;

        double bgR = 0, bgG = 0, bgB = 0;
        var hasBgSample = mode == PaletteMaskMode.AllyMiniHud;
        if (hasBgSample)
        {
            var sampleR = new List<byte>(24);
            var sampleG = new List<byte>(24);
            var sampleB = new List<byte>(24);
            var cornerH = Math.Min(3, h);
            var cornerW = Math.Min(4, w);
            for (var sy = 0; sy < cornerH; sy++)
            {
                var row = (y0 + sy) * stride;
                for (var sx = 0; sx < cornerW; sx++)
                {
                    var offL = row + (x0 + sx) * 4;
                    sampleB.Add(pixels[offL]);
                    sampleG.Add(pixels[offL + 1]);
                    sampleR.Add(pixels[offL + 2]);

                    var offR = row + (x1 - 1 - sx) * 4;
                    sampleB.Add(pixels[offR]);
                    sampleG.Add(pixels[offR + 1]);
                    sampleR.Add(pixels[offR + 2]);
                }
            }
            sampleR.Sort();
            sampleG.Sort();
            sampleB.Sort();
            var mid = sampleR.Count / 2;
            bgR = sampleR[mid];
            bgG = sampleG[mid];
            bgB = sampleB[mid];
        }

        var hist = new double[PaletteLength];
        var fallbackHist = new double[PaletteLength];
        var validCount = 0;

        for (var ly = 0; ly < h; ly++)
        {
            var row = (y0 + ly) * stride;
            var dyNorm = mode == PaletteMaskMode.Card ? (ly - h * 0.48) / Math.Max(1.0, h * 0.42) : 0.0;
            for (var lx = 0; lx < w; lx++)
            {
                var off = row + (x0 + lx) * 4;
                var b = pixels[off];
                var g = pixels[off + 1];
                var r = pixels[off + 2];

                var mx = Math.Max(r, Math.Max(g, b));
                var mn = Math.Min(r, Math.Min(g, b));
                var df = mx - mn;
                var v = mx / 255.0;
                var s = mx > 0 ? (double)df / mx : 0.0;

                double hue = 0.0;
                if (df > 0)
                {
                    if (mx == r) hue = (g - b) / (double)df;
                    else if (mx == g) hue = (b - r) / (double)df + 2.0;
                    else hue = (r - g) / (double)df + 4.0;
                    hue = ((hue % 6.0) + 6.0) % 6.0 / 6.0;
                }

                var wSp = mode == PaletteMaskMode.Card
                    ? Math.Exp(-0.5 * (Math.Pow((lx - w * 0.5) / Math.Max(1.0, w * 0.42), 2.0) + dyNorm * dyNorm))
                    : 1.0;

                int bin;
                double weight;
                if (s >= 0.20)
                {
                    bin = Math.Clamp((int)(hue * HueBins), 0, HueBins - 1);
                    weight = wSp * (0.4 + s);
                }
                else
                {
                    var ab = Math.Clamp((int)(v * ValueBins), 0, ValueBins - 1);
                    bin = HueBins + ab;
                    weight = wSp * (ab == ValueBins - 1 ? 0.22 : (ab == 0 ? 0.70 : 0.35));
                }

                fallbackHist[bin] += weight;

                var isValid = true;
                if (mode == PaletteMaskMode.EnemyMiniHud)
                {
                    if (r < 155 && g < 105 && b < 95 && (r - b) >= 14 && (r - g) >= 10) isValid = false;
                    else if (mx < 45 && s > 0.15) isValid = false;
                }
                else if (hasBgSample)
                {
                    var l1 = (Math.Abs(r - bgR) + Math.Abs(g - bgG) + Math.Abs(b - bgB)) / 3.0;
                    if (l1 <= 22.0) isValid = false;
                }

                if (isValid)
                {
                    hist[bin] += weight;
                    validCount++;
                }
            }
        }

        var chosen = validCount >= 16 ? hist : fallbackHist;
        var sum = 0.0;
        for (var i = 0; i < chosen.Length; i++) sum += chosen[i];
        if (sum < 1e-5) return null;

        var sig = new float[PaletteLength];
        for (var i = 0; i < PaletteLength; i++)
            sig[i] = (float)Math.Sqrt(chosen[i] / sum);
        return sig;
    }

    public static DuelCardDescriptor? MatchBestActiveUnit(
        float[]? gridSig,
        float[]? paletteSig,
        IReadOnlyList<DuelCardDescriptor> roster,
        IReadOnlySet<int>? usedRosterIndices = null,
        double minScore = 0.55)
    {
        if (roster.Count == 0) return null;

        var hasPaletteRoster = paletteSig is not null && roster.Any(c => c.PaletteSignature is not null);
        if (!hasPaletteRoster)
            return MatchBest(gridSig, roster, minSimilarity: 0.50);

        DuelCardDescriptor? best = null;
        var bestScore = minScore;
        DuelCardDescriptor? bestAny = null;
        var bestAnyScore = minScore;

        for (var i = 0; i < roster.Count; i++)
        {
            var card = roster[i];
            if (card.PaletteSignature is not { } cp || cp.Length != paletteSig!.Length) continue;
            var score = 0.0;
            for (var k = 0; k < cp.Length; k++) score += paletteSig[k] * cp[k];
            if (gridSig is not null && card.PortraitSignature is not null)
                score += 0.08 * Math.Max(0.0, CosineSimilarity(gridSig, card.PortraitSignature));

            if (score > bestAnyScore)
            {
                bestAnyScore = score;
                bestAny = card;
            }
            if (usedRosterIndices is not null && card.RosterIndex >= 0 && usedRosterIndices.Contains(card.RosterIndex))
                continue;
            if (score > bestScore)
            {
                bestScore = score;
                best = card;
            }
        }
        return best ?? bestAny;
    }

    public static DuelCardDescriptor?[] MatchActiveUnitsOptimal(
        IReadOnlyList<RawActiveUnit> units,
        IReadOnlyList<DuelCardDescriptor> roster,
        IReadOnlySet<int>? deadRosterIndices = null,
        double minScore = 0.55)
    {
        var result = new DuelCardDescriptor?[units.Count];
        if (units.Count == 0 || roster.Count == 0) return result;

        var hasPalette = units.Any(u => u.PaletteSignature is not null) && roster.Any(c => c.PaletteSignature is not null);
        if (!hasPalette)
        {
            for (var i = 0; i < units.Count; i++)
                result[i] = MatchBest(units[i].PortraitSignature, roster, minSimilarity: 0.50);
            return result;
        }

        var uCount = units.Count;
        var rCount = roster.Count;
        var scores = new double[uCount, rCount];
        var allowed = new bool[rCount];
        for (var r = 0; r < rCount; r++)
        {
            var card = roster[r];
            allowed[r] = deadRosterIndices is null || card.RosterIndex < 0 || !deadRosterIndices.Contains(card.RosterIndex);
            for (var u = 0; u < uCount; u++)
            {
                var unit = units[u];
                if (unit.PaletteSignature is not { } up || card.PaletteSignature is not { } cp || up.Length != cp.Length)
                {
                    scores[u, r] = -1.0;
                    continue;
                }
                var dot = 0.0;
                for (var k = 0; k < cp.Length; k++) dot += up[k] * cp[k];
                if (unit.PortraitSignature is not null && card.PortraitSignature is not null)
                    dot += 0.08 * Math.Max(0.0, CosineSimilarity(unit.PortraitSignature, card.PortraitSignature));
                scores[u, r] = dot;
            }
        }

        var bestAssign = new int[uCount];
        Array.Fill(bestAssign, -1);
        var bestTotal = -1.0;
        var bestCount = -1;
        var current = new int[uCount];
        var used = new bool[rCount];

        void Search(int idx, double total, int assigned)
        {
            if (idx == uCount)
            {
                if (assigned > bestCount || (assigned == bestCount && total > bestTotal))
                {
                    bestCount = assigned;
                    bestTotal = total;
                    Array.Copy(current, bestAssign, uCount);
                }
                return;
            }

            // Option 1: assign an allowed distinct roster card >= minScore
            for (var r = 0; r < rCount; r++)
            {
                if (used[r] || !allowed[r] || scores[idx, r] < minScore) continue;
                used[r] = true;
                current[idx] = r;
                Search(idx + 1, total + scores[idx, r], assigned + 1);
                used[r] = false;
            }

            // Option 2: leave unassigned
            current[idx] = -1;
            Search(idx + 1, total, assigned);
        }

        Search(0, 0.0, 0);

        for (var u = 0; u < uCount; u++)
        {
            if (bestAssign[u] >= 0)
            {
                result[u] = roster[bestAssign[u]];
            }
            else if (deadRosterIndices is { Count: > 0 })
            {
                // Fallback only if dead mask excluded every viable candidate
                var fbIdx = -1;
                var fbScore = minScore;
                for (var r = 0; r < rCount; r++)
                {
                    if (Array.IndexOf(bestAssign, r) >= 0) continue;
                    if (scores[u, r] > fbScore)
                    {
                        fbScore = scores[u, r];
                        fbIdx = r;
                    }
                }
                if (fbIdx >= 0) result[u] = roster[fbIdx];
            }
        }
        return result;
    }
}
