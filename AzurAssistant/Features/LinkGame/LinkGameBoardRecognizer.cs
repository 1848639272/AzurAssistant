using AzurAssistant.Contracts;

namespace AzurAssistant.Features.LinkGame;

/// <summary>
/// Dynamically detects tile grid geometry and clusters identical sprites without requiring per-kibo templates.
/// Invariant to white normal faces, light-mint hover faces, and deep-teal clicked faces.
/// </summary>
public sealed class LinkGameBoardRecognizer
{
    private const int SpatialGridSize = 12;
    private const int SpatialLength = SpatialGridSize * SpatialGridSize * 3;
    private const int HistogramLength = 64; // 4x4x4 RGB bins
    private const double ClusterThreshold = 0.30;
    private const double OddClusterMergeThreshold = 0.42;

    private readonly record struct TileSample(int Row, int Col, ClientPoint Center, bool IsSelected, bool IsHovered,
        double[] Spatial, double[] Histogram);

    public LinkBoardSnapshot? Recognize(FrameSnapshot frame, LinkGridGeometry? cachedGrid = null)
    {
        if (frame.Width != LinkGameLayout.ReferenceWidth || frame.Height != LinkGameLayout.ReferenceHeight)
            return null;

        var grid = cachedGrid ?? InferGrid(frame);
        if (grid is null) return null;

        var samples = ExtractSamples(frame, grid);
        if (samples.Count == 0)
            return new LinkBoardSnapshot(grid, [], CreateEmptyGrid(grid.Rows, grid.Cols));

        var typeIds = ClusterSamples(samples);
        var typeGrid = CreateEmptyGrid(grid.Rows, grid.Cols);
        var tiles = new List<LinkTile>(samples.Count);
        for (var i = 0; i < samples.Count; i++)
        {
            var s = samples[i];
            typeGrid[s.Row, s.Col] = typeIds[i];
            tiles.Add(new LinkTile(s.Row, s.Col, typeIds[i], s.Center, s.IsSelected, s.IsHovered));
        }
        return new LinkBoardSnapshot(grid, tiles, typeGrid);
    }

    /// <summary>
    /// Infers grid rows/columns and pitch from white/mint/teal tile faces inside the wooden board.
    /// Splits runs that merged due to hover/click outer glow so hovered/selected tiles never distort grid sizing.
    /// </summary>
    public static LinkGridGeometry? InferGrid(FrameSnapshot frame)
    {
        const int xMin = LinkGameLayout.BoardLeft;
        const int xMax = LinkGameLayout.BoardRight;
        const int yMin = LinkGameLayout.BoardTop;
        const int yMax = LinkGameLayout.BoardBottom;
        var width = xMax - xMin;
        var height = yMax - yMin;

        var xProj = new int[width];
        var yProj = new int[height];
        var pixels = frame.Pixels.Span;
        var stride = frame.Stride;

        for (var y = yMin; y < yMax; y++)
        {
            var row = y * stride;
            var ry = y - yMin;
            for (var x = xMin; x < xMax; x++)
            {
                var i = row + x * 4;
                if (IsAnyTileFace(pixels[i + 2], pixels[i + 1], pixels[i]))
                {
                    xProj[x - xMin]++;
                    yProj[ry]++;
                }
            }
        }

        var xSlots = ExtractSlots(xProj, xMin);
        var ySlots = ExtractSlots(yProj, yMin);
        if (xSlots.Count < 2 || ySlots.Count < 2) return null;

        var xCenters = xSlots.Select(s => (s.Start + s.End) / 2.0).ToArray();
        var yCenters = ySlots.Select(s => (s.Start + s.End) / 2.0).ToArray();

        var stepX = EstimatePitch(xCenters);
        var stepY = EstimatePitch(yCenters);
        if (stepX is < 35 or > 140 || stepY is < 35 or > 140) return null;

        var cols = (int)Math.Round((xCenters[^1] - xCenters[0]) / stepX) + 1;
        var rows = (int)Math.Round((yCenters[^1] - yCenters[0]) / stepY) + 1;
        if (cols is < 2 or > 16 || rows is < 2 or > 12) return null;

        // Refine span pitch across full board width/height to eliminate rounding drift.
        if (cols > 1) stepX = (xCenters[^1] - xCenters[0]) / (cols - 1);
        if (rows > 1) stepY = (yCenters[^1] - yCenters[0]) / (rows - 1);

        var tileW = (int)Math.Round(Median(xSlots.Select(s => (double)(s.End - s.Start + 1)).ToArray()));
        var tileH = (int)Math.Round(Median(ySlots.Select(s => (double)(s.End - s.Start + 1)).ToArray()));
        if (tileW is < 30 or > 120 || tileH is < 30 or > 120) return null;

        return new LinkGridGeometry(rows, cols, xCenters[0], yCenters[0], stepX, stepY, tileW, tileH);
    }

