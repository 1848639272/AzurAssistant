using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Ui;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.Commissions;

public sealed record CommissionLayout(int SchemaVersion, string Version, Dictionary<string, PixelRegion> Regions, Dictionary<string, ClientPoint> Points)
{
    public int[][] AlternateChapterCenters { get; init; } = [];

    public static CommissionLayout Load(string? directory = null)
    {
        var value = JsonSerializer.Deserialize<CommissionLayout>(File.ReadAllText(Path.Combine(directory ??
            Path.Combine(AppContext.BaseDirectory, "assets", "commissions"), "layout.json"))) ?? throw new InvalidDataException("委托布局为空。");
        if (value.SchemaVersion != 1 || string.IsNullOrWhiteSpace(value.Version)) throw new InvalidDataException("委托布局版本不受支持。");
        if (value.AlternateChapterCenters.Any(row => row.Length is < 1 or > 4 || row.Any(x => x is < 25 or > 1895)
            || row.Distinct().Count() != row.Length)) throw new InvalidDataException("委托章节位置无效。");
        foreach (var region in value.Regions.Values) region.Validate(1920, 1080);
        foreach (var point in value.Points.Values)
            if (point.X is < 0 or >= 1920 || point.Y is < 0 or >= 1080) throw new InvalidDataException("委托坐标超出客户区。");
        return value;
    }
}

