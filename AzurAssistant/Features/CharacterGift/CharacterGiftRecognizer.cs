using System.Globalization;
using System.Text.RegularExpressions;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Ui;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.CharacterGift;

public enum CharacterGiftScreen
{
    Unknown,
    World,
    Menu,
    CharacterList,
    GiftDialogue,
    GiftBar
}

public sealed record DailyGiftLimit(int Remaining, int Max, string RawText, string Diagnostic)
{
    public bool IsDepleted => Remaining <= 0;
}

public sealed record CharacterPageSnapshot(
    string RawName,
    string? MatchedName,
    bool IsAffinityMax,
    string AffinityText);

public sealed record GiftDialogueSnapshot(
    bool IsGiftDialogue,
    string RawCharacterName,
    string? MatchedCharacterName,
    ClientPoint? GiftButtonCenter,
    string ButtonText);

public sealed record QuantityBarSnapshot(
    QuantityBarControls Controls,
    double ConfirmScore,
    int? ShownCount,
    string RawCountText);

public interface ICharacterGiftRecognizer
{
    Task<CharacterGiftScreen> ObserveScreenAsync(FrameSnapshot frame, CancellationToken token);
    Task<CharacterPageSnapshot> ReadCharacterPageAsync(FrameSnapshot frame, CancellationToken token);
    Task<GiftDialogueSnapshot> ReadGiftDialogueAsync(FrameSnapshot frame, CancellationToken token);
    Task<bool> HasAffinityGainAsync(FrameSnapshot frame, string name, CancellationToken token) => Task.FromResult(false);
    Task<DailyGiftLimit?> ReadDailyLimitAsync(FrameSnapshot frame, CancellationToken token);
    Task<IReadOnlyList<GiftCardObservation>> ReadGiftCardsAsync(FrameSnapshot frame, CancellationToken token);
    Task<QuantityBarSnapshot?> ReadQuantityBarAsync(FrameSnapshot frame, CancellationToken token);
}

