using AzurAssistant.Contracts;
using AzurAssistant.Game.Ui;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.HomeCenter;

internal sealed class HomeCraftRecognizer(IDailyUiRecognizer inner, TemplateCatalog daily, TemplateCatalog templates,
    bool millQueue = false) : IDailyUiRecognizer
{
    public async Task<DailyUiObservation> ObserveAsync(FrameSnapshot frame, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var targets = new Dictionary<string, ClientPoint>();
        bool Find(TemplateCatalog catalog, string id, string? asName = null, PixelRegion? region = null)
        {
            if (catalog.Match(frame, id, region) is not { } hit) return false;
            targets[asName ?? id] = hit.Center;
            return true;
        }
        DailyUiObservation Page(DailyPage page) => new(page, targets)
            { EvidenceKey = string.Join(",", targets.Keys), Diagnostic = string.Join("、", targets.Keys) };

        if (Find(daily, "home-level-title") && Find(daily, "home-level-rewards")) return Page(DailyPage.HomeLevelUp);
        if (Find(daily, "home-reward") && Find(daily, "home-reward-close")) return Page(DailyPage.HomeReward);

        targets.Clear();
        if (Find(templates, "seed-title"))
        {
            var closed = Find(templates, "close");
            Find(templates, "seed-add");
            return Page(closed ? DailyPage.SeedWarehouse : DailyPage.Unknown);
        }
        if (Find(templates, "farm-title"))
        {
            var closed = Find(templates, "close") || Find(daily, "dining-close", "close");
            Find(templates, "farm-seeds");
            return Page(closed ? DailyPage.FarmHut : DailyPage.Unknown);
        }

        // Hatchery and production share a close button and a left-side "空闲中" label.
        // Ask the hatchery recognizer first so an open hatchery is never labeled HomeProduction.
        var innerObserved = await inner.ObserveAsync(frame, token);
        if (innerObserved.Page is DailyPage.Hatchery or DailyPage.HatchConfirmation
            or DailyPage.HatchedPet or DailyPage.HatchCardDepleted)
            return innerObserved;

        targets.Clear();
        var close = Find(templates, "close") || Find(daily, "dining-close", "close");
        if (close)
        {
            Find(templates, "start");
            Find(templates, "max");
            Find(templates, "tab-all-selected");
            Find(templates, "tab-goods-selected");
            // close + idle/done is not enough: the hatchery queue also shows 空闲中 / 孵化完成.
            if (targets.ContainsKey("start") || targets.ContainsKey("max"))
            {
                for (var i = 0; i < HomeCraftCatalog.QueueSlots; i++)
                {
                    var slot = millQueue ? MillLayout.QueueSlot(i) : HomeCraftCatalog.QueueSlot(i);
                    if (templates.Match(frame, "done", slot) is { } done) targets[$"done-{i}"] = done.Center;
                    else if (templates.Match(frame, "idle", slot) is { } idle) targets[$"idle-{i}"] = idle.Center;
                }
                return Page(DailyPage.HomeProduction);
            }
        }

        // Keep a visible close button on unknown facility pages (for example a mine)
        // so a mistaken open can be closed without waiting out the confirmation timeout.
        if (close && innerObserved.Page == DailyPage.Unknown && !innerObserved.Has("close"))
        {
            var merged = new Dictionary<string, ClientPoint>(innerObserved.Targets) { ["close"] = targets["close"] };
            return innerObserved with
            {
                Targets = merged,
                EvidenceKey = string.IsNullOrEmpty(innerObserved.EvidenceKey) ? "close" : innerObserved.EvidenceKey + ",close",
                Diagnostic = string.IsNullOrEmpty(innerObserved.Diagnostic) ? "close" : innerObserved.Diagnostic + "、close"
            };
        }

        return innerObserved;
    }
}
