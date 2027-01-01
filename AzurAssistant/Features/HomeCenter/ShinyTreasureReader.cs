using System.Globalization;
using System.Text.RegularExpressions;
using AzurAssistant.Contracts;
using AzurAssistant.Runtime;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.HomeCenter;

/// <summary>闪亮奇珍的选项默认值、取值范围与规范化规则。</summary>
public static class ShinyTreasurePreferences
{
    public const int AnyDiscount = 0;
    public const int DefaultBalanceThreshold = 1_000_000;
    /// <summary>余额阈值下限（含）：0 表示永不因余额停止购买。</summary>
    public const int MinBalanceThreshold = 0;
    /// <summary>余额阈值上限（含）：一亿家园币，输入框只接受 0–100000000 的整数。</summary>
    public const int MaxBalanceThreshold = 100_000_000;
    public const string CycleDaily = "每日";
    public const string CycleWeekly = "每周";
    public const string CycleMonthly = "每月";
    public const string CyclePermanent = "永久限购";
    public const string CyclePeriod = "本期限购";

    public static readonly IReadOnlyList<int> DiscountOptions = [AnyDiscount, 90, 85, 70, 60, 50, 40];
    public static readonly IReadOnlyList<string> AllCycles = [CycleDaily, CycleWeekly, CycleMonthly, CyclePermanent, CyclePeriod];

    public static bool IsCycle(string? name) => name is CycleDaily or CycleWeekly or CycleMonthly or CyclePermanent or CyclePeriod;

    /// <summary>null（缺字段）取默认全勾；空集合保持空（全不勾=不买任何东西）；未知项被丢弃并恢复固定顺序。</summary>
    public static IReadOnlyList<string> Cycles(IEnumerable<string>? configured)
    {
        if (configured is null) return AllCycles.ToArray();
        var set = configured.Where(IsCycle).ToHashSet(StringComparer.Ordinal);
        return AllCycles.Where(set.Contains).ToArray();
    }

    public static int Discount(int configured) => DiscountOptions.Contains(configured) ? configured : AnyDiscount;
    public static int BalanceThreshold(int configured) => configured is >= MinBalanceThreshold and <= MaxBalanceThreshold ? configured : DefaultBalanceThreshold;

    /// <summary>
    /// 输入框口径：只接受纯十进制整数（不允许小数、负号、正号、字母、空白或其他字符），
    /// 且必须落在 0–100000000（含两端）。空串/纯空白视为非法（调用方保持上一次已保存值并给出提示）。
    /// </summary>
    public static bool TryParseBalanceThreshold(string? text, out int threshold)
    {
        threshold = DefaultBalanceThreshold;
        var trimmed = (text ?? "").Trim();
        if (trimmed.Length is 0 or > 9) return false;
        foreach (var c in trimmed)
            if (c is < '0' or > '9') return false;
        if (!int.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)) return false;
        if (parsed is < MinBalanceThreshold or > MaxBalanceThreshold) return false;
        threshold = parsed;
        return true;
    }
}

public sealed record ShinyTreasureSettings(
    bool Enabled,
    int DiscountThreshold,
    IReadOnlySet<string> Cycles,
    long BalanceThreshold)
{
    public static ShinyTreasureSettings From(AssistantSettings settings) => new(
        settings.HomeShinyTreasure,
        ShinyTreasurePreferences.Discount(settings.HomeShinyDiscount),
        ShinyTreasurePreferences.Cycles(settings.HomeShinyCycles).ToHashSet(StringComparer.Ordinal),
        ShinyTreasurePreferences.BalanceThreshold(settings.HomeShinyBalanceThreshold));
}

public enum ShinyTreasureCycle { Unknown, Daily, Weekly, Monthly, Permanent, Period }

public enum ShinyTreasureScreen { Unknown, Home, Shop, PurchaseDialog, CompleteDialog }

public sealed record ShinyTreasureCard(
    int Column,
    int Top,
    bool FullyVisible,
    string Name,
    int? DiscountPercent,
    string DiscountText,
    string DiscountDiagnostic,
    ShinyTreasureCycle Cycle,
    string CycleText,
    string LimitText,
    int? LimitCount,
    int? LimitTotal,
    string LimitDiagnostic,
    bool SoldOut,
    string SoldOutText,
    ClientPoint Center)
{
    public bool DiscountUnreadable { get; init; }

    public string Describe()
    {
        var discount = DiscountUnreadable
            ? $"折扣原文=[{DiscountText}]→读不到"
            : DiscountPercent is int value ? $"折扣原文=[{DiscountText}]→-{value}%" : $"折扣原文=[{DiscountText}]→无折扣";
        var count = LimitCount is int c ? (LimitTotal is int t ? $" {c}/{t}" : $" {c}") : "";
        return $"列{Column + 1} 顶{Top} 名称=[{Name}] {discount} 限购=[{LimitText}]→{CycleText}{count} "
            + $"售罄={(SoldOut ? "是" : "否")}({SoldOutText}) 点击=({Center.X},{Center.Y})";
    }
}

