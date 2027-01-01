using System.IO;
using System.Text.RegularExpressions;
using AzurAssistant.Contracts;
using AzurAssistant.Runtime;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.HomeCenter;

public sealed record OrderBoardSettings(
    bool Enabled,
    int MinAmount,
    IReadOnlyDictionary<string, IReadOnlyList<string>> ForbiddenGoods,
    bool RefreshInsufficient = false)
{
    public static OrderBoardSettings From(AssistantSettings settings) => new(
        settings.HomeOrderBoard,
        HomeOrderPreferences.Threshold(settings.HomeOrderMinAmount),
        HomeOrderPreferences.Goods(settings.HomeOrderForbiddenGoods),
        settings.HomeOrderRefreshInsufficient);
}

public enum OrderCardType { Unknown, Advanced, Intermediate, Normal }

public enum OrderButtonState { Unknown, SubmitOrder, Insufficient }

public sealed record OrderBoardCard(
    int Column,
    int Left,
    int Top,
    bool FullyVisible,
    string Title,
    OrderCardType Type,
    string TypeText,
    int? Amount,
    string AmountText,
    OrderButtonState Button,
    string ButtonText,
    ClientPoint? ButtonPoint,
    double RefreshScore,
    bool RefreshEvaluated,
    ClientPoint? RefreshPoint,
    double ForbiddenScore,
    bool ForbiddenMatched,
    bool ForbiddenKnown)
{
    public bool RefreshAvailable => RefreshPoint is not null;

    /// <summary>刷新模板诊断（只读，仅供日志）：搜索区、峰偏移、得分、匹配中心与最终刷新点。</summary>
    public string RefreshDiagnostic { get; init; } = "";

    public string Describe() =>
        $"列{Column + 1} 顶{Top} [{Title}] {TypeText} 金额{AmountText} 按钮{ButtonText} "
        + $"刷新分={RefreshScore:F3} 禁用物分={ForbiddenScore:F3}"
        + (RefreshDiagnostic.Length > 0 ? $" 刷新诊断={RefreshDiagnostic}" : "");
}

public sealed record OrderBoardSnapshot(
    IReadOnlyList<OrderBoardCard> Cards,
    int? RefreshCount,
    string RefreshCountText,
    int? OrderLimitCount,
    string OrderLimitText)
{
    public int? OrderLimitCapacity { get; init; }
    public bool HasClippedCards => Cards.Any(card => !card.FullyVisible);

    // 诊断信息只用于日志回溯（每轮 OCR 的原文与解析路径），不参与判定。
    public string RefreshCountDiagnostic { get; init; } = "";
    public string OrderLimitDiagnostic { get; init; } = "";
}

public sealed record BoardCountRead(int? Count, string Text, string Diagnostic)
{
    public int? Capacity { get; init; }
}

/// <summary>订单看板的纯视觉读取：OCR 文本给出卡位/类型/金额/按钮，模板匹配给出刷新键与禁用货物图标。</summary>
public sealed class OrderBoardReader(TemplateCatalog templates, PpOcrReader ocr)
{
    public const int ReferenceWidth = 1920;
    public const int ReferenceHeight = 1080;
    public const int CardWidth = 300;
    public const int CardHeight = 466;
    public const int RowPitch = 492;
    public const int ColumnPitch = 303;
    public const int PanelLeft = 586;
    public const int PanelTop = 140;
    public const int PanelRight = 1886;
    public const int PanelBottom = 960;
    public const int ListTop = 150;
    public const int ListBottom = 958;
    public const int TypeOffsetY = 142;
    public const int AmountOffsetY = 357;
    public const int ButtonOffsetY = 405;
    public static readonly int[] ColumnLefts = [646, 949, 1252, 1555];
    public static readonly double[] ColumnCenters = [796, 1099, 1402, 1705];

    private const double TypeOffsetX = -10;
    private const double AmountOffsetX = 33;
    private const double ButtonOffsetX = 0;

