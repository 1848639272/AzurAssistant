using System.IO;
using System.Text.RegularExpressions;
using AzurAssistant.Contracts;
using OpenCvSharp;

namespace AzurAssistant.Vision;

/// <summary>Fast marker veto on every combat observation. Only read a name near an actual lock.</summary>
internal sealed class KiboHuntVision : IDisposable
{
    private static readonly Regex Level = new(@"^(?:Lv\.?[0-9]{1,3}|[0-9]{1,3}级)|(?:Lv\.?[0-9]{1,3}|[0-9]{1,3}级)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private readonly List<Mat> _originals = [];
    private readonly SpecialKiboReader _special;
    internal PpOcrReader Ocr { get; } = new();

    internal KiboHuntVision()
    {
        static Mat Load(string name)
        {
            var path = Path.Combine(AppContext.BaseDirectory, "assets", "route-actions", $"marker-{name}.png");
            var mat = Cv2.ImDecode(File.ReadAllBytes(path), ImreadModes.Color);
            if (!mat.Empty()) return mat;
            mat.Dispose();
            throw new InvalidDataException($"特殊奇波标记素材无效：{name}");
        }
        try
        {
            foreach (var name in new[] { "kibo", "kibo-alternate", "kibo-bright-alternate" }) _originals.Add(Load(name));
            _special = new SpecialKiboReader(Load, _originals.ToArray(), []);
        }
        catch
        {
            foreach (var mat in _originals) mat.Dispose();
            Ocr.Dispose();
            throw;
        }
    }

    private readonly Mat _nameplate = LoadNameplate();

    private static Mat LoadNameplate()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "assets", "route-actions", "marker-special-name.png");
        return File.Exists(path) ? Cv2.ImDecode(File.ReadAllBytes(path), ImreadModes.Color) : new Mat();
    }

    internal bool Special(FrameSnapshot frame, CancellationToken token) => ReadMarkers(frame, token).Count > 0
        || LocateSpecial(frame).Count > 0 || Nameplates(frame).Length > 0;

    internal List<SpecialPlate> LocateSpecial(FrameSnapshot frame, SpecialPlate? previous = null)
        => CaptureSight.Detect(frame, _nameplate, previous);

    internal unsafe (int X, int Y)[] Nameplates(FrameSnapshot frame)
    {
        if (_nameplate.Empty()) return [];
        var hits = new List<(int X, int Y)>();
        fixed (byte* pixels = frame.Pixels.Span)
        {
            using var raw = Mat.FromPixelData(frame.Height, frame.Width, MatType.CV_8UC4, (nint)pixels);
            using var crop = new Mat(raw, new Rect(300, 120, 1320, 700));
            using var bgr = new Mat();
            Cv2.CvtColor(crop, bgr, ColorConversionCodes.BGRA2BGR);
            using var small = new Mat();
            Cv2.Resize(bgr, small, new Size(660, 350), interpolation: InterpolationFlags.Area);
            using var template = new Mat();
            using var scores = new Mat();
            foreach (var scale in new[] { .5, .4, .65, .85, 1.25 })
            {
                Cv2.Resize(_nameplate, template, default, scale, scale, InterpolationFlags.Area);
                Cv2.MatchTemplate(small, template, scores, TemplateMatchModes.CCoeffNormed);
                for (var i=0; i<3; i++)
                {
                    Cv2.MinMaxLoc(scores, out _, out var score, out _, out var pos);
                    if (!(score >= .67)) break;
                    Cv2.Rectangle(scores, new Rect(pos.X-12, pos.Y-7, 25, 15), Scalar.All(-1), -1);
                    var x = 300 + 2*pos.X + template.Width;
                    var y = 120 + 2*pos.Y + template.Height;
                    if (!hits.Any(p => Math.Abs(x-p.X)<38 && Math.Abs(y-p.Y)<22)) hits.Add((x,y));
                }
            }
        }
        return hits.ToArray();
    }

    internal unsafe SpecialKiboReading ReadMarkers(FrameSnapshot frame, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        fixed (byte* pixels = frame.Pixels.Span)
        {
            using var raw = Mat.FromPixelData(frame.Height, frame.Width, MatType.CV_8UC4, (nint)pixels);
            using var bgr = new Mat();
            Cv2.CvtColor(raw, bgr, ColorConversionCodes.BGRA2BGR);
            return _special.Read(bgr, token);
        }
    }

    internal async Task<string?> ReadNameAsync(FrameSnapshot frame, ClientPoint point, string[] species, CancellationToken token)
    {
        if (point.X is < 440 or > 1480 || point.Y is < 180 or > 900 || EnemyHealthBars.BossGauge(frame)) return null;
        var top = Math.Max(105, point.Y - 275);
        var region = new PixelRegion(point.X - 175, top, 350, point.Y - top);
        return Match(await Ocr.ReadAsync(frame, token, region, 2), point, species);
    }

    internal static string? Match(IReadOnlyList<TextRegion> lines, ClientPoint point, string[] species)
    {
        string? found = null;
        foreach (var line in lines)
        {
            var dy = point.Y - (line.Y + line.Height / 2);
            if (!(dy is >= 12 and <= 270 && Math.Abs(line.X + line.Width / 2 - point.X) <= 85
                && line.Width > 0 && line.Height is >= 9 and <= 55)) continue;
            var text = Level.Replace(string.Concat(line.Text.Where(c => !char.IsWhiteSpace(c))), "");
            if (!text.Any(char.IsLetter)) continue;
            // Multiple possible nameplates, extra words and partial matches do not establish identity.
            if (found is not null || !(line.Confidence >= .88) || !species.Contains(text, StringComparer.Ordinal)) return null;
            found = text;
        }
        return found;
    }

    public void Dispose()
    {
        _nameplate.Dispose();
        _special.Dispose();
        foreach (var mat in _originals) mat.Dispose();
        Ocr.Dispose();
    }
}