public sealed record ShinyTreasureBalance(
    long? Amount, string Text, double Confidence, string Diagnostic,
    bool WhiteParsed = false, long? WhiteAmount = null, double WhiteConfidence = 0, string WhiteText = "",
    bool DigitsParsed = false, long? DigitsAmount = null, double DigitsConfidence = 0, string DigitsText = "",
    bool DialogFallback = false)
{
    public bool Known => Amount is not null;

    public string Describe() =>
        $"余额原文=[{Text}] 置信度={Confidence:F2} 换算={(Amount is long value ? value.ToString(CultureInfo.InvariantCulture) : "未识别")}"
        + (DialogFallback ? " 兜底=白字单路" : "");
}

public sealed record ShinyTreasureCategory(string Name, int Y);

public sealed record ShinyTreasureSnapshot(
    IReadOnlyList<ShinyTreasureCard> Cards,
    IReadOnlyList<ShinyTreasureCategory> Categories,
    ShinyTreasureBalance Balance,
    string TitleDiagnostic);

public sealed record ShinyPurchaseDialog(ClientPoint MaxPoint, ClientPoint BuyPoint, string Diagnostic, double MaxConfidence = 0, double BuyConfidence = 0, bool PriceInsufficient = false)
{
    public string Describe() => $"MAX=({MaxPoint.X},{MaxPoint.Y}) 置信度={MaxConfidence:F2}；购买=({BuyPoint.X},{BuyPoint.Y}) 置信度={BuyConfidence:F2}"
        + (PriceInsufficient ? "；现价标红=是(余额不足单件)" : "");
}

public sealed record ShinyCompleteDialog(ClientPoint? ClosePoint, string Diagnostic, double Confidence = 0)
{
    public string Describe() => ClosePoint is { } point
        ? $"关闭提示点击=({point.X},{point.Y}) 置信度={Confidence:F2}"
        : $"关闭提示未识别（不点击固定坐标） 置信度={Confidence:F2}";
}

public sealed record ShinyDialogRead(
    ShinyTreasureScreen Screen,
    ShinyPurchaseDialog? Purchase,
    ShinyCompleteDialog? Complete,
    ShinyTreasureBalance? Balance,
    string Diagnostic);

/// <summary>闪亮奇珍页面的观察结果：生产环境由主机用识别器与下方 Reader 组装，自检用假主机直接构造。</summary>
public sealed record ShinyTreasureObservation(
    ShinyTreasureScreen Screen,
    ShinyTreasureSnapshot? Snapshot = null,
    ShinyPurchaseDialog? Purchase = null,
    ShinyCompleteDialog? Complete = null,
    ShinyTreasureBalance? Balance = null,
    string Diagnostic = "")
{
    /// <summary>过渡态（遮罩/淡入淡出/全暗）截帧：画面无法识别但不是失败，调用方应继续等待重采。</summary>
    public bool Transitional { get; init; }

    public static ShinyTreasureObservation Unknown(string diagnostic) => new(ShinyTreasureScreen.Unknown, Diagnostic: diagnostic);
    public static ShinyTreasureObservation Home(string diagnostic) => new(ShinyTreasureScreen.Home, Diagnostic: diagnostic);
}

/// <summary>闪亮奇珍的纯视觉读取：左上角标题与右上角余额走 OCR，卡片按固定 6 列网格逐行读取，弹窗用中部区域文本判定。</summary>
public sealed class ShinyTreasureReader(PpOcrReader ocr)
{
    public const int ReferenceWidth = 1920;
    public const int ReferenceHeight = 1080;
    public const int ColumnCount = 6;
    public const int RowPitch = 360;
    // 折扣识别框必须完全位于列表内，顶部固定栏最下方是余额框的下边界。
    public const int RowMinTop = 90 - DiscountBandTopOffset;
    public const int RowMaxTop = 730;
    public const int ContentLeft = 280;
    public const int ContentWidth = 1560;
    public const int LimitTopOffset = 183;
    public const int LimitBandTopOffset = 160;
    public const int LimitBandHeight = 64;
    public const int DiscountBandTopOffset = -28;
    public const int DiscountBandHeight = 86;
    public const int CardCenterOffsetY = 150;

    public static readonly int[] ColumnCenters = [439, 696, 954, 1211, 1469, 1726];
    public static readonly PixelRegion TitleLogRegion = new(30, 10, 260, 80);
    public static readonly PixelRegion BalanceRegion = new(1600, 8, 310, 82);
    public static readonly PixelRegion DialogRegion = new(360, 270, 1240, 560);
    public static readonly PixelRegion HomeEntryRegion = new(300, 900, 360, 150);
    public static readonly string[] CategoryNames = ["角色养成", "星结卡", "奇波养成", "珍品道具", "礼物"];

    private static readonly Regex NumberUnitPattern = new(@"^([0-9]{1,3}(?:,[0-9]{3})+|[0-9]+(?:\.[0-9]+)?)(万)?$", RegexOptions.Compiled);
    // 商店余额沿用原区域（17:11 现场日志在该区域稳定读到 [238万](1.00)），不扩大，避免混入商店右上角其它文字。
    private static readonly PixelRegion BalanceDigitsShop = new(1654, 20, 161, 45);
    // 弹窗遮罩下原区域会截断「238万」为单个「2」；新区域覆盖完整余额文字，右/上下边界按弹窗墨迹证据收紧，
    // 不贴屏幕右缘，也不在非弹窗帧上扩读邻字。弹窗读取策略与商店分离。
    private static readonly PixelRegion BalanceDigitsDialog = new(1654, 20, 236, 48);
    private const double MinBalanceConfidence = 0.85;
    private const double DialogWhiteMinConfidence = 0.95;