    private static readonly Regex AmountPattern = new(@"[Xx×]\s*([0-9][0-9,\s]*)", RegexOptions.Compiled);
    private static readonly Regex CountPattern = new(@"总刷新次数[^0-9]*([0-9]{1,3})", RegexOptions.Compiled);
    private static readonly Regex OrderLimitPattern = new(@"订单上限[^0-9]*([0-9]+)\s*/\s*([0-9]+)", RegexOptions.Compiled);

    public void ValidateFrame(FrameSnapshot frame)
    {
        if (frame.Width != ReferenceWidth || frame.Height != ReferenceHeight)
            throw new InvalidOperationException(
                $"订单看板当前仅支持 {ReferenceWidth}×{ReferenceHeight} 客户区，实际 {frame.Width}×{frame.Height}。");
    }

    public async Task<OrderBoardSnapshot> ReadBoardAsync(FrameSnapshot frame, OrderBoardSettings settings,
        CancellationToken token)
    {
        ValidateFrame(frame);
        var regions = await ocr.ReadAsync(frame, token,
            new PixelRegion(PanelLeft, PanelTop, PanelRight - PanelLeft, PanelBottom - PanelTop));
        token.ThrowIfCancellationRequested();
        var cards = ParseCards(frame, regions, settings);
        var refreshRead = await ReadRefreshCountAsync(frame, token);
        token.ThrowIfCancellationRequested();
        var limitRead = await ReadOrderLimitAsync(frame, token);
        return new OrderBoardSnapshot(Order(cards).ToArray(), refreshRead.Count, refreshRead.Text, limitRead.Count, limitRead.Text)
        {
            RefreshCountDiagnostic = refreshRead.Diagnostic,
            OrderLimitDiagnostic = limitRead.Diagnostic,
            OrderLimitCapacity = limitRead.Capacity,
        };
    }

    public async Task<BoardCountRead> ReadRefreshCountAsync(FrameSnapshot frame, CancellationToken token)
    {
        ValidateFrame(frame);
        var region = new PixelRegion(1680, 980, 235, 65);
        var texts = new List<string>();
        var attempts = new List<string>();
        // 实机 3x/Original 与 2x/WhiteText 首中率显著高于 2x/Original，优先尝试可省去大量重复 OCR 开销；前路未命中再顺序兜底。
        foreach (var (scale, preprocessing) in new[]
        {
            (3, OcrPreprocessing.Original),
            (2, OcrPreprocessing.WhiteText),
            (2, OcrPreprocessing.Original),
        })
        {
            var regions = await ocr.ReadAsync(frame, token, region, scale, preprocessing);
            var text = JoinRegions(regions);
            if (text.Length > 0) texts.Add(text);
            attempts.Add($"{scale}x/{preprocessing}=[{text}]");
            if (TryParseRefreshCount(text, out var count, out var parsePath))
                return new(count, text, $"{scale}x/{preprocessing} {parsePath}；尝试=[{string.Join(" | ", attempts)}]");
        }
        return new(null, string.Join(" | ", texts), $"未解析；尝试=[{string.Join(" | ", attempts)}]");
    }

    private static bool TryParseRefreshCount(string text, out int count, out string parsePath)
    {
        count = 0;
        parsePath = "";
        var compact = RemoveSpaces(text);
        var match = CountPattern.Match(compact);
        if (match.Success && int.TryParse(match.Groups[1].Value, out count))
        {
            parsePath = "正则命中";
            return true;
        }
        // 个别帧 OCR 会把标签与数字分别识别，退回到数字收集；但只接受区域内唯一的连续数字段，
        // 且文本仍带“次数/刷新”标签线索，避免把零散数字（如 1 与 3）拼成 13 的串台读数。
        var runs = Regex.Matches(compact, "[0-9]+");
        if (runs.Count == 1 && runs[0].Length is >= 1 and <= 3
            && (compact.Contains("次数", StringComparison.Ordinal) || compact.Contains("刷新", StringComparison.Ordinal))
            && int.TryParse(runs[0].Value, out count))
        {
            parsePath = "兜底单段数字";
            return true;
        }
        count = 0;
        return false;
    }

