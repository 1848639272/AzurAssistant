using System.Text.RegularExpressions;
using AzurAssistant.Contracts;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.BossFarm;

/// <summary>
/// 读地图右侧详情面板里的「· 本日剩余挑战次数 N/5」。
/// 读到 N 就能直接决定这个点位今天还要打几次（N=0 直接跳过），不用再靠 10 秒/75 秒的兜底规则猜。
/// </summary>
public static partial class BossCountReader
{
    [GeneratedRegex(@"(\d{1,2})\s*/\s*(\d{1,2})")]
    private static partial Regex CountPattern();

    /// <summary>返回剩余次数；读不到返回 null（调用方退回兜底规则）。</summary>
    public static async Task<int?> ReadRemainingAsync(PpOcrReader ocr, FrameSnapshot frame, BossFarmRect region,
        CancellationToken token)
    {
        if (frame.Width != 1920 || frame.Height != 1080) return null;
        var area = new KiboFarmRegion2(region.X, region.Y, region.Width, region.Height);
        IReadOnlyList<TextRegion> texts;
        try { texts = await ocr.ReadAsync(frame, token, area.ToPixelRegion()); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
        foreach (var text in texts)
        {
            var match = CountPattern().Match(text.Text ?? "");
            if (!match.Success) continue;
            if (!int.TryParse(match.Groups[1].Value, out var remaining)) continue;
            if (!int.TryParse(match.Groups[2].Value, out var total)) continue;
            if (total is < 1 or > 99 || remaining < 0 || remaining > total) continue;
            return remaining;
        }
        return null;
    }
}

/// <summary>OCR 需要的最小区域包装（避免 Features 层直接依赖 Vision 的 PixelRegion 构造细节）。</summary>
public readonly record struct KiboFarmRegion2(int X, int Y, int Width, int Height)
{
    public PixelRegion ToPixelRegion() => new(X, Y, Width, Height);
}
