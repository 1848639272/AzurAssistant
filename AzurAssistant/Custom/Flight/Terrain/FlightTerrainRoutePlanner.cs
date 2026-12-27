using System.IO;
using AzurAssistant.Features.Routes;

namespace AzurAssistant.Game.Navigation.Terrain;

public sealed record TerrainRouteSample(double X, double Y, TerrainFlightLeg Leg);
public sealed record TerrainRoutePlan(IReadOnlyList<TerrainRouteSample> Samples, double MinimumGroundRadiusMeters,
    double DistanceMeters, int RefinedLegs);

/// <summary>Plans short, level flight legs from the outdoor terrain surface. Heights remain model estimates.</summary>
public static class FlightTerrainRoutePlanner
{
    public const double MaximumLegMeters = 20;
    public const double MinimumLegMeters = 2;
    public const double ProbeStepMeters = 2;
    public const double CorridorHalfWidthMeters = 3;
    public const double HeightEstimateReserveMeters = 8;
    public const double ArrivalReserveMeters = 2;

    public static double GroundRadius(double scanRadius, double heightDifference)
    {
        if (!double.IsFinite(scanRadius) || scanRadius <= 0 || !double.IsFinite(heightDifference))
            throw new ArgumentOutOfRangeException(nameof(scanRadius));
        var h = Math.Abs(heightDifference);
        return h >= scanRadius ? 0 : Math.Sqrt((scanRadius - h) * (scanRadius + h));
    }

    public static double MaximumHeightDifference(double scanRadius, double groundRadius)
    {
        if (!double.IsFinite(scanRadius) || scanRadius <= 0 || !double.IsFinite(groundRadius)
            || groundRadius < 0 || groundRadius >= scanRadius) throw new ArgumentOutOfRangeException(nameof(groundRadius));
        return Math.Sqrt((scanRadius - groundRadius) * (scanRadius + groundRadius));
    }

