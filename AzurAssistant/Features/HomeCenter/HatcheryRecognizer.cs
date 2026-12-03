using AzurAssistant.Contracts;
using AzurAssistant.Game.Ui;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.HomeCenter;

internal sealed class HatcheryRecognizer(IDailyUiRecognizer daily, TemplateCatalog templates, PpOcrReader ocr) : IDailyUiRecognizer
{
    private static readonly string[] SlotStates = ["slot-ready", "slot-idle", "slot-occupied"];
    internal const string WarehouseFullToastKey = "warehouse-full-toast";
    // Top-center band on the 1920×1080 hatchery page, above the egg cards and clear of
    // the left title 「孵化桩」. The toast is only on screen for about one second.
    internal static PixelRegion WarehouseFullToastRegion { get; } = new(520, 8, 880, 180);
    // Set only around the short watch after clicking 「完成孵化」. Opening a pile,
    // confirming the page, or returning to the home center must not OCR this band.
    internal static bool WatchWarehouseFullToast { get; private set; }
    // Remember a HatchedPet hit during that same watch, even if a later frame is Unknown.
    internal static (FrameSnapshot Frame, DailyUiObservation Ui)? HatchedPetSeenDuringWatch { get; private set; }

    internal static void BeginFinishWatch()
    {
        HatchedPetSeenDuringWatch = null;
        WatchWarehouseFullToast = true;
    }

    internal static void EndFinishWatch()
    {
        WatchWarehouseFullToast = false;
        HatchedPetSeenDuringWatch = null;
    }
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
        if (Find("pet-close") && Find("pet-actions"))
        {
            var hatched = Page(DailyPage.HatchedPet);
            if (WatchWarehouseFullToast) HatchedPetSeenDuringWatch = (frame, hatched);
            return hatched;
        }
        targets.Clear();
        if (Find("title"))
        {
            if (!Find("close") || !Find("panel-level")) return Page(DailyPage.Unknown);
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
            if (WatchWarehouseFullToast)
                await TryReadWarehouseFullToastAsync(frame, targets, token);
            return Page(DailyPage.Hatchery);
        }
        var observed = await daily.ObserveAsync(frame, token);
        if (observed.Page != DailyPage.Buildings || !observed.Has("buildings-production")) return observed;
        foreach (var pair in observed.Targets) targets.Add(pair.Key, pair.Value);
        await buildings.ReadAsync(frame, targets, token);
        return Page(DailyPage.Buildings);
    }

    private async Task TryReadWarehouseFullToastAsync(FrameSnapshot frame, Dictionary<string, ClientPoint> targets,
        CancellationToken token)
    {
        foreach (var preprocessing in new[] { OcrPreprocessing.Original, OcrPreprocessing.WhiteText })
        {
            var blocks = await ocr.ReadAsync(frame, token, WarehouseFullToastRegion, 2, preprocessing);
            var text = string.Concat(blocks.Select(block => block.Text));
            if (!LooksLikeWarehouseFullToast(text)) continue;
            targets[WarehouseFullToastKey] = new ClientPoint(960, 80);
            return;
        }
    }

    internal static bool LooksLikeWarehouseFullToast(string text)
    {
        var compact = string.Concat(text.Where(c => !char.IsWhiteSpace(c) && c is not '·' and not '・' and not '！' and not '!'));
        if (compact.Length == 0) return false;
        if (compact.Contains("奇波小屋已满", StringComparison.Ordinal)
            || compact.Contains("小屋已满或已上锁", StringComparison.Ordinal)
            || compact.Contains("已满或已上锁", StringComparison.Ordinal))
            return true;
        return compact.Contains("无法领取", StringComparison.Ordinal)
            && (compact.Contains("已满", StringComparison.Ordinal)
                || compact.Contains("已上锁", StringComparison.Ordinal)
                || compact.Contains("小屋", StringComparison.Ordinal));
    }

    private void ReadEggs(FrameSnapshot frame, Dictionary<string,ClientPoint> targets)
    {
        var selected = new List<(int Index, ClientPoint Point, bool Candidate)>();
        for (var index = 0; index < 25; index++)
        {
            var x = 585 + index % 5 * 127;
            var y = 250 + index / 5 * 149;
            var cell = new PixelRegion(x - 61, y - 67, 121, 128);
            if (templates.Match(frame, "egg-nest", cell) is null)
            {
                if (EmptyCell(frame, x, y)) { targets["egg-list-end"] = new(x, y); break; }
                // An unreadable earlier card cannot be skipped in favour of spending on a later one.
                targets["egg-list-unreadable"] = new(x, y);
                break;
            }
            var ready = templates.Match(frame, "egg-ready", cell) is not null;
            var running = templates.Match(frame, "egg-running", cell) is not null;
            var queued = templates.Match(frame, "egg-queued", cell) is not null;
            var point = new ClientPoint(x, y);
            if (ready) targets[$"ready-egg-{index}"] = point;
            else if (running) targets[$"running-egg-{index}"] = point;
            else if (queued) targets[$"queued-egg-{index}"] = point;
            var candidate = !ready && !running && !queued;
            if (candidate) targets[$"egg-{index}"] = point;
            if (SelectedRim(frame, x, y)) selected.Add((index, point, candidate));
        }
        if (selected.Count != 1) return;
        var current = selected[0];
        targets[$"selected-egg-{current.Index}"] = current.Point;
        if (current.Candidate && !targets.ContainsKey("cancel-egg")
            && !targets.ContainsKey("finish") && targets.TryGetValue("start", out var start))
            targets[$"start-egg-{current.Index}"] = start;
    }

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
