using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.KiboAtlas;

/// <summary>星临图志文本解析与编号规范化工具（纯逻辑，不依赖画面与平台）。</summary>
public static partial class KiboAtlasParser
{
    public const int DefaultSkillMaxCount = KiboAtlasSnapshot.DefaultSkillMaxCount;

    [GeneratedRegex(@"[Nn][Oo0]\s*[\.\-·,:：]?\s*(\d+)\s*([A-Za-z]?)", RegexOptions.CultureInvariant)]
    private static partial Regex NoRegex();

    [GeneratedRegex(@"^([0-9OoIl|]+)\s*/\s*([0-9OoIl|]+)$", RegexOptions.CultureInvariant)]
    private static partial Regex PureFractionRegex();

    [GeneratedRegex(@"([0-9OoIl|]+)\s*/\s*([0-9OoIl|]+)", RegexOptions.CultureInvariant)]
    private static partial Regex AnyFractionRegex();

    [GeneratedRegex(@"(\d+)\s*次", RegexOptions.CultureInvariant)]
    private static partial Regex SkillTargetCountRegex();

    [GeneratedRegex(@"(?:提升至|升至|达到|達到)\s*(\d+)\s*[级級]", RegexOptions.CultureInvariant)]
    private static partial Regex LevelTargetPrimaryRegex();

    [GeneratedRegex(@"(\d+)\s*[级級]", RegexOptions.CultureInvariant)]
    private static partial Regex LevelTargetFallbackRegex();

    [GeneratedRegex(@"(SSS|SS|S|A|B|C|D)\s*[级級]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PotentialGradeRegex();

    [GeneratedRegex(@"[Xx×]\s*(\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex StarBondExpRegex();

    [GeneratedRegex(@"(?:还可获取|還可獲取|可获取|可獲取)\s*([0-9OoIl|]+)\s*(?:次数|次數|次)", RegexOptions.CultureInvariant)]
    private static partial Regex StarBondRemainingRegex();

    [GeneratedRegex(@"累计释放\s*(.+?)\s*主动战斗技能", RegexOptions.CultureInvariant)]
    private static partial Regex SkillOwnerRegex();

    /// <summary>从主动技任务文本「累计释放XXX主动战斗技能N次」中提取奇波全名；读不到返回 null。</summary>
    public static string? ExtractSkillPetName(string? rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText)) return null;
        var match = SkillOwnerRegex().Match(ToHalfWidth(rawText).Trim());
        if (!match.Success) return null;
        var name = match.Groups[1].Value.Trim();
        // 名字过短（只读出 1 个字）或过长都不是正常奇波名，宁可不采用。
        return name.Length is >= 2 and <= 12 ? name : null;
    }

    /// <summary>
    /// 标题里的名字被 OCR 截断（例如「怯影之翼」读成「怯」）时，用技能文本里的全名补全；
    /// 仅当技能文本里的名字更长且以标题名为前缀时替换，其余情况保留原样，避免误改不同形态的名称。
    /// </summary>
    public static KiboAtlasEntry WithFullSkillName(KiboAtlasEntry entry)
    {
        if (!entry.Unlocked) return entry;
        var recorded = entry.Name?.Trim();
        var full = ExtractSkillPetName(entry.SkillTask?.RawText);
        if (full is null) return entry;
        if (string.IsNullOrEmpty(recorded)) return entry with { Name = full };
        if (full.Length > recorded.Length && full.StartsWith(recorded, StringComparison.Ordinal))
            return entry with { Name = full, TruncatedName = recorded };
        return entry;
    }

    /// <summary>把全角 ASCII 字符（数字、字母、常见符号）转为半角。</summary>
    public static string ToHalfWidth(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            sb.Append(ch switch
            {
                >= '\uFF01' and <= '\uFF5E' => (char)(ch - 0xFEE0),
                '\u3000' => ' ',
                '\u00A0' => ' ',
                _ => ch,
            });
        }
        return sb.ToString();
    }

    /// <summary>将 OCR 识别到的编号文本规范为 "NO.1"、"NO.11A" 格式；无法识别时返回 null。</summary>
    public static string? NormalizeNo(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var half = ToHalfWidth(raw).Trim();
        var match = NoRegex().Match(half);
        if (!match.Success) return null;
        if (!int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var num) || num <= 0)
            return null;
        var suffix = match.Groups[2].Value.ToUpperInvariant();
        return $"NO.{num}{suffix}";
    }

