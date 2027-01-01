using System.Diagnostics;
using OpenCvSharp;

namespace AzurAssistant.Vision;

internal readonly record struct MarkerHit(Point Center, double Score);
internal sealed record SpecialKiboReading(MarkerHit[] World, MarkerHit? Minimap, int Candidates, int Rechecks,
    double WorldMs, double MinimapMs)
{
    // A minimap hit establishes presence, not a second entity.
    internal int Count => Math.Max(World.Length, Minimap.HasValue ? 1 : 0);
}

/// <summary>Both channels consume one normalized BGR observation. All matching is local to the reader.</summary>
internal sealed class SpecialKiboReader : IDisposable
{
    private readonly List<(Mat Detail, Mat Preview, bool Large)> _world = [];
    private readonly List<Mat> _map = [];
    private readonly (Mat Template, bool Core)[] _original;
    private readonly List<(Mat Detail, Mat Preview)> _edgeCores = [];
    private static readonly Point MapCenter = new(144, 124);

    internal SpecialKiboReader(Func<string, Mat> load, Mat[] originals, Mat[] cores)
    {
        _original = originals.Select(m => (m, false)).Concat(cores.Select(m => (m, true))).ToArray();
        try
        {
            // Match WorldMarkerReader.CoreAtScale without widening the global color search.
            using var bright = load("kibo-bright-alternate");
            using var resized = new Mat();
            foreach (var scale in new[] { .70, .85, 1.0, 1.15, 1.30 })
            {
                Cv2.Resize(bright, resized, default, scale, scale, InterpolationFlags.Linear);
                int dx = (int)Math.Round(resized.Width * .17), dy = (int)Math.Round(resized.Height * .18);
                using var core = new Mat(resized, new Rect(dx, dy, resized.Width - 2 * dx, resized.Height - 2 * dy));
                var preview = new Mat();
                _edgeCores.Add((core.Clone(), preview));
                Cv2.Resize(core, preview, new Size(core.Width / 2, core.Height / 2), interpolation: InterpolationFlags.Area);
            }
            AddWorld("kibo-world-near", [.85, 1, 1.15, 1.3, 1.45]);
            AddWorld("kibo-world-far", [.85, 1, 1.15]);
            foreach (var name in new[] { "kibo-minimap", "kibo-minimap-bright" })
            {
                using var image = load(name);
                using var signal = Purple(image);
                foreach (var scale in new[] { .90, 1, 1.10 })
                {
                    var template = new Mat();
                    _map.Add(template);
                    Cv2.Resize(signal, template, default, scale, scale);
                }
            }
        }
        catch { Dispose(); throw; }

        void AddWorld(string name, double[] scales)
        {
            using var source = load(name);
            using var scaled = new Mat();
            foreach (var scale in scales)
            {
                Cv2.Resize(source, scaled, default, scale, scale, scale < 1 ? InterpolationFlags.Area : InterpolationFlags.Linear);
                var detail = Purple(scaled);
                var preview = new Mat();
                _world.Add((detail, preview, scale > 1.15));
                Cv2.Resize(detail, preview, default, .5, .5, InterpolationFlags.Area);
            }
        }
    }

    private static Mat Purple(Mat bgr)
    {
        using var b = bgr.ExtractChannel(0);
        using var g = bgr.ExtractChannel(1);
        using var r = bgr.ExtractChannel(2);
        Cv2.Min(b, r, b);
        Cv2.Subtract(b, g, b);
        var signal = new Mat();
        b.ConvertTo(signal, MatType.CV_32FC1);
        return signal;
    }