public sealed class CommissionRecognizer(IDailyUiRecognizer shared, PpOcrReader ocr, TemplateCatalog templates, CommissionLayout layout,
    CloudGame.CloudTolerances? cloud = null) : ICommissionRecognizer, ISoloDungeonReader
{
    private readonly DungeonVision _dungeon = new(templates, ocr, layout);
    DungeonVision ISoloDungeonReader.Vision => _dungeon;
    private const double CrisisTitleMinHeight = 35;
    private static readonly HashSet<string> CrisisNames = Enumerable.Range(1, 6)
        .SelectMany(tier => CommissionOptions.GetCrisisChoices(tier).Concat(CommissionOptions.GetSpecialChoices(tier)))
        .Select(Normalize).ToHashSet(StringComparer.Ordinal);

    public static string Normalize(string text)
    {
        var value = string.Concat(text.Normalize(System.Text.NormalizationForm.FormKC).Where(char.IsLetterOrDigit));
        // Only aliases demonstrated by the supplied replay images are accepted.
        return value switch { "深巢梦魔" => "深巢梦魇", "丘数之陲" => "丘薮之陲", "干锤百炼" => "千锤百炼", _ => value };
    }

    internal static string ParsePreparationTeam(string text)
    {
        // The preparation header prefixes the name with a two-digit display index and a slash.
        // Remove only that first prefix; digits and slashes inside the actual team name are significant.
        var prefix = Regex.Match(text, @"^\s*[0-9]{2}\s*/\s*");
        return (prefix.Success ? text[prefix.Length..] : text).Trim();
    }

    internal static string ParsePreparationName(string text)
    {
        // Only the preparation title has this display prefix; strip it once before whole-name aliases.
        var display = text.Normalize(System.Text.NormalizationForm.FormKC);
        var prefix = Regex.Match(display, @"^\s*难度\s*(?:VI|IV|V|III|II|I)(?![A-Za-z0-9])\s*");
        var name = Normalize(prefix.Success ? display[prefix.Length..] : display);
        // The preserved preparation frame confirms this complete OCR reading, not a character-wide substitution.
        return name == "丘数之睡" ? "丘薮之陲" : name;
    }

    internal static string ParseCrisisDetailName(IReadOnlyList<TextRegion> words)
    {
        // In reference space, the title uses a larger font than the score and countdown.
        var parts = words.Where(word => word.Height >= CrisisTitleMinHeight && word.Confidence >= .80)
            .OrderBy(word => word.X).ToArray();
        if (parts.Length == 0 || parts.Max(word => word.Y) >= parts.Min(word => word.Y + word.Height)) return "";
        var title = string.Concat(parts.Select(word => word.Text));
        return CrisisNames.Contains(Normalize(title)) ? title : "";
    }

    internal static bool IsAutoBattleShortcut(IReadOnlyList<TextRegion> words, PixelRegion region)
        => words.Count == 1 && words[0] is var word && word.Text.Trim() == "F1"
            && double.IsFinite(word.Confidence) && word.Confidence is >= .85 and <= 1
            && word.Width > 0 && word.Height > 0 && word.X > region.X && word.Y > region.Y
            && word.X + word.Width < region.X + region.Width && word.Y + word.Height < region.Y + region.Height;

    internal IReadOnlyList<PixelRegion> TeamTitleRegions(FrameSnapshot frame)
    {
        var rows = new List<PixelRegion>();
        var nameColumn = layout.Regions["team-names"];
        var searches = new Stack<PixelRegion>();
        searches.Push(layout.Regions["team-headers"]);
        while (searches.TryPop(out var search) && rows.Count < 6)
        {
            if (search.Height < 28) continue;
            var selected = templates.Match(frame, "team-selected", search);
            var unselected = templates.Match(frame, "team-unselected", search);
            var found = selected is not null && (unselected is null || selected.Score >= unselected.Score) ? selected : unselected;
            if (found is null) continue;
            var center = found.Center.Y;
            var row = new PixelRegion(nameColumn.X, center - 17, nameColumn.Width, 34);
            if (row.Y >= nameColumn.Y && row.Y + row.Height <= nameColumn.Y + nameColumn.Height) rows.Add(row);
            var upperHeight = center - 17 - search.Y;
            if (upperHeight >= 28) searches.Push(search with { Height = upperHeight });
            var lowerY = center + 17;
            var lowerHeight = search.Y + search.Height - lowerY;
            if (lowerHeight >= 28) searches.Push(search with { Y = lowerY, Height = lowerHeight });
        }
        return rows.OrderBy(row => row.Y).ToArray();
    }

    internal static string ParseTeamTitle(IEnumerable<TextRegion> words, PixelRegion row)
    {
        var values = words.OrderBy(t => t.X).ToArray();
        if (values.Length == 0 || values.Any(t => t.Confidence < .80 || t.X <= row.X || t.X + t.Width >= row.X + row.Width
            || t.Y <= row.Y || t.Y + t.Height >= row.Y + row.Height)) return "";
        return Normalize(string.Concat(values.Select(t => t.Text)));
    }

    public async Task<CommissionObservation> ObserveAsync(FrameSnapshot frame, CommissionRead read, CancellationToken token)
    {
        templates.ValidateFrame(frame);
        token.ThrowIfCancellationRequested();
        var targets = new Dictionary<string, ClientPoint>();
        var diagnostic = new List<string>();
        bool Match(string id, string? target = null, PixelRegion? region = null)
        {
            var found = templates.Match(frame, id, out var score, region);
            diagnostic.Add($"{id}={score:F2}");
            if (found is null) return false;
            targets[target ?? id] = found.Center; return true;
        }
        bool InvestigationVisible() => Match("dungeon-exit-icon") && Match("investigate-objective");
        void ObserveReturnButton(bool hub = false)
        {
            if (read != CommissionRead.WeeklyExit && layout.Points.TryGetValue("back", out var legacyBack)) targets["back"] = legacyBack;
            else if (hub) Match("hub-close", "back");
            else if (!Match("catalog-back", "back") && !Match("catalog-back-light", "back")) Match("catalog-back-story", "back");
        }
        CommissionObservation Result(CommissionPage page) => new(page, page == CommissionPage.Unknown ? new Dictionary<string, ClientPoint>() : targets)
            { Diagnostic = string.Join(",", diagnostic) };
        async Task<IReadOnlyList<TextRegion>> Text(string id, int scale = 2, PixelRegion? region = null,
            bool keepLowConfidence = false, OcrPreprocessing preprocessing = OcrPreprocessing.Original)
        {
            var area = region ?? layout.Regions[id];
            if (frame.DeferIfObscured(area.X, area.Y, area.Width, area.Height)) return [];
            var text = await ocr.ReadAsync(frame, token, area, scale, preprocessing);
            diagnostic.Add(id + "=" + string.Join("/", text.Select(t => t.Text)));
            return keepLowConfidence ? text : text.Where(t => t.Confidence >= .80).ToArray();
        }
        async Task<string> Line(string id) => string.Concat((await Text(id)).OrderBy(t => t.Y).ThenBy(t => t.X).Select(t => t.Text));
        async Task AddNames(string region)
        {
            foreach (var text in await Text(region, 2))
            {
                var name = Normalize(text.Text);
                if (name.Length > 0) targets["name:" + name] = new((int)(text.X + text.Width / 2), (int)(text.Y + text.Height / 2));
            }
        }
        async Task AddDailyNames()
        {
            var region = layout.Regions["daily-list"];
            var known = CommissionOptions.DailyChoices.Select(c => Normalize(c.Name)).ToHashSet(StringComparer.Ordinal);
            var words = await Text("daily-list", 1, keepLowConfidence: true);
            foreach (var word in words)
            {
                var candidate = word;
                var name = Normalize(word.Text);
                if (word.Confidence < .80 || !known.Contains(name))
                {
                    var left = Math.Max(region.X, (int)Math.Floor(word.X) - 8);
                    var right = Math.Min(region.X + region.Width, (int)Math.Ceiling(word.X + word.Width) + 8);
                    var top = Math.Max(region.Y, (int)Math.Floor(word.Y) - 6);
                    var bottom = Math.Min(region.Y + region.Height, (int)Math.Ceiling(word.Y + word.Height) + 6);
                    if (right <= left || bottom <= top) continue;
                    var retry = await Text("daily-row-" + left + "-" + top, 2, new(left, top, right - left, bottom - top), true);
                    if (retry.Count != 1 || retry[0].Confidence < .80) continue;
                    candidate = retry[0]; name = Normalize(candidate.Text);
                }
                if (known.Contains(name) && candidate.X > region.X && candidate.X + candidate.Width < region.X + region.Width
                    && candidate.Y > region.Y && candidate.Y + candidate.Height < region.Y + region.Height)
                    targets["name:" + name] = new((int)(candidate.X + candidate.Width / 2), (int)(candidate.Y + candidate.Height / 2));
            }
        }
        async Task AddDailyTabs()
        {
            var categories = CommissionOptions.DailyChoices.Select(c => Normalize(c.Category)).ToHashSet(StringComparer.Ordinal);
            foreach (var word in await Text("daily-tabs"))
            {
                var name = Normalize(word.Text);
                if (categories.Contains(name)) targets["name:" + name] = new((int)(word.X + word.Width / 2), (int)(word.Y + word.Height / 2));
            }
        }
        async Task AddStoryNames(int chapter)
        {
            var numbers = await Text("story-numbers");
            var names = await Text("story-names", keepLowConfidence: true);
            foreach (var name in names)
            {
                var region = layout.Regions["story-names"];
                if (name.X <= region.X || name.X + name.Width >= region.X + region.Width) continue;
                var center = name.X + name.Width / 2;
                static Match Index(TextRegion word) => Regex.Match(word.Text.Replace(" ", ""), @"^([1-4])[-－—]([1-9]|10)$");
                var candidates = numbers.Where(n => Math.Abs(n.X + n.Width / 2 - center) <= 35 && Index(n).Success).ToArray();
                if (candidates.Length == 0)
                {
                    // A faint gold number can be merged with its card art in the wide strip. Re-read only that same card.
                    var left = Math.Max(region.X, (int)center - 78);
                    var right = Math.Min(region.X + region.Width, (int)center + 78);
                    candidates = (await Text("story-number-" + left, 3, new(left, 295, right - left, 68)))
                        .Where(n => Math.Abs(n.X + n.Width / 2 - center) <= 35 && Index(n).Success).ToArray();
                }
                if (candidates.Length != 1) continue;
                var index = Index(candidates[0]);
                if (int.Parse(index.Groups[1].Value) != chapter) continue;
                var candidate = name;
                var full = Normalize(index.Value + candidate.Text);
                var known = CommissionOptions.GetStoryChoices(chapter).Select(Normalize).ToHashSet(StringComparer.Ordinal);
                if (candidate.Confidence < .80 || !known.Contains(full))
                {
                    var left = Math.Max(region.X, (int)center - 90);
                    var right = Math.Min(region.X + region.Width, (int)center + 90);
                    var retry = await Text("story-name-" + left, 3, new(left, region.Y, right - left, region.Height), true);
                    if (retry.Count != 1 || retry[0].Confidence < .80) continue;
                    candidate = retry[0]; full = Normalize(index.Value + candidate.Text);
                }
                if (known.Contains(full) && candidate.X > region.X && candidate.X + candidate.Width < region.X + region.Width)
                    targets["name:" + full] = new((int)(candidate.X + candidate.Width / 2), (int)(candidate.Y + candidate.Height / 2));
            }
        }
        async Task AddCrisisNames()
        {
            var region = layout.Regions["crisis-list"];
            var words = await Text("crisis-list", 1, keepLowConfidence: true);
            const int rowPitch = 72;
            double? previous = null;
            foreach (var word in words.Where(t => t.X >= region.X && t.X <= region.X + 57).OrderBy(t => t.Y))
            {
                var center = word.Y + word.Height / 2;
                // A gap only identifies where to look. Never infer a name or a click from row order.
                if (previous is { } above && Math.Abs(center - above - 2 * rowPitch) <= 12)
                    await ReadRow((center + above) / 2);
                previous = center;

                var name = Normalize(word.Text);
                if (word.Confidence >= .80 && CrisisNames.Contains(name))
                    Add(name, word);
                else if (word.Confidence < .80 || cloud?.CrisisNameReread != false)
                    await ReadRow(center);
            }

            void Add(string name, TextRegion word) => targets["name:" + name] =
                new((int)(word.X + word.Width / 2), (int)(word.Y + word.Height / 2));

            async Task ReadRow(double center)
            {
                // Exclude adjacent rows and most of the dotted leader. An ellipsis can shift the first glyph inward.
                var top = Math.Max(region.Y, (int)Math.Round(center) - 28);
                var bottom = Math.Min(region.Y + region.Height, (int)Math.Round(center) + 28);
                if (bottom <= top) return;
                var row = new PixelRegion(region.X, top, Math.Min(region.Width, 320), bottom - top);
                for (var scale = 2; scale <= 3; scale++)
                {
                    var retry = (await Text("crisis-row-" + top, scale, row, keepLowConfidence: true))
                        .Where(t => t.X >= row.X && t.X <= row.X + 72
                            && Math.Abs(t.Y + t.Height / 2 - center) <= 12).ToArray();
                    if (retry.Length > 1) return;
                    if (retry.Length == 0 || retry[0].Confidence < .80) continue;
                    var name = Normalize(retry[0].Text);
                    if (!CrisisNames.Contains(name)) continue;
                    Add(name, retry[0]);
                    return;
                }
            }
        }
        async Task<int?> AddHigherCrisisTiers(int? selectedTier)
        {
            // The public catalog scrolls; anchor the selected numeral to the level label directly below it.
            var level = templates.Match(frame, "crisis-level-tag");
            if (level is null) return selectedTier;
            var selectedY = level.Center.Y - 32;
            if (selectedTier is null or 5 or 6)
            {
                var fifth = templates.Match(frame, "crisis-selected-five-public");
                var sixth = templates.Match(frame, "crisis-selected-six-public");
                var isFive = fifth is not null && Math.Abs(fifth.Center.Y - selectedY) <= 12;
                var isSix = sixth is not null && Math.Abs(sixth.Center.Y - selectedY) <= 12;
                if (isFive || isSix)
                {
                    targets.Remove("tier-5");
                    targets.Remove("tier-6");
                    if (isFive && isSix) return null;
                    var current = isFive ? 5 : 6;
                    var selected = (isFive ? fifth : sixth)!.Center;
                    targets[$"tier-{current}"] = selected;
                    // Only a visible adjacent numeral authorizes switching. A lock occupies the same slot.
                    var neighbor = templates.Match(frame, isFive ? "crisis-choice-six-public" : "crisis-choice-five-public");
                    var offset = isFive ? 117 : -117;
                    if (neighbor is not null && Math.Abs(neighbor.Center.Y - selected.Y - offset) <= 12)
                        targets[isFive ? "tier-6" : "tier-5"] = neighbor.Center;
                    return current;
                }
            }
            var column = layout.Regions["crisis-tiers"];
            var visible = await Text("crisis-tiers", 2);
            foreach (var word in visible)
            {
                var value = word.Text.Trim().Normalize(System.Text.NormalizationForm.FormKC);
                var tier = value switch { "V" => 5, "VI" => 6, _ => 0 };
                var x = (int)(word.X + word.Width / 2);
                var y = (int)(word.Y + word.Height / 2);
                if (tier == 0 || word.Confidence < .85 || Math.Abs(x - 97) > 9 || word.Height is < 20 or > 50
                    || word.Y <= column.Y || word.Y + word.Height >= column.Y + column.Height) continue;
                if (Enumerable.Range(1, 4).Any(n => targets.TryGetValue($"tier-{n}", out var other)
                    && Math.Abs(other.Y - y) < 28)) continue;
                targets[$"tier-{tier}"] = new(x, y);
                if (Math.Abs(y - selectedY) <= 10) selectedTier = tier;
            }
            if (selectedTier is null)
            {
                var glyph = new PixelRegion(59, selectedY - 24, 77, 48);
                var words = await Text("selected-crisis-numeral", 3, glyph);
                if (words.Count == 1 && words[0].Confidence >= .85)
                {
                    var value = words[0].Text.Trim().Normalize(System.Text.NormalizationForm.FormKC);
                    selectedTier = value switch { "V" => 5, "VI" => 6, _ => null };
                    if (selectedTier is { } tier) targets[$"tier-{tier}"] = new(97, selectedY);
                }
            }
            return selectedTier;
        }
        async Task<CommissionObservation> Resources(CommissionObservation value)
        {
            var region = layout.Regions["resources-menu"];
            int? stamina = null;
            var capacityMark = templates.Match(frame, "stamina-capacity");
            if (capacityMark is not null)
            {
                var suffix = templates.GetMatchBounds("stamina-capacity", capacityMark);
                var balance = new PixelRegion(suffix.X - 55, suffix.Y - 6, 55, suffix.Height + 12);
                var counts = new HashSet<int>();
                foreach (var scale in new[] { 2, 3 })
                {
                    var words = await Text("stamina-current", scale, balance, keepLowConfidence: true);
                    if (words is not [var word] || word.Text.Length is < 1 or > 4 || !word.Text.All(char.IsAsciiDigit)
                        || word.CharacterConfidences is not { } scores || scores.Count != word.Text.Length
                        || !scores.All(s => s is >= .80f and <= 1f)) continue;
                    counts.Add(int.Parse(word.Text));
                }
                if (counts.Count == 1) stamina = counts.Single();
                else if (counts.Count == 0)
                {
                    // The text detector can miss an isolated single digit. The fixed suffix
                    // supplies context on this last pass; a missing slash cannot supply a digit.
                    var line = balance with { Width = balance.Width + suffix.Width };
                    var words = await Text("stamina-line", 3, line, keepLowConfidence: true);
                    if (words is [var field] && Regex.Match(field.Text, @"^([0-9]{1,4})[/／]300$") is { Success: true } ratio
                        && field.CharacterConfidences is { } scores && scores.Count == field.Text.Length
                        && scores.Take(ratio.Groups[1].Length).All(s => s is >= .80f and <= 1f))
                        stamina = int.Parse(ratio.Groups[1].Value);
                }
                region = region with { Width = Math.Max(0, balance.X - region.X) };
            }
            var readings = new Dictionary<int, HashSet<int>>();
            if (region.Width > 0)
            {
                var entries = await Text("resources-menu", region: region);
                foreach (var entry in entries)
                {
                    var text = entry.Text.Replace(" ", "").Replace('／', '/');
                    var ratios = Regex.Matches(text, @"(?<!\d)([0-9]{1,4})/(300|10|5|3)(?!\d)");
                    foreach (Match ratio in ratios)
                    {
                        var capacity = int.Parse(ratio.Groups[2].Value);
                        if (!readings.TryGetValue(capacity, out var counts)) readings[capacity] = counts = [];
                        counts.Add(int.Parse(ratio.Groups[1].Value));
                    }
                }
            }
            int? Count(int capacity) => readings.TryGetValue(capacity, out var counts) && counts.Count == 1 ? counts.Single() : null;
            var weekly = Count(3);
            return value with { Stamina = capacityMark is null ? Count(300) : stamina, WeeklyRemaining = weekly <= 3 ? weekly : null,
                BlueKeys = Count(5), YellowKeys = Count(10) };
        }
        static int? Integer(string text)
        {
            var match = Regex.Match(text, @"(?<!\d)(\d{1,3})(?!\d)");
            return match.Success ? int.Parse(match.Value) : null;
        }

        // Overlay anchors precede every underlying menu or battle HUD.
        if (Match("bond-level-title"))
        {
            targets.Clear();
            targets["dismiss"] = layout.Points["bond-dismiss"];
            return Result(CommissionPage.BondLevelUp);
        }
        var reward = Match("reward-title");
        var claim = Match("reward-claim", "claim") || reward && Match("reward-claim-and-settle", "claim");
        if (reward || claim)
        {
            if (read == CommissionRead.WeeklyExit || !reward || !claim) return Result(CommissionPage.Unknown);
            if (!Match("reward-skip", "skip")) Match("reward-skip-and-settle", "skip");
            Match("reward-cancel", "cancel");
            var open = Match("multiplier-open");
            var value = await Resources(Result(open ? CommissionPage.Multiplier : CommissionPage.Reward));
            var cost = await RewardCostReader.ReadAsync(ocr, frame, layout.Regions["reward-cost"],
                layout.Regions["reward-cost-number"], token);
            diagnostic.Add(cost.Diagnostic);
            var multiplierText = await Line("multiplier");
            var m = Regex.Match(multiplierText, @"消耗\s*([123])\s*倍");
            if (m.Success)
            {
                targets["multiplier"] = layout.Points["multiplier"];
                if (open) for (var n = 1; n <= 3; n++) targets[$"multiplier-{n}"] = layout.Points[$"multiplier-{n}"];
            }
            var resource = value.Stamina is not null ? RewardResource.Stamina
                : value.BlueKeys is not null && value.YellowKeys is not null ? KeyColor(frame, new(952, 397, 20, 23)) : RewardResource.Unknown;
            return value with { Cost = cost.Value, Multiplier = m.Success ? int.Parse(m.Groups[1].Value) : value.WeeklyRemaining is not null ? 1 : null,
                Resource = resource, Diagnostic = string.Join(",", diagnostic) };
        }
        if (Match("leave-message"))
            return Result(Match("leave-confirm", "confirm") ? CommissionPage.LeaveParty : CommissionPage.Unknown);
        if (Match("mvp")) { targets["dismiss"] = layout.Points["mvp-dismiss"]; return Result(CommissionPage.Mvp); }
        if (Match("result-title"))
        {
            if (!Match("result-return", "return") || !Match("result-again", "again")) return Result(CommissionPage.Unknown);
            return Result(CommissionPage.Result);
        }
        if (Match("crisis-result-return", "return")
            && (Match("crisis-result-reward") || Match("crisis-result-complete-public", "crisis-result-reward")))
            return Result(CommissionPage.CrisisResult);
        targets.Clear();
        if (Match("crisis-lobby") && Match("crisis-launch", "launch")) return Result(CommissionPage.Lobby);
        if (Match("prepare-start", "start") && (Match("team-list", "teams") || Match("team-list-hover", "teams")))
        {
            if (read == CommissionRead.WeeklyExit) return Result(CommissionPage.Unknown);
            if (Match("team-title"))
            {
                if (read == CommissionRead.Navigation) return Result(CommissionPage.Teams);
                var rows = TeamTitleRegions(frame);
                diagnostic.Add("team-headers=" + string.Join('/', rows.Select(row => row.Y)));
                foreach (var row in rows)
                {
                    var name = ParseTeamTitle(await Text("team-row-" + row.Y, region: row, keepLowConfidence: true), row);
                    if (name.Length > 0) targets["name:" + name] = new(row.X + row.Width / 2, row.Y + row.Height / 2);
                }
                var selected = templates.Match(frame, "team-selected");
                var team = selected is null ? "" : targets.Where(t => t.Key.StartsWith("name:") && Math.Abs(t.Value.Y - selected.Center.Y) < 22)
                    .Select(t => t.Key[5..]).FirstOrDefault() ?? "";
                return Result(CommissionPage.Teams) with { Team = team };
            }
            var preparedName = ParsePreparationName(await Line("prepare-name"));
            var story = Enumerable.Range(1, 4).SelectMany(CommissionOptions.GetStoryChoices).Any(choice => Normalize(choice) == preparedName);
            return (await Resources(Result(CommissionPage.Prepare))) with
                { Name = preparedName, Team = ParsePreparationTeam(await Line("prepare-team")),
                    Cost = story ? Integer(await Line("prepare-cost")) : null, Resource = story ? RewardResource.Stamina : RewardResource.Unknown };
        }
        targets.Clear();
        if (read == CommissionRead.WeeklyExit)
        {
            // Only the page and its visible return control authorize navigation after settlement.
            var isWeekly = Match("weekly-title-public") || Match("weekly-title");
            var isHub = !isWeekly && Match("hub-title");
            targets.Clear();
            if (isWeekly || isHub)
            {
                ObserveReturnButton(hub: isHub);
                return Result(isWeekly ? CommissionPage.Weekly : CommissionPage.Hub);
            }
            var boundary = await shared.ObserveAsync(frame, token);
            return Result(boundary.Page switch
            {
                DailyPage.World => CommissionPage.World,
                DailyPage.Menu => CommissionPage.Menu,
                _ => CommissionPage.Unknown
            });
        }
        if (Match("story-title"))
        {
            var fourChapters = Enumerable.Range(1, 4).Select(n => layout.Points[$"chapter-{n}"].X).ToArray();
            var selected = (from centers in layout.AlternateChapterCenters.Prepend(fourChapters)
                from index in Enumerable.Range(0, centers.Length)
                where templates.Match(frame, "story-chapter-selected", new(centers[index] - 25, 925, 50, 62)) is not null
                select (centers, chapter: index + 1)).ToArray();
            if (selected.Length != 1) return Result(CommissionPage.Unknown);
            var (chapterCenters, chapter) = selected[0];
            ObserveReturnButton();
            for (var n = 1; n <= chapterCenters.Length; n++)
                targets[$"chapter-{n}"] = new(chapterCenters[n - 1], layout.Points[$"chapter-{n}"].Y);
            var value = Result(CommissionPage.Story) with { Chapter = chapter };
            if (read == CommissionRead.Navigation) return value;
            if (read == CommissionRead.Choices) await AddStoryNames(chapter);
            return await Resources(value with { Diagnostic = string.Join(",", diagnostic) });
        }
        targets.Clear();
        var daily = Match("daily-title");
        var weekly = !daily && (Match("weekly-title-public", "weekly-title") || Match("weekly-title"));
        if (daily || weekly)
        {
            ObserveReturnButton();
            if (!Match(daily ? "solo-daily" : "solo-weekly", "solo")) return Result(CommissionPage.Unknown);
            var page = daily ? CommissionPage.Daily : CommissionPage.Weekly;
            if (read == CommissionRead.Navigation) return Result(page);
            if (daily && read == CommissionRead.CategoryTabs)
            {
                await AddDailyTabs();
                return Result(page);
            }
            if (read == CommissionRead.Choices)
            {
                if (daily) { await AddDailyNames(); await AddDailyTabs(); }
                else await AddNames("weekly-list");
                return Result(page);
            }
            var name = await Line(daily ? "daily-name" : "weekly-name");
            var equipment = CommissionOptions.DailyChoices.SingleOrDefault(d => d.Category == "武备获取" && Normalize(d.Name) == Normalize(name));
            var first = layout.Points[daily ? "daily-tier-1" : "weekly-tier-1"];
            var choices = equipment is not null
                ? Enumerable.Range(equipment.MinDifficulty, 6 - equipment.MinDifficulty).Select(n => (n,
                    (equipment.MinDifficulty == 1 ? 1471 : equipment.MinDifficulty == 2 ? 1504 : 1571) + (int)Math.Round((n - equipment.MinDifficulty) * 66.7))).ToArray()
                : Enumerable.Range(1, 6).Select(n => (n, first.X + (int)Math.Round((n - 1) * 66.7))).ToArray();
            var selectedTiers = new List<int>();
            foreach (var (n, x) in choices)
            {
                var region = new PixelRegion(x - 28, first.Y - 27, 55, 55);
                if (templates.Match(frame, daily ? "lock-daily" : "lock-weekly", region) is null)
                    targets[$"tier-{n}"] = new(x, first.Y);
                if ((daily ? new[] { "ring-daily", "ring-boss", "ring-weapon" } : new[] { "ring-weekly" })
                    .Any(id => templates.Match(frame, id, region) is not null)) selectedTiers.Add(n);
            }
            return (await Resources(Result(page))) with { Name = name, Difficulty = selectedTiers.Count == 1 ? selectedTiers[0] : null,
                Cost = Integer(await Line(daily ? "daily-cost" : "weekly-cost")), Resource = RewardResource.Stamina };
        }
        if (Match("crisis-title"))
        {
            ObserveReturnButton();
            Match("crisis-solo", "solo");
            if (!Match("crisis-create", "create")) Match("crisis-create-dark", "create");
            Match("crisis-enter", "enter"); Match("crisis-change", "change");
            if (read == CommissionRead.Navigation)
                return Result(targets.ContainsKey("solo") || targets.ContainsKey("create") || targets.ContainsKey("enter") || targets.ContainsKey("change")
                    ? CommissionPage.Crisis : CommissionPage.Unknown);
            int? tier = null;
            for (var n = 1; n <= 6; n++)
            {
                if ((n <= 4 && Match($"crisis-tier-{n}-public", $"tier-{n}")) || Match($"crisis-tier-{n}", $"tier-{n}")) tier = n;
                else if (n > 4 || !Match($"crisis-glyph-{n}-public", $"tier-{n}")) Match($"crisis-glyph-{n}", $"tier-{n}");
            }
            if (targets.ContainsKey("solo") && (tier is null or 5 or 6 || targets.ContainsKey("tier-4") && !targets.ContainsKey("tier-6")))
                tier = await AddHigherCrisisTiers(tier);
            if (read == CommissionRead.Choices) { await AddCrisisNames(); return Result(CommissionPage.Crisis) with { Difficulty = tier }; }
            var title = await Text("crisis-name", keepLowConfidence: true);
            var name = ParseCrisisDetailName(title);
            if (name.Length == 0 && title.Count(t => t.Height >= CrisisTitleMinHeight) == 1)
                name = ParseCrisisDetailName(await Text("crisis-name", keepLowConfidence: true,
                    preprocessing: OcrPreprocessing.LocalContrast));
            return (await Resources(Result(CommissionPage.Crisis))) with { Difficulty = tier, Name = name };
        }
        if (Match("hub-title"))
        {
            var regionalSelected = Match("hub-regional-selected");
            var regionalUnselected = Match("hub-regional-unselected");
            var assemblySelected = Match("hub-assembly-selected");
            var assemblyUnselected = Match("hub-assembly-unselected");
            var regional = regionalSelected && !regionalUnselected && assemblyUnselected && !assemblySelected;
            var assembly = assemblySelected && !assemblyUnselected && regionalUnselected && !regionalSelected;
            if (!regional && !assembly) return Result(CommissionPage.Unknown);
            // Fixed cards are authorized only by the title and both mutually exclusive bottom-tab states.
            // Reading decorative card art with OCR is too slow for the one-second input observation budget.
            targets.Clear();
            ObserveReturnButton(hub: true);
            targets["name:地区委托"] = layout.Points["hub-regional-tab"];
            targets["name:星协集会"] = layout.Points["hub-assembly-tab"];
            if (regional)
            {
                targets["name:日常委托"] = layout.Points["hub-daily"];
                targets["name:往厄残影"] = layout.Points["hub-weekly"];
                targets["name:主线委托"] = layout.Points["hub-story"];
            }
            else targets["name:危机讨伐"] = layout.Points["hub-crisis"];
            return Result(CommissionPage.Hub) with
                { HubSection = regional ? CommissionHubSection.Regional : CommissionHubSection.Assembly };
        }
        targets.Clear();
        // Only the single-player battle entry may consume these objective observations.
        var hud = read == CommissionRead.SoloBattle ? await _dungeon.ReadAsync(frame, token) : default;
        var gear = Match("auto-gear");
        var runningText = Match("auto-running");
        if (gear || runningText)
        {
            // Either enabled-state marker prevents toggling F1; the background goal panel is not required.
            targets.Clear();
            return Result(CommissionPage.Battle) with { AutoRunning = true };
        }
        if (Match("auto-icon", "auto"))
        {
            var keyRegion = layout.Regions["auto-key"];
            var keyWords = await Text("auto-key", 3, keyRegion, keepLowConfidence: true);
            var shortcut = IsAutoBattleShortcut(keyWords, keyRegion);
            // A slightly blurred streamed label can be lost in the tight box; retry in a slightly larger one.
            if (!shortcut && cloud?.WideAutoKeyRetry == true)
            {
                var wider = new PixelRegion(keyRegion.X - 6, keyRegion.Y - 6, keyRegion.Width + 12, keyRegion.Height + 12);
                foreach (var scale in new[] { 3, 2 })
                    if (!shortcut) shortcut = IsAutoBattleShortcut(await Text($"auto-key-wide-x{scale}", scale, wider, keepLowConfidence: true), wider);
            }
            diagnostic.Add("auto-key-confirmed=" + shortcut);
            if (shortcut || Match("dungeon-goal") || Match("dungeon-goal-crisis") || Match("dungeon-goal-story") || InvestigationVisible()
                || hud is { Native: NativeBattle.Idle, Goal: not DungeonGoal.Unknown })
            {
                // F1 is a key action. Evidence-source changes must not reset otherwise stable battle observations.
                targets.Clear();
                return Result(CommissionPage.Battle) with { AutoRunning = false, AutoShortcutConfirmed = shortcut };
            }
        }
        targets.Clear();
        if (hud is { Native: NativeBattle.Absent, Goal: DungeonGoal.Investigate or DungeonGoal.Fight })
        {
            diagnostic.Add($"单人副本目标={hud.Goal}");
            return Result(hud.Goal == DungeonGoal.Fight ? CommissionPage.DungeonCombat : CommissionPage.Investigation)
                with { Dungeon = hud };
        }
        if (InvestigationVisible())
        {
            targets.Clear();
            return Result(CommissionPage.Investigation);
        }
        var common = await shared.ObserveAsync(frame, token);
        if (common.Page == DailyPage.Menu)
        {
            Match("menu-entry", "entry"); return Result(CommissionPage.Menu);
        }
        return Result(common.Page == DailyPage.World ? CommissionPage.World : CommissionPage.Unknown);
    }

    private static RewardResource KeyColor(FrameSnapshot frame, PixelRegion region)
    {
        var blue = 0; var gold = 0;
        for (var y = region.Y; y < region.Y + region.Height; y++)
        for (var x = region.X; x < region.X + region.Width; x++)
        {
            var p = (y * frame.Width + x) * 4;
            var b = frame.Pixels.Span[p]; var g = frame.Pixels.Span[p + 1]; var r = frame.Pixels.Span[p + 2];
            if (b > r + 25 && b > g + 5) blue++;
            if (r > b + 30 && g > b + 12) gold++;
        }
        return blue >= 8 && blue > gold * 2 ? RewardResource.BlueKey
            : gold >= 8 && gold > blue * 2 ? RewardResource.YellowKey : RewardResource.Unknown;
    }
}
