using AzurAssistant.Contracts;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.HomeCenter;

/// <summary>
/// 读右侧详情：蛋名 + 词条行。词条行只认「左侧短标签 + 右侧说明」的行，
/// 段落说明（例如特殊蛋的「必定在六次孵化之内…」）落在左栏且没有右侧说明块，不参与判档。
/// </summary>
internal sealed class HatcheryEggDetailReader(PpOcrReader ocr)
{
    public static PixelRegion NameRegion { get; } = new(1252, 192, 350, 58);
    public static PixelRegion TraitRegion { get; } = new(1252, 406, 450, 100);

    private const double NameMinConfidence = 0.80;
    private const double LabelMinConfidence = 0.75;
    private const double DescriptionMinConfidence = 0.70;
    private const double LabelRight = 1330;
    private const double RowTolerance = 8;

    private static readonly (int Scale, OcrPreprocessing Prep)[] NameAttempts =
    [
        (3, OcrPreprocessing.WhiteText),
        (2, OcrPreprocessing.WhiteText),
        (3, OcrPreprocessing.Original)
    ];

    private static readonly (int Scale, OcrPreprocessing Prep)[] TraitAttempts =
    [
        (3, OcrPreprocessing.Original),
        (3, OcrPreprocessing.LocalContrast),
        (2, OcrPreprocessing.Original)
    ];

    public async Task<HatchEggDetail?> ReadAsync(FrameSnapshot frame, CancellationToken token)
    {
        var name = await ReadNameAsync(frame, token);
        if (name is null) return null;
        var (traits, failed, diagnostic) = await ReadTraitsAsync(frame, token);
        return new HatchEggDetail(name, HatchEggClassifier.Classify(name), traits, failed, diagnostic);
    }

    /// <summary>只读右侧详情蛋名（名称区 OCR，不读词条、不取帧、不点击）；W1034 供前缀/busy 跳过日志记录真实蛋名。</summary>
    public async Task<string?> ReadNameAsync(FrameSnapshot frame, CancellationToken token)
    {
        foreach (var (scale, prep) in NameAttempts)
        {
            var blocks = await ocr.ReadAsync(frame, token, NameRegion, scale, prep);
            if (blocks.Count == 0 || blocks.Any(block => block.Confidence < NameMinConfidence)) continue;
            var text = Join(blocks.Where(block => !string.IsNullOrWhiteSpace(block.Text)).OrderBy(block => block.X));
            if (text.Length < 2) continue;
            // 名称行上方的装饰文字（如「~孵化~」）也落在区域边缘，只取含「蛋」的块。
            var nameBlocks = blocks.Where(block => block.Confidence >= NameMinConfidence
                    && HatchEggClassifier.Compact(block.Text).Contains('蛋'))
                .OrderBy(block => block.X).ToArray();
            if (nameBlocks.Length > 0) return Join(nameBlocks);
            if (text.Any(IsCjk)) return text;
        }
        return null;
    }

    private async Task<(HatchTraitReading Reading, bool Failed, string Diagnostic)> ReadTraitsAsync(FrameSnapshot frame,
        CancellationToken token)
    {
        var empty = new HatchTraitReading(HatchTraitLevel.None, HatchTraitLevel.None, HatchTraitLevel.None, false, "", "", 0);
        var seenAnyText = false;
        var lastDiagnostic = "";
        foreach (var (scale, prep) in TraitAttempts)
        {
            var blocks = await ocr.ReadAsync(frame, token, TraitRegion, scale, prep);
            var used = blocks.Where(block => !string.IsNullOrWhiteSpace(block.Text)
                && block.Y + block.Height > TraitRegion.Y && block.Y < TraitRegion.Y + TraitRegion.Height).ToArray();
            if (used.Length == 0) continue;
            seenAnyText = true;
            var (reading, failed, diagnostic) = ParseRows(used);
            if (!failed) return (reading, false, diagnostic);
            lastDiagnostic = diagnostic;
        }
        if (!seenAnyText)
            return (empty, true, "词条带无文字（OCR 未读到，按未识别处理，不盲判）");
        return (empty, true, lastDiagnostic.Length > 0 ? lastDiagnostic : "词条行未识别（fail-closed）");
    }