/// <summary>角色送礼视觉识别器：OCR 优先，少量无隐私小图标（红心、蓝底白勾确认按钮）作为锚点。</summary>
public sealed partial class CharacterGiftRecognizer(
    IDailyUiRecognizer daily,
    TemplateCatalog templates,
    PpOcrReader ocr) : ICharacterGiftRecognizer
{
    private const int HeartRedPixelThresholdWithTemplate = 65;

    [GeneratedRegex(@"(\d{1,2})\s*[/／]\s*(\d{1,2})", RegexOptions.CultureInvariant)]
    private static partial Regex RatioRegex();

    [GeneratedRegex(@"\d+", RegexOptions.CultureInvariant)]
    private static partial Regex DigitsRegex();

    public async Task<CharacterGiftScreen> ObserveScreenAsync(FrameSnapshot frame, CancellationToken token)
    {
        templates.ValidateFrame(frame);

        // 先检查左上角页面标题（角色 / 赠礼），区分度高且开销低
        var titleRegions = await ocr.ReadAsync(frame, token, CharacterGiftLayout.TopLeftTitleRegion, scale: 2, OcrPreprocessing.Original);
        var title = string.Concat(titleRegions.Select(r => r.Text)).Trim();

        if (title.Contains("赠礼", StringComparison.Ordinal))
        {
            // 区分「对话选项页（送你份礼物！）」和「底部礼物栏（右上角今日可赠送礼物次数）」
            var limitRegions = await ocr.ReadAsync(frame, token, CharacterGiftLayout.DailyLimitRegion, scale: 2, OcrPreprocessing.Original);
            var limitText = string.Concat(limitRegions.Select(r => r.Text));
            if (TryParseDailyLimit(limitText, out _, out _)
                || limitText.Contains("赠送", StringComparison.Ordinal)
                || limitText.Contains("礼物次数", StringComparison.Ordinal))
                return CharacterGiftScreen.GiftBar;

            return CharacterGiftScreen.GiftDialogue;
        }

        if (title.Contains("角色", StringComparison.Ordinal))
            return CharacterGiftScreen.CharacterList;

        var dailyUi = await daily.ObserveAsync(frame, token);
        return dailyUi.Page switch
        {
            DailyPage.World => CharacterGiftScreen.World,
            DailyPage.Menu => CharacterGiftScreen.Menu,
            _ => CharacterGiftScreen.Unknown
        };
    }

    public async Task<bool> HasAffinityGainAsync(FrameSnapshot frame, string name, CancellationToken token)
    {
        if (!CharacterGiftPreferences.IsBuiltInCharacter(name)) return false;
        var regions = await ocr.ReadAsync(frame, token, CharacterGiftLayout.AffinityRewardRegion, scale: 2, OcrPreprocessing.Original);
        var text = string.Concat(regions.Select(r => r.Text)).Replace(" ", "").Replace('＋', '+');
        return Regex.IsMatch(text, $@"与{Regex.Escape(name)}的好感度\+[1-9][0-9]{{0,5}}(?![0-9])", RegexOptions.CultureInvariant);
    }

    public async Task<CharacterPageSnapshot> ReadCharacterPageAsync(FrameSnapshot frame, CancellationToken token)
    {
        templates.ValidateFrame(frame);
        var nameRegions = await ocr.ReadAsync(frame, token, CharacterGiftLayout.CharacterNameRegion, scale: 2, OcrPreprocessing.Original);
        var rawName = string.Concat(nameRegions.OrderBy(r => r.X).Select(r => r.Text)).Trim();
        var matched = CharacterGiftPreferences.MatchBuiltInName(rawName);
        if (matched is null)
        {
            var altRegions = await ocr.ReadAsync(frame, token, CharacterGiftLayout.CharacterNameRegion, scale: 2, OcrPreprocessing.LocalContrast);
            var altName = string.Concat(altRegions.OrderBy(r => r.X).Select(r => r.Text)).Trim();
            if (altName.Length > 0)
            {
                var altMatched = CharacterGiftPreferences.MatchBuiltInName(altName);
                if (altMatched is not null || rawName.Length == 0)
                {
                    rawName = altName;
                    matched = altMatched;
                }
            }
        }
        if (matched is null)
        {
            var whiteRegions = await ocr.ReadAsync(frame, token, CharacterGiftLayout.CharacterNameRegion, scale: 2, OcrPreprocessing.WhiteText);
            var whiteName = string.Concat(whiteRegions.OrderBy(r => r.X).Select(r => r.Text)).Trim();
            if (whiteName.Length > 0)
            {
                var whiteMatched = CharacterGiftPreferences.MatchBuiltInName(whiteName);
                if (whiteMatched is not null || rawName.Length == 0)
                {
                    rawName = whiteName;
                    matched = whiteMatched;
                }
            }
        }

        var affinityRegions = await ocr.ReadAsync(frame, token, CharacterGiftLayout.AffinityProgressRegion, scale: 2, OcrPreprocessing.WhiteText);
        var affinityText = string.Join(" ", affinityRegions.OrderBy(r => r.Y).Select(r => r.Text)).Trim();
        if (affinityText.Length == 0)
        {
            var origAffinity = await ocr.ReadAsync(frame, token, CharacterGiftLayout.AffinityProgressRegion, scale: 2, OcrPreprocessing.Original);
            affinityText = string.Join(" ", origAffinity.OrderBy(r => r.Y).Select(r => r.Text)).Trim();
        }
        var isMax = IsAffinityMaxText(affinityText);
        return new(rawName, matched, isMax, affinityText);
    }

    public async Task<GiftDialogueSnapshot> ReadGiftDialogueAsync(FrameSnapshot frame, CancellationToken token)
    {
        templates.ValidateFrame(frame);
        var titleRegions = await ocr.ReadAsync(frame, token, CharacterGiftLayout.TopLeftTitleRegion, scale: 2, OcrPreprocessing.Original);
        var title = string.Concat(titleRegions.Select(r => r.Text));
        var isGiftDialogue = title.Contains("赠礼", StringComparison.Ordinal);

        var btnRegions = await ocr.ReadAsync(frame, token, CharacterGiftLayout.DialogueGiftButtonRegion, scale: 2, OcrPreprocessing.Original);
        var btnText = string.Concat(btnRegions.Select(r => r.Text)).Trim();
        ClientPoint? btnCenter = null;
        var giftBlock = btnRegions.FirstOrDefault(r =>
            r.Text.Contains("送你", StringComparison.Ordinal)
            || r.Text.Contains("礼物", StringComparison.Ordinal));
        if (giftBlock is not null)
        {
            btnCenter = new((int)Math.Round(giftBlock.X + giftBlock.Width / 2.0), (int)Math.Round(giftBlock.Y + giftBlock.Height / 2.0));
        }

        var nameRegions = await ocr.ReadAsync(frame, token, CharacterGiftLayout.DialogueCharacterNameRegion, scale: 2, OcrPreprocessing.WhiteText);
        var rawChar = string.Concat(nameRegions.OrderBy(r => r.X).Select(r => r.Text)).Trim();
        if (rawChar.Length == 0)
        {
            var origChar = await ocr.ReadAsync(frame, token, CharacterGiftLayout.DialogueCharacterNameRegion, scale: 2, OcrPreprocessing.Original);
            rawChar = string.Concat(origChar.OrderBy(r => r.X).Select(r => r.Text)).Trim();
        }
        var matched = CharacterGiftPreferences.MatchBuiltInName(rawChar);
        return new(isGiftDialogue, rawChar, matched, btnCenter, btnText);
    }

    public async Task<DailyGiftLimit?> ReadDailyLimitAsync(FrameSnapshot frame, CancellationToken token)
    {
        templates.ValidateFrame(frame);

        // 第 1 路：原图直接读整条胶囊（白字 10/10、3/10 等）
        var fullRegions = await ocr.ReadAsync(frame, token, CharacterGiftLayout.DailyLimitRegion, scale: 2, OcrPreprocessing.Original);
        var fullText = string.Concat(fullRegions.OrderBy(r => r.X).Select(r => r.Text)).Trim();
        if (TryParseDailyLimit(fullText, out var remaining, out var max))
            return new(remaining, max, fullText, "Original整条解析");

        // 第 2 路：专门针对 0/10 红字分子在深灰胶囊上对比度偏低的情况，合并 RedText 分子 + WhiteText 分母
        var redRegions = await ocr.ReadAsync(frame, token, CharacterGiftLayout.DailyLimitValueRegion, scale: 2, OcrPreprocessing.RedText);
        var redText = string.Concat(redRegions.OrderBy(r => r.X).Select(r => r.Text)).Trim();
        if (TryParseDailyLimit(redText, out remaining, out max))
            return new(remaining, max, redText, "RedText直接解析");

        var whiteRegions = await ocr.ReadAsync(frame, token, CharacterGiftLayout.DailyLimitValueRegion, scale: 2, OcrPreprocessing.WhiteText);
        var whiteText = string.Concat(whiteRegions.OrderBy(r => r.X).Select(r => r.Text)).Trim();
        if (TryParseDailyLimit(whiteText, out remaining, out max))
            return new(remaining, max, whiteText, "WhiteText直接解析");

        // 组合兜底：RedText 读到单独的 "0"，WhiteText 或 Original 读到 "/10"
        if (TryCombineRedNumeratorAndDenominator(redText, fullText + " " + whiteText, out remaining, out max))
            return new(remaining, max, $"{fullText} | red=[{redText}] white=[{whiteText}]", "Red分子+White分母组合解析");

        // 局部对比度兜底
        var contrastRegions = await ocr.ReadAsync(frame, token, CharacterGiftLayout.DailyLimitValueRegion, scale: 2, OcrPreprocessing.LocalContrast);
        var contrastText = string.Concat(contrastRegions.OrderBy(r => r.X).Select(r => r.Text)).Trim();
        if (TryParseDailyLimit(contrastText, out remaining, out max))
            return new(remaining, max, contrastText, "LocalContrast解析");

        return null;
    }

    public async Task<IReadOnlyList<GiftCardObservation>> ReadGiftCardsAsync(FrameSnapshot frame, CancellationToken token)
    {
        templates.ValidateFrame(frame);
        var detectedRects = CharacterGiftLayout.DetectGiftCardRects(frame);
        var cards = new List<GiftCardObservation>(detectedRects.Count);

        for (var slot = 0; slot < detectedRects.Count; slot++)
        {
            token.ThrowIfCancellationRequested();
            var rect = detectedRects[slot];
            var stockRect = CharacterGiftLayout.GiftCardStockRect(rect);
            var (stock, stockText) = await ReadPositiveIntAsync(frame, stockRect, token, preferWhiteText: true);

            var heartRect = CharacterGiftLayout.GiftCardHeartSearchRect(rect);
            var heartMatch = templates.Match(frame, "gift-heart", out var heartScore, heartRect);
            var redPixels = CharacterGiftLayout.CountRedHeartPixels(frame, heartRect);
            // 必须同时命中红心模板与红像素阈值，彻底杜绝红色礼物图标（如红苹果篮）误判为喜爱标记
            var isFavorite = heartMatch is not null && redPixels >= HeartRedPixelThresholdWithTemplate;

            cards.Add(new(
                slot,
                isFavorite,
                heartScore,
                redPixels,
                stock,
                stockText,
                CharacterGiftLayout.GiftCardCenter(rect)));
        }

        return cards;
    }

    public async Task<QuantityBarSnapshot?> ReadQuantityBarAsync(FrameSnapshot frame, CancellationToken token)
    {
        templates.ValidateFrame(frame);
        var match = templates.Match(frame, "gift-confirm", out var score, CharacterGiftLayout.ConfirmButtonSearchRegion);
        if (match is null) return null;

        var controls = CharacterGiftLayout.QuantityBarFromConfirm(match.Center);
        var (shownCount, rawText) = await ReadPositiveIntAsync(frame, controls.QuantityTextRegion, token, preferWhiteText: false, scale: 3);
        if (shownCount is null)
        {
            var glyphWidth = CharacterGiftLayout.MeasureDarkGlyphWidth(frame, controls.QuantityTextRegion);
            if (glyphWidth is >= 2 and <= 10
                && templates.Match(frame, "gift-quantity-1", controls.QuantityTextRegion) is not null)
            {
                shownCount = 1;
                rawText = "1(tpl)";
            }
        }
        return new(controls, score, shownCount, rawText);
    }

    private async Task<(int? Value, string RawText)> ReadPositiveIntAsync(
        FrameSnapshot frame, PixelRegion region, CancellationToken token, bool preferWhiteText, int scale = 2)
    {
        var firstMode = preferWhiteText ? OcrPreprocessing.WhiteText : OcrPreprocessing.Original;
        var secondMode = preferWhiteText ? OcrPreprocessing.Original : OcrPreprocessing.LocalContrast;

        var first = await ocr.ReadAsync(frame, token, region, scale: scale, firstMode);
        var raw1 = string.Concat(first.OrderBy(r => r.X).Select(r => r.Text)).Trim();
        if (TryParsePositiveInt(raw1, out var v1)) return (v1, raw1);

        var second = await ocr.ReadAsync(frame, token, region, scale: Math.Min(2, scale), secondMode);
        var raw2 = string.Concat(second.OrderBy(r => r.X).Select(r => r.Text)).Trim();
        if (TryParsePositiveInt(raw2, out var v2)) return (v2, raw2);

        return (null, raw1.Length > 0 ? raw1 : raw2);
    }

    public static bool IsAffinityMaxText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        return text.Contains("MAX", StringComparison.OrdinalIgnoreCase)
            || text.Contains("已满", StringComparison.Ordinal)
            || text.Contains("满级", StringComparison.Ordinal);
    }

    public static bool TryParseDailyLimit(string? text, out int remaining, out int max)
    {
        remaining = 0;
        max = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var m = RatioRegex().Match(text);
        if (!m.Success) return false;
        if (!int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var r)) return false;
        if (!int.TryParse(m.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var mx)) return false;
        if (mx is < 1 or > 50 || r < 0 || r > mx) return false;
        remaining = r;
        max = mx;
        return true;
    }

    public static bool TryCombineRedNumeratorAndDenominator(string? redText, string? whiteOrFullText, out int remaining, out int max)
    {
        remaining = 0;
        max = 0;
        if (string.IsNullOrWhiteSpace(redText) || string.IsNullOrWhiteSpace(whiteOrFullText)) return false;
        var denomMatch = Regex.Match(whiteOrFullText, @"[/／]\s*(\d{1,2})", RegexOptions.CultureInvariant);
        if (!denomMatch.Success) return false;
        if (!int.TryParse(denomMatch.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var mx)) return false;
        if (mx is < 1 or > 50) return false;

        // 红字 O/0 容错：RedText 通道下单独一个 "0" 或 "O" 均视为 0
        var trimmedRed = redText.Trim();
        if (trimmedRed is "0" or "O" or "o")
        {
            remaining = 0;
            max = mx;
            return true;
        }
        var numMatch = DigitsRegex().Match(trimmedRed);
        if (!numMatch.Success) return false;
        if (!int.TryParse(numMatch.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var r)) return false;
        if (r < 0 || r > mx) return false;
        remaining = r;
        max = mx;
        return true;
    }

    public static bool TryParsePositiveInt(string? text, out int value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var m = DigitsRegex().Match(text);
        if (!m.Success) return false;
        if (!int.TryParse(m.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)) return false;
        if (parsed is < 1 or > 99999) return false;
        value = parsed;
        return true;
    }
}