    internal SpecialKiboReading Read(Mat bgr, CancellationToken token)
    {
        var started = Stopwatch.GetTimestamp();
        token.ThrowIfCancellationRequested();
        var map = ReadMap(bgr);
        var mid = Stopwatch.GetTimestamp();
        using var full = Purple(bgr);
        using var half = new Mat();
        Cv2.Resize(full, half, new Size(960, 540), interpolation: InterpolationFlags.Area);
        using var binary = new Mat();
        Cv2.Compare(half, 12, binary, CmpTypes.GT);
        using var labels = new Mat();
        using var stats = new Mat();
        using var centers = new Mat();
        int count = Cv2.ConnectedComponentsWithStats(binary, labels, stats, centers);
        var hits = new List<MarkerHit>();
        int candidates = 0, rechecks = 0;
        using var scores = new Mat();
        for (int i = 1; i < count; ++i)
        {
            token.ThrowIfCancellationRequested();
            int width = stats.At<int>(i, 2), height = stats.At<int>(i, 3), area = stats.At<int>(i, 4);
            if (area is < 8 or > 180 || width is < 3 or > 30 || height is < 3 or > 30) continue;
            using var island = new Mat(half, new Rect(stats.At<int>(i, 0), stats.At<int>(i, 1), width, height));
            Cv2.MinMaxLoc(island, out _, out double peak, out _, out _);
            if (peak < 40) continue;
            int x = (int)Math.Round(centers.At<double>(i, 0)), y = (int)Math.Round(centers.At<double>(i, 1));
            var origin = new Point(x * 2, y * 2);
            if (origin.DistanceTo(MapCenter) <= 64) continue;
            candidates++;
            var best = Refine(full, half, x, y, area, scores, token, out var large);
            MarkerHit? hit = best;
            if (best is null || large || best.Value.Score < .905)
            {
                if (best is null && (area is < 16 or > 120 || width is < 4 or > 16 || height is < 4 or > 18)) continue;
                var hint = best?.Center ?? new Point(origin.X, origin.Y + 8);
                if (hint.DistanceTo(MapCenter) <= 92 || hits.Any(p => p.Center.DistanceTo(hint) <= 15)) continue;
                rechecks++;
                hit = VerifyColor(bgr, hint, scores, token);
            }
            if (hit is { } found && found.Center.DistanceTo(MapCenter) > 92 &&
                HasMarkerColors(bgr, found.Center, minimap: false) &&
                hits.All(p => p.Center.DistanceTo(found.Center) > 15)) hits.Add(found);
        }
        // A clipped outline or gold base can invalidate both the island and the color check.
        const int strip = 32;
        SearchEdge(new Rect(0, 0, bgr.Width, strip));
        SearchEdge(new Rect(0, bgr.Height - strip, bgr.Width, strip));
        SearchEdge(new Rect(0, 0, strip, bgr.Height));
        SearchEdge(new Rect(bgr.Width - strip, 0, strip, bgr.Height));
        return new(hits.ToArray(), map, candidates, rechecks, Stopwatch.GetElapsedTime(mid).TotalMilliseconds,
            Stopwatch.GetElapsedTime(started, mid).TotalMilliseconds);

        void SearchEdge(Rect edge)
        {
            using var mask = new Mat(binary, new Rect(edge.X / 2, edge.Y / 2, edge.Width / 2, edge.Height / 2));
            if (Cv2.CountNonZero(mask) < 4) return;
            using var region = new Mat(bgr, edge);
            using var small = new Mat();
            using var confirm = new Mat();
            Cv2.Resize(region, small, mask.Size(), interpolation: InterpolationFlags.Area);
            foreach (var (t, preview) in _edgeCores)
            {
                token.ThrowIfCancellationRequested();
                Cv2.MatchTemplate(small, preview, scores, TemplateMatchModes.CCoeffNormed);
                for (int i = 0; i < 12; i++)
                {
                    Cv2.MinMaxLoc(scores, out _, out var coarse, out _, out var at);
                    if (!(coarse >= .67)) break;
                    Cv2.Circle(scores, at, 7, Scalar.All(-1), -1);
                    var bounds = new Rect(edge.X + 2 * at.X - 5, edge.Y + 2 * at.Y - 5, t.Width + 10, t.Height + 10)
                        .Intersect(new Rect(0, 0, bgr.Width, bgr.Height));
                    using var local = new Mat(bgr, bounds);
                    if (!Fits(local, t)) continue;
                    candidates++;
                    rechecks++;
                    Cv2.MatchTemplate(local, t, confirm, TemplateMatchModes.CCoeffNormed);
                    Cv2.MinMaxLoc(confirm, out _, out var score, out _, out var offset);
                    if (!double.IsFinite(score) || score < .77) continue;
                    var center = new Point(bounds.X + offset.X + t.Width / 2, bounds.Y + offset.Y + t.Height / 2);
                    if (Math.Min(center.X, bgr.Width - center.X) > 18 && Math.Min(center.Y, bgr.Height - center.Y) > 18) continue;
                    if (center.DistanceTo(MapCenter) <= 92 || hits.Any(p => p.Center.DistanceTo(center) <= 15)) continue;
                    using var patch = new Mat(local, new Rect(offset, t.Size()));
                    if (Close(patch, t, 34)) hits.Add(new(center, score));
                }
            }
        }
    }

