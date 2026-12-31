using System.Text;
using AzurAssistant.Contracts;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.StartJourney;

public sealed class JourneyUpdateRecognizer(TemplateCatalog templates, PpOcrReader ocr)
{
    private static readonly PixelRegion Body = new(500, 467, 920, 170);

    public async Task<JourneyObservation?> ObserveAsync(FrameSnapshot frame, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var title = templates.Match(frame, "update-title");
        var required = templates.Match(frame, "update-required");
        var resources = templates.Match(frame, "update-resources");
        var confirm = templates.Match(frame, "update-confirm");
        var restart = templates.Match(frame, "update-restart");
        if (title is not null && confirm is { } button)
        {
            if (restart is not null && required is null && resources is null)
                return new(JourneyPage.RestartPrompt, ConfirmPoint: button.Center);
            // 标题和确定按钮必须来自同一帧。正文排版会随资源大小改变。
            var page = ClassifyBody(await ocr.ReadAsync(frame, token, Body));
            if (page == JourneyPage.RestartPrompt || (page == JourneyPage.UpdatePrompt && restart is null))
                return new(page, ConfirmPoint: button.Center);
        }
        // 弹窗证据不完整时阻止使用背景页面的点击目标。
        if (title is not null || required is not null || resources is not null || confirm is not null || restart is not null)
            return new(JourneyPage.Unknown);
        return templates.Match(frame, "update-progress") is not null ? new(JourneyPage.Updating) : null;
    }

    internal static JourneyPage ClassifyBody(IReadOnlyList<TextRegion> blocks)
    {
        // 同行分块的上边缘可能不齐。先按行中心分组，再按横坐标拼接，保留跨行的关键词。
        var sorted = blocks.OrderBy(b => b.Y + b.Height / 2).ToArray();
        var body = new StringBuilder();
        for (var start = 0; start < sorted.Length;)
        {
            var bottom = sorted[start].Y + sorted[start].Height;
            var end = start + 1;
            while (end < sorted.Length && sorted[end].Y + sorted[end].Height / 2 < bottom) end++;
            foreach (var block in sorted[start..end].OrderBy(b => b.X))
                foreach (var c in block.Text)
                    if (!char.IsWhiteSpace(c)) body.Append(c);
            start = end;
        }
        var text = body.ToString();
        if (!text.Contains("更新", StringComparison.Ordinal)) return JourneyPage.Unknown;
        return text.Contains("重启", StringComparison.Ordinal) ? JourneyPage.RestartPrompt : JourneyPage.UpdatePrompt;
    }
}