    internal static PixelRegion BalanceDigitsFor(bool dialog) => dialog ? BalanceDigitsDialog : BalanceDigitsShop;

    public void ValidateFrame(FrameSnapshot frame)
    {
        if (frame.Width != ReferenceWidth || frame.Height != ReferenceHeight)
            throw new InvalidOperationException(
                $"闪亮奇珍当前仅支持 {ReferenceWidth}×{ReferenceHeight} 客户区，实际 {frame.Width}×{frame.Height}。");
    }

    public async Task<ShinyTreasureBalance> ReadBalanceAsync(FrameSnapshot frame, CancellationToken token,
        bool dialog = false)
    {
        ValidateFrame(frame);
        // 大范围白字增强与独立数字区互校，避免漏掉小数点或单位造成数量级错误。
        async Task<(string Text, double Confidence)> ReadAsync(PixelRegion area, OcrPreprocessing mode)
        {
            var parts = (await ocr.ReadAsync(frame, token, area, 2, mode)).OrderBy(x => x.X).ToArray();
            return (JoinText(parts), parts.Length == 0 ? 0 : parts.Min(x => x.Confidence));
        }
        try
        {
            var digitsRegion = BalanceDigitsFor(dialog);
            var digitsRegionLabel = dialog ? "弹窗" : "商店";
            var white = await ReadAsync(BalanceRegion, OcrPreprocessing.WhiteText);
            var originalDigits = await ReadAsync(digitsRegion, OcrPreprocessing.Original);
            var digits = originalDigits;
            var digitsSource = "Original";
            var originalDiagnostic = "";
            // 仅弹窗视角在 Original 未解析出金额时补读 WhiteText；商店保持原读取策略，
            // 不改掉已解析出的冲突读数，避免把冲突值静默替换成期望值。
            if (dialog && !TryParseBalance(digits.Text, out _))
            {
                var fallback = await ReadAsync(digitsRegion, OcrPreprocessing.WhiteText);
                if (TryParseBalance(fallback.Text, out _) || fallback.Confidence > digits.Confidence)
                {
                    digits = fallback;
                    digitsSource = "WhiteText回退";
                    var originalParsed = TryParseBalance(originalDigits.Text, out var originalAmount);
                    originalDiagnostic = $" 原始数字区Original=[{originalDigits.Text}]({originalDigits.Confidence:F2}) "
                        + $"解析={(originalParsed ? originalAmount.ToString(CultureInfo.InvariantCulture) : "失败")}";
                }
            }
            token.ThrowIfCancellationRequested();
            return VerifyBalance(white.Text, white.Confidence, digits.Text, digits.Confidence,
                digitsSource, digitsRegionLabel, originalDiagnostic);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error)
        {
            return new(null, "", 0, $"余额识别异常 {error.GetType().Name}");
        }
    }

    internal static ShinyTreasureBalance VerifyBalance(string first, double a, string second, double b,
        string digitsSource = "", string digitsRegion = "", string digitsOriginal = "")
    {
        var firstOk = TryParseBalance(first, out var amount);
        var secondOk = TryParseBalance(second, out var other);
        var source = string.IsNullOrEmpty(digitsSource) ? "" : $" 数字区来源={digitsSource}";
        var region = string.IsNullOrEmpty(digitsRegion) ? "" : $" 数字区区域={digitsRegion}";
        var diagnostic = $"白字=[{first}]({a:F2}) 数字区=[{second}]({b:F2}){source}{region}{digitsOriginal} "
            + $"白字解析={(firstOk ? amount.ToString(CultureInfo.InvariantCulture) : "失败")} "
            + $"数字区解析={(secondOk ? other.ToString(CultureInfo.InvariantCulture) : "失败")}";
        var confidence = Math.Min(a, b);
        if (!(confidence >= MinBalanceConfidence) || !firstOk || !secondOk || amount != other)
        {
            return new(null, first, confidence, diagnostic + " 未确认余额",
                WhiteParsed: firstOk, WhiteAmount: firstOk ? amount : null, WhiteConfidence: a, WhiteText: first,
                DigitsParsed: secondOk, DigitsAmount: secondOk ? other : null, DigitsConfidence: b, DigitsText: second);
        }
        return new(amount, first, confidence, diagnostic,
            WhiteParsed: firstOk, WhiteAmount: firstOk ? amount : null, WhiteConfidence: a, WhiteText: first,
            DigitsParsed: secondOk, DigitsAmount: secondOk ? other : null, DigitsConfidence: b, DigitsText: second);
    }