    private MarkerHit? Refine(Mat full, Mat half, int x, int y, int area, Mat scores, CancellationToken token, out bool large)
    {
        var crop = new Rect(x - 24, y - 24, 49, 49).Intersect(new Rect(0, 0, half.Width, half.Height));
        using var preview = new Mat(half, crop);
        MarkerHit? best = null;
        large = false;
        foreach (var sample in _world)
        {
            token.ThrowIfCancellationRequested();
            if (sample.Large && area < 43 || !Fits(preview, sample.Preview)) continue;
            Cv2.MatchTemplate(preview, sample.Preview, scores, TemplateMatchModes.CCorrNormed);
            Cv2.MinMaxLoc(scores, out _, out var coarse, out _, out var rough);
            if (!(coarse >= .65)) continue;
            var t = sample.Detail;
            var bounds = new Rect((crop.X + rough.X) * 2 - 4, (crop.Y + rough.Y) * 2 - 4, t.Width + 9, t.Height + 9)
                .Intersect(new Rect(0, 0, full.Width, full.Height));
            using var local = new Mat(full, bounds);
            if (!Fits(local, t)) continue;
            Cv2.MatchTemplate(local, t, scores, TemplateMatchModes.CCorrNormed);
            Cv2.MinMaxLoc(scores, out _, out var score, out _, out var at);
            if (!double.IsFinite(score) || score < .84 || score <= (best?.Score ?? 0)) continue;
            var center = new Point(bounds.X + at.X + t.Width / 2, bounds.Y + at.Y + t.Height / 2);
            if (center.DistanceTo(new Point(x * 2, y * 2)) > 28 || center.DistanceTo(MapCenter) <= 92) continue;
            using var patch = new Mat(local, new Rect(at, t.Size()));
            if (!Close(patch, t, 6)) continue;
            best = new(center, score);
            large = sample.Large;
        }
        return best;
    }

    private MarkerHit? VerifyColor(Mat bgr, Point hint, Mat scores, CancellationToken token)
    {
        var bounds = new Rect(hint.X - 24, hint.Y - 24, 49, 49).Intersect(new Rect(0, 0, bgr.Width, bgr.Height));
        using var local = new Mat(bgr, bounds);
        foreach (var (t, core) in _original)
        {
            token.ThrowIfCancellationRequested();
            if (!Fits(local, t)) continue;
            Cv2.MatchTemplate(local, t, scores, TemplateMatchModes.CCoeffNormed);
            Cv2.MinMaxLoc(scores, out _, out var score, out _, out var at);
            if (!double.IsFinite(score) || score < (core ? .77 : .83)) continue;
            using var patch = new Mat(local, new Rect(at, t.Size()));
            var candidate = new Point(bounds.X + at.X + t.Width / 2, bounds.Y + at.Y + t.Height / 2);
            if (candidate.DistanceTo(hint) > 14 || (core && !Close(patch, t, 34))) continue;
            return new(candidate, score);
        }
        return null;
    }

