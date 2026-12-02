using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace AzurAssistant.CloudGame;

/// <summary>
/// 「网页快照」: saves every visible button, dialog, image, input and embedded page plus a screenshot to
/// <c>logs/cloud/page-snapshot-*</c>, so a page change can be fixed from the files alone. Read-only.
/// </summary>
internal static class CloudPageSnapshot
{
    public static async Task<string?> SaveAsync(CloudGameHost host, string reason)
    {
        var root = host.LogDirectory;
        if (root is null) { host.Log("无法保存网页快照：日志目录未知"); return null; }
        try
        {
            var directory = Path.Combine(root, "cloud");
            Directory.CreateDirectory(directory);
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
            var textPath = Path.Combine(directory, $"page-snapshot-{stamp}.txt");
            var dump = await host.ScanPageAsync("snapshot");
            var text = new StringBuilder();
            text.AppendLine($"蔚蓝助手云游戏网页快照 {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            text.AppendLine($"原因：{reason}");
            var status = host.Status;
            text.AppendLine($"页面状态：{status.Stage}（{status.Description}）；1080p 锁定={(host.Is1080pApplied ? "已应用" : "未应用")}；自动模式={(host.AutomationMode ? "是" : "否")}");
            text.AppendLine($"剩余时长：{host.TimeBalance?.Describe() ?? "未读取到"}");
            var scan = CloudPageScan.Parse(dump);
            text.AppendLine($"摘要：{scan.Describe()}");
            text.AppendLine();
            text.AppendLine("== 原始内容（JSON）==");
            text.AppendLine(JsonSerializer.Serialize(dump, new JsonSerializerOptions
            { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            await File.WriteAllTextAsync(textPath, text.ToString(), new UTF8Encoding(true));
            try { await File.WriteAllBytesAsync(Path.ChangeExtension(textPath, ".png"), await host.CapturePagePngAsync()); }
            catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException or FormatException or JsonException or KeyNotFoundException)
            { host.Log($"网页快照截图失败：{ex.Message}"); }
            host.Log($"已保存网页快照（{reason}）：{textPath}");
            return textPath;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or JsonException)
        {
            host.Log($"保存网页快照失败（{reason}）：{ex.Message}");
            return null;
        }
    }
}
