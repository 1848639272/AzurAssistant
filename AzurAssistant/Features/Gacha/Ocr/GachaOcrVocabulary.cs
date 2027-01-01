using System.IO;
using System.Text.Json;

namespace AzurAssistant.Features.Gacha;

/// <summary>通用界面词汇；本地覆盖文件可补充实测用词，不将推测的译名绑定到五池。</summary>
public sealed class GachaOcrVocabulary
{
    private static readonly object BuiltInGate = new();
    private static GachaOcrVocabulary? _builtIn;
    private readonly Dictionary<string, string[]> _keywords = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _categories = new(StringComparer.Ordinal);
    public static GachaOcrVocabulary Default
    {
        get { lock (BuiltInGate) return _builtIn ??= Load(); }
    }
    public string Language { get; private set; } = "auto";
    public const int MaxNameLength = 80;
    private static readonly string[] HeaderKeys = ["headerType", "headerName", "headerPool", "headerTime"];

    public static GachaOcrVocabulary Load(string? overridePath = null)
    {
        var result = new GachaOcrVocabulary();
        result.Apply(Path.Combine(AppContext.BaseDirectory, "assets", "gacha", "ocr-locales.json"));
        if (overridePath is not null && File.Exists(overridePath)) result.Apply(overridePath);
        return result;
    }

    private void Apply(string path)
    {
        Configuration config;
        try
        {
            config = JsonSerializer.Deserialize<Configuration>(File.ReadAllText(path), new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
            }) ?? throw new InvalidDataException("抽卡 OCR 语言配置为空。");
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            throw new InvalidDataException($"抽卡 OCR 语言配置 {Path.GetFileName(path)} 读取失败：{ex.Message}", ex);
        }
        if (config.SchemaVersion != 1 || config.Language is not ("auto" or "zh" or "ja" or "en"))
            throw new InvalidDataException("抽卡 OCR 语言配置版本或 language 无效（auto/zh/ja/en）。");
        if (config.Keywords is null || config.CategoryAliases is null)
            throw new InvalidDataException("抽卡 OCR 配置 keywords 和 categoryAliases 必须是对象，不能为 null。");
        Language = config.Language;
        foreach (var (key, words) in config.Keywords)
        {
            if (words is null || words.Any(word => string.IsNullOrWhiteSpace(word) || word.Length > MaxNameLength))
                throw new InvalidDataException($"抽卡 OCR 词汇无效：{key}");
            _keywords[key] = _keywords.GetValueOrDefault(key, []).Concat(words).Distinct(StringComparer.Ordinal).ToArray();
        }
        foreach (var (alias, category) in config.CategoryAliases)
        {
            if (string.IsNullOrWhiteSpace(alias) || alias.Length > MaxNameLength || !GachaCategories.All.Contains(category))
                throw new InvalidDataException("抽卡 OCR 分类别名必须指向现有五池分类。");
            _categories[Key(alias)] = category;
        }
    }

    public IReadOnlyList<string> Aliases(string concept) => _keywords.GetValueOrDefault(concept, []);
    public bool Contains(string? text, string concept) => Aliases(concept).Any(alias => Key(text).Contains(Key(alias), StringComparison.Ordinal));
    public bool IsExact(string? text, string concept) => Aliases(concept).Any(alias => Key(text) == Key(alias));
    public int HeaderColumn(string? text) => Array.FindIndex(HeaderKeys, concept => IsExact(text, concept));

    public bool IsUiLabel(string? text) => _keywords.Keys.Any(key => IsExact(text, key));

    public string? Category(string? text)
    {
        var key = Key(text).Trim(':');
        if (_categories.TryGetValue(key, out var mapped)) return mapped;
        return GachaCategories.All.FirstOrDefault(category => Key(category) == key);
    }

    /// <summary>外文页面与显式 ja/en 均禁止使用中文名称词典模糊改名；未知全汉字日文也由语言设置保护。</summary>
    public bool PreserveNames(IEnumerable<string> texts)
    {
        if (Language is "ja" or "en") return true;
        if (Language == "zh") return false;
        return texts.Any(text => text.Any(ch => ch is >= '\u3040' and <= '\u30ff' or >= '\u31f0' and <= '\u31ff')
            || HeaderColumn(text) >= 0 && text.Any(char.IsAsciiLetter)
            || new[] { "種類", "時間", "日時", "履歴", "観測", "記録", "確率", "提供割合" }
                .Any(marker => text.Contains(marker, StringComparison.Ordinal)));
    }

    public static bool HasForeignScript(string? text) => text?.Any(ch => ch is >= '\u3040' and <= '\u30ff'
        or >= '\u31f0' and <= '\u31ff' || char.IsAsciiLetter(ch)) == true;

    public static bool RequiresOriginalName(string? text)
    {
        var value = text ?? "";
        if (value.Any(ch => ch is >= '\u3040' and <= '\u30ff' or >= '\u31f0' and <= '\u31ff')) return true;
        var latin = value.Count(char.IsAsciiLetter);
        return latin >= 2 || latin == 1 && !value.Any(ch => ch is >= '\u3400' and <= '\u9fff');
    }

    public static string Key(string? text) => GachaOcrText.Normalize(text).ToLowerInvariant();

    private sealed class Configuration
    {
        public int SchemaVersion { get; set; }
        public string Language { get; set; } = "auto";
        public Dictionary<string, string[]> Keywords { get; set; } = [];
        public Dictionary<string, string> CategoryAliases { get; set; } = [];
    }
}