    public async Task<BoardCountRead> ReadOrderLimitAsync(FrameSnapshot frame, CancellationToken token)
    {
        ValidateFrame(frame);
        var regions = await ocr.ReadAsync(frame, token, new PixelRegion(1080, 75, 330, 65));
        return ParseOrderLimit(JoinRegions(regions));
    }

    internal static BoardCountRead ParseOrderLimit(string text)
    {
        var compact = RemoveSpaces(text);
        var match = OrderLimitPattern.Match(compact);
        if (match.Success && int.TryParse(match.Groups[1].Value, out var count) && count >= 0
            && int.TryParse(match.Groups[2].Value, out var capacity) && capacity > 0 && count <= capacity)
            return new(count, text, $"1x/Original 正则命中；原文=[{compact}] 解析={count}/{capacity}") { Capacity = capacity };
        return new(null, text, $"1x/Original 正则未命中或超出容量；原文=[{compact}]");
    }

    private enum AnchorKind { Type, Amount, Button }

    private sealed record Anchor(int Column, double Top, AnchorKind Kind, string Raw, int? Amount,
        OrderButtonState Button, OrderCardType Type, ClientPoint Point);

    private List<OrderBoardCard> ParseCards(FrameSnapshot frame, IReadOnlyList<TextRegion> regions,
        OrderBoardSettings settings)
    {
        var anchors = new List<Anchor>();
        foreach (var region in regions)
        {
            var text = Clean(region.Text);
            if (text.Length == 0) continue;
            var centerX = region.X + region.Width / 2;
            var centerY = region.Y + region.Height / 2;
            var point = new ClientPoint((int)Math.Round(centerX), (int)Math.Round(centerY));

            if (TryType(text, out var type))
            {
                var column = ColumnOf(centerX, TypeOffsetX);
                if (column < 0) continue;
                anchors.Add(new(column, region.Y - TypeOffsetY, AnchorKind.Type, region.Text, null,
                    OrderButtonState.Unknown, type, point));
                continue;
            }
            if (text.Contains("提交订单", StringComparison.Ordinal) || text.Contains("材料不足", StringComparison.Ordinal))
            {
                var column = ColumnOf(centerX, ButtonOffsetX);
                if (column < 0) continue;
                var state = text.Contains("提交订单", StringComparison.Ordinal)
                    ? OrderButtonState.SubmitOrder : OrderButtonState.Insufficient;
                anchors.Add(new(column, region.Y - ButtonOffsetY, AnchorKind.Button, region.Text, null,
                    state, OrderCardType.Unknown, point));
                continue;
            }
            if (TryAmount(text, out var amount))
            {
                var column = ColumnOf(centerX, AmountOffsetX);
                if (column < 0) continue;
                anchors.Add(new(column, region.Y - AmountOffsetY, AnchorKind.Amount, region.Text, amount,
                    OrderButtonState.Unknown, OrderCardType.Unknown, point));
            }
        }

        var cards = new List<OrderBoardCard>();
        foreach (var group in anchors.GroupBy(anchor => anchor.Column))
        {
            var ordered = group.OrderBy(anchor => anchor.Top).ToArray();
            var clusters = new List<List<Anchor>>();
            foreach (var anchor in ordered)
            {
                var last = clusters.Count > 0 ? clusters[^1] : null;
                if (last is null || anchor.Top - ClusterTop(last) > 24)
                    clusters.Add([anchor]);
                else
                    last.Add(anchor);
            }
            foreach (var cluster in clusters)
            {
                var typeAnchor = cluster.FirstOrDefault(anchor => anchor.Kind == AnchorKind.Type);
                var amountAnchor = cluster.FirstOrDefault(anchor => anchor.Kind == AnchorKind.Amount);
                var buttonAnchor = cluster.FirstOrDefault(anchor => anchor.Kind == AnchorKind.Button);
                var top = amountAnchor is not null ? amountAnchor.Top
                    : buttonAnchor is not null ? buttonAnchor.Top
                    : ClusterTop(cluster);
                var topRounded = (int)Math.Round(top);
                var left = ColumnLefts[group.Key];
                var title = regions
                    .Where(region =>
                    {
                        var centerY = region.Y + region.Height / 2.0;
                        var centerX = region.X + region.Width / 2.0;
                        var text = Clean(region.Text);
                        return centerY >= topRounded + 165 && centerY <= topRounded + 223
                            && Math.Abs(centerX - ColumnCenters[group.Key]) <= 150
                            && text.Length > 0 && !text.Contains("提交材料", StringComparison.Ordinal)
                            && !text.StartsWith('+');
                    })
                    .OrderByDescending(region => region.Text.Length)
                    .Select(region => Clean(region.Text))
                    .FirstOrDefault() ?? "";
                var fullyVisible = topRounded >= ListTop && topRounded + CardHeight <= ListBottom;
                var type = typeAnchor?.Type ?? OrderCardType.Unknown;
                var button = buttonAnchor?.Button ?? OrderButtonState.Unknown;
                var buttonText = buttonAnchor?.Raw ?? "";
                var buttonPoint = buttonAnchor?.Point;
                var amount = amountAnchor?.Amount;
                if (buttonAnchor is null && fullyVisible)
                {
                    // 按钮文字 OCR 读不出时才用按钮小图兜底定位与状态；OCR 仍是主识别。
                    var fallback = MatchButtonTemplate(frame, left, topRounded);
                    if (fallback.Button != OrderButtonState.Unknown)
                    {
                        button = fallback.Button;
                        buttonText = fallback.Text;
                        buttonPoint = fallback.Point;
                    }
                }

                double refreshScore = 0;
                var refreshEvaluated = false;
                ClientPoint? refreshPoint = null;
                var refreshDiagnostic = "未评估（卡片不完整可见）";
                double forbiddenScore = 0;
                var forbiddenMatched = false;
                var forbiddenKnown = false;
                if (fullyVisible)
                {
                    try
                    {
                        var refreshRegion = new PixelRegion(left + 202, topRounded + 30, 86, 64);
                        var refresh = templates.MatchWithCandidate(frame, "order-refresh", out var refreshBest, refreshRegion);
                        refreshScore = refreshBest.Score;
                        refreshEvaluated = true;
                        if (refresh is not null && refreshScore >= 0.85) refreshPoint = refresh.Center;
                        var finalPoint = refreshPoint is { } point ? $"({point.X},{point.Y})" : "未采用";
                        refreshDiagnostic = $"搜索区=({refreshRegion.X},{refreshRegion.Y},{refreshRegion.Width},{refreshRegion.Height}) "
                            + $"峰偏移=({refreshBest.PeakX},{refreshBest.PeakY}) 得分={refreshScore:F3} "
                            + $"匹配中心=({refreshBest.Center.X},{refreshBest.Center.Y}) 最终刷新点={finalPoint}";
                    }
                    catch (InvalidDataException)
                    {
                        refreshEvaluated = false;
                        refreshDiagnostic = "模板读取失败（order-refresh）";
                    }
                    (forbiddenScore, forbiddenMatched, forbiddenKnown) = MatchForbidden(
                        frame, left, topRounded, settings, type);
                }

                cards.Add(new OrderBoardCard(group.Key, left, topRounded, fullyVisible, title, type,
                    typeAnchor?.Raw ?? "", amount, amountAnchor?.Raw ?? "", button, buttonText,
                    buttonPoint, refreshScore, refreshEvaluated, refreshPoint,
                    forbiddenScore, forbiddenMatched, forbiddenKnown)
                {
                    RefreshDiagnostic = refreshDiagnostic
                });
            }
        }
        return cards;
    }

