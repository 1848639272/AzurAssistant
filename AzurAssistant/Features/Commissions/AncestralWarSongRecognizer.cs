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
        bool Visible(string key, TemplateMatch match)
        {
            var area = templates.GetMatchBounds(key, match);
            return !frame.DeferIfObscured(area.X, area.Y, area.Width, area.Height);
        }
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
            var power = Area("chest-power");
            var powerWords = await Text("chest-power", 3);
            var stamina = ChestPower(powerWords, power);
            if (powerWords.Count > 1 && stamina is null) evidence.Add("体力行存在多候选或缺字");
            var selectorKnown = multiplier is not null && (open is null) != (closed is null);
            var digits = Area("chest-cost-digits");
            var amounts = free || paid || selectorKnown ? await Text("chest-cost-digits", 3) : [];
            var value = amounts is [var amount] ? ParseNumber(amount, false) : null;

            // Only this chest has a stable full-line layout. A line read still needs independent evidence.
            int? linePrice = null;
            if (!free && selectorKnown && (!paid || value is null))
            {
                var line = new PixelRegion(digits.X - 245, digits.Y - 19, 305, 70);
                if (!frame.DeferIfObscured(line.X, line.Y, line.Width, line.Height))
                {
                    var words = await ocr.ReadAsync(frame, token, line, 3);
                    var verified = ChestLine(words, line, digits);
                    evidence.Add("开箱整行=" + verified.Reason);
                    linePrice = verified.Value;
                }
            }
            int? cost = null;
            if (!free && (paid || linePrice is not null))
            {
                var costReading = await RewardCostReader.ReadAsync(ocr, frame, layout.Regions["reward-cost"],
                    layout.Regions["reward-cost-number"], token);
                evidence.Add(costReading.Diagnostic);
                if (linePrice is int price)
                {
                    var checkedLine = VerifyChestAmount(amounts, digits, price, costReading);
                    evidence.Add("开箱复核=" + checkedLine.Reason);
                    cost = value = checkedLine.Value;
                    paid |= cost is not null;
                }
                else if (!costReading.Conflict && (costReading.Value is null || costReading.Value == value)) cost = value;
                else evidence.Add("金额冲突");
            }
            var rule = Billing(free, paid, value);
            if (free && (open is not null || closed is not null || selector.Count != 0 ||
                amounts.Any(w => w.Text.Any(char.IsDigit)))) rule = RewardResource.Unknown;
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
        if (shared.Page == CommissionPage.Battle && Match("dungeon-exit-icon") is { } exit)
        {
            if (shared.AutoRunning) return Page(CommissionPage.Battle) with { AutoRunning = true };
            if (Event("battle-reward-objective") is not null) return Page(CommissionPage.Unknown);
            if (shared.AutoShortcutConfirmed) return Page(CommissionPage.Battle);
            // A goal can establish the battle page without proving that F1 is available.
            // Re-read the entire keycap with a margin when the tight OCR box is clipped.
            var key = layout.Regions["auto-key"];
            var wider = new PixelRegion(key.X - 4, key.Y - 4, key.Width + 8, key.Height + 8);
            if (Match("auto-icon") is { } icon && !frame.DeferIfObscured(wider.X, wider.Y, wider.Width, wider.Height))
            {
                var words = await ocr.ReadAsync(frame, token, wider, 3);
                if (CommissionRecognizer.IsAutoBattleShortcut(words, wider)) return Page(CommissionPage.Battle);

                // Busy scenery behind a translucent keycap can hide the entire text block.
                // Isolate white glyphs only when the original read was empty and all dungeon cues are visible.
                if (words.Count == 0 && Match("dungeon-goal-story") is { } goal
                    && Visible("dungeon-goal-story", goal) && Visible("auto-icon", icon) && Visible("dungeon-exit-icon", exit)
                    && WhiteShortcut(await ocr.ReadAsync(frame, token, wider, 3, OcrPreprocessing.WhiteText), key))
                {
                    evidence.Add("auto-key-white=F1");
                    return Page(CommissionPage.Battle);
                }
            }
            return Page(CommissionPage.Investigation);
        }
        return Page(shared.Page == CommissionPage.Investigation ? CommissionPage.Investigation : CommissionPage.Unknown);
    }

    internal static bool WhiteShortcut(IReadOnlyList<TextRegion> words, PixelRegion key) =>
        CommissionRecognizer.IsAutoBattleShortcut(words, key)
        && words[0] is { Text: "F1", Confidence: >= .90, CharacterConfidences: [>= .85f and <= 1, >= .85f and <= 1] } word
        && Math.Abs(word.X + word.Width / 2 - (key.X + key.Width / 2.0)) <= 4
        && Math.Abs(word.Y + word.Height / 2 - (key.Y + key.Height / 2.0)) <= 4;

    internal static int? ChestPower(IReadOnlyList<TextRegion> words, PixelRegion area)
    {
        if (words is [var single]) return ParseNumber(single, true);
        int? result = null;
        var center = area.Y + area.Height / 2d;
        foreach (var word in words)
        {
            if (!double.IsFinite(word.X + word.Y + word.Width + word.Height) || word.Width <= 0 || word.Height <= 0)
                return null;
            // Performance overlays above the stamina row are unrelated. Never combine OCR blocks.
            if (word.Y + word.Height <= center - 11 && !word.Text.Contains('/') && !word.Text.Contains('／')) continue;
            if (result is not null || Math.Abs(word.Y + word.Height / 2 - center) > 7 ||
                word.X < area.X || word.X + word.Width >= area.X + area.Width - 1 ||
                word.Y < area.Y || word.Y + word.Height >= area.Y + area.Height - 1 ||
                ParseNumber(word, true) is not int current) return null;
            result = current;
        }
        return result;
    }

    internal static bool ChestAmountConflict(IReadOnlyList<TextRegion> words, int price)
    {
        if (words.Count == 0) return false;
        if (words.Count == 2 && AdjacentClosing(words[0], words[1])) words = [words[0]];
        if (words is not [var word]) return true;
        // The tight crop can leave a digit and part of the next glyph (such as 3C).
        // Only the full line can supply a price. Keep numbers surrounded by punctuation or units as vetoes.
        var text = word.Text.Normalize(System.Text.NormalizationForm.FormKC);
        var numbers = Regex.Matches(text, @"\d+");
        if (numbers.Count != 1) return numbers.Count > 1;
        var digits = numbers[0].Value;
        if (digits.Length == 1 && Regex.IsMatch(text, @"^\s*\(?\s*(?:[0-9][a-zA-Z]|[a-zA-Z][0-9])\s*\)?\s*$"))
            return false;
        return digits != price.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private static bool AdjacentClosing(TextRegion amount, TextRegion suffix) =>
        suffix.Text.Trim() is ")" or "）" && Regex.IsMatch(amount.Text, @"^\s*[1-9][0-9]{0,2}\s*$")
        && suffix.X - amount.X - amount.Width is >= -2 and <= 10
        && Math.Abs(suffix.Y + suffix.Height / 2 - amount.Y - amount.Height / 2) <= 8;

    internal static RewardCostCandidate VerifyChestAmount(IReadOnlyList<TextRegion> amounts, PixelRegion digits,
        int price, RewardCostReading independent)
    {
        const string source = "ancestral-check";
        var tight = amounts.OrderBy(w => w.X).ToArray();
        if (independent.Conflict || independent.Value is int other && other != price || ChestAmountConflict(tight, price))
            return new(source, null, "金额冲突", "");
        if (independent.Value == price) return new(source, price, "独立金额一致", "");
        // The tight crop can end on the closing parenthesis. Its presence after the last
        // digit proves the suffix was not cut off. Retain every digit and its score index.
        var completeSuffix = tight is [var word] && word.CharacterConfidences is not null &&
            word.Width > 0 && word.Height > 0 && word.X >= digits.X && word.X + word.Width <= digits.X + digits.Width &&
            word.Y >= digits.Y && word.Y + word.Height <= digits.Y + digits.Height &&
            word.Text.TrimEnd() is [.., ')' or '）'] &&
            ParseNumber(word with { Text = Regex.Replace(word.Text, @"[)）](?=\s*$)", " ") }, false) == price;
        if (completeSuffix || RewardCostReader.Evaluate(tight, digits, digits, false, source).Value == price)
            return new(source, price, "小框金额一致", "");
        return new(source, null, "缺少独立金额佐证", "");
    }

    internal static RewardCostCandidate ChestLine(IReadOnlyList<TextRegion> words, PixelRegion area, PixelRegion digits)
    {
        const string source = "ancestral-line";
        const string caption = "获取宝箱需要消耗";
        RewardCostCandidate Reject(string reason) => new(source, null, reason, "");
        var blocks = words.OrderBy(w => w.X).ToArray();
        if (blocks.Length is not (2 or 3)) return Reject("文案或金额不唯一");
        var label = blocks[0];
        var amount = blocks[1];
        if (blocks.Length == 3 && !AdjacentClosing(amount, blocks[2])) return Reject("金额分块不明确");
        var match = Regex.Match(label.Text, @"^\s*下?[（(]?(获取宝箱需要消耗)\s*$");
        if (!match.Success || label.Confidence is not (>= .80 and <= 1) ||
            label.CharacterConfidences is not { } scores || scores.Count != label.Text.Length ||
            scores.Skip(match.Groups[1].Index).Take(caption.Length).Any(s => s is not (>= .80f and <= 1f)))
            return Reject("收费文案未确认");
        var center = digits.Y + digits.Height / 2d;
        // The amount box can include padding before the first digit. Keep its center and most
        // of the narrower width in the digit field, independent of the trailing punctuation.
        var overlap = Math.Min(amount.X + amount.Width, digits.X + digits.Width) - Math.Max(amount.X, digits.X);
        if (!double.IsFinite(label.X + label.Y + label.Width + label.Height) ||
            label.Width <= 0 || label.Height <= 0 || label.X < area.X || label.Y < area.Y ||
            label.Y + label.Height >= area.Y + area.Height - 1 || label.X + label.Width > digits.X - 16 ||
            Math.Abs(label.Y + label.Height / 2 - center) > 10 ||
            Math.Abs(amount.Y + amount.Height / 2 - center) > 10 ||
            Math.Abs(label.Y + label.Height / 2 - amount.Y - amount.Height / 2) > 10 ||
            Math.Abs(amount.X + amount.Width / 2 - digits.X - digits.Width / 2d) > digits.Width / 2d ||
            amount.X < label.X + label.Width || overlap < Math.Min(amount.Width, digits.Width) * .6 ||
            amount.X < digits.X - digits.Width * .6 || amount.X + amount.Width > digits.X + digits.Width + 18)
            return Reject("文案或金额位置不符");
        return RewardCostReader.Evaluate(blocks.Skip(1), area, digits, false, source);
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