    /// <summary>自然顺序比较两个编号（先比数字大小，再比字母后缀）：NO.2 &lt; NO.10 &lt; NO.11A &lt; NO.12 &lt; NO.12A。</summary>
    public static int CompareNo(string? a, string? b)
    {
        var pa = ParseNoParts(a);
        var pb = ParseNoParts(b);
        var numCmp = pa.Number.CompareTo(pb.Number);
        if (numCmp != 0) return numCmp;
        var suffixCmp = string.Compare(pa.Suffix, pb.Suffix, StringComparison.OrdinalIgnoreCase);
        return suffixCmp != 0 ? suffixCmp : string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
    }

    private static (int Number, string Suffix) ParseNoParts(string? raw)
    {
        var norm = NormalizeNo(raw);
        if (norm is null) return (int.MaxValue, raw ?? string.Empty);
        var span = norm.AsSpan(3);
        var split = 0;
        while (split < span.Length && char.IsAsciiDigit(span[split])) split++;
        var number = int.TryParse(span[..split], NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : int.MaxValue;
        var suffix = split < span.Length ? span[split..].ToString() : string.Empty;
        return (number, suffix);
    }

    /// <summary>从详情页左上角标题文本块解析 (编号, 奇波名称)，兼容同行（NO.1小芽狐）或拆行。</summary>
    public static (string? No, string? Name) ParseLeftTitle(IReadOnlyList<TextRegion> texts)
    {
        if (texts.Count == 0) return (null, null);
        var ordered = texts
            .Where(t => !string.IsNullOrWhiteSpace(t.Text))
            .OrderBy(t => t.Y)
            .ThenBy(t => t.X)
            .ToArray();
        if (ordered.Length == 0) return (null, null);

        var joined = ToHalfWidth(string.Join(" ", ordered.Select(t => t.Text.Trim()))).Trim();
        var match = NoRegex().Match(joined);
        if (!match.Success) return (null, null);

        var no = NormalizeNo(match.Value);
        var after = joined[(match.Index + match.Length)..].Trim();
        var name = CleanKiboName(after);
        if (name is not null) return (no, name);

        foreach (var block in ordered)
        {
            var half = ToHalfWidth(block.Text).Trim();
            if (NoRegex().IsMatch(half)) continue;
            var candidate = CleanKiboName(half);
            if (candidate is not null) return (no, candidate);
        }

        return (no, null);
    }

    private static string? CleanKiboName(string raw)
    {
        var trimmed = raw.Trim().Trim('·', '.', '-', ':', '：', ' ', '\t');
        return trimmed.Length > 0 ? trimmed : null;
    }

    /// <summary>判断文本是否表示「未解锁」提示语句（简体/繁体）。</summary>
    public static bool IsLockedHintText(IReadOnlyList<TextRegion> texts)
    {
        var joined = ToHalfWidth(string.Concat(texts.Select(t => t.Text)));
        return joined.Contains("相遇解锁", StringComparison.Ordinal)
            || joined.Contains("相遇解鎖", StringComparison.Ordinal)
            || joined.Contains("解锁该条目", StringComparison.Ordinal)
            || joined.Contains("解鎖該條目", StringComparison.Ordinal);
    }

    /// <summary>根据任务标题关键词分类生态记录条目，不依赖固定展示顺序，支持简繁体。</summary>
    public static string ClassifyEcoTaskKind(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "unknown";
        var s = ToHalfWidth(text);
        if ((s.Contains("主动", StringComparison.Ordinal) || s.Contains("主動", StringComparison.Ordinal))
            && s.Contains("技能", StringComparison.Ordinal))
            return "skill";
        if (s.Contains("等级", StringComparison.Ordinal) || s.Contains("等級", StringComparison.Ordinal))
            return "level";
        if (s.Contains("六维", StringComparison.Ordinal) || s.Contains("六維", StringComparison.Ordinal)
            || s.Contains("潜能", StringComparison.Ordinal) || s.Contains("潛能", StringComparison.Ordinal))
            return "potential";
        return "unknown";
    }

    private static int? ParseConfusableDigits(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            sb.Append(ch switch
            {
                >= '0' and <= '9' => ch,
                'O' or 'o' => '0',
                'I' or 'l' or '|' => '1',
                _ => '\0',
            });
        }
        var digits = sb.ToString();
        if (digits.Contains('\0')) return null;
        return int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    /// <summary>从字符串中提取形如 "21/25" 的进度分数，容错 O→0、I/l/|→1。</summary>
    public static (int Current, int Target)? TryExtractFraction(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var half = ToHalfWidth(text);
        var match = AnyFractionRegex().Match(half);
        if (!match.Success) return null;
        if (ParseConfusableDigits(match.Groups[1].Value) is not { } current) return null;
        if (ParseConfusableDigits(match.Groups[2].Value) is not { } target) return null;
        return (current, target);
    }

    /// <summary>统一解析一条生态记录卡片（技能、等级、六维潜能及未来未知任务）。</summary>
    public static KiboEcoTask ParseEcoTask(
        IReadOnlyList<string> lines,
        bool cardLooksCompleted,
        int defaultMaxTarget = DefaultSkillMaxCount)
    {
        var normalizedLines = lines
            .Select(l => ToHalfWidth(l).Trim())
            .Where(l => l.Length > 0)
            .ToArray();

        (int Current, int Target)? fraction = null;
        var titleLines = new List<string>(normalizedLines.Length);
        foreach (var line in normalizedLines)
        {
            if (PureFractionRegex().IsMatch(line))
            {
                fraction ??= TryExtractFraction(line);
                continue;
            }
            var inlineFrac = AnyFractionRegex().Match(line);
            if (inlineFrac.Success && TryExtractFraction(inlineFrac.Value) is { } parsedInline)
            {
                fraction ??= parsedInline;
                var before = line[..inlineFrac.Index].Trim();
                if (before.Length > 0) titleLines.Add(before);
                continue;
            }
            titleLines.Add(line);
        }

        var rawTitle = string.Concat(titleLines).Trim();
        var rawText = string.Join(" ", normalizedLines);
        var kind = ClassifyEcoTaskKind(rawTitle.Length > 0 ? rawTitle : rawText);

        if (kind == "skill")
        {
            int? parsedTargetFromTitle = null;
            var targetMatch = SkillTargetCountRegex().Match(rawTitle);
            if (targetMatch.Success && int.TryParse(targetMatch.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var t))
                parsedTargetFromTitle = t;

            if (fraction is { } frac)
            {
                // Invalid OCR must not turn into a completed skill, even on a bright badge.
                if (frac.Target <= 0 || frac.Target > defaultMaxTarget || frac.Current > frac.Target)
                    return new KiboEcoTask(kind, rawTitle);
                var stageTarget = frac.Target;
                var maxTarget = defaultMaxTarget;
                var current = frac.Current;
                var completed = current >= maxTarget;
                return new KiboEcoTask(
                    Kind: kind,
                    RawText: rawTitle,
                    Current: current,
                    Target: stageTarget,
                    RemainingInStage: Math.Max(0, stageTarget - current),
                    RemainingToMax: Math.Max(0, maxTarget - current),
                    Completed: completed);
            }

            if (cardLooksCompleted)
            {
                var stageTarget = parsedTargetFromTitle ?? defaultMaxTarget;
                var maxTarget = Math.Max(defaultMaxTarget, stageTarget);
                return new KiboEcoTask(
                    Kind: kind,
                    RawText: rawTitle,
                    Current: maxTarget,
                    Target: stageTarget,
                    RemainingInStage: 0,
                    RemainingToMax: 0,
                    Completed: true);
            }

            return new KiboEcoTask(
                Kind: kind,
                RawText: rawTitle,
                Current: null,
                Target: parsedTargetFromTitle);
        }

        if (kind == "level")
        {
            int? targetLevel = null;
            var primary = LevelTargetPrimaryRegex().Match(rawTitle);
            if (primary.Success && int.TryParse(primary.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var lvl))
                targetLevel = lvl;
            else
            {
                var fallback = LevelTargetFallbackRegex().Match(rawTitle);
                if (fallback.Success && int.TryParse(fallback.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var flvl))
                    targetLevel = flvl;
            }
            targetLevel ??= fraction?.Target;

            return new KiboEcoTask(
                Kind: kind,
                RawText: rawText,
                Current: fraction?.Current,
                Target: fraction?.Target,
                TargetLevel: targetLevel);
        }

        if (kind == "potential")
        {
            string? targetGrade = null;
            var gradeMatch = PotentialGradeRegex().Match(rawTitle);
            if (gradeMatch.Success)
                targetGrade = gradeMatch.Groups[1].Value.ToUpperInvariant();

            return new KiboEcoTask(
                Kind: kind,
                RawText: rawText,
                Current: fraction?.Current,
                Target: fraction?.Target,
                TargetGrade: targetGrade);
        }

        return new KiboEcoTask(
            Kind: "unknown",
            RawText: rawText,
            Current: fraction?.Current,
            Target: fraction?.Target);
    }

    /// <summary>解析详情页右上角的伴星/调查等级与下一等级进度。</summary>
    public static KiboSurveyProgress? ParseSurveyHeader(
        IReadOnlyList<TextRegion> rankTexts,
        IReadOnlyList<TextRegion> nextLevelTexts)
    {
        var rank = NormalizeSurveyRank(CleanText(rankTexts));
        var nextJoined = CleanText(nextLevelTexts);
        var nextFrac = TryExtractFraction(nextJoined);

        if (rank is null && nextFrac is null)
            return null;

        return new KiboSurveyProgress(
            Rank: rank,
            NextLevelCurrent: nextFrac?.Current,
            NextLevelTarget: nextFrac?.Target);
    }

    internal static string? NormalizeSurveyRank(string? rank)
    {
        if (string.IsNullOrWhiteSpace(rank)) return null;
        var s = ToHalfWidth(rank).Trim()
            .Replace('Ⅰ', 'I')
            .Replace("Ⅱ", "II", StringComparison.Ordinal)
            .Replace("Ⅲ", "III", StringComparison.Ordinal);
        if (s.StartsWith("台星", StringComparison.Ordinal))
            s = "合星" + s[2..];
        if (s.EndsWith("工", StringComparison.Ordinal))
            s = s[..^1] + "I";
        else if (s.EndsWith("1", StringComparison.Ordinal) && s.Length > 1 && !char.IsAsciiDigit(s[^2]))
            s = s[..^1] + "I";
        return s;
    }

    /// <summary>解析详情页右下角的星结次数奖励任务（Kind = "starBond"）。</summary>
    public static KiboEcoTask? ParseStarBondTask(IReadOnlyList<TextRegion> starBondTexts)
    {
        var raw = CleanText(starBondTexts);
        if (string.IsNullOrWhiteSpace(raw)) return null;

        var half = ToHalfWidth(raw);
        if (half.Contains("已全部领取", StringComparison.Ordinal)
            || half.Contains("已全部領取", StringComparison.Ordinal)
            || half.Contains("全部领取完成", StringComparison.Ordinal)
            || half.Contains("全部領取完成", StringComparison.Ordinal))
        {
            return new KiboEcoTask(
                Kind: "starBond",
                RawText: raw,
                RemainingCount: 0,
                Completed: true);
        }

        int? rewardExp = null;
        var expMatch = StarBondExpRegex().Match(half);
        if (expMatch.Success && int.TryParse(expMatch.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var exp))
            rewardExp = exp;

        int? remaining = null;
        var remMatch = StarBondRemainingRegex().Match(half);
        if (remMatch.Success && ParseConfusableDigits(remMatch.Groups[1].Value) is { } remCount)
            remaining = remCount;

        return new KiboEcoTask(
            Kind: "starBond",
            RawText: raw,
            RewardExp: rewardExp,
            RemainingCount: remaining,
            Completed: remaining == 0);
    }

    private static string? CleanText(IReadOnlyList<TextRegion> regions)
    {
        if (regions.Count == 0) return null;
        var joined = ToHalfWidth(string.Concat(regions.OrderBy(r => r.Y).ThenBy(r => r.X).Select(r => r.Text))).Trim();
        return joined.Length > 0 ? joined : null;
    }
}
