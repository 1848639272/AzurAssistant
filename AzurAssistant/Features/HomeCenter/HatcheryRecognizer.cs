using AzurAssistant.Contracts;
using AzurAssistant.Game.Ui;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.HomeCenter;

internal sealed class HatcheryRecognizer(IDailyUiRecognizer daily, TemplateCatalog templates, PpOcrReader ocr,
    CloudGame.CloudTolerances? cloud = null, BuildingNumberReader? buildingReader = null) : IDailyUiRecognizer
{
    private static readonly string[] SlotStates = ["slot-ready", "slot-idle", "slot-occupied"];
    private readonly BuildingNumberReader buildings = buildingReader ?? new(templates, ocr);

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
            Find("close");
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
        buildings.ReadLayout(frame, targets);
        return Page(DailyPage.Buildings);
    }

    private void ReadEggs(FrameSnapshot frame, Dictionary<string,ClientPoint> targets)
    {
        var candidates = new List<(int Index, ClientPoint Point, bool Selected)>();
        for (var index = 0; index < 25; index++)
        {
            var x = 585 + index % 5 * 127;
            var y = 250 + index / 5 * 149;
            var cell = new PixelRegion(x - 61, y - 67, 121, 128);
            if (templates.Match(frame, "egg-nest", cell) is not { } nest)
            {
                if (EmptyCell(frame, x, y)) { targets["egg-list-end"] = new(x, y); break; }
                // An unreadable earlier card cannot be skipped in favour of spending on a later one.
                break;
            }
            if (Badge(frame, "egg-ready", cell))
            { targets[$"ready-egg-{index}"] = new(x, y); continue; }
            if (Badge(frame, "egg-running", cell) || Badge(frame, "egg-queued", cell)) continue;
            // 点击点用模板命中中心（比网格中心稳），网格中心只在模板没给出中心时兜底。
            var point = nest.Center;
            candidates.Add((index, point, SelectedRim(frame, x, y)));
            // A running/queued badge is only painted by the owning pile; expose every candidate so a busy first card can be skipped.
            targets[$"egg-{index}"] = point;
        }
        if (candidates.Count == 0) return;
        // 翻页后巢位整体纵向偏移。仅在多行巢位对齐、原网格没有唯一选中项时校正光圈位置。
        if (candidates.Count >= 15 && candidates.Count(c => c.Selected) != 1
            && candidates.All(c => Math.Abs(c.Point.X - (579 + c.Index % 5 * 127)) <= 5))
        {
            var offsets = candidates.Select(c => c.Point.Y - (289 + c.Index / 5 * 149)).Order().ToArray();
            var shift = offsets[offsets.Length / 2];
            if (Math.Abs(shift) is > 4 and <= 91 && offsets.All(y => Math.Abs(y - shift) <= 4))
            {
                for (var i = 0; i < candidates.Count; i++)
                {
                    var (index, point, _) = candidates[i];
                    candidates[i] = (index, point, SelectedRim(frame,
                        585 + index % 5 * 127, 250 + index / 5 * 149 + shift));
                }
            }
        }
        if (targets.ContainsKey("cancel-egg"))
        {
            // "取消孵化" marks the selected egg as already incubating, possibly in another pile.
            var busy = candidates.Where(c => c.Selected).ToArray();
            if (busy.Length == 1) targets[$"busy-egg-{busy[0].Index}"] = busy[0].Point;
            return;
        }
        if (targets.ContainsKey("finish")) return;
        var selected = candidates.Where(c => c.Selected).ToArray();
        if (selected.Length != 1 || !targets.TryGetValue("start", out var start)) return;
        targets[$"start-egg-{selected[0].Index}"] = start;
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

    // Bright golden-white outer glow rings the selected egg outside the unselected shell silhouette.
    private static bool SelectedRim(FrameSnapshot frame, int x, int y)
    {
        var pixels = frame.Pixels.Span;
        var sides = new int[2];
        for (var dy = -31; dy <= 12; dy++)
        {
            var ry = dy < 0 ? 41d : 33d;
            var radius = Math.Sqrt(1 - Math.Pow(dy / ry, 2));
            for (var side = 0; side < 2; side++)
            {
                var edge = radius * (side == 0 ? -29d : 30d);
                for (var dx = (int)Math.Ceiling(edge - 2); dx < edge + 2; dx++)
                {
                    var p = (y + dy) * frame.Stride + (x + dx) * 4;
                    var b = pixels[p];
                    var g = pixels[p + 1];
                    var r = pixels[p + 2];
                    if (r >= 235 && g >= 225 && b >= 180 && r >= b - 5)
                    {
                        sides[side]++;
                        break;
                    }
                }
            }
        }
        return sides[0] >= 18 && sides[1] >= 18;
    }
}
