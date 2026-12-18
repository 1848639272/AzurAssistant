using AzurAssistant.Contracts;
using AzurAssistant.Vision;

namespace AzurAssistant.Game.Ui;

public enum DailyPage { Unknown, World, Menu, Mail, MailReward, HomeCenter, Buildings, Ranch, HomeReward, MailEmpty, DiningTable, HomeLevelUp,
    ActivityDay, ActivityWeek, PassTasks, PassRewards, PassLevelUp, PassReward, PassSpecialReward,
    Shop, ShopFeatured, ShopLimited, ShopGiftDetail, ShopReward, Hatchery, HatchConfirmation, HatchedPet, HatchCardDepleted,
    FarmHut, SeedWarehouse, HomeProduction, PassSeasonIntro, HomeElementLimit, OrderBoard }

public record DailyUiObservation(DailyPage Page, IReadOnlyDictionary<string, ClientPoint> Targets)
{
    internal ClientPoint? ConfirmationCandidate { get; init; }
    public bool Has(string target) => Targets.ContainsKey(target);
    public string Diagnostic { get; init; } = "";
    public string EvidenceKey { get; init; } = "";
}

public interface IDailyUiRecognizer
{
    Task<DailyUiObservation> ObserveAsync(FrameSnapshot frame, CancellationToken token);
    Task<DailyUiObservation> ObserveWithCompactWorldEscAsync(FrameSnapshot frame, CancellationToken token) => ObserveAsync(frame, token);
}

public sealed class DailyUiRecognizer(TemplateCatalog templates, WorldHudReader hudReader, PpOcrReader? ocr = null) : IDailyUiRecognizer
{
    private static readonly PixelRegion OrderTitleRegion = new(72, 16, 154, 64);

    public Task<DailyUiObservation> ObserveAsync(FrameSnapshot frame, CancellationToken token) => ObserveAsync(frame, token, false);
    public Task<DailyUiObservation> ObserveWithCompactWorldEscAsync(FrameSnapshot frame, CancellationToken token) => ObserveAsync(frame, token, true);

    private async Task<DailyUiObservation> ObserveAsync(FrameSnapshot frame, CancellationToken token, bool compactEscFallback)
    {
        token.ThrowIfCancellationRequested();
        var (observed, worldCandidate) = await ObserveTemplatesAsync(frame, token);
        token.ThrowIfCancellationRequested();
        if (!worldCandidate) return observed;
        var esc = await hudReader.ReadEscAsync(frame, token);
        var enter = await hudReader.ReadEnterAsync(frame, token);
        var secondary = enter;
        var key = "world-enter";
        if (enter.Point is null && (esc.Point is not null || compactEscFallback))
        {
            secondary = await hudReader.ReadTabAsync(frame, token);
            key = "world-tab";
        }
        if (compactEscFallback && secondary.Point is not null && esc.Point is null)
            esc = await hudReader.RetryCompactEscAsync(frame, esc, token);
        token.ThrowIfCancellationRequested();
        return observed with
        {
            Page = esc.Point is not null && secondary.Point is not null ? DailyPage.World : DailyPage.Unknown,
            Targets = esc.Point is { } point && secondary.Point is { } hudPoint ? new Dictionary<string, ClientPoint>
                { ["world-esc"] = point, [key] = hudPoint } : observed.Targets,
            Diagnostic = observed.Diagnostic + ", " + esc.Diagnostic + ", " + enter.Diagnostic + (key == "world-tab" ? ", " + secondary.Diagnostic : "")
        };
    }

