using AzurAssistant.Contracts;
using AzurAssistant.Game.Ui;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.HomeCenter;

internal sealed class HatcheryRecognizer(IDailyUiRecognizer daily, TemplateCatalog templates, PpOcrReader ocr,
    CloudGame.CloudTolerances? cloud = null) : IDailyUiRecognizer
{
    private static readonly string[] SlotStates = ["slot-ready", "slot-idle", "slot-occupied"];
    private readonly BuildingNumberReader buildings = new(templates, ocr);

    public async Task<DailyUiObservation> ObserveAsync(FrameSnapshot frame, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var targets = new Dictionary<string, ClientPoint>();
        bool Find(string id)
        {
            if (templates.Match(frame, id) is not { } hit) return false;
            targets[id] = hit.Center;
            return true;
        }
        DailyUiObservation Page(DailyPage page) => new(page, targets)
            { EvidenceKey = string.Join(",", targets.Keys), Diagnostic = string.Join("、", targets.Keys) };

        if (Find("confirm-card-depleted"))
            return Page(Find("confirm-card-cancel") ? DailyPage.HatchCardDepleted : DailyPage.Unknown);
        var cost = Find("confirm-cost");
        var question = Find("confirm-question");
        if (cost || question)
            return Page(cost && question && Find("confirm") ? DailyPage.HatchConfirmation : DailyPage.Unknown);
        if (Find("pet-close") && Find("pet-actions")) return Page(DailyPage.HatchedPet);
        targets.Clear();
        if (Find("title"))
        {
            if (!Find("close")) return Page(DailyPage.Unknown);
            // A pile without a stationed Kibo shows 「+ 派驻」 instead of 「孵化效率」; the slot column identifies the page then.
            if (!Find("panel-level") && !(cloud?.HatcheryWithoutStationedPet == true && SlotColumnVisible(frame)))
                return Page(DailyPage.Unknown);
            Find("finish");
            Find("start");
            Find("cancel-egg");
            for (var row = 0; row < 4; row++)
            {
                var box = new PixelRegion(286, 550 + row * 99, 143, 92);
                foreach (var state in SlotStates)
                    if (templates.Match(frame, state, box) is { } found) targets[$"{state}-{row}"] = found.Center;
            }
            ReadEggs(frame, targets);
            return Page(DailyPage.Hatchery);
        }
        var observed = await daily.ObserveAsync(frame, token);
        if (observed.Page != DailyPage.Buildings || !observed.Has("buildings-production")) return observed;
        foreach (var pair in observed.Targets) targets.Add(pair.Key, pair.Value);
        await buildings.ReadAsync(frame, targets, token);
        return Page(DailyPage.Buildings);
    }

    private bool SlotColumnVisible(FrameSnapshot frame) => Enumerable.Range(0, 4).All(row =>
        SlotStates.Any(state => templates.Match(frame, state, new PixelRegion(286, 550 + row * 99, 143, 92)) is not null));

    private void ReadEggs(FrameSnapshot frame, Dictionary<string,ClientPoint> targets)
    {
        var candidates = new List<(int Index, ClientPoint Point, bool Selected)>();
        for (var index = 0; index < 25; index++)
        {
            var x = 585 + index % 5 * 127;
            var y = 250 + index / 5 * 149;
            var cell = new PixelRegion(x - 61, y - 67, 121, 128);
            if (templates.Match(frame, "egg-nest", cell) is null)
            {
                if (EmptyCell(frame, x, y)) { targets["egg-list-end"] = new(x, y); break; }
                // An unreadable earlier card cannot be skipped in favour of spending on a later one.
                break;
            }
            if (Badge(frame, "egg-ready", cell))
            { targets[$"ready-egg-{index}"] = new(x, y); continue; }
            if (Badge(frame, "egg-running", cell) || Badge(frame, "egg-queued", cell)) continue;
            var point = new ClientPoint(x,y);
            candidates.Add((index, point, SelectedRim(frame, x, y)));
        }
        if (candidates.Count == 0) return;
        var first = candidates[0];
        targets[$"egg-{first.Index}"] = first.Point;
        if (first.Selected && candidates.Count(c => c.Selected) == 1 && !targets.ContainsKey("cancel-egg")
            && !targets.ContainsKey("finish") && targets.TryGetValue("start", out var start))
            targets[$"start-egg-{first.Index}"] = start;
    }

    /// <summary>Streamed badges score just below the template threshold, far above eggs without one.</summary>
    private bool Badge(FrameSnapshot frame, string id, PixelRegion cell) =>
        templates.Match(frame, id, out var score, cell) is not null
        || cloud?.HatcheryBadgeThreshold is { } threshold && score >= threshold;

    private static bool EmptyCell(FrameSnapshot frame, int x, int y)
    {
        var pixels = frame.Pixels.Span;
        var min = 255;
        var max = 0;
        for (var dy = -31; dy <= 24; dy += 5)
        for (var dx = -27; dx <= 28; dx += 5)
        {
            var offset = (y + dy) * frame.Stride + (x + dx) * 4;
            var light = pixels[offset + 1];
            if (light < 165 || light > 244 || pixels[offset + 2] < light - 6 || light < pixels[offset] - 6) return false;
            min = Math.Min(min, light); max = Math.Max(max, light);
        }
        return max - min <= 18;
    }

    // Two thin golden arcs outline the currently selected egg, independently of the colour of its shell.
    private static bool SelectedRim(FrameSnapshot frame, int x, int y)
    {
        var pixels = frame.Pixels.Span;
        var sides = new int[2];
        for (var dy = -31; dy <= 7; dy++)
        {
            var radius = Math.Sqrt(1 - Math.Pow(dy / 39d, 2));
            for (var side = 0; side < 2; side++)
            {
                var edge = radius * (side == 0 ? -28 : 29);
                for (var dx = (int)Math.Ceiling(edge - 3); dx < edge + 3; dx++)
                {
                    var p = (y + dy) * frame.Stride + (x + dx) * 4;
                    if (pixels[p+2] > 238 && pixels[p+1] > 216 && pixels[p] > 171 && pixels[p+2] - pixels[p] > 7)
                        sides[side]++;
                }
            }
        }
        return sides[0] >= 88 && sides[1] >= 28;
    }
}
