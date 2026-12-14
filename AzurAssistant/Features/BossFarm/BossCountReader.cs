using System.IO;
using System.Text.RegularExpressions;
using AzurAssistant.Contracts;
using AzurAssistant.Vision;
using OpenCvSharp;

namespace AzurAssistant.Features.BossFarm;

/// <summary>
/// 读地图右侧详情面板里的「· 本日剩余挑战次数 N/5」。
/// 读到 N 就能直接决定这个点位今天还要打几次（N=0 直接跳过），不用再靠 10 秒/75 秒的兜底规则猜。
/// <para>
/// 之前读不到有两个原因：一是原来的取样框从 x=1310 开始，把「· 本日剩余挑战次数」那串字也框进去了，
/// OCR 容易整行糊掉；二是只认半角斜杠。现在先读"只框数字"的窄框，失败再退回整行宽框。
/// </para>
/// </summary>
public static partial class BossCountReader
{
    [GeneratedRegex(@"(\d{1,2})\s*[/／|lI]\s*(\d{1,2})")]
    private static partial Regex CountPattern();

    /// <summary>只框住 "N/5" 的框（实测：数字在面板中下部，纵向比我一开始估的低一些）。</summary>
    public static readonly BossFarmRect TightRegion = new(1600, 460, 300, 110);
    /// <summary>整行宽框，窄框读不到时兜底（放宽到 140 像素高，避免行位置随面板内容浮动导致切掉）。</summary>
    public static readonly BossFarmRect WideRegion = new(1380, 430, 520, 150);
    /// <summary>整个右侧详情面板：面板内容随 Boss 不同高度会浮动，最后用它兜底。</summary>
    public static readonly BossFarmRect PanelRegion = new(1370, 180, 550, 600);

    /// <summary>返回剩余次数；读不到返回 null（调用方退回兜底规则）。</summary>
    public static async Task<int?> ReadRemainingAsync(PpOcrReader ocr, FrameSnapshot frame, BossFarmRect region,
        CancellationToken token, Action<string>? log = null)
    {
        if (frame.Width != 1920 || frame.Height != 1080)
        {
            log?.Invoke($"次数 OCR 跳过：画面尺寸不是 1920×1080 而是 {frame.Width}×{frame.Height}");
            return null;
        }
        foreach (var candidate in new[] { TightRegion, region, WideRegion, PanelRegion })
        {
            if (await ReadAsync(ocr, frame, candidate, token, log) is { } value) return value;
        }
        // 连续几种框都读不到：把宽框和窄框都存成图片，方便事后看 OCR 到底看到什么。
        SaveDebug(frame, TightRegion, "debug-count-tight.png", log);
        SaveDebug(frame, WideRegion, "debug-count-wide.png", log);
        return null;
    }

    private static DateTime _lastDebugSave = DateTime.MinValue;
    private static void SaveDebug(FrameSnapshot frame, BossFarmRect region, string name, Action<string>? log)
    {
        // 每 30 秒最多落盘一次：PNG 编码跑在识别线程上，频繁写盘会拖出明显顿挫。
        if ((DateTime.UtcNow - _lastDebugSave).TotalSeconds < 30) return;
        _lastDebugSave = DateTime.UtcNow;
        try
        {
            var area = new KiboFarmRegion2(region.X, region.Y, region.Width, region.Height);
            using var mat = MapImageMatcher.ReadRegion(frame, area.ToPixelRegion());
            var path = Path.Combine(BossFarmPoints.DirectoryPath, name);
            Directory.CreateDirectory(BossFarmPoints.DirectoryPath);
            Cv2.ImWrite(path, mat);
            log?.Invoke($"次数 OCR 取样已保存：{path}");
        }
        catch (Exception ex) when (ex is OpenCVException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            log?.Invoke("保存次数取样失败：" + ex.Message);
        }
    }

    private static async Task<int?> ReadAsync(PpOcrReader ocr, FrameSnapshot frame, BossFarmRect region,
        CancellationToken token, Action<string>? log)
    {
        var area = new KiboFarmRegion2(region.X, region.Y, region.Width, region.Height);
        IReadOnlyList<TextRegion> texts;
        try { texts = await ocr.ReadAsync(frame, token, area.ToPixelRegion()); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log?.Invoke($"次数 OCR 抛异常：{ex.GetType().Name}: {ex.Message}");
            return null;
        }
        if (log is not null && texts.Count > 0)
            log($"次数 OCR 在 ({region.X},{region.Y},{region.Width},{region.Height}) 读到：{string.Join(" | ", texts.Select(t => (t.Text ?? "").Trim()))}");
        // **只认分母 = 5 的「N/5」**：面板上那行写死是「/5」，而 OCR 会把面板里别的文字读成「0/1」之类，
        // 以前取第一个匹配就返回 → 把 4/5 读成 0/5 → 误判"今日次数已用完" → 关面板跳过点位、根本不传送
        // （23:03 柯瑞夏）。宁可读不到（走"按每天 5 次兜底"），也不能误读成 0 就跳过一个点位。
        foreach (var text in texts)
        {
            var match = CountPattern().Match(text.Text ?? "");
            if (!match.Success) continue;
            if (!int.TryParse(match.Groups[1].Value, out var remaining)) continue;
            if (!int.TryParse(match.Groups[2].Value, out var total)) continue;
            if (total != BossPointProgress.DailyKills) continue;
            if (remaining < 0 || remaining > total) continue;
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