    private MarkerHit? ReadMap(Mat frame)
    {
        using var source = new Mat(frame, new Rect(42, 21, 204, 207));
        using var scaled = new Mat();
        Cv2.Resize(source, scaled, new Size(136, 138), interpolation: InterpolationFlags.Area);
        using var inner = new Mat(scaled, new Rect(0, 1, 136, 136));
        using var signal = Purple(inner);
        using var scores = new Mat();
        using var active = new Mat();
        MarkerHit? best = null;
        foreach (var t in _map)
        {
            Cv2.MatchTemplate(signal, t, scores, TemplateMatchModes.CCorrNormed);
            for (int i = 0; i < 3; ++i)
            {
                Cv2.MinMaxLoc(scores, out _, out var score, out _, out var at);
                if (!double.IsFinite(score) || score < .75 || score <= (best?.Score ?? 0)) break;
                Cv2.Rectangle(scores, new Rect(at.X - 6, at.Y - 6, 13, 13), Scalar.All(-1), -1);
                double x = at.X + t.Width * .5 + 28, y = at.Y + t.Height * .5 + 15;
                if ((x - 96) * (x - 96) + (y - 83) * (y - 83) > 62 * 62) continue;
                using var patch = new Mat(signal, new Rect(at, t.Size()));
                Cv2.Compare(patch, 8, active, CmpTypes.GT);
                var center = new Point((int)Math.Round(x * 1.5), (int)Math.Round(y * 1.5));
                if (Cv2.CountNonZero(active) >= 10 && Close(patch, t, 12) && HasMarkerColors(frame, center, minimap: true))
                    best = new(center, score);
            }
        }
        return best;
    }

    // Purple-only matching can accept dark map symbols and glowing scenery. Check the
    // blue-violet body and warm base at the candidate's original 1080p coordinates.
    private static unsafe bool HasMarkerColors(Mat bgr, Point center, bool minimap)
    {
        int radius = minimap ? 8 : 11;
        int left = Math.Max(0, center.X - radius), right = Math.Min(bgr.Width - 1, center.X + radius);
        int top = Math.Max(0, center.Y - radius), bottom = Math.Min(bgr.Height - 1, center.Y + (minimap ? 14 : 24));
        int blue = 0, violet = 0, gold = 0;
        int bodyBottom = top, goldTop = bottom;
        // 蓝紫轮廓与金色底座应当纵向相接。仅比较整块的上下边界会借到旁边的地形。
        Span<int> lastBody = stackalloc int[17];
        if (minimap) lastBody.Fill(-100);
        int alignedGold = 0;
        for (int y = top; y <= bottom; y++)
        {
            var pixel = (byte*)bgr.Ptr(y) + left * 3;
            for (int x = left; x <= right; x++, pixel += 3)
            {
                int b = pixel[0], g = pixel[1], r = pixel[2];
                if (y <= center.Y + radius && b >= 193 && b - r >= 14 && b - g >= 18 && g >= 110 && r >= 120)
                {
                    blue++;
                    bodyBottom = y;
                    if (minimap) lastBody[x - left] = y;
                }
                if (y <= center.Y + 3 && b >= 190 && r > g + 6 && b > r + 9 && r >= 143 && g >= 110)
                {
                    violet++;
                    bodyBottom = y;
                    if (minimap) lastBody[x - left] = y;
                }
                if (y >= center.Y + 3 && IsGold(b, g, r))
                {
                    if (minimap && y - lastBody[x - left] <= 8) alignedGold++;
                    if (gold == 0) goldTop = y;
                    gold++;
                }
            }
        }
        if (!minimap) return blue >= 55 && violet >= 14 && gold >= 10;
        const int requiredGold = 7;
        if (blue < 22 || violet < 7 || gold < requiredGold) return false;
        // 小地图上相互分离的紫色图标和金色地形不能拼成同一标记。
        // 在归一化的 1080p 图中为压缩和遮挡保留最多六行空隙。
        if (goldTop - bodyBottom - 1 > 6) return false;
        // 角色箭头可能遮住图标中部，贴近箭头时仍由下方的方向与轮廓校验排除借色。
        if (alignedGold < 3 && center.DistanceTo(MapCenter) > 18) return false;
        int baseTop = center.Y + 3;
        var baseArea = new Rect(left, baseTop, right - left + 1, bottom - baseTop + 1);
        return gold - PlayerArrowGold(bgr, baseArea) >= requiredGold;
    }