    public static TerrainRoutePlan Plan(FlightRegion region, IReadOnlyList<(double X, double Y)> points,
        (double X, double Y) departure, TerrainFlightSettings settings, Func<double, double, double?> heightAtCanvas,
        double horizontalDeviationMeters = 0,
        Func<double, double, double, double, (double Minimum, double Maximum)?>? heightBounds = null,
        Func<IReadOnlyList<(double X, double Y)>, bool>? allowDetour = null)
    {
        if (points.Count == 0) throw new InvalidDataException("地形路线没有坐标点。");
        if (!double.IsFinite(horizontalDeviationMeters) || horizontalDeviationMeters < 0)
            throw new ArgumentOutOfRangeException(nameof(horizontalDeviationMeters));
        settings.Validate();
        var requestedRadius = settings.AutomaticCoverage
            ? TerrainFlightSettings.MinimumAutomaticGroundRadiusMeters : settings.GroundRadiusMeters;
        var requiredRadius = requestedRadius + horizontalDeviationMeters + ArrivalReserveMeters;
        var maxHeight = MaximumHeightDifference(settings.ScanRadiusMeters, requiredRadius);
        if (settings.ClearanceMeters + HeightEstimateReserveMeters >= maxHeight)
            throw new InvalidDataException("地面覆盖半径与净空要求冲突，请减小覆盖半径或净空。");
        var samples = new List<TerrainRouteSample>();
        var minimumRadius = double.PositiveInfinity;
        var distance = 0.0;
        var refined = 0;
        var previous = departure;
        foreach (var point in points)
        {
            var dx = point.X - previous.X;
            var dy = point.Y - previous.Y;
            var length = Math.Sqrt(dx * dx + dy * dy) * region.MetersPerPixel;
            var steps = Math.Max(1, (int)Math.Ceiling(length / MaximumLegMeters));
            if (steps > 2000) throw new InvalidDataException("地形路线过长，请拆分短线后转换。");
            (double X, double Y) At(double i) => (previous.X + dx * i / steps, previous.Y + dy * i / steps);
            var marks = new (int Count, double Min, double Distance, int Refined)[steps];
            var restart = 0;
            for (var i = 0; i < steps; i++)
            {
                marks[i] = (samples.Count, minimumRadius, distance, refined);
                InvalidDataException? gap = null;
                try { AddLeg(At(i), At(i + 1), 0); }
                catch (InvalidDataException ex) when (ex.Data.Contains("CoverageGap")) { gap = ex; }
                if (!settings.AutomaticCoverage || allowDetour is null || length == 0)
                {
                    if (gap != null) throw gap;
                    continue;
                }
                var direct = gap == null ? samples.Skip(marks[i].Count).Min(s => s.Leg.GroundRadiusMeters)
                    - horizontalDeviationMeters : double.NegativeInfinity;
                if (direct < MaximumLegMeters + ArrivalReserveMeters)
                {
                    TerrainRoutePlan? best = null;
                    var bestScore = direct;
                    int start = 0, end = 0;
                    for (var offset = 4; offset <= 40; offset += 4)
                    for (var span = 1; span <= 4; span++)
                    foreach (var side in new[] { -1, 1 })
                    {
                        var a = Math.Max(restart, i - span);
                        var b = Math.Min(steps, i + 1 + span);
                        var center = At(i + .5);
                        var via = (X: center.X - side * dy * offset / length, Y: center.Y + side * dx * offset / length);
                        TerrainRoutePlan candidate;
                        try { candidate = Plan(region, [via, At(b)], At(a), settings, heightAtCanvas, horizontalDeviationMeters, heightBounds); }
                        catch (InvalidDataException) { continue; }
                        var extra = candidate.DistanceMeters - (b - a) * length / steps;
                        var score = Math.Min(settings.GroundRadiusMeters, candidate.MinimumGroundRadiusMeters) - extra * .25;
                        if (score <= bestScore || marks[a].Count + candidate.Samples.Count > 1950) continue;
                        if (!allowDetour([At(a), via, At(b)]) || !CoversOriginal(a, b, candidate)) continue;
                        (best, bestScore, start, end) = (candidate, score, a, b);
                    }
                    if (best is null)
                    {
                        if (gap != null) throw gap;
                        continue;
                    }
                    var mark = marks[start];
                    samples.RemoveRange(mark.Count, samples.Count - mark.Count);
                    samples.AddRange(best.Samples);
                    minimumRadius = Math.Min(mark.Min, best.MinimumGroundRadiusMeters);
                    distance = mark.Distance + best.DistanceMeters;
                    refined = mark.Refined + best.RefinedLegs;
                    restart = end;
                    i = end - 1;
                }
            }
            bool CoversOriginal(int a, int b, TerrainRoutePlan candidate)
            {
                var probes = Math.Max(1, (int)Math.Ceiling((b - a) * length / steps / ProbeStepMeters));
                for (var k = 0; k <= probes; k++)
                {
                    var p = At(a + (double)k * (b - a) / probes);
                    var ground = Height(p.X, p.Y);
                    if (!candidate.Samples.Any(s =>
                    {
                        var h = Math.Abs(s.Leg.FlightHeightMeters - ground) + HeightEstimateReserveMeters;
                        var r = GroundRadius(settings.ScanRadiusMeters, h);
                        var range = Math.Sqrt(Math.Pow(s.X - p.X, 2) + Math.Pow(s.Y - p.Y, 2)) * region.MetersPerPixel;
                        return range + ArrivalReserveMeters + horizontalDeviationMeters <= r;
                    })) return false;
                }
                return true;
            }
            previous = point;
        }
        return new(samples, minimumRadius, distance, refined);

        double Height(double x, double y)
        {
            var canvas = region.ToCanvas(x, y);
            var height = heightAtCanvas(canvas.X, canvas.Y);
            if (height is not { } h || !double.IsFinite(h))
                throw new InvalidDataException($"3D地形在坐标 ({x:0}, {y:0}) 缺少地表，请调整路线或关闭地形升降。");
            return h;
        }

        void AddLeg((double X, double Y) from, (double X, double Y) to, int depth)
        {
            if (samples.Count >= 1950) throw new InvalidDataException("地形跟随需要超过路线点数上限，请将路线拆成较短的段。");
            var dx = to.X - from.X;
            var dy = to.Y - from.Y;
            var lengthPixels = Math.Sqrt(dx * dx + dy * dy);
            var lengthMeters = lengthPixels * region.MetersPerPixel;
            var steps = Math.Max(1, (int)Math.Ceiling(lengthMeters / ProbeStepMeters));
            var minGround = double.PositiveInfinity;
            var maxGround = double.NegativeInfinity;
            var offsetX = lengthPixels > 1e-9 ? -dy / lengthPixels * CorridorHalfWidthMeters / region.MetersPerPixel : 0;
            var offsetY = lengthPixels > 1e-9 ? dx / lengthPixels * CorridorHalfWidthMeters / region.MetersPerPixel : 0;
            for (var i = 0; i <= steps; i++)
            {
                var x = from.X + dx * i / steps;
                var y = from.Y + dy * i / steps;
                minGround = Math.Min(minGround, Height(x, y));
                maxGround = Math.Max(maxGround, Height(x, y));
                if (lengthPixels > 1e-9)
                {
                    var left = Height(x + offsetX, y + offsetY);
                    var right = Height(x - offsetX, y - offsetY);
                    minGround = Math.Min(minGround, Math.Min(left, right));
                    maxGround = Math.Max(maxGround, Math.Max(left, right));
                }
            }
            if (heightBounds is not null)
            {
                var margin = CorridorHalfWidthMeters / region.MetersPerPixel;
                var low = region.ToCanvas(Math.Min(from.X, to.X) - margin, Math.Min(from.Y, to.Y) - margin);
                var high = region.ToCanvas(Math.Max(from.X, to.X) + margin, Math.Max(from.Y, to.Y) + margin);
                if (heightBounds(low.X, low.Y, high.X, high.Y) is not { } envelope)
                    throw new InvalidDataException($"3D地形走廊在坐标 ({to.X:0}, {to.Y:0}) 附近缺块，请调整路线。");
                minGround = Math.Min(minGround, envelope.Minimum);
                maxGround = Math.Max(maxGround, envelope.Maximum);
            }
            var flightHeight = maxGround + settings.ClearanceMeters;
            var instantaneousRadius = GroundRadius(settings.ScanRadiusMeters,
                flightHeight - minGround + HeightEstimateReserveMeters);
            var scanGap = lengthMeters;
            var radius = instantaneousRadius <= scanGap ? 0
                : Math.Sqrt((instantaneousRadius - scanGap) * (instantaneousRadius + scanGap));
            var preferShorter = settings.AutomaticCoverage && lengthMeters > 2 * ArrivalReserveMeters
                && radius < settings.GroundRadiusMeters + horizontalDeviationMeters + ArrivalReserveMeters;
            if (radius < requiredRadius || preferShorter)
            {
                if (lengthMeters > MinimumLegMeters && depth < 12)
                {
                    refined++;
                    var mid = ((from.X + to.X) / 2, (from.Y + to.Y) / 2);
                    AddLeg(from, mid, depth + 1);
                    AddLeg(mid, to, depth + 1);
                    return;
                }
                if (settings.AutomaticCoverage)
                    throw new InvalidDataException($"坐标 ({to.X:0}, {to.Y:0}) 附近高差过大，未找到兼顾净空和扫描的局部绕行。")
                        { Data = { ["CoverageGap"] = true } };
                throw new InvalidDataException($"坐标 ({to.X:0}, {to.Y:0}) 附近陡坡使地面覆盖仅 {radius:0.#} 米，低于要求 {requiredRadius:0.#} 米；请在坡脚/坡顶分开画线或减小覆盖要求。");
            }
            var leg = new TerrainFlightLeg(from.X, from.Y, Height(from.X, from.Y), Height(to.X, to.Y),
                flightHeight, minGround, maxGround, radius);
            samples.Add(new(to.X, to.Y, leg));
            minimumRadius = Math.Min(minimumRadius, Math.Max(0, radius - horizontalDeviationMeters));
            distance += lengthMeters;
        }
    }
}
