#if !UPSTREAM
using System.IO;
using AzurAssistant.CloudGame;
using OpenCvSharp;

/// <summary>network-blur &lt;png&gt;...: blur score of cloud frames and of degraded copies (720p, blur, JPEG).</summary>
static class OfflineNetwork
{
    private sealed record Variant(string Name, Func<Mat, Mat> Make);

    private static readonly Variant[] Variants =
    [
        new("原图", m => m.Clone()),
        new("720p 放大", m => Rescale(m, 1280, 720)),
        new("540p 放大", m => Rescale(m, 960, 540)),
        new("轻微模糊 σ0.8", m => Blur(m, 0.8)),
        new("模糊 σ1.5", m => Blur(m, 1.5)),
        new("JPEG 质量 15", m => Jpeg(m, 15)),
        new("720p + JPEG 30", m => { using var r = Rescale(m, 1280, 720); return Jpeg(r, 30); })
    ];

    public static int Blur(IEnumerable<string> files)
    {
        var scores = Variants.ToDictionary(v => v.Name, _ => new List<double>());
        var skipped = Variants.ToDictionary(v => v.Name, _ => 0);
        var textures = Variants.ToDictionary(v => v.Name, _ => new List<double>());
        foreach (var file in files)
        {
            using var color = Cv2.ImDecode(File.ReadAllBytes(file), ImreadModes.Color);
            if (color.Empty() || color.Width != 1920 || color.Height != 1080) { Console.WriteLine($"跳过（不是 1920×1080）：{Path.GetFileName(file)}"); continue; }
            var line = new List<string>();
            foreach (var variant in Variants)
            {
                using var degraded = variant.Make(color);
                var metrics = Measure(degraded);
                textures[variant.Name].Add(metrics.Texture);
                if (metrics.Judgeable) scores[variant.Name].Add(metrics.Blur);
                else skipped[variant.Name]++;
                line.Add(metrics.Judgeable ? $"{metrics.Blur:0.000}/{metrics.Texture:0}" : $"—({metrics.Blur:0.000}/{metrics.Texture:0.0}/{metrics.Luma:0})");
            }
            Console.WriteLine($"{Path.GetFileName(file),-60} {string.Join("  ", line)}");
        }
        Console.WriteLine();
        Console.WriteLine("各版本模糊度（只算细节足够的画面）：最小 / 5% / 中位 / 95% / 最大，无法判断的张数");
        foreach (var variant in Variants)
        {
            var list = scores[variant.Name].Order().ToList();
            Console.WriteLine(list.Count == 0 ? $"  {variant.Name}：没有可判断的画面"
                : $"  {variant.Name,-16} {list[0]:0.000} / {Pct(list, 0.05):0.000} / {Pct(list, 0.5):0.000} / {Pct(list, 0.95):0.000} / {list[^1]:0.000}，无法判断 {skipped[variant.Name]} 张");
        }
        Console.WriteLine("各版本粗细节（8 像素间隔的平均差）：最小 / 5% / 10% / 中位");
        foreach (var variant in Variants)
        {
            var list = textures[variant.Name].Order().ToList();
            if (list.Count > 0) Console.WriteLine($"  {variant.Name,-16} {list[0]:0.0} / {Pct(list, 0.05):0.0} / {Pct(list, 0.1):0.0} / {Pct(list, 0.5):0.0}");
        }
        return 0;
    }

    private static double Pct(List<double> sorted, double p) => sorted[Math.Clamp((int)Math.Ceiling(sorted.Count * p) - 1, 0, sorted.Count - 1)];

    internal static CloudFrameMetrics Measure(Mat bgr)
    {
        using var bgra = new Mat();
        Cv2.CvtColor(bgr, bgra, ColorConversionCodes.BGR2BGRA);
        var pixels = new byte[bgra.Width * bgra.Height * 4];
        System.Runtime.InteropServices.Marshal.Copy(bgra.Data, pixels, 0, pixels.Length);
        return CloudFrameQuality.Measure(pixels, bgra.Width, bgra.Height);
    }

    /// <summary>Like a smaller stream drawn at 1920×1080 by the page (downscale, then bilinear upscale).</summary>
    private static Mat Rescale(Mat m, int width, int height)
    {
        using var small = new Mat();
        Cv2.Resize(m, small, new Size(width, height), 0, 0, InterpolationFlags.Area);
        var back = new Mat();
        Cv2.Resize(small, back, new Size(m.Width, m.Height), 0, 0, InterpolationFlags.Linear);
        return back;
    }

    private static Mat Blur(Mat m, double sigma)
    {
        var result = new Mat();
        Cv2.GaussianBlur(m, result, new Size(0, 0), sigma);
        return result;
    }

    private static Mat Jpeg(Mat m, int quality)
    {
        Cv2.ImEncode(".jpg", m, out var bytes, new ImageEncodingParam(ImwriteFlags.JpegQuality, quality));
        return Cv2.ImDecode(bytes, ImreadModes.Color);
    }
}
#endif
