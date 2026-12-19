using System.IO;
using System.Text.RegularExpressions;
using AzurAssistant.Contracts;
using AzurAssistant.Vision;
using OpenCvSharp;

namespace AzurAssistant.Features.BossFarm;
/// <summary>定位本日次数标签，只对同行数字作严格 N/5 识别。</summary>
public static partial class BossCountReader
{
    [GeneratedRegex(@"^\s*([0-5])\s*[/／]\s*5\s*$")]
    private static partial Regex CountPattern();

    /// <summary>只框住 "N/5" 的框（实测：数字在面板中下部，纵向比我一开始估的低一些）。</summary>
    public static readonly BossFarmRect TightRegion = new(1600, 460, 300, 110);
    /// <summary>整行宽框，窄框读不到时兜底（放宽到 140 像素高，避免行位置随面板内容浮动导致切掉）。</summary>
    public static readonly BossFarmRect WideRegion = new(1380, 430, 520, 150);
    /// <summary>整个右侧详情面板：面板内容随 Boss 不同高度会浮动，最后用它兜底。</summary>
    public static readonly BossFarmRect PanelRegion = new(1370, 180, 550, 600);

    /// <summary>返回剩余次数；读不到返回 null（调用方跳过点位）。</summary>
    public static async Task<int?> ReadRemainingAsync(PpOcrReader ocr, FrameSnapshot frame, BossFarmRect region,
        CancellationToken token, Action<string>? log = null)
    {
        if (BossSignals.DailyLabel(frame) is not { } label) return null;
        var row = new BossFarmRect(1760, label.Y-21, 75, 42);
        return await ReadAsync(ocr,frame,row,token,log);
    }



    private static async Task<int?> ReadAsync(PpOcrReader ocr, FrameSnapshot frame, BossFarmRect region,
        CancellationToken token, Action<string>? log)
    {
        var area = new KiboFarmRegion2(region.X, region.Y, region.Width, region.Height);
        IReadOnlyList<TextRegion> texts;
        try { texts = await ocr.ReadAsync(frame, token, area.ToPixelRegion(), scale: 3); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log?.Invoke($"次数 OCR 抛异常：{ex.GetType().Name}: {ex.Message}");
            return null;
        }
        if (log is not null && texts.Count > 0)
            log($"次数 OCR 在 ({region.X},{region.Y},{region.Width},{region.Height}) 读到：{string.Join(" | ", texts.Select(t => (t.Text ?? "").Trim()))}");

        return Parse(string.Concat(texts.Select(t=>t.Text)));
    }

    internal static int? Parse(string text)
    {
        var match=CountPattern().Match(text);
        return match.Success ? int.Parse(match.Groups[1].Value) : null;
    }
}

/// <summary>OCR 需要的最小区域包装（避免 Features 层直接依赖 Vision 的 PixelRegion 构造细节）。</summary>
public readonly record struct KiboFarmRegion2(int X, int Y, int Width, int Height)
{
    public PixelRegion ToPixelRegion() => new(X, Y, Width, Height);
}
