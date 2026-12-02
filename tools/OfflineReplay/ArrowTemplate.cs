using System.IO;
using OpenCvSharp;

/// <summary>
/// Builds and checks the minimap facing template (assets/cloud/minimap-arrow.png) from real stream arrows.
///   arrow-extract labels.csv imagesDir outDir   81×81 patches around the minimap centre, named &lt;degrees&gt;.png
///   arrow-eval samplesDir                        leave-one-out error per sample
///   arrow-build samplesDir out.png               the template from all samples (BGR, north-up, 41×41) and its mask
/// Samples: tools/OfflineReplay/arrow-samples, headed by the walked direction in the log.
/// </summary>
static class ArrowTemplate
{
    public const int Patch = 81, Half = 40, T = 41, TH = 20;

    public static int Extract(string labels, string images, string outDir)
    {
        Directory.CreateDirectory(outDir);
        foreach (var line in File.ReadAllLines(labels).Where(l => l.Contains(',')))
        {
            var parts = line.Split(',');
            using var frame = Cv2.ImRead(Path.Combine(images, parts[0]), ImreadModes.Color);
            using var patch = new Mat(frame, new Rect(144 - Half, 124 - Half, Patch, Patch));
            var name = parts[1];
            for (var n = 2; File.Exists(Path.Combine(outDir, name + ".png")); n++) name = $"{parts[1]}-{n}";
            Cv2.ImWrite(Path.Combine(outDir, name + ".png"), patch);
        }
        return 0;
    }

    public record Sample(string Name, Mat Patch, double? Truth);

    public static List<Sample> LoadSamples(string dir) => Directory.GetFiles(dir, "*.png").Order().Select(f =>
    {
        var name = Path.GetFileNameWithoutExtension(f);
        var degrees = name.Split('-')[0];
        return new Sample(name, Cv2.ImRead(f, ImreadModes.Color), double.TryParse(degrees, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : null);
    }).ToList();

    /// <summary>Loose arrow-colour test (bright yellow-orange) used only to centre a patch.</summary>
    public static Point2d? ArrowCentre(Mat patch)
    {
        using var mask = new Mat(patch.Size(), MatType.CV_8UC1, Scalar.All(0));
        for (var y = Half - 15; y <= Half + 15; y++)
            for (var x = Half - 15; x <= Half + 15; x++)
            {
                var p = patch.At<Vec3b>(y, x);
                if (p.Item2 >= 190 && p.Item2 - p.Item0 >= 70 && p.Item1 >= 120) mask.Set(y, x, (byte)255);
            }
        using var labels = new Mat(); using var stats = new Mat(); using var centroids = new Mat();
        Cv2.ConnectedComponentsWithStats(mask, labels, stats, centroids);
        var best = -1; var area = 0;
        for (var i = 1; i < stats.Rows; i++)
        {
            var a = stats.At<int>(i, 4);
            var cx = centroids.At<double>(i, 0) - Half; var cy = centroids.At<double>(i, 1) - Half;
            if (a > area && cx * cx + cy * cy < 100) { area = a; best = i; }
        }
        return best < 0 || area < 12 ? null : new Point2d(centroids.At<double>(best, 0), centroids.At<double>(best, 1));
    }

    /// <summary>Rotates the patch so the arrow (heading <paramref name="degrees"/>, north-clockwise) points north, centred.</summary>
    public static Mat Upright(Mat patch, Point2d centre, double degrees)
    {
        using var m = Cv2.GetRotationMatrix2D(new Point2f((float)centre.X, (float)centre.Y), degrees, 1);
        m.Set(0, 2, m.At<double>(0, 2) + TH - centre.X);
        m.Set(1, 2, m.At<double>(1, 2) + TH - centre.Y);
        var output = new Mat();
        using var f = new Mat(); patch.ConvertTo(f, MatType.CV_32FC3);
        Cv2.WarpAffine(f, output, m, new Size(T, T), InterpolationFlags.Linear, BorderTypes.Replicate);
        return output;
    }

    public static (Mat Template, Mat Mask) Build(IEnumerable<Sample> samples)
    {
        var sum = new Mat(T, T, MatType.CV_32FC3, Scalar.All(0));
        var count = 0;
        foreach (var s in samples)
        {
            if (s.Truth is not { } truth || ArrowCentre(s.Patch) is not { } c) continue;
            using var u = Upright(s.Patch, c, truth);
            Cv2.Add(sum, u, sum); count++;
        }
        var template = new Mat(); sum.ConvertTo(template, MatType.CV_32FC3, 1.0 / count); sum.Dispose();
        // Mask: where the average looks like the arrow (bright orange body or its dark outline next to it).
        var mask = new Mat(T, T, MatType.CV_8UC1, Scalar.All(0));
        for (var y = 0; y < T; y++)
            for (var x = 0; x < T; x++)
            {
                var p = template.At<Vec3f>(y, x);
                if (p.Item2 >= 170 && p.Item2 - p.Item0 >= 60) mask.Set(y, x, (byte)255);
            }
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(5, 5));
        Cv2.Dilate(mask, mask, kernel);
        return (template, mask);
    }

    public sealed record Reading(double Degrees, double Score, double Margin, Point Shift);

