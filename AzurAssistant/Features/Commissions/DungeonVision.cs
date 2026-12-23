using System.IO;
using System.Text.RegularExpressions;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Interaction;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.Commissions;

internal enum DungeonGoal { Unknown, Investigate, Fight, Chest }
internal enum NativeBattle { Uncertain, Absent, Idle, Running }
internal readonly record struct DungeonHud(DungeonGoal Goal, NativeBattle Native, bool Countdown = false);
internal readonly record struct DungeonGuide(TemplateMatch? Marker, bool Prompt = false, bool Open = false, int? Meters = null);

internal interface ISoloDungeonReader
{
    DungeonVision Vision { get; }
}

/// <summary>Reads the challenge HUD independently of the current target and the F1 key label.</summary>
internal sealed class DungeonVision(TemplateCatalog templates, PpOcrReader ocr, CommissionLayout layout)
{
    private static readonly Lazy<InteractionAssets> Interaction = new(() =>
        InteractionAssets.Load(Path.Combine(AppContext.BaseDirectory, "assets", "realtime")));

    private static bool Obscured(FrameSnapshot frame, PixelRegion r) => frame.DeferIfObscured(r.X, r.Y, r.Width, r.Height);

    internal DungeonHud Read(FrameSnapshot frame) => Read(frame, out _);

    internal async Task<DungeonHud> ReadAsync(FrameSnapshot frame, CancellationToken token)
    {
        var hud = Read(frame, out var label);
        if (label is not { } row) return hud;
        if (hud.Native == NativeBattle.Absent)
        {
            // A party's objective and enemy bars can look identical to a solo challenge.
            var scores = new PixelRegion(44, 313, 274, 52);
            if (Obscured(frame, scores)) return default;
            var headers = await ocr.ReadAsync(frame, token, scores, 2);
            if (headers.Any(w => w.Confidence >= .80 && w.Text.Contains("伤害"))) return default;
        }
        if (hud.Goal != DungeonGoal.Unknown) return hud;
        // Older challenge panels use a smaller font. Only the row directly below a recognized title is eligible.
        var words = await ocr.ReadAsync(frame, token, row, 3);
        if (words.Count == 0 || words.Any(w => w.Confidence < .85)) return hud;
        var line = CommissionRecognizer.Normalize(string.Concat(words.OrderBy(w => w.X).Select(w => w.Text)));
        var goal = line switch
        {
            "前往调查" or "前往调查01" when !hud.Countdown => DungeonGoal.Investigate,
            "打开宝箱领取任务奖励" when !hud.Countdown => DungeonGoal.Chest,
            _ when Regex.IsMatch(line, @"^击败敌人波次[0-9]{0,4}$") => DungeonGoal.Fight,
            _ => DungeonGoal.Unknown
        };
        return hud with { Goal = goal };
    }

    private DungeonHud Read(FrameSnapshot frame, out PixelRegion? label)
    {
        label = null;
        bool Has(string id) => templates.Match(frame, id) is not null;
        if (Obscured(frame, templates.SearchRegion("dungeon-exit-icon")) || !Has("dungeon-exit-icon")
            || Has("reward-title") || Has("reward-claim") || Has("result-title") || Has("crisis-result-return")
            || Has("bond-level-title") || Has("mvp") || Has("leave-message") || Has("prepare-start")
            || Interaction.Value.Find(frame, "dialogue-prompt-question") is not null
            || Interaction.Value.Find(frame, "dialogue-skip") is not null) return default;

        if (Obscured(frame, templates.SearchRegion("auto-icon")) || Obscured(frame, layout.Regions["auto-key"])
            || Obscured(frame, templates.SearchRegion("auto-gear")) || Obscured(frame, templates.SearchRegion("auto-running")))
            return default;
        if (templates.Match(frame, "auto-gear", out var gear) is not null ||
            templates.Match(frame, "auto-running", out var text) is not null)
            return new(DungeonGoal.Unknown, NativeBattle.Running);
        var idle = templates.Match(frame, "auto-icon", out var icon);
        // A faded control, a blank capture region or a partially obscured shortcut cannot establish absence.
        var native = idle is not null ? NativeBattle.Idle :
            icon is > 0 and < .55 && gear < .56 && text < .60 ? NativeBattle.Absent : NativeBattle.Uncertain;
        var title = templates.Match(frame, "dungeon-objective-title") ?? templates.Match(frame, "dungeon-goal")
            ?? templates.Match(frame, "dungeon-goal-crisis") ?? templates.Match(frame, "dungeon-goal-story")
            ?? templates.Match(frame, "dungeon-goal", templates.SearchRegion("dungeon-goal-story"));
        var countdown = Has("dungeon-countdown");
        if (title is null) return new(DungeonGoal.Unknown, native, countdown);
        var row = new PixelRegion(Math.Max(0, title.Center.X - 66), title.Center.Y + 8, 316, 52);
        if (Obscured(frame, row) || frame.DeferIfObscured(row.X, row.Y - 40, 150, 40)) return default;
        label = row;
        var wave = templates.Match(frame, "dungeon-wave-objective", row) is not null;
        var chest = templates.Match(frame, "dungeon-chest-objective", row) is not null;
        var investigate = templates.Match(frame, "investigate-objective", row) is not null;
        // A visible enemy with a countdown is stronger than lingering investigation text.
        var engaged = !chest && (countdown || investigate) && EnemyHealthBars.Visible(frame);
        var goal = (wave, chest, investigate) switch
        {
            (true, false, false) => DungeonGoal.Fight,
            _ when engaged => DungeonGoal.Fight,
            (false, true, false) when !countdown => DungeonGoal.Chest,
            (false, false, true) when !countdown => DungeonGoal.Investigate,
            _ => DungeonGoal.Unknown
        };
        return new(goal, native, countdown);
    }