    private (OrderButtonState Button, string Text, ClientPoint? Point) MatchButtonTemplate(
        FrameSnapshot frame, int left, int top)
    {
        var region = new PixelRegion(left + 20, top + 388, 270, 80);
        var best = 0d;
        var state = OrderButtonState.Unknown;
        var text = "";
        ClientPoint? point = null;
        foreach (var (id, candidate, label) in new[]
        {
            ("order-submit-button", OrderButtonState.SubmitOrder, "提交订单"),
            ("order-insufficient-button", OrderButtonState.Insufficient, "材料不足"),
        })
        {
            try
            {
                var match = templates.Match(frame, id, out var score, region);
                if (match is null || score < 0.85 || score <= best) continue;
                best = score;
                state = candidate;
                text = label;
                point = match.Center;
            }
            catch (InvalidDataException)
            {
                // 旧资源包可能缺少按钮兜底模板，保持 OCR 结果不中断。
            }
        }
        return (state, text, point);
    }

    private (double Score, bool Matched, bool Known) MatchForbidden(FrameSnapshot frame, int left, int top,
        OrderBoardSettings settings, OrderCardType type)
    {
        if (type == OrderCardType.Unknown) return (0, false, false);
        var orderType = type switch
        {
            OrderCardType.Advanced => OrderBoardGoods.Advanced,
            OrderCardType.Intermediate => OrderBoardGoods.Intermediate,
            OrderCardType.Normal => OrderBoardGoods.Normal,
            _ => ""
        };
        var configured = OrderBoardGoods.Configured(settings.ForbiddenGoods, orderType);
        if (configured.Count == 0) return (0, false, true);
        var region = new PixelRegion(left + 110, top + 265, 76, 76);
        var best = 0d;
        var matched = false;
        var known = true;
        foreach (var good in configured)
        {
            try
            {
                templates.Match(frame, good.TemplateId, out var score, region);
                best = Math.Max(best, score);
                matched |= score >= 0.85;
            }
            catch (InvalidDataException)
            {
                known = false;
            }
        }
        return (best, matched, known);
    }