    /// <summary>Best rotation of the template over the patch centre (±6 px), north-clockwise.</summary>
    public static Reading Match(Mat patch, Mat template, Mat mask, Func<Mat, Mat> feature)
    {
        using var f = new Mat(); patch.ConvertTo(f, MatType.CV_32FC3);
        const int search = 6;
        using var area = new Mat(f, new Rect(Half - TH - search, Half - TH - search, T + 2 * search, T + 2 * search));
        using var areaFeature = feature(area);
        var scores = new double[120];
        var shifts = new Point[120];
        for (var i = 0; i < 120; i++)
        {
            var degrees = i * 3;
            using var m = Cv2.GetRotationMatrix2D(new Point2f(TH, TH), -degrees, 1);
            using var rotated = new Mat(); using var rotatedMask = new Mat();
            Cv2.WarpAffine(template, rotated, m, new Size(T, T), InterpolationFlags.Linear, BorderTypes.Replicate);
            Cv2.WarpAffine(mask, rotatedMask, m, new Size(T, T), InterpolationFlags.Nearest);
            using var tf = feature(rotated);
            using var result = new Mat();
            Cv2.MatchTemplate(areaFeature, tf, result, TemplateMatchModes.CCoeffNormed, rotatedMask);
            Cv2.PatchNaNs(result, -1);
            Cv2.MinMaxLoc(result, out _, out var max, out _, out var loc);
            scores[i] = max; shifts[i] = new(loc.X - search, loc.Y - search);
        }
        var best = Array.IndexOf(scores, scores.Max());
        var other = scores.Where((_, i) => Math.Min(Math.Abs(i - best), 120 - Math.Abs(i - best)) > 15).Max();
        // Parabolic refinement between neighbours.
        double left = scores[(best + 119) % 120], right = scores[(best + 1) % 120], mid = scores[best];
        var denominator = left - 2 * mid + right;
        var offset = Math.Abs(denominator) < 1e-9 ? 0 : Math.Clamp(.5 * (left - right) / denominator, -.5, .5);
        return new(((best + offset) * 3 + 360) % 360, scores[best], scores[best] - other, shifts[best]);
    }

    public static Mat Bgr(Mat m) => m.Clone();
    public static Mat Orangeness(Mat m)
    {
        var ch = m.Split();
        var o = new Mat(); Cv2.Subtract(ch[2], ch[0], o);
        foreach (var c in ch) c.Dispose();
        return o;
    }
    public static Mat Gray(Mat m) { var g = new Mat(); Cv2.CvtColor(m, g, ColorConversionCodes.BGR2GRAY); return g; }

    public static double Error(double a, double b) { var d = Math.Abs(a - b) % 360; return d > 180 ? 360 - d : d; }

    public static int Evaluate(string dir)
    {
        var samples = LoadSamples(dir);
        var labelled = samples.Where(s => s.Truth is not null).ToList();
        foreach (var (name, feature) in new (string, Func<Mat, Mat>)[] { ("彩色", Bgr), ("橙色度", Orangeness), ("灰度", Gray) })
        {
            Console.WriteLine($"=== 特征：{name}（留一法：每张用其余 {labelled.Count - 1} 张做模板）");
            var rows = new List<(Sample S, Reading R, double Err)>();
            foreach (var s in labelled)
            {
                var (template, mask) = Build(labelled.Where(o => o != s));
                var r = Match(s.Patch, template, mask, feature);
                var err = Error(r.Degrees, s.Truth!.Value);
                rows.Add((s, r, err));
                Console.WriteLine($"  {s.Name,-28} 真值 {s.Truth,6:0.0} 读出 {r.Degrees,6:0.0} 误差 {err,5:0.0} 得分 {r.Score:F2} 差距 {r.Margin:F2} 偏移 ({r.Shift.X},{r.Shift.Y})");
                template.Dispose(); mask.Dispose();
            }
            Console.WriteLine($"  汇总：≤10° {rows.Count(r => r.Err <= 10)}，≤20° {rows.Count(r => r.Err <= 20)}，>45° {rows.Count(r => r.Err > 45)}，共 {rows.Count}");
            foreach (var (minScore, minMargin) in new[] { (.5, .05), (.6, .05), (.6, .1), (.7, .1), (.7, .15), (.8, .1) })
            {
                var accepted = rows.Where(r => r.R.Score >= minScore && r.R.Margin >= minMargin).ToList();
                Console.WriteLine($"  门槛 得分≥{minScore} 差距≥{minMargin}：接受 {accepted.Count}/{rows.Count}，其中误差>20° {accepted.Count(r => r.Err > 20)}，最大误差 {(accepted.Count == 0 ? 0 : accepted.Max(r => r.Err)):0}");
            }
        }
        return 0;
    }
}

static class ArrowBuild
{
    /// <summary>arrow-build samplesDir out.png: the north-up average of all labelled samples, 8-bit BGR 41×41.</summary>
    public static int Run(string dir, string output)
    {
        var (template, mask) = ArrowTemplate.Build(ArrowTemplate.LoadSamples(dir));
        using var bytes = new OpenCvSharp.Mat(); template.ConvertTo(bytes, OpenCvSharp.MatType.CV_8UC3);
        OpenCvSharp.Cv2.ImWrite(output, bytes);
        Console.WriteLine($"模板 {bytes.Width}×{bytes.Height}，掩码像素 {OpenCvSharp.Cv2.CountNonZero(mask)}");
        template.Dispose(); mask.Dispose();
        return 0;
    }
}
