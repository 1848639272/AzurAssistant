using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AzurAssistant.Contracts;
using AzurAssistant.Vision;

namespace AzurAssistant.CloudGame;

/// <summary>
/// 「识别诊断」: saves the current cloud frame and every template's best score against its threshold, so the effect of
/// stream compression on recognition can be measured page by page. Sends no input.
/// </summary>
internal static class CloudRecognitionReport
{
    private static readonly string[] AssetSets = ["daily", "activity", "shop", "battle-pass", "commissions", "hatchery"];

    public static async Task<string> RunAsync(CloudGameHost host, string logDirectory, Action<string> log, CancellationToken token)
    {
        var frame = await new CloudFrameSource(host).ReadAsync(token);
        return await Task.Run(() => Write(frame, host, logDirectory, log), token);
    }

    private static string Write(FrameSnapshot frame, CloudGameHost host, string logDirectory, Action<string> log)
    {
        var directory = Path.Combine(logDirectory, "cloud");
        Directory.CreateDirectory(directory);
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var imagePath = Path.Combine(directory, $"cloud-diagnostic-{stamp}.png");
        var reportPath = Path.Combine(directory, $"cloud-diagnostic-{stamp}.txt");
        var bitmap = BitmapSource.Create(frame.Width, frame.Height, 96, 96, PixelFormats.Bgra32, null, frame.Pixels.ToArray(), frame.Stride);
        bitmap.Freeze();
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using (var output = File.Create(imagePath)) encoder.Save(output);

        var rows = new List<(string Id, double Score, double Threshold)>();
        var text = new StringBuilder();
        var game = host.Viewport;
        text.AppendLine($"蔚蓝助手云游戏识别诊断 {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        text.AppendLine($"画面：{(host.LastCaptureSize is { } s && (s.Width != frame.Width || s.Height != frame.Height) ? $"码流 {s.Width}×{s.Height} 缩放到 " : "")}{frame.Width}×{frame.Height}；" +
            $"元素={game?.Kind}；截图方式={host.CaptureMethod}；1080p 锁定={(host.Lock1080p ? "开" : "关")}");
        text.AppendLine("说明：差值 = 得分 − 阈值。差值 ≥ 0 表示当前画面上能识别到该模板；只有当前页面应该出现的按钮才需要关注。");
        text.AppendLine();
        foreach (var set in AssetSets)
        {
            var folder = Path.Combine(AppContext.BaseDirectory, "assets", set);
            TemplateCatalog catalog;
            TemplateManifest manifest;
            try
            {
                catalog = new TemplateCatalog(folder);
                manifest = JsonSerializer.Deserialize<TemplateManifest>(File.ReadAllText(Path.Combine(folder, "recognition.json")))!;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or ArgumentException or NotSupportedException)
            {
                text.AppendLine($"[{set}] 无法加载模板：{ex.Message}");
                continue;
            }
            foreach (var (id, definition) in manifest.Templates.OrderBy(t => t.Key, StringComparer.Ordinal))
            {
                try
                {
                    catalog.Match(frame, id, out var score);
                    rows.Add(($"{set}/{id}", score, definition.Threshold));
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or InvalidDataException)
                {
                    text.AppendLine($"{set}/{id}\t无法匹配：{ex.Message}");
                }
            }
        }
        // The real-time assist's templates use their own manifest format.
        try
        {
            foreach (var entry in CloudRealtimeTemplates.Load().All.OrderBy(e => e.Id, StringComparer.Ordinal))
                rows.Add(($"realtime/{entry.Id}", OpenCvTemplateMatcher.Match(frame, entry.Template, entry.Search).Score, entry.Threshold));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or ArgumentException or NotSupportedException)
        {
            text.AppendLine($"[realtime] 无法加载模板：{ex.Message}");
        }
        var hits = rows.Where(r => r.Score >= r.Threshold).OrderByDescending(r => r.Score - r.Threshold).ToList();
        var near = rows.Where(r => r.Score < r.Threshold && r.Score >= r.Threshold - 0.08).OrderByDescending(r => r.Score - r.Threshold).ToList();
        string Line((string Id, double Score, double Threshold) r) =>
            $"{r.Id,-40}\t得分 {r.Score:0.000}\t阈值 {r.Threshold:0.00}\t差值 {r.Score - r.Threshold:+0.000;-0.000}";
        text.AppendLine($"== 命中（{hits.Count}）==");
        foreach (var r in hits) text.AppendLine(Line(r));
        text.AppendLine();
        text.AppendLine($"== 接近阈值但未命中（差值 −0.08 以内，{near.Count}）==");
        foreach (var r in near) text.AppendLine(Line(r));
        text.AppendLine();
        text.AppendLine("== 全部模板 ==");
        foreach (var r in rows) text.AppendLine(Line(r));
        File.WriteAllText(reportPath, text.ToString(), new UTF8Encoding(true));
        var summary = CloudLog.Prefix + $"识别诊断已保存：{reportPath}（命中 {hits.Count} 个模板，接近阈值未命中 {near.Count} 个；画面 {imagePath}）";
        log(summary);
        return summary;
    }
}