    /// <summary>
    /// 购买弹窗余额的期望值校验：保留双路一致优先；白字高置信且等于购买前余额时，
    /// 允许数字区未解析/低置信但无金额冲突；任一通路读出的金额与期望不同仍 fail-closed。
    /// </summary>
    internal static ShinyTreasureBalance VerifyDialogBalance(ShinyTreasureBalance reading, long expectedAmount)
    {
        if (reading.WhiteParsed && reading.WhiteAmount != expectedAmount)
            return RejectDialogBalance(reading, $"余额冲突：白字={reading.WhiteAmount} 期望={expectedAmount}");
        if (reading.DigitsParsed && reading.DigitsAmount != expectedAmount)
        {
            var hint = IsLikelyTruncatedDigits(reading, expectedAmount)
                ? "（疑似截断误读：数字区仅1-2位纯数字，仍 fail-closed）"
                : "";
            return RejectDialogBalance(reading, $"余额冲突：数字区={reading.DigitsAmount} 期望={expectedAmount}{hint}");
        }

        if (reading.Known && reading.Amount is long confirmed)
        {
            if (confirmed != expectedAmount)
                return RejectDialogBalance(reading, $"余额冲突：已确认={confirmed} 期望={expectedAmount}");
            return reading with
            {
                Diagnostic = reading.Diagnostic + $" 弹窗判定=通过（已确认余额={confirmed} 等于期望={expectedAmount}）"
            };
        }

        if (!reading.WhiteParsed)
        {
            var reason = reading.DigitsParsed ? "白字解析失败" : "两路均未解析";
            return RejectDialogBalance(reading, reason);
        }
        if (reading.WhiteConfidence < DialogWhiteMinConfidence)
            return RejectDialogBalance(reading, $"白字置信度={reading.WhiteConfidence:F2}<{DialogWhiteMinConfidence:F2}");
        if (reading.WhiteAmount != expectedAmount)
            return RejectDialogBalance(reading, $"余额冲突：白字={reading.WhiteAmount} 期望={expectedAmount}");

        var digitsReason = reading.DigitsParsed
            ? $"数字区={reading.DigitsAmount} 置信度={reading.DigitsConfidence:F2}"
                + (reading.DigitsConfidence >= MinBalanceConfidence ? "（与白字一致）" : $"（低于{MinBalanceConfidence:F2}但无金额冲突）")
            : "数字区未解析（无金额冲突）";
        return reading with
        {
            Amount = expectedAmount,
            Confidence = reading.Confidence,
            DialogFallback = true,
            Diagnostic = reading.Diagnostic + $" 弹窗判定=通过（白字置信度={reading.WhiteConfidence:F2}≥{DialogWhiteMinConfidence:F2} "
                + $"且解析={reading.WhiteAmount} 等于期望={expectedAmount}；{digitsReason}；"
                + $"置信度口径=白字单路兜底 min={reading.Confidence:F2}）"
        };
    }

    /// <summary>识别「数字区只读出孤立1-2位纯数字且与期望位数悬殊」的截断误读特征；只用于 WARN，不改变 fail-closed。</summary>
    internal static bool IsLikelyTruncatedDigits(ShinyTreasureBalance reading, long expectedAmount)
    {
        if (!reading.DigitsParsed || reading.DigitsAmount is not long digits || digits < 0 || digits > 99)
            return false;
        if (expectedAmount < 10000) return false;
        return Regex.IsMatch(reading.DigitsText.Trim(), @"^[0-9]{1,2}$");
    }

    private static ShinyTreasureBalance RejectDialogBalance(ShinyTreasureBalance reading, string reason) =>
        reading with { Amount = null, DialogFallback = false, Diagnostic = reading.Diagnostic + $" 弹窗判定=拒绝（{reason}）" };

    public async Task<ShinyTreasureSnapshot> ReadShopAsync(FrameSnapshot frame, CancellationToken token)
    {
        ValidateFrame(frame);
        var balance = await ReadBalanceAsync(frame, token);
        token.ThrowIfCancellationRequested();
        IReadOnlyList<TextRegion> full;
        try
        {
            full = await ocr.ReadAsync(frame, token);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error)
        {
            return new ShinyTreasureSnapshot([], [], balance, $"整屏OCR异常：{error.GetType().Name} {error.Message}");
        }
        token.ThrowIfCancellationRequested();

        var titleRegions = full.Where(region => CenterX(region) >= TitleLogRegion.X && CenterX(region) <= TitleLogRegion.X + TitleLogRegion.Width
            && CenterY(region) >= TitleLogRegion.Y && CenterY(region) <= TitleLogRegion.Y + TitleLogRegion.Height).ToArray();
        var titleText = JoinText(titleRegions.OrderBy(region => region.X).ToArray());
        var titleConfidence = titleRegions.Length > 0 ? titleRegions.Max(region => region.Confidence) : 0;
        var titleDiagnostic = titleText.Length > 0
            ? $"标题区域({TitleLogRegion.X},{TitleLogRegion.Y},{TitleLogRegion.Width},{TitleLogRegion.Height}) 原文=[{titleText}] 置信度={titleConfidence:F2}"
            : $"标题区域({TitleLogRegion.X},{TitleLogRegion.Y},{TitleLogRegion.Width},{TitleLogRegion.Height}) 整屏OCR未读到标题文字";

        var categories = new List<ShinyTreasureCategory>();
        foreach (var region in full)
        {
            var cleaned = Clean(region.Text);
            if (Array.IndexOf(CategoryNames, cleaned) < 0) continue;
            if (CenterX(region) > 480 || region.Y < 60 || region.Y > 1045) continue;
            categories.Add(new(cleaned, (int)Math.Round(region.Y)));
        }
        var orderedCategories = categories.GroupBy(category => category.Name, StringComparer.Ordinal)
            .Select(group => group.OrderBy(category => category.Y).First()).OrderBy(category => category.Y).ToArray();

        var limitAnchors = full.Where(region =>
        {
            var text = Clean(region.Text);
            if (!text.Contains("限购", StringComparison.Ordinal) && !text.Contains("限构", StringComparison.Ordinal)) return false;
            var cx = CenterX(region);
            return cx >= 300 && cx <= 1860 && region.Y >= 200 && region.Y <= 1020;
        }).OrderBy(region => CenterY(region)).ToArray();

        var clusters = new List<List<TextRegion>>();
        foreach (var anchor in limitAnchors)
        {
            var last = clusters.Count > 0 ? clusters[^1] : null;
            if (last is not null && Math.Abs(CenterY(anchor) - last.Average(CenterY)) <= 22) last.Add(anchor);
            else clusters.Add([anchor]);
        }

        var cards = new List<ShinyTreasureCard>();
        foreach (var cluster in clusters)
        {
            token.ThrowIfCancellationRequested();
            var limitTop = Median(cluster.Select(region => region.Y));
            var top = (int)Math.Round(limitTop - LimitTopOffset);
            if (top < -40 || top > 880) continue;
            await ReadRowAsync(frame, top, full, cards, token);
        }

        return new ShinyTreasureSnapshot(cards.OrderBy(card => card.Top).ThenBy(card => card.Column).ToArray(),
            orderedCategories, balance, titleDiagnostic);
    }

