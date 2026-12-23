using System.IO;
using System.Text.Json;

namespace AzurAssistant.Features.Gacha;

/// <summary>卡池分类 / 池名 / 物品名对照表（来自 AP-Url 的 data/templates/mappings.json，随程序附带只读副本）。</summary>
public sealed class GachaMappings
{
    private readonly Dictionary<int, string> _categories = [];
    private readonly Dictionary<int, (string Name, int Category)> _pools = [];
    private readonly Dictionary<string, int> _knownStars = new(StringComparer.Ordinal);
    private readonly HashSet<string> _itemNames = new(StringComparer.Ordinal);
    private readonly HashSet<string> _characterNames = new(StringComparer.Ordinal);
    private readonly object _learnGate = new();
    // 卡池轮换后从游戏观测界面自动读取到的新池名 → 分类（写时复制快照，读线程无需加锁）。
    private IReadOnlyDictionary<string, string> _learnedPools = new Dictionary<string, string>(StringComparer.Ordinal);

    public string ResourceVersion { get; private set; } = "";
    public IReadOnlyList<string> CategoryNames { get; private set; } = [];
    public IReadOnlyList<string> PoolNames { get; private set; } = [];

    public static string DefaultPath => Path.Combine(AppContext.BaseDirectory, "assets", "gacha", "mappings.json");

    public static GachaMappings Load(string? path = null)
    {
        path ??= DefaultPath;
        if (!File.Exists(path))
            throw new FileNotFoundException("缺少抽卡对照表 assets/gacha/mappings.json", path);
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var root = doc.RootElement;
        var result = new GachaMappings();
        if (root.TryGetProperty("resource_version", out var version) && version.ValueKind == JsonValueKind.String)
            result.ResourceVersion = version.GetString() ?? "";
        if (root.TryGetProperty("categories", out var categories) && categories.ValueKind == JsonValueKind.Object)
        {
            foreach (var item in categories.EnumerateObject())
                if (int.TryParse(item.Name, out var id) && item.Value.ValueKind == JsonValueKind.String)
                    result._categories[id] = item.Value.GetString() ?? "";
        }
        if (root.TryGetProperty("pools", out var pools) && pools.ValueKind == JsonValueKind.Object)
        {
            foreach (var item in pools.EnumerateObject())
            {
                if (!int.TryParse(item.Name, out var id) || item.Value.ValueKind != JsonValueKind.Object) continue;
                var name = item.Value.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() ?? "" : "";
                var category = item.Value.TryGetProperty("category", out var c) && c.TryGetInt32(out var cat) ? cat : 0;
                result._pools[id] = (name, category);
            }
        }
        if (root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Object)
        {
            foreach (var item in items.EnumerateObject())
            {
                if (item.Value.ValueKind != JsonValueKind.Object) continue;
                var name = item.Value.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? (n.GetString() ?? "").Trim() : "";
                if (name.Length == 0) continue;
                var stars = item.Value.TryGetProperty("stars", out var s) && s.TryGetInt32(out var st) ? st : 0;
                result._itemNames.Add(name);
                if (stars is 3 or 4 or 5) result._knownStars[name] = stars;
                // 角色条目形如 "1:101010"（前缀 1 = 角色类别，编号 >= 100000）；灵子为 9:xxxxx。
                var colon = item.Name.IndexOf(':');
                if (colon > 0 && item.Name[..colon] == "1" && int.TryParse(item.Name[(colon + 1)..], out var number) && number >= 100000)
                    result._characterNames.Add(name);
            }
        }
        result.CategoryNames = result._categories.Values.ToArray();
        result.PoolNames = result._pools.Values.Select(p => p.Name).Where(n => n.Length > 0).Distinct().ToArray();
        return result;
    }

    public bool IsCategory(string? text) => !string.IsNullOrWhiteSpace(text) && _categories.ContainsValue(text.Trim());

    public string? CategoryForId(int id) => _categories.TryGetValue(id, out var name) ? name : null;

    public string? CategoryForPoolName(string? poolName)
    {
        if (string.IsNullOrWhiteSpace(poolName)) return null;
        var name = poolName.Trim();
        foreach (var (pool, category) in _pools.Values)
            if (pool == name && _categories.TryGetValue(category, out var categoryName)) return categoryName;
        return _learnedPools.TryGetValue(name, out var learned) ? learned : null;
    }

    public string PoolForCategory(string category)
    {
        foreach (var (name, categoryId) in _pools.Values)
            if (_categories.TryGetValue(categoryId, out var categoryName) && categoryName == category) return name;
        // 静态表里没有该分类的池名时，用自动读取到的最新池名兜底（如常驻池轮换）。
        foreach (var (name, learnedCategory) in _learnedPools)
            if (learnedCategory == category) return name;
        return "";
    }