    private static List<TileSample> ExtractSamples(FrameSnapshot frame, LinkGridGeometry grid)
    {
        var pixels = frame.Pixels.Span;
        var stride = frame.Stride;
        var result = new List<TileSample>(grid.Rows * grid.Cols);

        for (var r = 0; r < grid.Rows; r++)
        {
            for (var c = 0; c < grid.Cols; c++)
            {
                var (left, top, tileW, tileH) = grid.GetCellRect(r, c);
                if (left < 0 || top < 0 || left + tileW >= frame.Width || top + tileH >= frame.Height)
                    continue;

                // 1. Distinguish occupied tile from wooden tan board background.
                long bgDiffSum = 0;
                var bgSamples = 0;
                for (var y = top; y < top + tileH; y += 2)
                {
                    var row = y * stride;
                    for (var x = left; x < left + tileW; x += 2)
                    {
                        var i = row + x * 4;
                        bgDiffSum += Math.Abs(pixels[i + 2] - LinkGameLayout.BoardBgR)
                            + Math.Abs(pixels[i + 1] - LinkGameLayout.BoardBgG)
                            + Math.Abs(pixels[i] - LinkGameLayout.BoardBgB);
                        bgSamples += 3;
                    }
                }
                if ((double)bgDiffSum / Math.Max(1, bgSamples) <= 20.0) continue;

                // 2. Detect clicked (deep teal) vs hovered (light mint) state from the 4 tile face corners.
                var (isSelected, isHovered) = DetectFaceState(pixels, stride, left, top, tileW, tileH);

                // 3. Extract mint/teal-invariant 12x12 RGB thumbnail + 4x4x4 foreground color histogram.
                var insetX = Math.Max(4, tileW / 14);
                var insetY = Math.Max(4, tileH / 14);
                var innerLeft = left + insetX;
                var innerTop = top + insetY;
                var innerW = Math.Max(12, tileW - insetX * 2);
                var innerH = Math.Max(12, tileH - insetY * 2);

                var spatial = new double[SpatialLength];
                var spatialCounts = new int[SpatialGridSize * SpatialGridSize];
                var hist = new double[HistogramLength];
                var fgCount = 0;

                for (var dy = 0; dy < innerH; dy++)
                {
                    var row = (innerTop + dy) * stride;
                    var by = dy * SpatialGridSize / innerH;
                    for (var dx = 0; dx < innerW; dx++)
                    {
                        var i = row + (innerLeft + dx) * 4;
                        int b = pixels[i], g = pixels[i + 1], red = pixels[i + 2];
                        var bx = dx * SpatialGridSize / innerW;
                        var cellIndex = by * SpatialGridSize + bx;
                        spatialCounts[cellIndex]++;

                        var isFace = IsAnyTileFace(red, g, b);
                        var spOffset = cellIndex * 3;
                        if (isFace)
                        {
                            spatial[spOffset] += 255.0;
                            spatial[spOffset + 1] += 255.0;
                            spatial[spOffset + 2] += 255.0;
                        }
                        else
                        {
                            spatial[spOffset] += red;
                            spatial[spOffset + 1] += g;
                            spatial[spOffset + 2] += b;

                            var bin = ((red >> 6) << 4) | ((g >> 6) << 2) | (b >> 6);
                            hist[bin]++;
                            fgCount++;
                        }
                    }
                }

                for (var cell = 0; cell < SpatialGridSize * SpatialGridSize; cell++)
                {
                    var denom = Math.Max(1, spatialCounts[cell]) * 255.0;
                    var offset = cell * 3;
                    spatial[offset] /= denom;
                    spatial[offset + 1] /= denom;
                    spatial[offset + 2] /= denom;
                }

                if (fgCount > 0)
                {
                    for (var bin = 0; bin < HistogramLength; bin++) hist[bin] /= fgCount;
                }

                result.Add(new TileSample(r, c, grid.GetCellCenter(r, c), isSelected, isHovered, spatial, hist));
            }
        }

        return result;
    }