    internal bool CanFight(FrameSnapshot frame) => Read(frame) is
        { Goal: DungeonGoal.Fight, Native: NativeBattle.Absent or NativeBattle.Idle };

    internal async Task<bool> KeyAbsentAsync(FrameSnapshot frame, CancellationToken token)
    {
        var area = layout.Regions["auto-key"];
        if (Obscured(frame, area)) return false;
        var words = await ocr.ReadAsync(frame, token, area, 3);
        return words.All(word => !word.Text.Contains('F', StringComparison.OrdinalIgnoreCase));
    }

    internal async Task<DungeonGuide> GuideAsync(FrameSnapshot frame, DungeonGoal goal, bool distance, CancellationToken token)
    {
        if (goal is not (DungeonGoal.Investigate or DungeonGoal.Chest)) return default;
        if (goal == DungeonGoal.Chest)
        {
            if (frame.DeferIfObscured(1075, 509, 283, 371)) return new(null, Prompt: true);
            var key = Interaction.Value.FindInteractKey(frame);
            var label = templates.Match(frame, "dungeon-chest-interaction");
            if (key is not null || label is not null)
            {
                return new(null, Prompt: true, Open: SameRow(key, label));
            }
        }
        TemplateMatch? Find(string id) => templates.Match(frame, id) is { } match
            && !Obscured(frame, templates.GetMatchBounds(id, match)) ? match : null;
        var marker = goal == DungeonGoal.Chest ? Find("dungeon-chest-marker") :
            Find("dungeon-investigation-marker-variant-1") ?? Find("dungeon-investigation-marker-variant-2");
        if (!distance || marker is null) return new(marker);
        var area = new PixelRegion(marker.Center.X - 38, marker.Center.Y + 15, 76, 33);
        if (Obscured(frame, area)) return new(marker);
        var words = await ocr.ReadAsync(frame, token, area, 3);
        var text = string.Concat(words.Where(w => w.Confidence >= .75).OrderBy(w => w.X).Select(w => w.Text));
        var number = Regex.Match(text.Trim(), @"^([0-9]{1,3})\s*[mM米]$");
        return new(marker, Meters: number.Success ? int.Parse(number.Groups[1].Value) : null);
    }

    internal static bool SameRow(TemplateMatch? key, TemplateMatch? label) =>
        key is not null && label is not null && Math.Abs(key.Center.Y - label.Center.Y) <= 9
            && label.Center.X - key.Center.X is >= 115 and <= 185;

    internal async Task<bool> FailureAsync(FrameSnapshot frame, CancellationToken token)
    {
        var area = new PixelRegion(590, 145, 740, 300);
        if (Obscured(frame, area)) return false;
        var words = await ocr.ReadAsync(frame, token, area);
        return IsFailure(words);
    }

    internal static bool IsFailure(IEnumerable<TextRegion> words) => words.Any(w => w.Confidence >= .90
        && CommissionRecognizer.Normalize(w.Text) is "挑战失败" or "挑战超时" or "讨伐失败");
}
