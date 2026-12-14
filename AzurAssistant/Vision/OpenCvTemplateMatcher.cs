using System.Runtime.InteropServices;
using AzurAssistant.Contracts;
using OpenCvSharp;

namespace AzurAssistant.Vision;

public enum TemplateChannel { Gray, RedMinusBlue }
public sealed record ImageTemplate(int Width, int Height, byte[] ChannelPixels, TemplateChannel Channel = TemplateChannel.Gray);
public sealed record TemplateMatch(double Score, ClientPoint Center);

public static class OpenCvTemplateMatcher
{
    public const double DefaultUiThreshold = 0.85;

    public static ImageTemplate Create(int width, int height, ReadOnlySpan<byte> bgra, TemplateChannel channel = TemplateChannel.Gray)
    {
        using var color = new Mat(height, width, MatType.CV_8UC4);
        if (bgra.Length != checked(width * height * 4)) throw new ArgumentException("模板像素尺寸无效。");
        Marshal.Copy(bgra.ToArray(), 0, color.Data, bgra.Length);
        using var gray = new Mat();
        ConvertChannel(color, gray, channel);
        Cv2.MeanStdDev(gray, out _, out var deviation);
        if (deviation.Val0 < 1) throw new ArgumentException("模板缺少可匹配的图像特征。");
        var pixels = new byte[width * height];
        Marshal.Copy(gray.Data, pixels, 0, pixels.Length);
        return new(width, height, pixels, channel);
    }

    public static TemplateMatch Match(FrameSnapshot frame, ImageTemplate template, PixelRegion search, bool allowInvertedContrast = false)
    {
        // **云游戏 canvas 常是 1918×1080（宽度差 1~2 px）**：搜索区域以前直接按 1920×1080 的坐标去
        // Validate(frame.Width…)，差 2 px 就"识别区域超出画面"或认不出来 —— 世界 HUD 模板（world-menu /
        // world-hud）在云游戏原始帧上就是这么失效的，连带战斗流程整段瞎掉（读不到帧、不出手）。
        // 现在把区域按实际画幅等比缩放并夹进画面：1920±40 的画幅都按 1920×1080 的坐标来解释。
        search = FitRegion(search, template, frame.Width, frame.Height);
        search.Validate(frame.Width, frame.Height);
        if (template.Width > search.Width || template.Height > search.Height)
            throw new ArgumentException("模板超出搜索区域。");
        var pixels = new byte[checked(search.Width * search.Height * 4)];
        for (var y = 0; y < search.Height; y++)
            frame.Pixels.Span.Slice(((search.Y + y) * frame.Width + search.X) * 4, search.Width * 4)
                .CopyTo(pixels.AsSpan(y * search.Width * 4));
        using var color = new Mat(search.Height, search.Width, MatType.CV_8UC4);
        Marshal.Copy(pixels, 0, color.Data, pixels.Length);
        using var gray = new Mat();
        ConvertChannel(color, gray, template.Channel);
        Cv2.MeanStdDev(gray, out _, out var deviation);
        if (deviation.Val0 < 1) return new(0, default);
        using var target = new Mat(template.Height, template.Width, MatType.CV_8UC1);
        Marshal.Copy(template.ChannelPixels, 0, target.Data, template.ChannelPixels.Length);
        using var scores = new Mat();
        Cv2.MatchTemplate(gray, target, scores, TemplateMatchModes.CCoeffNormed);
        Cv2.MinMaxLoc(scores, out var minimum, out var best, out var minimumPoint, out var point);
        if (allowInvertedContrast && -minimum > best) { best = -minimum; point = minimumPoint; }
        return new(double.IsFinite(best) ? best : 0,
            new ClientPoint(search.X + point.X + template.Width / 2, search.Y + point.Y + template.Height / 2));
    }

    /// <summary>把按 1920×1080 定义的模板搜索区域映射到实际画幅（1920±40 / 1080±40 才缩放，其余原样返回）。</summary>
    private static PixelRegion FitRegion(PixelRegion region, ImageTemplate template, int width, int height)
    {
        if (width <= 0 || height <= 0) return region;
        if (Math.Abs(width - 1920) > 40 || Math.Abs(height - 1080) > 40) return region;
        if (width == 1920 && height == 1080) return region;
        double sx = width / 1920.0, sy = height / 1080.0;
        int x = (int)Math.Round(region.X * sx), y = (int)Math.Round(region.Y * sy);
        int w = Math.Max(template.Width, (int)Math.Round(region.Width * sx));
        int h = Math.Max(template.Height, (int)Math.Round(region.Height * sy));
        // 夹进画面（右边/下边贴边），否则 Validate 会抛"识别区域超出画面"。
        x = Math.Clamp(x, 0, Math.Max(0, width - w));
        y = Math.Clamp(y, 0, Math.Max(0, height - h));
        w = Math.Min(w, width);
        h = Math.Min(h, height);
        return new(x, y, w, h);
    }

    private static void ConvertChannel(Mat source, Mat target, TemplateChannel channel)
    {
        if (channel == TemplateChannel.Gray) { Cv2.CvtColor(source, target, ColorConversionCodes.BGRA2GRAY); return; }
        if (channel != TemplateChannel.RedMinusBlue) throw new ArgumentOutOfRangeException(nameof(channel));
        // Opponent color suppresses neutral lighting while retaining warm/cool shape contrast.
        using var red = new Mat();
        using var blue = new Mat();
        Cv2.ExtractChannel(source, red, 2);
        Cv2.ExtractChannel(source, blue, 0);
        Cv2.AddWeighted(red, 0.5, blue, -0.5, 127.5, target);
    }
}