    private static double ClusterTop(List<Anchor> cluster)
    {
        var amount = cluster.FirstOrDefault(anchor => anchor.Kind == AnchorKind.Amount);
        if (amount is not null) return amount.Top;
        var button = cluster.FirstOrDefault(anchor => anchor.Kind == AnchorKind.Button);
        if (button is not null) return button.Top;
        var types = cluster.Where(anchor => anchor.Kind == AnchorKind.Type).ToArray();
        return types.Length > 0 ? types.Average(anchor => anchor.Top) : cluster[0].Top;
    }

    private static IEnumerable<OrderBoardCard> Order(IEnumerable<OrderBoardCard> cards) =>
        cards.OrderBy(card => card.Top).ThenBy(card => card.Column);

    private static int ColumnOf(double centerX, double offset)
    {
        var corrected = centerX - offset;
        var best = -1;
        var distance = double.MaxValue;
        for (var i = 0; i < ColumnCenters.Length; i++)
        {
            var current = Math.Abs(corrected - ColumnCenters[i]);
            if (current < distance) { distance = current; best = i; }
        }
        return distance <= 120 ? best : -1;
    }

    private static bool TryType(string text, out OrderCardType type)
    {
        type = OrderCardType.Unknown;
        if (text.Contains("高级", StringComparison.Ordinal) && text.Length <= 5)
        {
            type = OrderCardType.Advanced; return true;
        }
        if (text.Contains("中级", StringComparison.Ordinal) && text.Length <= 5)
        {
            type = OrderCardType.Intermediate; return true;
        }
        if (text.Contains("普通", StringComparison.Ordinal) && text.Length <= 5)
        {
            type = OrderCardType.Normal; return true;
        }
        return false;
    }

    private static bool TryAmount(string text, out int amount)
    {
        amount = 0;
        var compact = RemoveSpaces(text);
        var match = AmountPattern.Match(compact);
        string digits;
        if (match.Success)
        {
            digits = new string(match.Groups[1].Value.Where(char.IsDigit).ToArray());
        }
        else if (compact.Length is >= 4 and <= 9 && compact.All(char.IsDigit))
        {
            digits = compact;
        }
        else return false;
        return digits.Length is >= 4 and <= 9 && int.TryParse(digits, out amount);
    }

    private static string JoinRegions(IReadOnlyList<TextRegion> regions) =>
        string.Concat(regions.OrderBy(region => (int)(region.Y / 24)).ThenBy(region => region.X)
            .Select(region => Clean(region.Text)));

    private static string Clean(string text) => RemoveSpaces(text);
    private static string RemoveSpaces(string text) =>
        string.Concat(text.Where(c => !char.IsWhiteSpace(c) && c != '\u3000'));
}
