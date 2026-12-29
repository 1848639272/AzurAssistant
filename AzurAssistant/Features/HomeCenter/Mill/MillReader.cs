using AzurAssistant.Contracts;
using AzurAssistant.Game.Ui;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.HomeCenter;

internal readonly record struct MillMaterial(int Owned, int Required, int Quantity, bool Red)
{
    public int UnitCost => Quantity > 0 && Required > 0 && Required % Quantity == 0 ? Required / Quantity : 0;
}

internal interface IMillReader
{
    Task<string> TitleAsync(HomeBuildingSession session, ObservedUi page, CancellationToken token);
    Task<RecipeLabel?> FindRecipeAsync(ObservedUi page, string expected, CancellationToken token);
    Task<bool> DetailTitleMatchesAsync(ObservedUi page, string expected, CancellationToken token);
    Task<MillMaterial?> MaterialAsync(ObservedUi page, CancellationToken token);
    // null 表示未确认弹窗，空数组表示弹窗已出现但库存不可靠。
    Task<IReadOnlyList<MillLayout.StarCardStock>?> PopupAsync(FrameSnapshot frame, CancellationToken token);
    Task<bool> RunningAsync(FrameSnapshot frame, int slot, CancellationToken token);
}

internal sealed class MillReader(PpOcrReader ocr) : IMillReader
{
    public Task<string> TitleAsync(HomeBuildingSession session, ObservedUi page, CancellationToken token)
        => session.ReadDetailTitleAsync(page, token);

    private async Task<string> ReadAsync(FrameSnapshot frame, PixelRegion region, int scale, CancellationToken token,
        OcrPreprocessing preprocessing = OcrPreprocessing.Original)
    {
        var blocks = await ocr.ReadAsync(frame, token, region, scale, preprocessing);
        return blocks.Any(b => b.Confidence < 0.80) ? ""
            : string.Concat(blocks.OrderBy(b => b.X).Select(b => b.Text.Trim()));
    }

    public async Task<MillMaterial?> MaterialAsync(ObservedUi page, CancellationToken token)
    {
        var region = page.Ui.Targets.TryGetValue("max", out var max)
            ? HomeCraftCatalog.CraftQtyRegionAtMax(max) : HomeCraftCatalog.CraftQtyRegion;
        (int Owned, int Required)? ratio = null;
        int? quantity = null;
        foreach (var scale in new[] { 2, 3 })
        {
            var raw = await ReadAsync(page.Frame, MillLayout.MaterialCountRegion, scale, token);
            if (MillLayout.ReadRatio(page.Frame, raw) is { } value)
            {
                if (ratio.HasValue && ratio.Value != value) return null;
                ratio = value;
            }
            var text = await ReadAsync(page.Frame, region, scale, token);
            if (ParseQuantity(text) is { } number)
            {
                if (quantity.HasValue && quantity.Value != number) return null;
                quantity = number;
            }
        }
        if (ratio is not { } r) return null;

        // 宽区域可能漏掉单个数字，也可能将 1 读成字母。只接受重新识别到的有效数字。
        foreach (var (center, scale) in MillLayout.QuantityFallbacks)
        {
            if (quantity.HasValue) break;
            quantity = ParseQuantity(await ReadAsync(page.Frame, center, scale, token));
        }
        if (quantity is not { } qty) return null;
        var material = new MillMaterial(r.Owned, r.Required, qty, MillLayout.HasRedOwnedCount(page.Frame));
        return material.UnitCost > 0 ? material : null;

        static int? ParseQuantity(string value) =>
            !value.EndsWith('万') && MillLayout.ParseStock(value) is int n && n > 0 ? n : null;
    }

    public async Task<IReadOnlyList<MillLayout.StarCardStock>?> PopupAsync(FrameSnapshot frame, CancellationToken token)
    {
        var title = await ReadAsync(frame, MillLayout.StarPopupTitleRegion, 2, token);
        if (!MillLayout.IsStarPopupTitle(title)) return null;
        var button = await ReadAsync(frame, MillLayout.StarPopupUseButtonRegion, 2, token, OcrPreprocessing.WhiteText);
        if (!MillLayout.IsStarPopupUseButton(button)
            && !MillLayout.IsStarPopupUseButton(await ReadAsync(frame, MillLayout.StarPopupUseButtonRegion, 3, token)))
            return [];
        foreach (var (scale, prep) in new (int, OcrPreprocessing)[]
        {
            (2, OcrPreprocessing.WhiteText), (3, OcrPreprocessing.WhiteText),
            (2, OcrPreprocessing.Original), (3, OcrPreprocessing.Original)
        })
        {
            var blocks = await ocr.ReadAsync(frame, token, MillLayout.StarPopupCardsCountStrip, scale, prep);
            var cards = MillLayout.ParseStarCards(blocks);
            if (MillLayout.CompleteRow(cards)) return cards;
        }
        return await ReadSmallStocksAsync(frame, token);
    }

