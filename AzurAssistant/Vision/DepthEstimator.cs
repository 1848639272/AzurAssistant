using System.IO;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace AzurAssistant.Vision;

/// <summary>
/// Depth Anything V2（ONNX）单目深度估计：输入游戏画面 → 输出相对深度图（0..1，小=近）。
/// 模型放 <c>assets/ai-model/depth_anything_v2_vits.onnx</c>；没有模型时 <see cref="TryCreate"/> 返回 null，
/// 上层据此把「AI 视觉模型」标成不可用，其余识别方式照常。
/// </summary>
public sealed class DepthEstimator : IDisposable
{
    public const string VitsFileName = "depth_anything_v2_vits.onnx";
    public const string VitlFileName = "depth_anything_v2_vitl_quantized.onnx";

    private static readonly float[] Mean = { 0.485f, 0.456f, 0.406f };
    private static readonly float[] Std = { 0.229f, 0.224f, 0.225f };

    private readonly InferenceSession _session;
    private readonly string _inputName;
    private readonly int _inSize;

    public string ModelPath { get; }

    private DepthEstimator(InferenceSession session, string inputName, string path, int inSize)
    {
        _session = session;
        _inputName = inputName;
        ModelPath = path;
        _inSize = inSize;
    }

    public static string ModelDirectory => Path.Combine(AppContext.BaseDirectory, "assets", "ai-model");

    public static string DefaultModelPath => PathFor("vits");

    /// <summary>某个档位的模型路径（"vits" / "vitl"）。</summary>
    public static string PathFor(string variant) =>
        Path.Combine(ModelDirectory, string.Equals(variant, "vitl", StringComparison.OrdinalIgnoreCase) ? VitlFileName : VitsFileName);

    /// <summary>内置档位是否存在（AI 模式是否可用只取决于这一句，不做任何推理）。</summary>
    public static bool Available => File.Exists(PathFor("vits"));

    public static bool IsAvailable(string variant) => File.Exists(PathFor(variant));

    /// <summary>
    /// 创建会话。variant: "vits"（内置 27.5 MB）或 "vitl"（348 MB 量化版，需自行安装）。
    /// 输入尺寸从 ONNX 元数据读，避免硬编码。没有模型或加载失败返回 null。
    /// </summary>
    public static DepthEstimator? TryCreate(string variant = "vits")
    {
        var path = PathFor(variant);
        if (!File.Exists(path)) return null;
        try
        {
            var options = new SessionOptions
            {
                IntraOpNumThreads = 4,
                InterOpNumThreads = 1,
            };
            var session = new InferenceSession(path, options);
            var input = session.InputMetadata.First().Key;
            var inSize = 392;
            var dims = session.InputMetadata.First().Value.Dimensions;
            if (dims.Length == 4 && dims[2] > 0) inSize = dims[2];
            return new DepthEstimator(session, input, path, inSize);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 估算深度。入参是 BGRA 像素（和采集层一致），输出 <paramref name="outW"/>×<paramref name="outH"/> 的相对深度（0..1，小=近）。
    /// </summary>
    public float[] Estimate(byte[] bgra, int width, int height, int outW, int outH)
    {
        if (bgra.Length < width * height * 4) throw new ArgumentException("像素不足", nameof(bgra));
        var rgb = ResizeToRgb(bgra, width, height, _inSize, _inSize);
        int plane = _inSize * _inSize;
        var tensor = new DenseTensor<float>(new float[3 * plane], new[] { 1, 3, _inSize, _inSize });
        var span = tensor.Buffer.Span;
        for (int i = 0; i < plane; i++)
        {
            int o = i * 3;
            span[i] = (rgb[o] / 255f - Mean[0]) / Std[0];
            span[plane + i] = (rgb[o + 1] / 255f - Mean[1]) / Std[1];
            span[plane * 2 + i] = (rgb[o + 2] / 255f - Mean[2]) / Std[2];
        }

        using var results = _session.Run(new[] { NamedOnnxValue.CreateFromTensor(_inputName, tensor) });
        var output = results.First().AsTensor<float>();
        var dims = output.Dimensions;
        int oh, ow;
        if (dims.Length >= 4) { oh = dims[2]; ow = dims[3]; }
        else if (dims.Length == 3) { oh = dims[1]; ow = dims[2]; }
        else { oh = dims[dims.Length - 2]; ow = dims[dims.Length - 1]; }
        var flat = output.ToArray();
        float[] raw;
        if (dims.Length <= 3)
        {
            // 输出直接是 [1,H,W]（Depth Anything V2 就是这种），展平即结果
            raw = flat;
            oh = flat.Length / Math.Max(oh, 1);
            if (oh <= 0 || flat.Length % Math.Max(oh, 1) != 0) { oh = (int)Math.Sqrt(flat.Length); }
        }
        else
        {
            raw = new float[ow * oh];
            Array.Copy(flat, raw, Math.Min(raw.Length, flat.Length));
        }

        float min = float.MaxValue, max = float.MinValue;
        foreach (var v in raw)
        {
            if (v < min) min = v;
            if (v > max) max = v;
        }
        float range = MathF.Max(max - min, 1e-9f);
        for (int i = 0; i < raw.Length; i++) raw[i] = (raw[i] - min) / range;

        return ResizeNearest(raw, ow, oh, outW, outH);
    }

    private static byte[] ResizeToRgb(byte[] bgra, int w, int h, int ow, int oh)
    {
        var rgb = new byte[ow * oh * 3];
        for (int y = 0; y < oh; y++)
        {
            double sy = (y + 0.5) * h / oh - 0.5;
            int y0 = Math.Clamp((int)Math.Floor(sy), 0, h - 1);
            int y1 = Math.Min(y0 + 1, h - 1);
            double fy = Math.Clamp(sy - y0, 0, 1);
            for (int x = 0; x < ow; x++)
            {
                double sx = (x + 0.5) * w / ow - 0.5;
                int x0 = Math.Clamp((int)Math.Floor(sx), 0, w - 1);
                int x1 = Math.Min(x0 + 1, w - 1);
                double fx = Math.Clamp(sx - x0, 0, 1);
                int o = (y * ow + x) * 3;
                for (int c = 0; c < 3; c++)
                {
                    // BGRA 里的 B,G,R 顺序 → RGB
                    int src = c == 0 ? 2 : c == 1 ? 1 : 0;
                    double v00 = bgra[(y0 * w + x0) * 4 + src];
                    double v10 = bgra[(y0 * w + x1) * 4 + src];
                    double v01 = bgra[(y1 * w + x0) * 4 + src];
                    double v11 = bgra[(y1 * w + x1) * 4 + src];
                    rgb[o + c] = (byte)Math.Clamp((v00 * (1 - fx) + v10 * fx) * (1 - fy) + (v01 * (1 - fx) + v11 * fx) * fy, 0, 255);
                }
            }
        }
        return rgb;
    }

    private static float[] ResizeNearest(float[] src, int sw, int sh, int ow, int oh)
    {
        var dst = new float[ow * oh];
        for (int y = 0; y < oh; y++)
        {
            int sy = Math.Min(sh - 1, y * sh / oh);
            for (int x = 0; x < ow; x++)
                dst[y * ow + x] = src[sy * sw + Math.Min(sw - 1, x * sw / ow)];
        }
        return dst;
    }

    public void Dispose() => _session.Dispose();
}
