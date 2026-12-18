using AzurAssistant.Contracts;
using AzurAssistant.Vision;

namespace AzurAssistant.Game.Ui;

public enum DailyPage { Unknown, World, Menu, Mail, MailReward, HomeCenter, Buildings, Ranch, HomeReward, MailEmpty, DiningTable, HomeLevelUp,
    ActivityDay, ActivityWeek, PassTasks, PassRewards, PassLevelUp, PassReward, PassSpecialReward,
    Shop, ShopFeatured, ShopLimited, ShopGiftDetail, ShopReward, Hatchery, HatchConfirmation, HatchedPet, HatchCardDepleted,
    FarmHut, SeedWarehouse, HomeProduction, PassSeasonIntro, HomeElementLimit }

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

public sealed class DailyUiRecognizer(TemplateCatalog templates, WorldHudReader hudReader) : IDailyUiRecognizer
{
    public Task<DailyUiObservation> ObserveAsync(FrameSnapshot frame, CancellationToken token) => ObserveAsync(frame, token, false);
    public Task<DailyUiObservation> ObserveWithCompactWorldEscAsync(FrameSnapshot frame, CancellationToken token) => ObserveAsync(frame, token, true);

    private async Task<DailyUiObservation> ObserveAsync(FrameSnapshot frame, CancellationToken token, bool compactEscFallback)
    {
        token.ThrowIfCancellationRequested();
        var observed = ObserveTemplates(frame, out var worldCandidate);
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
        // Esc 那一小块在作物/灌木、雨雪、亮背景上会 OCR 不出来，但 Enter/Tab 明明读到了。
        // 这时候再按紧凑区域重读一次 Esc，能读出来就还是大世界（否则整条大世界判定就废了，
        // 表现是"卡在确认当前页面 12 秒未确认 Unknown"，菇噜噜这次就是这么卡的）。
        if (!compactEscFallback && secondary.Point is not null && esc.Point is null)
            esc = await hudReader.RetryCompactEscAsync(frame, esc, token);
        token.ThrowIfCancellationRequested();
        // 兜底：Esc 那一小块偶尔怎么都读不出来（灌木/亮背景/雪地），但底部 Enter/Tab 读到了，
        // 而这一步本来就只有"没有任何菜单模板命中"才会走到（worldCandidate）。这时认大世界，
        // 否则整条走位直接卡死（实测菇噜噜就是卡在"确认当前页面 12 秒未确认 Unknown"，一步都动不了）。
        var escOnly = esc.Point is null && secondary.Point is not null;
        return observed with
        {
            Page = (esc.Point is not null || escOnly) && secondary.Point is not null ? DailyPage.World : DailyPage.Unknown,
            Targets = secondary.Point is { } hudPoint ? new Dictionary<string, ClientPoint>
                {
                    ["world-esc"] = esc.Point ?? hudPoint,
                    [key] = hudPoint,
                } : observed.Targets,
            Diagnostic = observed.Diagnostic + ", " + esc.Diagnostic + ", " + enter.Diagnostic
                + (key == "world-tab" ? ", " + secondary.Diagnostic : "")
                + (escOnly ? "（Esc 未读出，按 Enter/Tab 判定大世界）" : "")
        };
    }

    private DailyUiObservation ObserveTemplates(FrameSnapshot frame, out bool worldCandidate)
    {
        worldCandidate = false;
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
        if (homeLevel && levelRewards) return Result(DailyPage.HomeLevelUp);
        if (homeLevel || levelRewards) return Result(DailyPage.Unknown);
        var emptyMessage = Match("mail-empty-message");
        var emptyConfirm = Match("mail-empty-confirm");
        if (emptyMessage && emptyConfirm) return Result(DailyPage.MailEmpty);
        if (emptyConfirm) return Result(DailyPage.Unknown) with { ConfirmationCandidate = targets["mail-empty-confirm"] };
        if (emptyMessage) return Result(DailyPage.Unknown);
        var mailReward = Match("mail-reward");
        var mailDismiss = Match("mail-dismiss");
        if (mailReward && !mailDismiss && Match("reward-dismiss-faint"))
        {
            mailDismiss = true;
            targets["mail-dismiss"] = targets["reward-dismiss-faint"];
        }
        if (mailReward && mailDismiss) return Result(DailyPage.MailReward);
        if (mailReward || mailDismiss) return Result(DailyPage.Unknown);
        var homeReward = Match("home-reward");
        var homeClose = Match("home-reward-close");
        if (homeReward && homeClose) return Result(DailyPage.HomeReward);
        if (homeReward || homeClose) return Result(DailyPage.Unknown);
        var diningTitle = Match("dining-title");
        var diningSatiety = Match("dining-satiety");
        if (diningTitle || diningSatiety)
        {
            var diningClose = MatchHomeClose("dining-close");
            if (!diningTitle || !diningSatiety || !diningClose) return Result(DailyPage.Unknown);
            Match("dining-add");
            if (Match("dining-cake-one")) targets["dining-cake"] = targets["dining-cake-one"];
            else if (Match("dining-cake-two")) targets["dining-cake"] = targets["dining-cake-two"];
            return Result(DailyPage.DiningTable);
        }
        if (Match("mail-title") && Match("mail-close"))
        {
            if (Match("mail-empty-banner")) return Result(DailyPage.MailEmpty);
            Match("mail-claim");
            return Result(DailyPage.Mail);
        }
        if (Match("buildings-title"))
        {
            Match("buildings-back");
            if (Match("buildings-production")) Match("buildings-claim-label");
            return Result(DailyPage.Buildings);
        }
        if (Match("ranch-management"))
        {
            if (!MatchHomeClose("ranch-close") && !Match("ranch-title")) return Result(DailyPage.Unknown);
            var claim = Match("ranch-claim");
            var empty = Match("ranch-basket-empty");
            if (claim && empty)
            {
                // Conflicting basket appearances cannot authorize either collection or an empty result.
                targets.Remove("ranch-claim");
                targets.Remove("ranch-basket-empty");
            }
            return Result(DailyPage.Ranch);
        }
        var homeTitle = Match("home-title");
        var dining = Match("home-dining");
        var buildings = Match("home-buildings");
        var ranch = Match("home-ranch");
        if (homeTitle && (dining || buildings || ranch))
        {
            MatchHomeClose("home-close");
            Match("home-farm");
            if (ranch || dining && buildings)
            {
                // The ranch occupies the fourth bottom shortcut in this hub layout.
                targets["home-ranch"] = new(1667, 962);
                Match("home-ranch-locked");
            }
            return Result(DailyPage.HomeCenter);
        }
        if (Match("menu-mail"))
        {
            var home = Match("menu-home");
            if (home || Match("menu-party")) return Result(DailyPage.Menu);
        }
        // Translucent HUD backgrounds invalidate image correlation; full text is the world-page evidence.
        worldCandidate = true;
        return Result(DailyPage.Unknown);
    }
}