    private async Task ReadRowAsync(FrameSnapshot frame, int top, IReadOnlyList<TextRegion> full,
        List<ShinyTreasureCard> cards, CancellationToken token)
    {
        var discountRegion = new PixelRegion(ContentLeft, top + DiscountBandTopOffset, ContentWidth, DiscountBandHeight);
        var limitRegion = new PixelRegion(ContentLeft, top + LimitBandTopOffset, ContentWidth, LimitBandHeight);
        var clipped = top < RowMinTop;
        (IReadOnlyList<TextRegion> discountRegions, string discountBandDiagnostic) = clipped
            ? (Array.Empty<TextRegion>(), "折扣区域被顶部固定栏遮挡")
            : await ReadBandAsync(frame, discountRegion, 2, token);
        var (limitRegions, limitBandDiagnostic) = await ReadBandAsync(frame, limitRegion, 2, token);
        token.ThrowIfCancellationRequested();

        var fullyVisible = top >= RowMinTop && top <= RowMaxTop;
        for (var column = 0; column < ColumnCount; column++)
        {
            var colCenter = ColumnCenters[column];

            // ---- 折扣（左上角标签，2x 分带读取） ----
            var discountCell = discountRegions.Where(region => Math.Abs(CenterX(region) - colCenter) <= 118).ToArray();
            var discountRaw = JoinText(discountCell.OrderBy(region => region.X).ToArray());
            var discountConfidence = discountCell.Length > 0 ? discountCell.Max(region => region.Confidence) : 0;
            var bandFailed = discountBandDiagnostic.StartsWith("异常", StringComparison.Ordinal);
            int? discountPercent = null;
            var discountUnreadable = false;
            if (!clipped && !bandFailed)
            {
                discountPercent = ParseDiscountPercent(discountRaw, out discountUnreadable);
            }
            else
            {
                discountUnreadable = true;
            }
            var discountSource = $"区域({discountRegion.X},{discountRegion.Y},{discountRegion.Width},{discountRegion.Height}) 2x/Original";
            if (discountUnreadable && fullyVisible)
            {
                // 折扣角标上的闪光可能遮住百分号，缩小到本列重读，仍不确定则交给流程取新帧。
                var area = new PixelRegion(colCenter - 128, top - 18, 163, 70);
                var (label, _) = await ReadBandAsync(frame, area, 3, token);
                var text = JoinText(label.OrderBy(item => item.X).ToArray());
                if (ParseDiscountPercent(text, out var failed) is int recovered && !failed)
                {
                    discountSource = $"复读区域({area.X},{area.Y},{area.Width},{area.Height}) 3x/Original";
                    discountRaw = text;
                    discountPercent = recovered;
                    discountUnreadable = false;
                    discountConfidence = label.Min(x => x.Confidence);
                    bandFailed = false;
                }
            }
            var discountDiagnostic = $"{discountSource} "
                + $"原文=[{discountRaw}] 置信度={discountConfidence:F2} 解析="
                + (clipped || bandFailed ? discountBandDiagnostic : discountPercent is int d ? $"{d}%" : discountUnreadable ? "读不到" : "无折扣");

            // ---- 限购（底部文案，2x 分带为主，1x 整屏兜底补计数） ----
            var limitCell = limitRegions.Where(region => Math.Abs(CenterX(region) - colCenter) <= 118
                && IsLimitFragment(Clean(region.Text))).ToArray();
            var limitRaw = JoinText(limitCell.OrderBy(region => region.X).ToArray());
            var limitConfidence = limitCell.Length > 0 ? limitCell.Max(region => region.Confidence) : 0;
            var parsed = TryParseLimitText(limitRaw, out var cycle, out var count, out var total);
            var fallbackText = "";
            if (!parsed || count is null)
            {
                var fullCell = full.Where(region => Math.Abs(CenterX(region) - colCenter) <= 118
                    && CenterY(region) >= top + 163 && CenterY(region) <= top + 222
                    && IsLimitFragment(Clean(region.Text)))
                    .OrderBy(region => region.X).ToArray();
                fallbackText = JoinText(fullCell);
                if (fallbackText.Length > 0 && TryParseLimitText(fallbackText, out var fallbackCycle, out var fallbackCount, out var fallbackTotal))
                {
                    if (!parsed) { parsed = true; cycle = fallbackCycle; }
                    else if (cycle == ShinyTreasureCycle.Unknown) cycle = fallbackCycle;
                    if (count is null) { count = fallbackCount; if (total is null) total = fallbackTotal; }
                }
            }
            var limitText = limitRaw.Length > 0 ? limitRaw : fallbackText;
            var limitDiagnostic = $"区域({limitRegion.X},{limitRegion.Y},{limitRegion.Width},{limitRegion.Height}) 2x/Original "
                + $"原文=[{limitRaw}] 置信度={limitConfidence:F2} 解析={DescribeLimit(cycle, count, total)}"
                + (fallbackText.Length > 0 ? $"；1x整屏兜底原文=[{fallbackText}] 合并后={DescribeLimit(cycle, count, total)}" : "");
            var cycleText = CycleName(cycle);

            // ---- 名称与售罄文字（1x 整屏 OCR） ----
            var nameRegions = full.Where(region => Math.Abs(CenterX(region) - colCenter) <= 118
                    && CenterY(region) >= top + 216 && CenterY(region) <= top + 262)
                .OrderByDescending(region => Clean(region.Text).Length).ToArray();
            var nameRaw = nameRegions.Length > 0 ? Clean(nameRegions[0].Text) : "";

            var soldOutRegions = full.Where(region => Math.Abs(CenterX(region) - colCenter) <= 118
                    && CenterY(region) >= top + 118 && CenterY(region) <= top + 176
                    && IsSoldOutFragment(Clean(region.Text)))
                .OrderBy(region => region.X).ToArray();
            var soldOutText = JoinText(soldOutRegions.OrderBy(region => region.X).ToArray());
            var soldOut = IsSoldOutText(soldOutText) || count == 0;

            var hasAnything = nameRaw.Length > 0 || limitText.Length > 0 || discountRaw.Length > 0 || soldOutText.Length > 0;
            if (!hasAnything) continue;

            cards.Add(new ShinyTreasureCard(column, top, fullyVisible, nameRaw, discountPercent, discountRaw,
                discountDiagnostic, cycle, cycleText, limitText, count, total, limitDiagnostic, soldOut, soldOutText,
                new ClientPoint(colCenter, top + CardCenterOffsetY))
            {
                DiscountUnreadable = discountUnreadable,
            });
        }
    }

