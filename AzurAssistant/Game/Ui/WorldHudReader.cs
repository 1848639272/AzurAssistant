using System.IO;
using System.Text.Json;
using AzurAssistant.Contracts;
using AzurAssistant.Vision;

namespace AzurAssistant.Game.Ui;

public sealed record WorldHudEvidence(ClientPoint? Point, string Diagnostic);

public sealed class WorldHudReader
{
    private readonly PpOcrReader _ocr;
    private readonly Settings _settings;
    private sealed record Label(PixelRegion Region, int[] Scales, double MinimumConfidence, PixelRegion? Region900 = null);
    private sealed record Settings(int SchemaVersion, int Width, int Height, Label Esc, Label Enter, Label Tab);

    public WorldHudReader(PpOcrReader ocr, string? directory = null)
    {
        _ocr = ocr;
        _settings = JsonSerializer.Deserialize<Settings>(File.ReadAllText(Path.Combine(
            directory ?? Path.Combine(AppContext.BaseDirectory, "assets", "daily"), "world-ocr.json")))
            ?? throw new InvalidDataException("大世界OCR配置为空。");
        if (_settings.SchemaVersion != 2 || _settings.Width != 1920 || _settings.Height != 1080
            || _settings.Esc is null || _settings.Enter is null || _settings.Tab is null)
            throw new InvalidDataException("大世界OCR配置版本或参数不受支持。");
        foreach (var label in new[] { _settings.Esc, _settings.Enter, _settings.Tab })
        {
            if (label.Scales is null || label.Scales.Length is < 1 or > 2 || label.Scales.Any(s => s is < 1 or > 3)
                || label.Scales.Distinct().Count() != label.Scales.Length || !double.IsFinite(label.MinimumConfidence) || label.MinimumConfidence is <= 0 or > 1)
                throw new InvalidDataException("大世界OCR标签参数不受支持。");
            label.Region.Validate(_settings.Width, _settings.Height);
            label.Region900?.Validate(_settings.Width, _settings.Height);
        }
    }

    public Task<WorldHudEvidence> ReadEscAsync(FrameSnapshot frame, CancellationToken token) => ReadAsync(frame, _settings.Esc, "Esc", token);
    public Task<WorldHudEvidence> ReadEnterAsync(FrameSnapshot frame, CancellationToken token) => ReadAsync(frame, _settings.Enter, "Enter", token);

    internal Task<WorldHudEvidence> ReadTabAsync(FrameSnapshot frame, CancellationToken token) => ReadAsync(frame, _settings.Tab, "Tab", token);

    // A bright terrain edge beside the translucent Esc label can join its OCR text box.
    internal Task<WorldHudEvidence> RetryCompactEscAsync(FrameSnapshot frame, WorldHudEvidence previous, CancellationToken token)
    {
        if (_settings.Esc.Region900 is not { } compact || frame.ContentWidth == 1600 && frame.ContentHeight == 900)
            return Task.FromResult(previous);
        return ReadAsync(frame, _settings.Esc with { Region = compact, Region900 = null }, "Esc", token);
    }

    // 半透明键帽边缘会和场景亮纹连在一起。只在同帧已确认另一枚快捷键时补读文字内区。
    internal async Task<WorldHudEvidence> RetryEscTextAsync(FrameSnapshot frame, WorldHudEvidence previous, CancellationToken token)
    {
        if (previous.Point is not null || _settings.Esc.Region900 is not { Width: >= 36, Height: >= 24 } compact)
            return previous;
        var text = new PixelRegion(compact.X + 2, compact.Y + 4, compact.Width - 4, compact.Height - 9);
        var retry = await ReadAsync(frame, _settings.Esc with { Region = text, Region900 = null, Scales = [3] },
            "Esc", token, [OcrPreprocessing.Original]);
        return retry.Point is null ? previous : retry with { Diagnostic = retry.Diagnostic + "，键帽内区复核" };
    }

    // 登录淡入时半透明底色变化大。仅在同帧已有辅助键证据后，补读一次完整 Esc。
    internal Task<WorldHudEvidence> RetryJourneyEscAsync(FrameSnapshot frame, WorldHudEvidence previous, CancellationToken token)
    {
        if (_settings.Esc.Region900 is not { } compact || previous.Point is not null)
            return Task.FromResult(previous);
        return ReadAsync(frame, _settings.Esc with { Region = compact, Region900 = null, Scales = [3] },
            "Esc", token, [OcrPreprocessing.LocalContrast]);
    }

    private async Task<WorldHudEvidence> ReadAsync(FrameSnapshot frame, Label label, string expected, CancellationToken token,
        OcrPreprocessing[]? modes = null)
    {
        if (frame.Width != _settings.Width || frame.Height != _settings.Height)
            throw new InvalidOperationException("大世界识别当前仅支持1920×1080客户区。");
        PixelRegion[] regions = frame.ContentWidth == 1600 && frame.ContentHeight == 900 && label.Region900 is { } compact
            ? [compact, label.Region] : [label.Region];
        foreach (var region in regions)
        foreach (var preprocessing in modes ?? [OcrPreprocessing.Original, OcrPreprocessing.WhiteText])
        foreach (var scale in label.Scales)
        {
            var text = await _ocr.ReadAsync(frame, token, region, scale, preprocessing);
            var matches = text.Where(item => item.Confidence >= label.MinimumConfidence
                && string.Equals(item.Text.Trim(), expected, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length != 1) continue;
            var match = matches[0];
            return new(new((int)Math.Round(match.X + match.Width / 2), (int)Math.Round(match.Y + match.Height / 2)),
                $"world-{expected.ToLowerInvariant()}-ocr={expected}命中，置信度{match.Confidence:F3}，倍率{scale}，{preprocessing}");
        }
        return new(null, $"world-{expected.ToLowerInvariant()}-ocr=未确认完整{expected}文字");
    }
}