    internal static (HatchTraitReading Reading, bool Failed, string Diagnostic) ParseRows(TextRegion[] blocks)
    {
        var rows = new List<(double Y, List<TextRegion> Label, List<TextRegion> Description)>();
        foreach (var block in blocks.OrderBy(block => block.Y).ThenBy(block => block.X))
        {
            var y = block.Y + block.Height / 2;
            var row = rows.FirstOrDefault(candidate => Math.Abs(candidate.Y - y) <= RowTolerance);
            if (row.Label is null)
            {
                rows.Add((y, [], []));
                row = rows[^1];
            }
            if (block.X + block.Width <= LabelRight && block.Width <= 110 && block.Text.Length <= 6)
                row.Label.Add(block);
            else if (block.X >= LabelRight - 12)
                row.Description.Add(block);
        }

        // W992 P-3：左栏出现「像词条标签」的行（compact 后是 资质/星彩/闪光）却没有右侧说明/说明为空时，
        // 不能静默丢弃当「无该词条」（否则 None 被 Accepts 放行 → fail-open）；按词条未识别 fail-closed。
        // 只认 资质/星彩/闪光 三个词（允许 OCR 多读 1 个尾字符），普通左栏段落（如特殊蛋「必定在六次孵化之内…」）不误伤。
        var traitRows = new List<(int Row, List<TextRegion> Label, List<TextRegion> Description)>();
        var paragraphRows = new List<(int Row, List<TextRegion> Label)>();
        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            if (row.Label.Count == 0) continue;
            if (row.Description.Count > 0)
            {
                traitRows.Add((index + 1, row.Label, row.Description));
                continue;
            }
            var label = HatchEggClassifier.Compact(string.Concat(row.Label.OrderBy(b => b.X).Select(b => b.Text)));
            if (IsTraitLabel(label))
                return (default, true, $"第 {index + 1} 行（y≈{row.Y:F0}）标签={label} 说明缺失，按未识别处理（fail-closed）");
            paragraphRows.Add((index + 1, row.Label));
        }
        if (traitRows.Count == 0 && paragraphRows.Count > 0)
        {
            // 只有左栏段落（例如 0 词条蛋的描述），没有任何词条行。
            var leftText = string.Join(" / ", paragraphRows.SelectMany(row => row.Label).Select(block => block.Text));
            return (new HatchTraitReading(HatchTraitLevel.None, HatchTraitLevel.None, HatchTraitLevel.None, false,
                "", leftText, 1), false, $"无词条行；左栏文本=[{leftText}]");
        }
        if (traitRows.Count > 2)
            return (default, true, $"词条行超过 2 行（{traitRows.Count} 行），布局未知，按未识别处理");

        HatchTraitLevel quality = HatchTraitLevel.None, sunburst = HatchTraitLevel.None, shine = HatchTraitLevel.None;
        var labels = new List<string>();
        var descriptions = new List<string>();
        var minConfidence = 1d;
        foreach (var row in traitRows)
        {
            var labelBlock = row.Label.OrderBy(block => block.X).First();
            var label = HatchEggClassifier.Compact(string.Concat(row.Label.OrderBy(block => block.X).Select(b => b.Text)));
            var description = HatchEggClassifier.Compact(string.Concat(row.Description.OrderBy(b => b.X).Select(b => b.Text)));
            if (description.Length == 0)
                return (default, true, $"第 {row.Row} 行 标签={label} 说明缺失，按未识别处理（fail-closed）");
            labels.Add(label);
            descriptions.Add(description);
            minConfidence = Math.Min(minConfidence, labelBlock.Confidence);
            minConfidence = Math.Min(minConfidence, row.Description.Min(block => block.Confidence));
            if (row.Description.Any(block => block.Confidence < DescriptionMinConfidence)
                || labelBlock.Confidence < LabelMinConfidence)
                return (default, true, $"词条「{label}」置信度不足（label={labelBlock.Confidence:F2}, "
                    + $"desc={row.Description.Min(block => block.Confidence):F2}），按未识别处理");
            var level = description.Contains("概率增高", StringComparison.Ordinal)
                ? HatchTraitLevel.Probability
                : HatchTraitLevel.Certain;
            var type = TypeOf(label);
            if (type is null) return (default, true, $"词条标签「{label}」无法归一到资质/星彩/闪光，按未识别处理");
            switch (type.Value)
            {
                case HatchTraitType.Quality:
                    if (quality != HatchTraitLevel.None) return (default, true, $"资质词条重复「{label}」");
                    quality = level;
                    break;
                case HatchTraitType.Sunburst:
                    if (sunburst != HatchTraitLevel.None) return (default, true, $"星彩词条重复「{label}」");
                    sunburst = level;
                    break;
                default:
                    if (shine != HatchTraitLevel.None) return (default, true, $"闪光词条重复「{label}」");
                    shine = level;
                    break;
            }
        }

        var reading = new HatchTraitReading(quality, sunburst, shine, traitRows.Count > 0,
            string.Join("｜", labels), string.Join("｜", descriptions), minConfidence);
        return (reading, false,
            $"词条行={traitRows.Count} 标签=[{reading.LabelText}] 说明=[{reading.DescriptionText}] "
            + $"档位=资质:{HatchEggClassifier.LevelName(quality)}/星彩:{HatchEggClassifier.LevelName(sunburst)}/"
            + $"闪光:{HatchEggClassifier.LevelName(shine)} 置信={minConfidence:F2}");
    }

    /// <summary>W992 P-3：左栏只有标签没有右侧说明时，判断它是否「像词条标签」（资质/星彩/闪光，允许最多 1 个 OCR 尾字符）。
    /// 普通左栏段落（如特殊蛋描述「必定在六次孵化之内…」）不命中，避免误伤 0 词条蛋。</summary>
    private static bool IsTraitLabel(string label)
    {
        foreach (var word in new[] { "资质", "星彩", "闪光" })
        {
            if (label.StartsWith(word, StringComparison.Ordinal) && label.Length - word.Length <= 1) return true;
        }
        return false;
    }

    private static HatchTraitType? TypeOf(string label)
    {
        if (label.Contains('资')) return HatchTraitType.Quality;
        if (label.Contains('星')) return HatchTraitType.Sunburst;
        if (label.Contains('闪')) return HatchTraitType.Shine;
        return null;
    }

    private static string Join(IEnumerable<TextRegion> blocks) =>
        HatchEggClassifier.Compact(string.Concat(blocks.Select(block => block.Text)));

    private static bool IsCjk(char c) => c is >= '\u4e00' and <= '\u9fff';
}
