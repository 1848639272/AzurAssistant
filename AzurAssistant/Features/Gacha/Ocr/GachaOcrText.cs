using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace AzurAssistant.Features.Gacha;

/// <summary>OCR 文本规整与模糊匹配（移植自 AP-Url 的 parser.py / dicts.py 规则）。</summary>
public static partial class GachaOcrText
{
    // 允许 OCR 漏掉右括号（如「枫糖(4星」），仍取出名称与星级。
    [GeneratedRegex(@"\(\s*(?:([345])\s*(?:星|[★☆]|stars?)|[★☆]\s*([345]))\s*\)?$|\(\s*([★☆]{3,5})\s*\)?$", RegexOptions.IgnoreCase)]
    private static partial Regex StarSuffixPattern();

    [GeneratedRegex(@"(20\d{2})[-/.年](\d{1,2})[-/.月](\d{1,2})[日T\s]*(\d{1,2}):(\d{2})")]
    private static partial Regex TimePattern();

    [GeneratedRegex(@"(20\d{2})(\d{2})(\d{2})(\d{2}):(\d{2})")]
    private static partial Regex CompactTimePattern();

    [GeneratedRegex(@"UID[:：]?(\d{6,})", RegexOptions.IgnoreCase)]
    private static partial Regex UidPattern();

    [GeneratedRegex(@"^(\d{1,3})/(\d{1,3})$")]
    private static partial Regex PageFractionPattern();

    /// <summary>全角转半角（：／（）０-９ 等），并去掉空白；与 AP-Url FULL2HALF 等价。</summary>
    public static string Normalize(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var normalized = text.Normalize(NormalizationForm.FormKC);
        var builder = new StringBuilder(normalized.Length);
        foreach (var ch in normalized)
            if (ch is not (' ' or '\u3000' or '\t' or '\r' or '\n')) builder.Append(ch);
        return builder.ToString();
    }

    public static string JoinFragments(string left, string right)
    {
        if (left.Length == 0) return right;
        if (right.Length == 0) return left;
        return char.IsAsciiLetterOrDigit(left[^1]) && char.IsAsciiLetterOrDigit(right[0])
            ? left + " " + right : left + right;
    }

    /// <summary>外文名称保留词间空格，中文沿用原有去空白规则。</summary>
    public static string NormalizeName(string? text)
    {
        var value = (text ?? "").Normalize(NormalizationForm.FormKC);
        return GachaOcrVocabulary.HasForeignScript(value)
            ? string.Join(" ", value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            : Normalize(value);
    }

    /// <summary>从名称后缀读取中日英星级，不将名称里的星号或数字当成稀有度。</summary>
    public static (string Name, int Stars) SplitStars(string? text)
    {
        var normalized = NormalizeName(text).Trim();
        var match = StarSuffixPattern().Match(normalized);
        if (!match.Success) return (normalized, 0);
        var name = normalized[..match.Index].Trim();
        if (match.Groups[3].Success) return (name, match.Groups[3].Value.Length);
        var digits = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
        return int.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out var stars)
            ? (name, stars) : (name, 0);
    }

    /// <summary>OCR 时间统一成 yyyy-MM-dd HH:mm 并校验为真实日期；无法解析返回空串。</summary>
    public static string NormalizeTime(string? text)
    {
        var value = Normalize(text);
        foreach (var pattern in new[] { TimePattern(), CompactTimePattern() })
        {
            var match = pattern.Match(value);
            if (!match.Success) continue;
            if (!TryInt(match.Groups[1].Value, out var year) || !TryInt(match.Groups[2].Value, out var month)
                || !TryInt(match.Groups[3].Value, out var day) || !TryInt(match.Groups[4].Value, out var hour)
                || !TryInt(match.Groups[5].Value, out var minute)) continue;
            try
            {
                var time = new DateTime(year, month, day, hour, minute, 0, DateTimeKind.Unspecified);
                return time.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            }
            catch (ArgumentOutOfRangeException) { return ""; }
        }
        return "";
    }

    public static bool IsValidTime(string? text) =>
        DateTime.TryParseExact(text ?? "", "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out _);

    /// <summary>从 OCR 文本中提取 UID（左下角 UID: 数字）。</summary>
    public static string ReadUid(string? text)
    {
        var normalized = Normalize(text);
        var match = UidPattern().Match(normalized);
        return match.Success ? match.Groups[1].Value : "";
    }

    /// <summary>页码「3/12」→ (3, 12)；要求 1 ≤ 当前页 ≤ 总页数。</summary>
    public static (int Current, int Total)? ParsePageFraction(string? text)
    {
        var value = Normalize(text);
        var match = PageFractionPattern().Match(value);
        if (!match.Success) return null;
        if (!TryInt(match.Groups[1].Value, out var current) || !TryInt(match.Groups[2].Value, out var total)) return null;
        return current >= 1 && current <= total ? (current, total) : null;
    }

    private static bool TryInt(string text, out int value) =>
        int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);

    /// <summary>Python difflib.SequenceMatcher.ratio() 的等价实现（最长匹配块递归）。</summary>
    public static double Similarity(string? left, string? right)
    {
        var a = left ?? "";
        var b = right ?? "";
        if (a.Length == 0 && b.Length == 0) return 1.0;
        if (a.Length == 0 || b.Length == 0) return 0.0;
        var matches = MatchingCharacters(a, 0, a.Length, b, 0, b.Length);
        return 2.0 * matches / (a.Length + b.Length);
    }

    private static int MatchingCharacters(string a, int aLo, int aHi, string b, int bLo, int bHi)
    {
        var n = aHi - aLo;
        var m = bHi - bLo;
        if (n <= 0 || m <= 0) return 0;
        var bestSize = 0;
        var bestI = aLo;
        var bestJ = bLo;
        var dp = new int[n + 1, m + 1];
        for (var i = n - 1; i >= 0; i--)
            for (var j = m - 1; j >= 0; j--)
                if (a[aLo + i] == b[bLo + j]) dp[i, j] = dp[i + 1, j + 1] + 1;
        // 与 SequenceMatcher.find_longest_match 相同：i/j 正向遍历，只有严格更大才替换。
        for (var i = 0; i < n; i++)
        {
            for (var j = 0; j < m; j++)
            {
                var size = dp[i, j];
                if (size > bestSize)
                {
                    bestSize = size;
                    bestI = aLo + i;
                    bestJ = bLo + j;
                }
            }
        }
        if (bestSize == 0) return 0;
        return bestSize
            + MatchingCharacters(a, aLo, bestI, b, bLo, bestJ)
            + MatchingCharacters(a, bestI + bestSize, aHi, b, bestJ + bestSize, bHi);
    }
}