    private async Task<(DailyUiObservation Observed, bool WorldCandidate)> ObserveTemplatesAsync(
        FrameSnapshot frame, CancellationToken token)
    {
        var targets = new Dictionary<string, ClientPoint>();
        var scores = new List<string>();
        DailyUiObservation Result(DailyPage page) => new(page, page == DailyPage.Unknown ? new Dictionary<string, ClientPoint>() : targets)
            { Diagnostic = string.Join(", ", scores) };
        bool Match(string id)
        {
            var match = templates.Match(frame, id, out var score);
            scores.Add($"{id}={score:F3}{(match is null ? "未命中" : "命中")}");
            if (match is null) return false;
            targets[id] = match.Center;
            return true;
        }
        bool MatchHomeClose(string target)
        {
            if (Match("dining-close")) targets[target] = targets["dining-close"];
            else if (Match("home-close-hover")) targets[target] = targets["home-close-hover"];
            else return false;
            return true;
        }

        // Overlays are checked first because the underlying page may remain visible.
        var homeLevel = Match("home-level-title");
        var levelRewards = Match("home-level-rewards");
        if (homeLevel && levelRewards) return (Result(DailyPage.HomeLevelUp), false);
        if (homeLevel || levelRewards) return (Result(DailyPage.Unknown), false);
        var emptyMessage = Match("mail-empty-message");
        var emptyConfirm = Match("mail-empty-confirm");
        if (emptyMessage && emptyConfirm) return (Result(DailyPage.MailEmpty), false);
        if (emptyConfirm) return (Result(DailyPage.Unknown) with { ConfirmationCandidate = targets["mail-empty-confirm"] }, false);
        if (emptyMessage) return (Result(DailyPage.Unknown), false);
        var mailReward = Match("mail-reward");
        var mailDismiss = Match("mail-dismiss");
        if (mailReward && !mailDismiss && Match("reward-dismiss-faint"))
        {
            mailDismiss = true;
            targets["mail-dismiss"] = targets["reward-dismiss-faint"];
        }
        if (mailReward && mailDismiss) return (Result(DailyPage.MailReward), false);
        if (mailReward || mailDismiss) return (Result(DailyPage.Unknown), false);
        var homeReward = Match("home-reward");
        var homeClose = Match("home-reward-close");
        if (homeReward && homeClose) return (Result(DailyPage.HomeReward), false);
        if (homeReward || homeClose) return (Result(DailyPage.Unknown), false);
        // 订单看板标题是文字：先在固定左上角标题区做 OCR，不能全屏查找（家园中枢底部入口也写着“订单看板”）。
        var orderTitleOcr = await ReadOrderTitleAsync(frame, token);
        scores.Add(orderTitleOcr.Diagnostic);
        if (orderTitleOcr.Center is { } orderTitleCenter)
        {
            targets["order-title"] = orderTitleCenter;
            // OCR 已用标题确认页面；关闭按钮模板与餐桌/邮箱同形，这里只用于定位关闭点击目标，不再作为页面证据。
            if (!Match("order-close"))
            {
                if (Match("dining-close")) targets["order-close"] = targets["dining-close"];
                else if (Match("home-close-hover")) targets["order-close"] = targets["home-close-hover"];
            }
            return (Result(DailyPage.OrderBoard), false);
        }
        var orderTitle = Match("order-title");
        if (orderTitle)
        {
            // OCR 读不出标题时回退旧模板判定：订单标题模板与关闭按钮模板同时命中才认定。
            var orderClose = Match("order-close");
            return (Result(orderClose ? DailyPage.OrderBoard : DailyPage.Unknown), false);
        }
        var diningTitle = Match("dining-title");
        var diningSatiety = Match("dining-satiety");
        if (diningTitle || diningSatiety)
        {
            var diningClose = MatchHomeClose("dining-close");
            if (!diningTitle || !diningSatiety || !diningClose) return (Result(DailyPage.Unknown), false);
            Match("dining-add");
            if (Match("dining-cake-one")) targets["dining-cake"] = targets["dining-cake-one"];
            else if (Match("dining-cake-two")) targets["dining-cake"] = targets["dining-cake-two"];
            return (Result(DailyPage.DiningTable), false);
        }
        if (Match("mail-title") && Match("mail-close"))
        {
            if (Match("mail-empty-banner")) return (Result(DailyPage.MailEmpty), false);
            Match("mail-claim");
            return (Result(DailyPage.Mail), false);
        }
        if (Match("buildings-title"))
        {
            Match("buildings-back");
            if (Match("buildings-production")) Match("buildings-claim-label");
            return (Result(DailyPage.Buildings), false);
        }
        if (Match("ranch-management"))
        {
            if (!MatchHomeClose("ranch-close") && !Match("ranch-title")) return (Result(DailyPage.Unknown), false);
            var claim = Match("ranch-claim");
            var empty = Match("ranch-basket-empty");
            if (claim && empty)
            {
                // Conflicting basket appearances cannot authorize either collection or an empty result.
                targets.Remove("ranch-claim");
                targets.Remove("ranch-basket-empty");
            }
            return (Result(DailyPage.Ranch), false);
        }
        var homeTitle = Match("home-title");
        var dining = Match("home-dining");
        var buildings = Match("home-buildings");
        var ranch = Match("home-ranch");
        var order = Match("home-order-board");
        if (homeTitle && (dining || buildings || ranch || order))
        {
            MatchHomeClose("home-close");
            Match("home-farm");
            if (ranch || dining && buildings)
            {
                // The ranch occupies the fourth bottom shortcut in this hub layout.
                targets["home-ranch"] = new(1667, 962);
                Match("home-ranch-locked");
            }
            return (Result(DailyPage.HomeCenter), false);
        }
        if (Match("menu-mail"))
        {
            var home = Match("menu-home");
            if (home || Match("menu-party")) return (Result(DailyPage.Menu), false);
        }
        // Translucent HUD backgrounds invalidate image correlation; full text is the world-page evidence.
        return (Result(DailyPage.Unknown), true);
    }

    private async Task<(ClientPoint? Center, string Diagnostic)> ReadOrderTitleAsync(
        FrameSnapshot frame, CancellationToken token)
    {
        if (ocr is null) return (null, "order-title-ocr=未启用");
        IReadOnlyList<TextRegion> regions;
        try
        {
            regions = await ocr.ReadAsync(frame, token, OrderTitleRegion, 2, OcrPreprocessing.Original);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception error)
        {
            return (null, $"order-title-ocr=读取异常{error.GetType().Name}");
        }
        var candidates = regions.Where(region => region.Confidence >= 0.80).ToArray();
        var text = string.Concat(candidates.OrderBy(region => region.X).Select(region => RemoveSpaces(region.Text)));
        if (!text.Contains("订单看板", StringComparison.Ordinal))
            return (null, $"order-title-ocr=未读到订单看板[{text}]");
        var left = candidates.Min(region => region.X);
        var top = candidates.Min(region => region.Y);
        var right = candidates.Max(region => region.X + region.Width);
        var bottom = candidates.Max(region => region.Y + region.Height);
        var center = new ClientPoint((int)Math.Round((left + right) / 2), (int)Math.Round((top + bottom) / 2));
        return (center, $"order-title-ocr=订单看板置信度{candidates.Max(region => region.Confidence):F3}中心({center.X},{center.Y})");
    }

    private static string RemoveSpaces(string text) =>
        string.Concat(text.Where(character => !char.IsWhiteSpace(character) && character != '\u3000'));
}