    /// <summary>
    /// 登记从游戏观测界面自动读取到的卡池名与分类（卡池更新后无需改 mappings.json）。
    /// 返回 false 表示名称或分类无效、或与静态表的同名池分类冲突（不改动现有映射）。
    /// </summary>
    public bool RegisterPool(string? poolName, string? category)
    {
        var name = (poolName ?? "").Trim();
        var cat = (category ?? "").Trim();
        if (name.Length is < 2 or > GachaOcrVocabulary.MaxNameLength || !_categories.ContainsValue(cat)) return false;
        lock (_learnGate)
        {
            foreach (var (staticName, categoryId) in _pools.Values)
            {
                if (staticName != name) continue;
                // 静态表已收录同名池：分类一致视为已登记，分类不一致时拒绝覆盖静态数据。
                return _categories.TryGetValue(categoryId, out var staticCategory) && staticCategory == cat;
            }
            if (_learnedPools.TryGetValue(name, out var existing))
            {
                if (existing == cat) return true;
                var updated = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var pair in _learnedPools) if (pair.Key != name) updated[pair.Key] = pair.Value;
                updated[name] = cat;
                _learnedPools = updated;
                return true;
            }
            var copy = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var pair in _learnedPools) copy[pair.Key] = pair.Value;
            copy[name] = cat;
            _learnedPools = copy;
            if (!PoolNames.Contains(name, StringComparer.Ordinal)) PoolNames = [.. PoolNames, name];
            return true;
        }
    }

    public int ItemStars(string? name) => !string.IsNullOrWhiteSpace(name) && _knownStars.TryGetValue(name.Trim(), out var stars) ? stars : 0;

    public bool IsKnownItem(string? name) => !string.IsNullOrWhiteSpace(name) && _itemNames.Contains(name.Trim());

    /// <summary>左侧分类名纠错（集合只有 5 个，阈值 0.55，同 AP-Url Dictionary.fix_category）。</summary>
    public string FixCategory(string? text)
    {
        var value = (text ?? "").Trim();
        if (value.Length == 0) return "";
        if (_categories.ContainsValue(value)) return value;
        var best = value;
        var score = 0.0;
        foreach (var candidate in _categories.Values)
        {
            var ratio = GachaOcrText.Similarity(value, candidate);
            if (ratio > score) { best = candidate; score = ratio; }
        }
        return score >= 0.55 ? best : value;
    }

    /// <summary>卡池名称纠错（静态池名 + 自动读取到的新池名，阈值 0.5，同 fix_pool_name）。</summary>
    public string FixPoolName(string? text, bool preserveUnknown = false)
    {
        var value = (text ?? "").Trim();
        if (value.Length == 0) return "";
        if (PoolNames.Contains(value, StringComparer.Ordinal)) return value;
        if (preserveUnknown || GachaOcrVocabulary.RequiresOriginalName(value)) return value;
        var best = value;
        var score = 0.0;
        foreach (var candidate in PoolNames)
        {
            var ratio = GachaOcrText.Similarity(value, candidate);
            if (ratio > score) { best = candidate; score = ratio; }
        }
        return score >= 0.5 ? best : value;
    }

    /// <summary>
    /// 道具/角色名纠错：只在相似度很高且唯一时才替换（同 fix_item_name）。
    /// 返回 (名称, 是否可疑)；未知名称保持原样并标记可疑，绝不把「岚境之灵 / 焰境之灵」这类真实近名互相替换。
    /// </summary>
    public (string Name, bool Suspect) FixItemName(string? text, bool preserveUnknown = false)
    {
        var value = (text ?? "").Trim();
        if (value.Length == 0) return ("", true);
        if (_itemNames.Contains(value) || _characterNames.Contains(value)) return (value, false);
        if (preserveUnknown || GachaOcrVocabulary.RequiresOriginalName(value)) return (value, true);
        var topRatio = 0.0;
        var secondRatio = 0.0;
        var top = value;
        foreach (var candidate in _itemNames)
        {
            var ratio = GachaOcrText.Similarity(value, candidate);
            if (ratio > topRatio)
            {
                secondRatio = topRatio;
                topRatio = ratio;
                top = candidate;
            }
            else if (ratio > secondRatio) secondRatio = ratio;
        }
        return topRatio >= 0.92 && topRatio - secondRatio >= 0.08 ? (top, false) : (value, true);
    }

    /// <summary>没有类型列时按图鉴反推：角色条目（1:xxxxxx）或已知角色名 → 角色，其余算灵子。</summary>
    public bool LooksLikeCharacter(string? name) => !string.IsNullOrWhiteSpace(name) && _characterNames.Contains(name.Trim());
}