    private static (bool IsSelected, bool IsHovered) DetectFaceState(ReadOnlySpan<byte> pixels, int stride,
        int left, int top, int tileW, int tileH)
    {
        var rValues = new List<int>(144);
        var gValues = new List<int>(144);
        var bValues = new List<int>(144);

        static void SampleCorner(ReadOnlySpan<byte> buf, int rowStride, int xStart, int yStart,
            List<int> rs, List<int> gs, List<int> bs)
        {
            for (var y = yStart; y < yStart + 6; y++)
            {
                var row = y * rowStride;
                for (var x = xStart; x < xStart + 6; x++)
                {
                    var i = row + x * 4;
                    bs.Add(buf[i]);
                    gs.Add(buf[i + 1]);
                    rs.Add(buf[i + 2]);
                }
            }
        }

        SampleCorner(pixels, stride, left + 4, top + 4, rValues, gValues, bValues);
        SampleCorner(pixels, stride, left + tileW - 10, top + 4, rValues, gValues, bValues);
        SampleCorner(pixels, stride, left + 4, top + tileH - 10, rValues, gValues, bValues);
        SampleCorner(pixels, stride, left + tileW - 10, top + tileH - 10, rValues, gValues, bValues);

        rValues.Sort();
        gValues.Sort();
        bValues.Sort();
        var mid = rValues.Count / 2;
        int r = rValues[mid], g = gValues[mid], b = bValues[mid];

        // Clicked state (click.png): deep teal RGB ~(125, 227, 177).
        var isSelected = g > 195 && g - r > 55 && b > 145;
        // Hover state (gogogo.png): light mint RGB ~(203, 252, 228).
        var isHovered = !isSelected && g > 230 && g - r > 15 && b > 205;
        return (isSelected, isHovered);
    }

    private static int[] ClusterSamples(IReadOnlyList<TileSample> samples)
    {
        var n = samples.Count;
        var dist = new double[n, n];
        for (var i = 0; i < n; i++)
        {
            for (var j = i + 1; j < n; j++)
            {
                var d = ComputeDistance(samples[i], samples[j]);
                dist[i, j] = dist[j, i] = d;
            }
        }

        var typeIds = new int[n];
        Array.Fill(typeIds, -1);
        var clusters = new List<List<int>>();
        var queue = new Queue<int>();

        for (var i = 0; i < n; i++)
        {
            if (typeIds[i] >= 0) continue;
            var id = clusters.Count;
            var members = new List<int> { i };
            typeIds[i] = id;
            queue.Enqueue(i);
            while (queue.Count > 0)
            {
                var u = queue.Dequeue();
                for (var v = 0; v < n; v++)
                {
                    if (typeIds[v] >= 0 || dist[u, v] >= ClusterThreshold) continue;
                    typeIds[v] = id;
                    members.Add(v);
                    queue.Enqueue(v);
                }
            }
            clusters.Add(members);
        }

        // Safety net: if an outlier lighting shift split a single tile into an odd-sized cluster,
        // merge the closest pair of odd clusters only if their distance is still far below inter-species distance.
        while (true)
        {
            int bestA = -1, bestB = -1;
            var bestDist = OddClusterMergeThreshold;
            for (var a = 0; a < clusters.Count; a++)
            {
                if ((clusters[a].Count & 1) == 0) continue;
                for (var b = a + 1; b < clusters.Count; b++)
                {
                    if ((clusters[b].Count & 1) == 0) continue;
                    var pairMin = double.MaxValue;
                    foreach (var u in clusters[a])
                        foreach (var v in clusters[b])
                            if (dist[u, v] < pairMin) pairMin = dist[u, v];
                    if (pairMin < bestDist)
                    {
                        bestDist = pairMin;
                        bestA = a;
                        bestB = b;
                    }
                }
            }
            if (bestA < 0) break;
            foreach (var v in clusters[bestB])
            {
                typeIds[v] = bestA;
                clusters[bestA].Add(v);
            }
            clusters[bestB].Clear();
        }

        return typeIds;
    }