    // 孤立的 0、1 容易被整行文字检测漏掉。只在能分出五组白字时重排像素，
    // 每组横向重复三次，要求识别出的三份文本完全一致。点击仍用原帧中的文字中心。
    private async Task<IReadOnlyList<MillLayout.StarCardStock>> ReadSmallStocksAsync(FrameSnapshot frame, CancellationToken token)
    {
        var strip = MillLayout.StarPopupCardsCountStrip;
        var band = strip;
        var groups = GroupDigits(frame, band, darkBackground: false);
        if (!ValidGroups(groups))
        {
            // 浅色卡片间隙有时和白字连成一片。复查中间六成高度，要求白字同列还留有深色底。
            var margin = (int)Math.Round(strip.Height * .2);
            band = new PixelRegion(strip.X, strip.Y + margin, strip.Width, strip.Height - 2 * margin);
            groups = GroupDigits(frame, band, darkBackground: true);
            if (!ValidGroups(groups)) return [];
        }

        static bool ValidGroups(List<(int Left, int Right)> groups) =>
            groups.Count == 5 && groups.All(g => g.Right - g.Left is >= 3 and <= 105);

        const int width = 360, pitch = 56;
        var pixels = new byte[width * pitch * groups.Count * 4];
        for (var i = 0; i < groups.Count; i++)
        {
            var (left, right) = groups[i];
            var w = right - left + 1;
            for (var j = 0; j < 3; j++)
            for (var y = 0; y < band.Height; y++)
            {
                var source = (band.Y + y) * frame.Stride + left * 4;
                var target = ((i * pitch + y + (pitch - band.Height) / 2) * width + 12 + (w + 3) * j) * 4;
                frame.Pixels.Span.Slice(source, w * 4).CopyTo(pixels.AsSpan(target));
            }
        }
        var rows = frame with { Pixels = pixels, Width = width, Height = pitch * groups.Count };
        var blocks = await ocr.ReadAsync(rows, token, null, 2, OcrPreprocessing.WhiteText);
        var results = new List<MillLayout.StarCardStock>();
        if (blocks.Count != groups.Count) return [];
        foreach (var block in blocks.OrderBy(b => b.Y))
        {
            var i = results.Count;
            var s = block.Text.Trim();
            var n = s.Length / 3;
            if (block.Confidence < 0.85 || (int)((block.Y + block.Height / 2) / pitch) != i || n == 0
                || s != s[..n] + s[..n] + s[..n] || MillLayout.ParseStock(s[..n]) is not int stock) return [];
            results.Add(new((groups[i].Left + groups[i].Right) / 2, stock, s.EndsWith('万')));
        }
        return MillLayout.CompleteRow(results) ? results : [];
    }

    private static List<(int Left, int Right)> GroupDigits(FrameSnapshot frame, PixelRegion band, bool darkBackground)
    {
        var groups = new List<(int Left, int Right)>();
        var pixels = frame.Pixels.Span;
        for (var x = band.X; x < band.X + band.Width; x++)
        {
            int white = 0, dark = 0;
            for (var y = band.Y; y < band.Y + band.Height; y++)
            {
                var k = y * frame.Stride + x * 4;
                if (pixels[k] >= 190 && pixels[k+1] >= 190 && pixels[k+2] >= 190) white++;
                else if (pixels[k] < 150 && pixels[k+1] < 150 && pixels[k+2] < 150) dark++;
            }
            if (white < 2 || (darkBackground && dark < 3)) continue;
            if (groups.Count == 0 || x - groups[^1].Right > 12) groups.Add((x, x));
            else groups[^1] = (groups[^1].Left, x);
        }
        if (darkBackground) groups.RemoveAll(g => g.Right - g.Left < 3);
        return groups;
    }

    public async Task<bool> RunningAsync(FrameSnapshot frame, int slot, CancellationToken token)
    {
        var area = MillLayout.QueueSlot(slot);
        var label = await ReadAsync(frame, area, 3, token);
        return label.Contains("制作中") || label.Contains("生产中") || label.Contains("等待中")
            || label.Contains("排队中") || System.Text.RegularExpressions.Regex.IsMatch(label, @"[0-9]{1,3}[:：][0-5][0-9]|[0-9]+(?:秒|分|时)");
    }

    public async Task<bool> DetailTitleMatchesAsync(ObservedUi page, string expected, CancellationToken token)
    {
        foreach (var (scale, prep) in new (int, OcrPreprocessing)[]
        {
            (2, OcrPreprocessing.Original),
            (3, OcrPreprocessing.Original),
            (2, OcrPreprocessing.WhiteText),
            (3, OcrPreprocessing.WhiteText),
            (3, OcrPreprocessing.LocalContrast)
        })
        {
            var blocks = await ocr.ReadAsync(page.Frame, token, HomeCraftCatalog.DetailTitleRegion, scale, prep);
            if (blocks.Any(b => b.Confidence < 0.80)) continue;
            var text = string.Concat(blocks.OrderBy(b => b.Y).ThenBy(b => b.X).Select(b => b.Text));
            if (MillLayout.DetailRecipe(text) is { } title)
                return title == expected && MillLayout.SupportedRecipes.Contains(expected);
        }
        return false;
    }

    public async Task<RecipeLabel?> FindRecipeAsync(
        ObservedUi page, string expected, CancellationToken token)
    {
        var region = HomeCraftCatalog.MaterialListRegion;
        var blocks = (await ocr.ReadAsync(page.Frame, token, region, 2)).ToList();
        if (blocks.Count == 0)
            blocks.AddRange(await ocr.ReadAsync(page.Frame, token, region, 2, OcrPreprocessing.WhiteText));
        if (region.Height >= 600)
        {
            var lowerTop = region.Y + region.Height * 11 / 20;
            var lower = new PixelRegion(region.X, lowerTop, region.Width, region.Y + region.Height - lowerTop);
            var extra = await ocr.ReadAsync(page.Frame, token, lower, 2);
            if (extra.Count == 0)
                extra = await ocr.ReadAsync(page.Frame, token, lower, 2, OcrPreprocessing.WhiteText);
            blocks.AddRange(extra);
        }
        return HomeCraftCatalog.LocateRecipeLabel(blocks, expected);
    }

}