    private async Task<(IReadOnlyList<TextRegion> Regions, string Diagnostic)> ReadBandAsync(FrameSnapshot frame, PixelRegion region, int scale,
        CancellationToken token)
    {
        try
        {
            var regions = await ocr.ReadAsync(frame, token, region, scale);
            return (regions, $"{scale}x/Original 区域({region.X},{region.Y},{region.Width},{region.Height}) 区域数={regions.Count}");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error)
        {
            return ([], $"异常{error.GetType().Name}:{error.Message}");
        }
    }

    public async Task<ShinyDialogRead> ReadDialogAsync(FrameSnapshot frame, CancellationToken token)
    {
        ValidateFrame(frame);
        IReadOnlyList<TextRegion> regions;
        try
        {
            regions = await ocr.ReadAsync(frame, token, DialogRegion, 1);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error)
        {
            return new(ShinyTreasureScreen.Unknown, null, null, null,
                $"弹窗区域({DialogRegion.X},{DialogRegion.Y},{DialogRegion.Width},{DialogRegion.Height}) OCR异常：{error.GetType().Name}");
        }

        var max = regions.Where(region => Clean(region.Text).Contains("MAX", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(region => region.Confidence).FirstOrDefault();
        var buy = regions.Where(region => Clean(region.Text).Contains("购买", StringComparison.Ordinal))
            .OrderByDescending(region => region.Confidence).FirstOrDefault();
        if (max is not null && buy is not null)
        {
            var maxPoint = Center(max);
            var buyPoint = Center(buy);
            var priceInsufficient = IsDialogPriceRed(frame, buyPoint);
            var diagnostic = $"购买弹窗 区域({DialogRegion.X},{DialogRegion.Y},{DialogRegion.Width},{DialogRegion.Height}) 1x/Original "
                + $"MAX原文=[{max.Text}] 置信度={max.Confidence:F2} 坐标=({maxPoint.X},{maxPoint.Y})；"
                + $"购买原文=[{buy.Text}] 置信度={buy.Confidence:F2} 坐标=({buyPoint.X},{buyPoint.Y})"
                + (priceInsufficient ? "；现价标红=是" : "");
            var balance = await ReadBalanceAsync(frame, token, dialog: true);
            return new(ShinyTreasureScreen.PurchaseDialog,
                new ShinyPurchaseDialog(maxPoint, buyPoint, diagnostic, max.Confidence, buy.Confidence, priceInsufficient), null, balance, diagnostic);
        }

        var close = regions.Where(region =>
            {
                var text = Clean(region.Text);
                return text.Contains("空白处", StringComparison.Ordinal)
                    || text.Contains("下方空白", StringComparison.Ordinal)
                    || (text.Contains("点击下方", StringComparison.Ordinal) && text.Contains("关闭", StringComparison.Ordinal));
            })
            .OrderByDescending(region => region.Confidence).FirstOrDefault();
        var gain = regions.Where(region => Clean(region.Text).Contains("获得", StringComparison.Ordinal))
            .OrderByDescending(region => region.Confidence).FirstOrDefault();
        if (close is not null || gain is not null)
        {
            // 关闭点必须来自本次识别到的「点击下方空白处关闭」文本；读不到就不给点（调用方等待/报错），
            // 不再回退到固定坐标 (960,812)——该坐标与下排卡片点击区重叠，会误开别的商品弹窗。
            var closePoint = close is not null ? Center(close) : (ClientPoint?)null;
            var closeText = closePoint is { } point ? $"({point.X},{point.Y})" : "未识别（不点击固定坐标）";
            var diagnostic = $"完成弹窗 区域({DialogRegion.X},{DialogRegion.Y},{DialogRegion.Width},{DialogRegion.Height}) 1x/Original "
                + $"关闭提示原文=[{close?.Text ?? "未读到"}] 置信度={close?.Confidence ?? 0:F2} 点击={closeText}；"
                + $"获得原文=[{gain?.Text ?? "无"}] 置信度={gain?.Confidence ?? 0:F2}";
            return new(ShinyTreasureScreen.CompleteDialog, null,
                new ShinyCompleteDialog(closePoint, diagnostic, close?.Confidence ?? 0), null, diagnostic);
        }

        return new(ShinyTreasureScreen.Unknown, null, null, null, "弹窗区域未识别到购买/完成弹窗");
    }

    // ---------------- 解析工具 ----------------

    /// <summary>余额文本：数字×单位，「万」×10000，支持小数与千分位逗号；纯数字直接用。</summary>
    public static bool TryParseBalance(string text, out long amount)
    {
        amount = 0;
        var compact = RemoveSpaces(text).Replace('，', ',').Replace('．', '.');
        var match = NumberUnitPattern.Match(compact);
        if (!match.Success || (!match.Groups[2].Success && compact.Contains('.'))) return false;
        if (!decimal.TryParse(match.Groups[1].Value.Replace(",", ""), NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var number) || number > 9_000_000_000_000m) return false;
        if (match.Groups[2].Success) number *= 10_000m;
        if (number < 0 || number > 9_000_000_000_000m) return false;
        amount = (long)decimal.Round(number, 0, MidpointRounding.AwayFromZero);
        return true;
    }

    /// <summary>折扣文本：OCR 可能丢负号；归一为绝对百分比（1~99）。无文本=无折扣；有文本但解析不出=读不到。</summary>
    public static int? ParseDiscountPercent(string text, out bool unreadable)
    {
        unreadable = false;
        var compact = RemoveSpaces(text);
        if (compact.Length == 0) return null;
        var match = Regex.Match(compact, @"([0-9]{1,2})\s*[%％折]");
        if (!match.Success)
        {
            // OCR 可能漏掉 %，只接受“可选负号/破折号 + 两位数字”的短文本，不把无关数字当折扣。
            var bare = Regex.Match(compact, @"^[-－—–~～]?([0-9]{2})$");
            if (!bare.Success)
            {
                unreadable = true;
                return null;
            }
            match = bare;
        }
        if (!int.TryParse(match.Groups[1].Value, out var percent) || percent is < 1 or > 99)
        {
            unreadable = true;
            return null;
        }
        return percent;
    }

    public static bool TryParseLimitText(string text, out ShinyTreasureCycle cycle, out int? count, out int? total)
    {
        cycle = ShinyTreasureCycle.Unknown;
        count = null;
        total = null;
        var compact = RemoveSpaces(text).Replace("限构", "限购", StringComparison.Ordinal);
        if (compact.Length == 0) return false;
        var index = compact.IndexOf("限购", StringComparison.Ordinal);
        if (compact.Contains("永久限购", StringComparison.Ordinal)) cycle = ShinyTreasureCycle.Permanent;
        else if (compact.Contains("本期限购", StringComparison.Ordinal)) cycle = ShinyTreasureCycle.Period;
        else if (compact.Contains("本月限购", StringComparison.Ordinal) || compact.Contains("每月限购", StringComparison.Ordinal)) cycle = ShinyTreasureCycle.Monthly;
        else if (compact.Contains("本周限购", StringComparison.Ordinal)) cycle = ShinyTreasureCycle.Weekly;
        else if (compact.Contains("本日限购", StringComparison.Ordinal)) cycle = ShinyTreasureCycle.Daily;
        else if (index >= 0)
        {
            if (compact.Contains("永久", StringComparison.Ordinal)) cycle = ShinyTreasureCycle.Permanent;
            else if (compact.Contains("月", StringComparison.Ordinal)) cycle = ShinyTreasureCycle.Monthly;
            else if (compact.Contains("周", StringComparison.Ordinal)) cycle = ShinyTreasureCycle.Weekly;
            else if (compact.Contains("日", StringComparison.Ordinal)) cycle = ShinyTreasureCycle.Daily;
            else if (compact.Contains("期", StringComparison.Ordinal)) cycle = ShinyTreasureCycle.Period;
        }
        if (cycle == ShinyTreasureCycle.Unknown) return false;
        // 计数只取「限购」之后的文本：标签前的数字（价格、倒计时等）一律不计入，避免把无关数字当成余量。
        var tail = index >= 0 ? compact[(index + 2)..] : "";
        var match = Regex.Match(tail, @"([0-9]+)(?:/([0-9]+))?");
        if (match.Success)
        {
            if (int.TryParse(match.Groups[1].Value, out var value)) count = value;
            if (match.Groups[2].Success && int.TryParse(match.Groups[2].Value, out var limit)) total = limit;
        }
        return true;
    }

    public static string CycleName(ShinyTreasureCycle cycle) => cycle switch
    {
        ShinyTreasureCycle.Daily => ShinyTreasurePreferences.CycleDaily,
        ShinyTreasureCycle.Weekly => ShinyTreasurePreferences.CycleWeekly,
        ShinyTreasureCycle.Monthly => ShinyTreasurePreferences.CycleMonthly,
        ShinyTreasureCycle.Permanent => ShinyTreasurePreferences.CyclePermanent,
        ShinyTreasureCycle.Period => ShinyTreasurePreferences.CyclePeriod,
        _ => "未知"
    };

    /// <summary>售罄文字判定：售罄/售馨/售磬/已售/告罄（购买后遮罩文案是「已告罄」，不含「售」）。</summary>
    public static bool IsSoldOutText(string text) =>
        text.Contains("售", StringComparison.Ordinal)
        || text.Contains("罄", StringComparison.Ordinal)
        || text.Contains("磬", StringComparison.Ordinal);

    /// <summary>检测购买弹窗金色购买条左侧现价文字是否标红（余额不足以购买单件时游戏将现价显示为亮红色）。</summary>
    public static bool IsDialogPriceRed(FrameSnapshot frame, ClientPoint buyPoint)
    {
        if (frame.Pixels.Length < frame.Width * frame.Height * 4) return false;
        var x0 = Math.Clamp(buyPoint.X - 240, 0, frame.Width - 1);
        var x1 = Math.Clamp(buyPoint.X - 100, 0, frame.Width - 1);
        var y0 = Math.Clamp(buyPoint.Y - 18, 0, frame.Height - 1);
        var y1 = Math.Clamp(buyPoint.Y + 18, 0, frame.Height - 1);
        var redCount = 0;
        var stride = frame.Width * 4;
        var pixels = frame.Pixels.Span;
        for (var y = y0; y <= y1; y++)
        {
            var rowOffset = y * stride;
            for (var x = x0; x <= x1; x++)
            {
                var idx = rowOffset + x * 4;
                var b = pixels[idx];
                var g = pixels[idx + 1];
                var r = pixels[idx + 2];
                if (r >= 200 && (r - g) >= 90 && (r - b) >= 90)
                {
                    if (++redCount >= 20) return true;
                }
            }
        }
        return false;
    }

    private static bool IsSoldOutFragment(string text) =>
        text.Contains("售", StringComparison.Ordinal)
        || text.Contains("罄", StringComparison.Ordinal)
        || text.Contains("磬", StringComparison.Ordinal);

    private static bool IsLimitFragment(string text) =>
        text.Contains("限购", StringComparison.Ordinal)
        || text.Contains("限构", StringComparison.Ordinal)
        || Regex.IsMatch(text, @"^[0-9]+(?:/[0-9]+)?$")
        || text.All(character => character is '：' or ':' or '／' or '/');

    private static string DescribeLimit(ShinyTreasureCycle cycle, int? count, int? total) =>
        cycle == ShinyTreasureCycle.Unknown
            ? "未识别限购类型"
            : $"{CycleName(cycle)} 余量={(count is int c ? c.ToString(CultureInfo.InvariantCulture) : "未识别")}"
              + (total is int t ? $" 上限={t}" : "");

    public static string Clean(string text) => RemoveSpaces(text);
    public static string JoinText(IReadOnlyList<TextRegion> regions) =>
        string.Concat(regions.Select(region => Clean(region.Text)));

    private static string RemoveSpaces(string text) =>
        string.Concat(text.Where(c => !char.IsWhiteSpace(c) && c != '\u3000'));

    private static double CenterX(TextRegion region) => region.X + region.Width / 2;
    private static double CenterY(TextRegion region) => region.Y + region.Height / 2;
    private static ClientPoint Center(TextRegion region) =>
        new((int)Math.Round(CenterX(region)), (int)Math.Round(CenterY(region)));

    private static double Median(IEnumerable<double> values)
    {
        var ordered = values.OrderBy(value => value).ToArray();
        if (ordered.Length == 0) return 0;
        return ordered.Length % 2 == 1 ? ordered[ordered.Length / 2] : (ordered[ordered.Length / 2 - 1] + ordered[ordered.Length / 2]) / 2;
    }
}