    private static double ComputeDistance(TileSample a, TileSample b)
    {
        double spatialSum = 0;
        for (var i = 0; i < SpatialLength; i++)
            spatialSum += Math.Abs(a.Spatial[i] - b.Spatial[i]);
        double histSum = 0;
        for (var i = 0; i < HistogramLength; i++)
            histSum += Math.Abs(a.Histogram[i] - b.Histogram[i]);
        return (spatialSum / SpatialLength) * 2.0 + histSum * 0.5;
    }

    private static bool IsAnyTileFace(int r, int g, int b)
    {
        // Normal white tile face.
        if (r > 235 && g > 235 && b > 225) return true;
        // Hover light-mint tile face.
        if (g > 230 && b > 205 && r > 180 && g - r > 15 && g - b > 8) return true;
        // Clicked deep-teal tile face.
        return g > 190 && b > 145 && r is > 95 and < 200 && g - r > 55 && g - b > 25;
    }

    private static List<(int Start, int End)> ExtractSlots(int[] projection, int offset)
    {
        var rawRuns = new List<(int Start, int End)>();
        var inRun = false;
        var start = 0;
        for (var i = 0; i < projection.Length; i++)
        {
            if (projection[i] >= 35 && !inRun)
            {
                inRun = true;
                start = i;
            }
            else if (projection[i] < 35 && inRun)
            {
                inRun = false;
                if (i - start >= 35) rawRuns.Add((start, i - 1));
            }
        }
        if (inRun && projection.Length - start >= 35) rawRuns.Add((start, projection.Length - 1));
        if (rawRuns.Count == 0) return [];

        var minLen = rawRuns.Min(run => run.End - run.Start + 1);
        var baseTileSize = Median(rawRuns.Select(run => (double)(run.End - run.Start + 1))
            .Where(len => len <= minLen * 1.35).ToArray());

        var slots = new List<(int Start, int End)>();
        foreach (var (a, b) in rawRuns)
        {
            var len = b - a + 1;
            var count = Math.Max(1, (int)Math.Round(len / (baseTileSize + 7.0)));
            if (count == 1)
            {
                if (len > baseTileSize + 4)
                {
                    var mid = (a + b) / 2.0;
                    slots.Add(((int)Math.Round(mid - baseTileSize / 2.0) + offset,
                        (int)Math.Round(mid + baseTileSize / 2.0) + offset));
                }
                else
                {
                    slots.Add((a + offset, b + offset));
                }
            }
            else
            {
                var step = (double)len / count;
                for (var k = 0; k < count; k++)
                {
                    var sa = a + k * step;
                    var sb = a + (k + 1) * step - 1;
                    var mid = (sa + sb) / 2.0;
                    slots.Add(((int)Math.Round(mid - baseTileSize / 2.0) + offset,
                        (int)Math.Round(mid + baseTileSize / 2.0) + offset));
                }
            }
        }
        return slots;
    }

    private static double EstimatePitch(double[] centers)
    {
        if (centers.Length < 2) return 0;
        var diffs = new double[centers.Length - 1];
        for (var i = 0; i < diffs.Length; i++) diffs[i] = centers[i + 1] - centers[i];
        var minDiff = diffs.Min();
        var adjacent = diffs.Where(d => d < minDiff * 1.4).ToArray();
        return adjacent.Length > 0 ? Median(adjacent) : minDiff;
    }

    private static double Median(double[] values)
    {
        if (values.Length == 0) return 0;
        Array.Sort(values);
        var mid = values.Length / 2;
        return (values.Length & 1) == 1 ? values[mid] : (values[mid - 1] + values[mid]) / 2.0;
    }

    private static int[,] CreateEmptyGrid(int rows, int cols)
    {
        var grid = new int[rows, cols];
        for (var r = 0; r < rows; r++)
            for (var c = 0; c < cols; c++)
                grid[r, c] = -1;
        return grid;
    }
}