    private static bool IsGold(int b, int g, int r) =>
        r > b + 30 && r >= 170 && g >= 118 && r > g - 15 && g > b + 10;

    // A violet terrain feature can borrow the player's gold arrow as its base. Only
    // discount an isolated arrow whose outline and bright interior agree on a heading.
    private static unsafe int PlayerArrowGold(Mat frame, Rect baseArea)
    {
        const int radius = 25;
        var region = new Rect(MapCenter.X - radius, MapCenter.Y - radius, 2 * radius + 1, 2 * radius + 1);
        var overlap = region.Intersect(baseArea);
        if (overlap.Width <= 0 || overlap.Height <= 0) return 0;
        overlap.X -= region.X;
        overlap.Y -= region.Y;

        using var local = new Mat(frame, region);
        using var gold = new Mat(local.Size(), MatType.CV_8UC1);
        for (int y = 0; y < region.Height; y++)
        {
            var pixel = (byte*)local.Ptr(y);
            var row = (byte*)gold.Ptr(y);
            for (int x = 0; x < region.Width; x++, pixel += 3)
                row[x] = IsGold(pixel[0], pixel[1], pixel[2]) ? (byte)255 : (byte)0;
        }

        using var labels = new Mat();
        using var stats = new Mat();
        using var centers = new Mat();
        int count = Cv2.ConnectedComponentsWithStats(gold, labels, stats, centers);
        for (int id = 1; id < count; id++)
        {
            // Normalized 1080p HUD. A cut-off or merged silhouette is ambiguous.
            if (stats.At<int>(id, 4) is < 65 or > 155 ||
                stats.At<int>(id, 2) is < 9 or > 21 || stats.At<int>(id, 3) is < 9 or > 21) continue;
            double dx = centers.At<double>(id, 0) - radius, dy = centers.At<double>(id, 1) - radius;
            if (dx * dx + dy * dy > 13 * 13) continue;
            using var component = new Mat();
            Cv2.Compare(labels, id, component, CmpTypes.EQ);
            using var shared = new Mat(component, overlap);
            var pixels = Cv2.CountNonZero(shared);
            if (pixels == 0 || ArrowOrientation.Read(component) is not { } outline) continue;
            using var core = new Mat();
            Cv2.InRange(local, new Scalar(0, 101, 231), new Scalar(190, 240, 255), core);
            Cv2.BitwiseAnd(core, component, core);
            if (ArrowOrientation.Read(core) is not { } heading ||
                Math.Abs(Math.IEEERemainder(heading - outline, 360)) > 15) continue;
            // Keep a touching base if the warm pixels extend past the arrow's soft edge.
            Cv2.Dilate(core, core, null, iterations: 5);
            Cv2.BitwiseAnd(component, core, core);
            if (Cv2.CountNonZero(core) == stats.At<int>(id, 4)) return pixels;
        }
        return 0;
    }

    private static bool Fits(Mat image, Mat t) => image.Width >= t.Width && image.Height >= t.Height;
    private static bool Close(Mat patch, Mat t, double rmse) =>
        Cv2.Norm(patch, t, NormTypes.L2) <= rmse * Math.Sqrt(t.Total() * t.Channels());

    public void Dispose()
    {
        foreach (var pair in _world) { pair.Preview.Dispose(); pair.Detail.Dispose(); }
        foreach (var pair in _edgeCores) { pair.Preview.Dispose(); pair.Detail.Dispose(); }
        foreach (var mat in _map) mat.Dispose();
    }
}
