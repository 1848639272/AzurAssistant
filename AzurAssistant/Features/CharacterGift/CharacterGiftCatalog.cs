using System.Globalization;
using AzurAssistant.Runtime;

namespace AzurAssistant.Features.CharacterGift;

/// <summary>角色送礼礼物偏好策略。</summary>
public enum GiftPreferenceMode
{
    /// <summary>仅送带红心标记的喜爱礼物（默认，最大程度避免误消耗通用/其他角色礼物）。</summary>
    FavoriteOnly,
    /// <summary>先送带红心标记的喜爱礼物，送完再送无红心的普通礼物。</summary>
    FavoriteThenNormal,
    /// <summary>仅送无红心标记的普通礼物。</summary>
    NormalOnly
}

/// <summary>角色送礼的内置角色名单、偏好策略、取值范围与归一化规则。</summary>
public static class CharacterGiftPreferences
{
    public const string PreferenceFavoriteOnly = "favorite-only";
    public const string PreferenceFavoriteThenNormal = "favorite-then-normal";
    public const string PreferenceNormalOnly = "normal-only";

    public const int DefaultPerCharacterLimit = 10;
    public const int MinPerCharacterLimit = 1;
    public const int MaxPerCharacterLimit = 10;

    public const int DefaultReserveCount = 0;
    public const int MinReserveCount = 0;
    public const int MaxReserveCount = 9999;

    /// <summary>游戏现版本可送礼角色内置候选表（共 24 名，不含主角星临者）。</summary>
    public static IReadOnlyList<string> BuiltInCharacters { get; } = Array.AsReadOnly<string>([
        // ★5（14 名）
        "魁墨", "丁香", "源千代", "阿比", "姬瑟贝露", "法兰塔", "兰香子",
        "璐璐卡", "米砂", "末音", "佩佩", "红宝石", "夏儿", "涂山小玉",
        // ★4（10 名）
        "艾妮丝", "寒悠悠", "卡塔露", "莉莉", "枫糖", "米蒂", "诺诺", "芃芃", "西芙莉雅", "忒拉拉"
    ]);

    private static readonly HashSet<string> BuiltInSet = new(BuiltInCharacters, StringComparer.Ordinal);

    public static bool IsBuiltInCharacter(string? name) =>
        !string.IsNullOrWhiteSpace(name) && BuiltInSet.Contains(name.Trim());

    /// <summary>保留用户优先级顺序，去除空值、重复项及不在内置候选表内的条目。</summary>
    public static IReadOnlyList<string> NormalizeTargets(IEnumerable<string>? configured)
    {
        if (configured is null) return [];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<string>();
        foreach (var raw in configured)
        {
            var trimmed = (raw ?? "").Trim();
            if (trimmed.Length == 0 || !BuiltInSet.Contains(trimmed) || !seen.Add(trimmed)) continue;
            list.Add(trimmed);
        }
        return list.ToArray();
    }

    public static string NormalizePreference(string? configured) => (configured ?? "").Trim() switch
    {
        PreferenceFavoriteOnly => PreferenceFavoriteOnly,
        PreferenceFavoriteThenNormal => PreferenceFavoriteThenNormal,
        PreferenceNormalOnly => PreferenceNormalOnly,
        _ => PreferenceFavoriteOnly
    };

    public static GiftPreferenceMode ParsePreferenceMode(string? configured) => NormalizePreference(configured) switch
    {
        PreferenceFavoriteThenNormal => GiftPreferenceMode.FavoriteThenNormal,
        PreferenceNormalOnly => GiftPreferenceMode.NormalOnly,
        _ => GiftPreferenceMode.FavoriteOnly
    };

    public static string DescribePreference(GiftPreferenceMode mode) => mode switch
    {
        GiftPreferenceMode.FavoriteThenNormal => "先喜爱后普通",
        GiftPreferenceMode.NormalOnly => "仅普通",
        _ => "仅喜爱"
    };

    public static int NormalizePerCharacterLimit(int configured) =>
        configured is >= MinPerCharacterLimit and <= MaxPerCharacterLimit ? configured : DefaultPerCharacterLimit;

    public static int NormalizeReserveCount(int configured) =>
        configured is >= MinReserveCount and <= MaxReserveCount ? configured : DefaultReserveCount;

    public static bool TryParsePerCharacterLimit(string? text, out int limit)
    {
        limit = DefaultPerCharacterLimit;
        var trimmed = (text ?? "").Trim();
        if (trimmed.Length is 0 or > 2) return false;
        foreach (var c in trimmed)
            if (c is < '0' or > '9') return false;
        if (!int.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)) return false;
        if (parsed is < MinPerCharacterLimit or > MaxPerCharacterLimit) return false;
        limit = parsed;
        return true;
    }

    public static bool TryParseReserveCount(string? text, out int reserve)
    {
        reserve = DefaultReserveCount;
        var trimmed = (text ?? "").Trim();
        if (trimmed.Length is 0 or > 4) return false;
        foreach (var c in trimmed)
            if (c is < '0' or > '9') return false;
        if (!int.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)) return false;
        if (parsed is < MinReserveCount or > MaxReserveCount) return false;
        reserve = parsed;
        return true;
    }

    /// <summary>归一化 OCR 识别出来的角色名（去空白与标点）并尝试匹配内置名单。</summary>
    public static string? MatchBuiltInName(string? ocrText)
    {
        if (string.IsNullOrWhiteSpace(ocrText)) return null;
        var cleaned = CleanName(ocrText);
        if (cleaned.Length == 0) return null;
        if (BuiltInSet.Contains(cleaned)) return cleaned;
        // 容错：右侧角色名区域偶尔粘带旁边星级/装饰符号，限制多余字符不超过 2 个，避免长噪声误匹配短名
        string? best = null;
        foreach (var name in BuiltInCharacters)
        {
            if (cleaned.Length - name.Length <= 2
                && cleaned.Contains(name, StringComparison.Ordinal)
                && (best is null || name.Length > best.Length))
                best = name;
        }
        return best;
    }

    public static string CleanName(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var chars = new char[text.Length];
        var len = 0;
        foreach (var c in text)
        {
            if (char.IsLetterOrDigit(c) || c is >= '\u4e00' and <= '\u9fff')
                chars[len++] = c;
        }
        return new string(chars, 0, len);
    }
}

/// <summary>单次角色送礼运行的不可变配置快照。</summary>
public sealed record CharacterGiftSettings(
    bool Enabled,
    IReadOnlyList<string> Targets,
    int PerCharacterLimit,
    GiftPreferenceMode Preference,
    int ReserveCount)
{
    public static CharacterGiftSettings From(AssistantSettings settings) => new(
        settings.CharacterGift,
        CharacterGiftPreferences.NormalizeTargets(settings.CharacterGiftTargets),
        CharacterGiftPreferences.NormalizePerCharacterLimit(settings.CharacterGiftPerCharacterLimit),
        CharacterGiftPreferences.ParsePreferenceMode(settings.CharacterGiftPreference),
        CharacterGiftPreferences.NormalizeReserveCount(settings.CharacterGiftReserveCount));
}
