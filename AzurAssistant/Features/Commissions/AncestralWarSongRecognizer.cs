using System.Text.RegularExpressions;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Ui;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.Commissions;

/// <summary>Event-only evidence. Ordinary commissions keep their own reward and result requirements.</summary>
internal sealed class AncestralWarSongRecognizer(ICommissionRecognizer common, TemplateCatalog templates,
    PpOcrReader ocr, CommissionLayout layout) : ICommissionRecognizer, ISoloDungeonReader
{
    public DungeonVision Vision { get; } = new(templates, ocr, layout);

    // The pitch bounds drag alignment and rejects inconsistent numerals. It never supplies a missing target.
    internal const int CardPitch = 162;

    private void ReadCards(FrameSnapshot frame, Dictionary<string, ClientPoint> targets, List<string> evidence)
    {
        int? origin = null;
        var chapters = CommissionOptions.AncestralChapters;
        for (var i = 0; i < chapters.Count; ++i)
        {
            var id = $"ancestral-chapter-{i + 1}";
            if (templates.Match(frame, id) is not { } card) continue;
            var bounds = templates.GetMatchBounds(id, card);
            if (frame.DeferIfObscured(bounds.X, bounds.Y, bounds.Width, bounds.Height))
            {
                targets.Clear();
                return;
            }
            var offset = card.Center.X - CardPitch * i;
            origin ??= offset;
            if (Math.Abs(offset - origin.Value) > 8)
            {
                evidence.Add("章节编号与卡片间距冲突");
                targets.Clear();
                return;
            }
            targets.Add(chapters[i], card.Center);
        }
        if (targets.Count < 2) targets.Clear();
        evidence.Add("章节卡片=" + string.Join("/", targets.Select(t => $"{t.Key}@{t.Value.X}")));
    }

    public async Task<CommissionObservation> ObserveAsync(FrameSnapshot frame, CommissionRead read, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        templates.ValidateFrame(frame);
        var targets = new Dictionary<string, ClientPoint>();
        var evidence = new List<string>();
        CommissionObservation Page(CommissionPage page) => new(page, targets) { Diagnostic = string.Join(", ", evidence) };
        TemplateMatch? Match(string key) => templates.Match(frame, key);
        TemplateMatch? Event(string key) => Match("ancestral-" + key);
        PixelRegion Area(string key) => layout.Regions["ancestral-" + key];
        async Task<IReadOnlyList<TextRegion>> Text(string key, int scale)
        {
            var area = Area(key);
            if (frame.DeferIfObscured(area.X, area.Y, area.Width, area.Height)) return [];
            var words = await ocr.ReadAsync(frame, token, area, scale);
            if (key != "event-list") evidence.Add(key + "=" + string.Join("/", words.Select(w => w.Text)));
            return words;
        }
        async Task<string> Chapter(string key)
        {
            var words = await Text(key, 2);
            return words is [var word] && word.Confidence >= .80 && CommissionOptions.AncestralChapters.Contains(word.Text.Trim()) ? word.Text.Trim() : "";
        }
        async Task<int?> Number(string key, bool stamina)
        {
            var words = await Text(key, 3);
            return words is [var word] ? ParseNumber(word, stamina) : null;
        }

        if (Event("menu-title") is not null)
        {
            var selected = Event("row-selected");
            var row = Event("row-unselected");
            var banner = Event("banner");
            var view = Event("view") ?? Event("view-variant-1");
            if (selected is not null && banner is not null && row is null)
            {
                if (view is not null) targets["view"] = view.Center;
                return Page(CommissionPage.AncestralList) with { Name = "祖灵战歌" };
            }
            if (selected is not null || banner is not null) return Page(CommissionPage.Unknown);
            if (row is not null)
            {
                targets["event"] = row.Center;
                return Page(CommissionPage.AncestralList);
            }
            // Only recognizable, overlapping lists can establish a scroll boundary.
            var rows = (await Text("event-list", 2)).Where(w => w.Confidence >= .80)
                .OrderBy(w => w.Y).ToArray();
            foreach (var word in rows)
            {
                var name = CommissionRecognizer.Normalize(word.Text);
                if (name.Length < 2) continue;
                if (name.Contains("祖灵战歌")) return Page(CommissionPage.Unknown);
                targets["row:" + name] = new((int)(word.X + word.Width / 2), (int)(word.Y + word.Height / 2));
            }
            return Page(targets.Count >= 2 ? CommissionPage.AncestralList : CommissionPage.Unknown);
        }

        if (Event("stage-title") is not null)
        {
            var chapter = await Chapter("stage-chapter");
            if (read == CommissionRead.Navigation)
            {
                if (chapter.Length > 0) ReadCards(frame, targets, evidence);
                return Page(CommissionPage.AncestralStage) with { Name = chapter };
            }
            var stamina = await Number("stage-power", true);
            var free = Event("stage-free") is not null;
            var paid = Event("stage-consumption") is not null;
            var cost = free || paid ? await Number("stage-cost-digits", false) : null;
            var rule = Billing(free, paid, cost);
            if (chapter.Length > 0 && (rule == RewardResource.Free || rule == RewardResource.Stamina && cost > 0 && stamina >= cost)
                && Event("stage-challenge") is { } challenge) targets["challenge"] = challenge.Center;
            evidence.Add($"free={free},paid={paid}");
            return Page(CommissionPage.AncestralStage) with { Name = chapter, Stamina = stamina, Resource = rule, Cost = cost };
        }

        if (Match("reward-title") is not null)
        {
            var claim = Match("reward-claim") ?? Event("chest-claim-hover");
            var skip = Match("reward-skip");
            var free = Event("chest-free") is not null;
            var paid = Event("chest-consumption") is not null;
            var open = Event("multiplier-open");
            var closed = Event("multiplier-closed");
            var selector = await Text("chest-multiplier", 3);
            var multiplier = selector is [var word] ? ParseMultiplier(word) : null;
            var stamina = await Number("chest-power", true);
            var value = free || paid ? await Number("chest-cost-digits", false) : null;
            var rule = Billing(free, paid, value);
            if (free && (open is not null || closed is not null || selector.Count != 0)) rule = RewardResource.Unknown;
            int? cost = null;
            if (paid && !free)
            {
                var costReading = await RewardCostReader.ReadAsync(ocr, frame, layout.Regions["reward-cost"],
                    layout.Regions["reward-cost-number"], token);
                evidence.Add(costReading.Diagnostic);
                if (!costReading.Conflict && (costReading.Value is null || costReading.Value == value)) cost = value;
            }
            evidence.Add($"free={free},paid={paid},open={open is not null},closed={closed is not null}");
            // Only the right button is a target. An open or ambiguous selector never exposes a claim.
            if (skip is not null && claim is not null && claim.Center.X > skip.Center.X)
            {
                if (rule == RewardResource.Free) targets["claim"] = claim.Center;
                if (rule == RewardResource.Stamina && multiplier is not null && cost > 0 && stamina is not null)
                {
                    if (closed is not null && open is null)
                    {
                        targets["multiplier"] = closed.Center;
                        if (stamina >= cost) targets["claim"] = claim.Center;
                    }
                    if (open is not null && closed is null)
                    {
                        var options = (await Text("chest-menu", 2)).OrderBy(w => w.Y).ToArray();
                        if (options.Length == 3 && options.Select(ParseMultiplier).SequenceEqual(new int?[] { 1, 2, 3 })
                            && options.Zip(options.Skip(1)).All(p => p.First.Y + p.First.Height < p.Second.Y))
                        {
                            for (var i = 0; i < options.Length; i++)
                            {
                                var option = options[i];
                                targets[$"multiplier-{i + 1}"] = new((int)(option.X + option.Width / 2), (int)(option.Y + option.Height / 2));
                            }
                        }
                    }
                }
            }
            return Page(open is not null ? CommissionPage.Multiplier : CommissionPage.Reward) with
                { Resource = rule, Multiplier = multiplier, Stamina = stamina, Cost = cost };
        }

        if (Match("result-title") is not null)
        {
            if (Match("result-return") is not { } back) return Page(CommissionPage.Unknown);
            targets["return"] = back.Center;
            return Page(CommissionPage.Result);
        }

        if (Match("prepare-start") is { } start && (Match("team-list") ?? Match("team-list-hover")) is not null)
        {
            if (Match("team-title") is not null) return Page(CommissionPage.Teams);
            var chapter = await Chapter("team-chapter");
            if (chapter.Length > 0) targets["start"] = start.Center;
            return Page(CommissionPage.Prepare) with { Name = chapter };
        }

        var shared = await common.ObserveAsync(frame, read, token);
        if (read == CommissionRead.SoloBattle && shared.Page is CommissionPage.Investigation or CommissionPage.DungeonCombat)
            return shared;
        if (shared.Page == CommissionPage.World) return Page(CommissionPage.World);
        if (shared.Page == CommissionPage.Menu)
        {
            if (Event("activity-entry") is { } activity) targets["activity"] = activity.Center;
            return Page(CommissionPage.Menu);
        }
        if (shared.Page == CommissionPage.Battle && Match("dungeon-exit-icon") is not null)
        {
            if (shared.AutoRunning) return Page(CommissionPage.Battle) with { AutoRunning = true };
            if (Event("battle-reward-objective") is not null) return Page(CommissionPage.Unknown);
            if (shared.AutoShortcutConfirmed) return Page(CommissionPage.Battle);
            // A goal can establish the battle page without proving that F1 is available.
            // Re-read the entire keycap with a margin when the tight OCR box is clipped.
            var key = layout.Regions["auto-key"];
            var wider = new PixelRegion(key.X - 4, key.Y - 4, key.Width + 8, key.Height + 8);
            if (Match("auto-icon") is not null && !frame.DeferIfObscured(wider.X, wider.Y, wider.Width, wider.Height)
                && CommissionRecognizer.IsAutoBattleShortcut(await ocr.ReadAsync(frame, token, wider, 3), wider))
                return Page(CommissionPage.Battle);
            return Page(CommissionPage.Investigation);
        }
        return Page(shared.Page == CommissionPage.Investigation ? CommissionPage.Investigation : CommissionPage.Unknown);
    }

    internal static RewardResource Billing(bool free, bool paid, int? amount = null) => (free, paid) switch
    {
        (true, false) when amount is null => RewardResource.Free,
        (false, true) => RewardResource.Stamina,
        _ => RewardResource.Unknown
    };

    internal static int? ParseNumber(TextRegion word, bool stamina)
    {
        if (!(word.Confidence is >= .80 and <= 1)) return null;
        if (word.CharacterConfidences is { } scores && (scores.Count != word.Text.Length ||
            scores.Where((_, i) => char.IsAsciiDigit(word.Text[i])).Any(s => s is not (>= .80f and <= 1f)))) return null;
        var text = word.Text.Normalize(System.Text.NormalizationForm.FormKC);
        var match = Regex.Match(text, stamina ? @"^\s*([0-9]{1,5})\s*/\s*[1-9][0-9]{0,4}\s*$" : @"^\s*([1-9][0-9]{0,3})\s*$");
        return match.Success ? int.Parse(match.Groups[1].Value) : null;
    }

    private static int? ParseMultiplier(TextRegion word)
    {
        var match = Regex.Match(word.Text, @"^\s*消耗\s*([123])\s*倍领取\s*$");
        return word.Confidence is >= .80 and <= 1 && match.Success ? int.Parse(match.Groups[1].Value) : null;
    }
}
