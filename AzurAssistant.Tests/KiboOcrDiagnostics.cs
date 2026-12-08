using System.IO;
using System.Runtime.InteropServices;
using AzurAssistant.Contracts;
using AzurAssistant.Features.KiboFarm;
using AzurAssistant.Vision;
using OpenCvSharp;

namespace AzurAssistant.Tests;

/// <summary>诊断：把页码识别在真实截图上的结果写到临时文件，便于排查乱翻页问题。</summary>
public sealed class KiboOcrDiagnostics
{
    private const string ShotDirectory = @"F:\AzurPromilia\shots\client";

    [Fact]
    public async Task 诊断_页码识别结果()
    {
        if (!Directory.Exists(ShotDirectory)) return;
        var directory = Path.Combine(TestAssets.Directory, "kibo");
        var layout = KiboFarmLayout.Load(directory);
        using var ocr = new PpOcrReader();
        var lines = new List<string>();

        foreach (var name in new[] { "09-kibo-replace", "09b-kibo-replace-bottom" })
        {
            using var source = Cv2.ImRead(Path.Combine(ShotDirectory, name + ".png"), ImreadModes.Color);
            using var bgra = new Mat(source.Height, source.Width, MatType.CV_8UC4);
            Cv2.CvtColor(source, bgra, ColorConversionCodes.BGR2BGRA);
            var pixels = new byte[source.Width * source.Height * 4];
            Marshal.Copy(bgra.Data, pixels, 0, pixels.Length);
            var frame = new FrameSnapshot(1, TimeSpan.Zero, DateTimeOffset.UnixEpoch, source.Width, source.Height,
                1, 0, pixels);

            var region = layout.PageTitleRegion;
            foreach (var scale in new[] { 1, 2, 3 })
            {
                var texts = await ocr.ReadAsync(frame, CancellationToken.None,
                    new PixelRegion(region.X, region.Y, region.Width, region.Height), scale);
                var joined = string.Concat(texts.Select(text => text.Text));
                lines.Add($"{name} scale={scale}: 段落={texts.Count} 文本=[{joined}] 解析={KiboFarmPlan.ParsePageName(joined)?.ToString() ?? "null"}" +
                          string.Concat(texts.Select(t => $" <{t.Text}|{t.Confidence:F2}>")));
            }

            // 再试一次放大区域：有时候标题左右的图标会把识别带偏。
            var wide = new PixelRegion(region.X - 60, region.Y - 20, region.Width + 120, region.Height + 40);
            var wideTexts = await ocr.ReadAsync(frame, CancellationToken.None, wide, 2);
            var wideJoined = string.Concat(wideTexts.Select(text => text.Text));
            lines.Add($"{name} 大区域 scale=2: 文本=[{wideJoined}] 解析={KiboFarmPlan.ParsePageName(wideJoined)?.ToString() ?? "null"}");
        }

        File.WriteAllLines(Path.Combine(Path.GetTempPath(), "kibo-ocr-report.txt"), lines);
    }
}
