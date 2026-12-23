using System.IO;
using System.Diagnostics;
using AzurAssistant.Contracts;
using OpenCvSharp;

namespace AzurAssistant.Vision;

internal enum MarkerMode { Legacy, Shadow, Fusion }
internal sealed record MarkerSample(long FrameId, TimeSpan Timestamp, long Viewport, long Generation,
    MarkerMode Mode, Point[] Legacy, SpecialKiboReading? Fusion, double TotalMs);

/// <summary>Count distinct world markers in a normalized game frame; distances and names are outside the templates.</summary>
internal sealed class WorldMarkerReader : IDisposable
{
    private readonly Mat[] _egg;
    private readonly Mat[] _kibo;
    private readonly Mat[] _kiboCores;
    private readonly SpecialKiboReader? _fusion;
    private readonly MarkerMode _mode;
    internal static readonly DiagnosticListener Diagnostics = new("AzurAssistant.Markers");

    public WorldMarkerReader(bool eggs, bool kibo, MarkerMode? mode = null)
    {
        _mode = mode ?? (AppContext.GetData("AzurAssistant.MarkerMode") as MarkerMode? ?? MarkerMode.Fusion);
        var directory = Path.Combine(AppContext.BaseDirectory, "assets", "route-actions");
        _egg = eggs ? [Load("egg"), Load("egg-alternate")] : [];
        _kibo = kibo ? [Load("kibo"), Load("kibo-alternate"), Load("kibo-bright-alternate")] : [];
        _kiboCores = kibo ? new[] { .70, .85, 1.0, 1.15, 1.30 }.Select(CoreAtScale).ToArray() : [];
        if (kibo && _mode is MarkerMode.Shadow or MarkerMode.Fusion)
        {
            try { _fusion = new SpecialKiboReader(Load, _kibo, _kiboCores); }
            catch { Dispose(); throw; }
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
    public unsafe (int Eggs, int Kibo) Count(FrameSnapshot frame) => Count(frame, 0, default);

    internal unsafe (int Eggs, int Kibo) Count(FrameSnapshot frame, long generation, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var start = Stopwatch.GetTimestamp();
        fixed (byte* pixels = frame.Pixels.Span)
        {
            using var raw = Mat.FromPixelData(frame.Height, frame.Width, MatType.CV_8UC4, (nint)pixels);
            using var small = new Mat();
            using var bgr = new Mat();
            Cv2.CvtColor(raw, bgr, ColorConversionCodes.BGRA2BGR);
            using var full = new Mat();
            Cv2.Resize(bgr, full, new Size(1920, 1080), interpolation: InterpolationFlags.Linear);
            if (_egg.Length > 0 || _mode != MarkerMode.Fusion)
                Cv2.Resize(full, small, new Size(full.Width / 2, full.Height / 2), interpolation: InterpolationFlags.Area);
            var eggCenters = new List<Point>();
            var kiboCenters = new List<Point>();
            CountOne(_egg, eggCenters);
            if (_mode != MarkerMode.Fusion)
            {
                CountOne(_kibo, kiboCenters);
                CountOne(_kiboCores, kiboCenters, core: true);
            }
            var observation = _fusion?.Read(full, token);
            if (Diagnostics.IsEnabled("Read"))
                Diagnostics.Write("Read", new MarkerSample(frame.Id, frame.SystemTimestamp, frame.ViewportVersion,
                    generation, _mode, kiboCenters.ToArray(), observation, Stopwatch.GetElapsedTime(start).TotalMilliseconds));
            return (eggCenters.Count, _mode == MarkerMode.Fusion ? observation?.Count ?? 0 : kiboCenters.Count);

            void CountOne(Mat[] samples, List<Point> centers, bool core = false)
            {
                foreach (var scaled in samples)
                {
                    token.ThrowIfCancellationRequested();
                    using var reduced = new Mat();
                    Cv2.Resize(scaled, reduced, new Size(scaled.Width / 2, scaled.Height / 2), interpolation: InterpolationFlags.Area);
                    using var scores = new Mat();
                    Cv2.MatchTemplate(small, reduced, scores, TemplateMatchModes.CCoeffNormed);
                    for (var i = 0; i < (core ? 12 : 24); i++)
                    {
                        Cv2.MinMaxLoc(scores, out _, out var score, out _, out var at);
                        if (score < (core ? .67 : .63)) break;
                        var search = new Rect(at.X * 2 - 5, at.Y * 2 - 5, scaled.Width + 10, scaled.Height + 10)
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
                        Cv2.Rectangle(scores, new Rect(at.X - reduced.Width, at.Y - reduced.Height,
                            2 * reduced.Width + 1, 2 * reduced.Height + 1), Scalar.All(-1), -1);
                    }
                }
            }
        }
    }
    public void Dispose() { _fusion?.Dispose(); foreach (var sample in _egg.Concat(_kibo).Concat(_kiboCores)) sample.Dispose(); }
}
