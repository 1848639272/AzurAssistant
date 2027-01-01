using System.Runtime.InteropServices;
using AzurAssistant.Contracts;
using OpenCvSharp;

namespace AzurAssistant.Vision;

public enum TemplateChannel { Gray, RedMinusBlue, GreenMinusRed }
public sealed record ImageTemplate(int Width, int Height, byte[] ChannelPixels, TemplateChannel Channel = TemplateChannel.Gray);
public sealed record TemplateMatch(double Score, ClientPoint Center)
{
    /// <summary>匹配峰在搜索区内的左上角偏移（仅诊断日志用，不参与判定）。</summary>
    public int PeakX { get; init; }
    public int PeakY { get; init; }
}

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
        search.Validate(frame.Width, frame.Height);
        if (template.Width > search.Width || template.Height > search.Height)
            throw new ArgumentException("模板超出搜索区域。");
        var source = frame.Pixels.Span;
        if (source.Length < checked(frame.Width * frame.Height * 4)) throw new ArgumentException("画面像素不足。");
        using var gray = new Mat();
        unsafe
        {
            fixed (byte* first = source)
            {
                var offset = (search.Y * frame.Width + search.X) * 4;
                using var color = Mat.FromPixelData(search.Height, search.Width, MatType.CV_8UC4, (nint)(first + offset), frame.Width * 4L);
                ConvertChannel(color, gray, template.Channel);
            }
        }
        Cv2.MeanStdDev(gray, out _, out var deviation);
        if (deviation.Val0 < 1) return new(0, default);
        using var target = new Mat(template.Height, template.Width, MatType.CV_8UC1);
        Marshal.Copy(template.ChannelPixels, 0, target.Data, template.ChannelPixels.Length);
        using var scores = new Mat();
        Cv2.MatchTemplate(gray, target, scores, TemplateMatchModes.CCoeffNormed);
        Cv2.MinMaxLoc(scores, out var minimum, out var best, out var minimumPoint, out var point);
        if (allowInvertedContrast && -minimum > best) { best = -minimum; point = minimumPoint; }
        return new(double.IsFinite(best) ? best : 0,
            new ClientPoint(search.X + point.X + template.Width / 2, search.Y + point.Y + template.Height / 2))
        {
            PeakX = point.X,
            PeakY = point.Y
        };
    }

    private static void ConvertChannel(Mat source, Mat target, TemplateChannel channel)
    {
        if (channel == TemplateChannel.Gray) { Cv2.CvtColor(source, target, ColorConversionCodes.BGRA2GRAY); return; }
        if (channel == TemplateChannel.GreenMinusRed)
        {
            using var green = new Mat();
            using var redChannel = new Mat();
            Cv2.ExtractChannel(source, green, 1);
            Cv2.ExtractChannel(source, redChannel, 2);
            Cv2.AddWeighted(green, 1, redChannel, -1, 128, target);
            return;
        }
        if (channel != TemplateChannel.RedMinusBlue) throw new ArgumentOutOfRangeException(nameof(channel));
        // Opponent color suppresses neutral lighting while retaining warm/cool shape contrast.
        using var red = new Mat();
        using var blue = new Mat();
        Cv2.ExtractChannel(source, red, 2);
        Cv2.ExtractChannel(source, blue, 0);
        Cv2.AddWeighted(red, 0.5, blue, -0.5, 127.5, target);
    }
}
