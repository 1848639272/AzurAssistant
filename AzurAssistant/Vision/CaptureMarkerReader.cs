using System.IO;
using AzurAssistant.Contracts;
using OpenCvSharp;

namespace AzurAssistant.Vision;

/// <summary>Count distinct world markers in a normalized game frame; distances and names are outside the templates.</summary>
internal sealed class CaptureMarkerReader : IDisposable
{
    /// <summary>图标计数与每个图标中心（1920×1080 基准坐标）：画面图标用于计数，小地图图标用于算方位角与距离。</summary>
    internal sealed record MarkerCount(int Eggs, int Kibo, IReadOnlyList<(int X, int Y)> EggCenters, IReadOnlyList<(int X, int Y)> KiboCenters,
        IReadOnlyList<(int X, int Y)> MinimapEggCenters, IReadOnlyList<(int X, int Y)> MinimapKiboCenters);
    private readonly Mat[] _egg;
    private readonly Mat[] _kibo;
    private readonly Mat[] _kiboCores;
    private readonly Mat[] _kiboMini;
    private readonly SpecialKiboReader? _fusion;
    private readonly Mat? _eggMini;
    private readonly Dictionary<Mat, Mat> _reduced = new(ReferenceEqualityComparer.Instance);
    public CaptureMarkerReader(bool eggs, bool kibo)
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "assets", "route-actions");
        _egg = eggs ? [Load("egg"), Load("egg-alternate")] : [];
        _eggMini = eggs && File.Exists(Path.Combine(directory, "marker-egg-minimap.png")) ? Load("egg-minimap") : null;
        _kibo = kibo ? [Load("kibo"), Load("kibo-alternate"), Load("kibo-bright-alternate")] : [];
        _kiboCores = kibo ? new[] { .70, .85, 1.0, 1.15, 1.30 }.Select(CoreAtScale).ToArray() : [];
        _kiboMini = kibo ? new[] { "kibo-minimap", "kibo-minimap-bright" }
            .Where(name => File.Exists(Path.Combine(directory, $"marker-{name}.png"))).Select(MiniAt1080).ToArray() : [];
        _fusion = kibo ? new SpecialKiboReader(Load, _kibo, _kiboCores) : null;
        foreach (var scaled in _egg.Concat(_kibo).Concat(_kiboCores))
        {
            var reduced = new Mat();
            _reduced.Add(scaled, reduced);
            Cv2.Resize(scaled, reduced, new Size(scaled.Width / 2, scaled.Height / 2), interpolation: InterpolationFlags.Area);
        }
        Mat MiniAt1080(string name)
        {
            // SpecialKiboReader 的小地图模板以 720p 为基准。
            using var image = Load(name);
            var resized = new Mat();
            Cv2.Resize(image, resized, default, 1.5, 1.5, InterpolationFlags.Linear);
            return resized;
        }
        Mat CoreAtScale(double scale)
        {
            using var resized = new Mat();
            Cv2.Resize(_kibo[^1], resized, default, scale, scale, InterpolationFlags.Linear);
            int dx = (int)Math.Round(resized.Width * .17), dy = (int)Math.Round(resized.Height * .18);
            using var core = new Mat(resized, new Rect(dx, dy, resized.Width - 2 * dx, resized.Height - 2 * dy));
            return core.Clone();
        }
        Mat Load(string name)
        {
            var result = Cv2.ImDecode(File.ReadAllBytes(Path.Combine(directory, $"marker-{name}.png")), ImreadModes.Color);
            if (result.Empty()) { result.Dispose(); throw new InvalidDataException("特殊标记素材无法读取。"); }
            return result;
        }
    }
    internal MarkerCount Count(FrameSnapshot frame, int generation, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var result = Count(frame);
        token.ThrowIfCancellationRequested();
        return result;
    }

    private FrameSnapshot? _previous;
    private MarkerCount? _lastHits;
    private TimeSpan _lastWide;
    private string? _region;
    private long _generation;
    internal MarkerCount Track(FrameSnapshot frame, int cx, int cy, int radius, string? region, long generation)
    {
        var hits = _lastHits;
        var follow = hits is not null && hits.EggCenters.Count + hits.KiboCenters.Count is > 0 and <= 4
            && _previous is { } old && region is not null && region == _region && generation == _generation
            && old.SameViewport(frame) && frame.Id > old.Id && frame.SystemTimestamp > old.SystemTimestamp
            && frame.SystemTimestamp - old.SystemTimestamp < TimeSpan.FromSeconds(1)
            && frame.SystemTimestamp - _lastWide < TimeSpan.FromMilliseconds(1300);
        var result = Search(frame,cx,cy,radius,follow ? hits : null);
        if (follow && (result.Eggs < hits!.Eggs || result.Kibo < hits.Kibo
            || result.MinimapEggCenters.Count > hits.MinimapEggCenters.Count
            || result.MinimapKiboCenters.Count > hits.MinimapKiboCenters.Count))
        {
            follow = false;
            result = Search(frame,cx,cy,radius,null);
        }
        if (!follow) _lastWide = frame.SystemTimestamp;
        _previous = frame with { Pixels=default, DeferRegion=null };
        _region = region;
        _generation = generation;
        _lastHits = result;
        return result;
    }

    public MarkerCount Count(FrameSnapshot frame, int minimapCenterX = 0, int minimapCenterY = 0, int minimapRadius = 0)
        => Search(frame,minimapCenterX,minimapCenterY,minimapRadius,null);

    private unsafe MarkerCount Search(FrameSnapshot frame, int minimapCenterX, int minimapCenterY, int minimapRadius, MarkerCount? tracking)
    {
        fixed (byte* pixels = frame.Pixels.Span)
        {
            using var raw = Mat.FromPixelData(frame.Height, frame.Width, MatType.CV_8UC4, (nint)pixels);
            using var small = new Mat();
            using var bgr = new Mat();
            Cv2.CvtColor(raw, bgr, ColorConversionCodes.BGRA2BGR);
            using var resized = frame.Width == 1920 && frame.Height == 1080 ? null : new Mat();
            if (resized is not null)
                Cv2.Resize(bgr, resized, new Size(1920, 1080), interpolation: InterpolationFlags.Linear);
            var full = resized ?? bgr;
            Cv2.Resize(full, small, new Size(full.Width / 2, full.Height / 2), interpolation: InterpolationFlags.Area);
            var eggCenters = new List<Point>();
            var kiboCenters = new List<Point>();
            var minimapEggs = new List<Point>();
            var minimapKibos = new List<Point>();
            // 实测小地图绘制尺寸大于 layout（160px）——蛋图标落在距中心 68px 处，layout 半径 67 会把它筛掉，
            // 搜索与过滤半径统一放宽到 1.5 倍（≈100px，对应截图里约 200px 直径的小地图）。
            var reach = minimapRadius * 3 / 2;
            var crop = new Rect(0,0,small.Width,small.Height);
            if (tracking is not null)
            {
                var locations = tracking.EggCenters.Concat(tracking.KiboCenters).ToArray();
                var left = locations.Min(p => p.X) / 2 - 112;
                var top = locations.Min(p => p.Y) / 2 - 80;
                var right = locations.Max(p => p.X) / 2 + 112;
                var bottom = locations.Max(p => p.Y) / 2 + 80;
                crop = crop.Intersect(new Rect(left,top,right-left,bottom-top));
            }
            using var scene = new Mat(small,crop);
            CountOne(_egg, eggCenters);
            CountOne(_kibo, kiboCenters);
            CountOne(_kiboCores, kiboCenters, core: true);
            if (_eggMini is not null && minimapRadius > 0)
                FindMinimapEggs(full, minimapCenterX, minimapCenterY, minimapRadius, minimapEggs);
            // 小地图只提供方位，同一目标在地图与场景各出现一次时只测一次距离。
            if (_kibo.Length > 0 && minimapRadius > 0)
                FindMinimapKibo(full, minimapCenterX, minimapCenterY, minimapRadius, minimapKibos);
            if (reach > 0)
            {
                bool OnMap(Point p) => (p.X - minimapCenterX) * (p.X - minimapCenterX)
                    + (p.Y - minimapCenterY) * (p.Y - minimapCenterY) <= reach * reach;
                eggCenters.RemoveAll(OnMap);
                kiboCenters.RemoveAll(OnMap);
            }
            // 保留多目标读数。单侧缺失时使用常规标记识别的同帧结果补足，避免丢失弱光远标。
            if (_fusion is not null && (kiboCenters.Count == 0 || (reach > 0 && minimapKibos.Count == 0)))
            {
                var seen = _fusion.Read(full, CancellationToken.None);
                if (kiboCenters.Count == 0)
                    kiboCenters.AddRange(seen.World.Select(hit => hit.Center));
                if (reach > 0 && minimapKibos.Count == 0 && seen.Minimap is { } icon)
                    minimapKibos.Add(icon.Center);
            }
            return new MarkerCount(eggCenters.Count, kiboCenters.Count,
                eggCenters.Select(p => (p.X, p.Y)).ToArray(), kiboCenters.Select(p => (p.X, p.Y)).ToArray(),
                minimapEggs.Select(p => (p.X, p.Y)).ToArray(), minimapKibos.Select(p => (p.X, p.Y)).ToArray());

            void FindMinimapKibo(Mat full, int cx, int cy, int radius, List<Point> centers)
            {
                var search = new Rect(cx - reach, cy - reach, reach * 2 + 1, reach * 2 + 1)
                    .Intersect(new Rect(0, 0, full.Width, full.Height));
                foreach (var template in _kiboMini.Concat(_kibo))
                {
                    if (search.Width < template.Width || search.Height < template.Height) continue;
                    using var region = new Mat(full, search);
                    using var scores = new Mat();
                    Cv2.MatchTemplate(region, template, scores, TemplateMatchModes.CCoeffNormed);
                    for (var i = 0; i < 8; i++)
                    {
                        Cv2.MinMaxLoc(scores, out _, out var score, out _, out var at);
                        if (score < .62) break;
                        var center = new Point(search.X + at.X + template.Width / 2, search.Y + at.Y + template.Height / 2);
                        var dx = center.X - cx;
                        var dy = center.Y - cy;
                        if (dx * dx + dy * dy <= reach * reach && centers.All(p => p.DistanceTo(center) > 12) && VioletCore(full, center))
                            centers.Add(center);
                        Cv2.Circle(scores, at, 12, Scalar.All(-1), -1);
                    }
                }
            }

            void FindMinimapEggs(Mat full, int cx, int cy, int radius, List<Point> centers)
            {
                var search = new Rect(cx - reach, cy - reach, reach * 2 + 1, reach * 2 + 1)
                    .Intersect(new Rect(0, 0, full.Width, full.Height));
                if (search.Width < _eggMini.Width || search.Height < _eggMini.Height) return;
                using var region = new Mat(full, search);
                using var scores = new Mat();
                Cv2.MatchTemplate(region, _eggMini, scores, TemplateMatchModes.CCoeffNormed);
                for (var i = 0; i < 8; i++)
                {
                    Cv2.MinMaxLoc(scores, out _, out var score, out _, out var at);
                    if (score < .68) break;
                    var center = new Point(search.X + at.X + _eggMini.Width / 2, search.Y + at.Y + _eggMini.Height / 2);
                    var dx = center.X - cx;
                    var dy = center.Y - cy;
                    if (dx * dx + dy * dy <= reach * reach && centers.All(p => p.DistanceTo(center) > 12) && YellowCore(full, center))
                        centers.Add(center);
                    Cv2.Circle(scores, at, 12, Scalar.All(-1), -1);
                }
            }

            // 奇波图标主体是紫蓝色（B 高、R 低一些），排除其它圆形图标。
            static bool VioletCore(Mat bgr, Point center)
            {
                var rect = new Rect(center.X - 2, center.Y - 2, 5, 5).Intersect(new Rect(0, 0, bgr.Width, bgr.Height));
                if (rect.Width < 4 || rect.Height < 4) return false;
                using var core = new Mat(bgr, rect);
                var mean = Cv2.Mean(core);
                return mean.Val0 > 185 && mean.Val0 > mean.Val2 + 15;
            }

                // 蛋心是亮黄（BGR 里 R、G 高、B 低），排除金色地形等相似形状。
                // 实测新版蛋图标中心带深色纹章：蛋一 BGR=(104,184,211)，蛋二 BGR=(103,165,186)（暗一些），
                // 阈值放宽到 R>170、G>145、B<175，并要求 R/G 明显高于 B。
                static bool YellowCore(Mat bgr, Point center)
                {
                    var rect = new Rect(center.X - 2, center.Y - 2, 5, 5).Intersect(new Rect(0, 0, bgr.Width, bgr.Height));
                    if (rect.Width < 4 || rect.Height < 4) return false;
                    using var core = new Mat(bgr, rect);
                    var mean = Cv2.Mean(core);
                    return mean.Val2 > 170 && mean.Val1 > 145 && mean.Val0 < 175
                        && mean.Val2 - mean.Val0 > 50 && mean.Val1 - mean.Val0 > 35;
                }

            void CountOne(Mat[] samples, List<Point> centers, bool core = false)
            {
                foreach (var scaled in samples)
                {
                    var reduced = _reduced[scaled];
                    using var scores = new Mat();
                    Cv2.MatchTemplate(scene, reduced, scores, TemplateMatchModes.CCoeffNormed);
                    for (var i = 0; i < (core ? 12 : 24); i++)
                    {
                        Cv2.MinMaxLoc(scores, out _, out var score, out _, out var at);
                        if (score < (core ? .67 : .63)) break;
                        var search = new Rect((at.X+crop.X)*2 - 5, (at.Y+crop.Y)*2 - 5, scaled.Width + 10, scaled.Height + 10)
                            .Intersect(new Rect(0, 0, full.Width, full.Height));
                        if (search.Width >= scaled.Width && search.Height >= scaled.Height)
                        {
                            using var region = new Mat(full, search);
                            using var confirm = new Mat();
                            Cv2.MatchTemplate(region, scaled, confirm, TemplateMatchModes.CCoeffNormed);
                            Cv2.MinMaxLoc(confirm, out _, out var verified, out _, out var offset);
                            var center = new Point(search.X + offset.X + scaled.Width / 2, search.Y + offset.Y + scaled.Height / 2);
                            if (verified >= (core ? .77 : .83) && centers.All(p => p.DistanceTo(center) > 15))
                            {
                                using var patch = new Mat(region, new Rect(offset, scaled.Size()));
                                // The core excludes the animated outline; absolute color rejects similar monochrome shapes.
                                if (!core || Cv2.Norm(patch, scaled, NormTypes.L2) <= 34 * Math.Sqrt(scaled.Total() * 3))
                                    centers.Add(center);
                            }
                        }
                        Cv2.Circle(scores, at, 7, Scalar.All(-1), -1);
                    }
                }
            }
        }
    }
    public void Dispose()
    {
        foreach (var sample in _egg.Concat(_kibo).Concat(_kiboCores).Concat(_kiboMini)) sample.Dispose();
        foreach (var reduced in _reduced.Values) reduced.Dispose();
        _fusion?.Dispose();
        _eggMini?.Dispose();
    }
}
