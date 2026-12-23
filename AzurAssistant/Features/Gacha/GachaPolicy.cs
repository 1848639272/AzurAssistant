using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AzurAssistant.Features.Gacha;

public sealed class GachaRole
{
    [JsonPropertyName("classification")] public string? Classification { get; set; }
    [JsonPropertyName("standard_since")] public string? StandardSince { get; set; }
}

public sealed class GachaRule
{
    [JsonPropertyName("category")] public string Category { get; set; } = "";
    [JsonPropertyName("pool_name")] public string PoolName { get; set; } = "";
    [JsonPropertyName("start")] public string Start { get; set; } = "";
    [JsonPropertyName("end")] public string End { get; set; } = "";
    [JsonPropertyName("up")] public List<string> Up { get; set; } = [];
}

/// <summary>
/// 限定/常驻判定规则（banners.json）：列出当前 UP 的限定角色名，出金命中算「中 UP（不歪）」，
/// 没命中算「歪」；只有角色池（弦定观测）与灵子池（羁点观测）参与不歪率统计。
/// </summary>
public sealed class GachaPolicy
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public List<string> Limited { get; set; } = [];
    public Dictionary<string, GachaRole> Roles { get; set; } = new(StringComparer.Ordinal);
    public List<GachaRule> Rules { get; set; } = [];

    public static string Clean(string? name)
    {
        var text = (name ?? "").Trim();
        foreach (var separator in new[] { '(', '（', '[' })
        {
            var index = text.IndexOf(separator);
            if (index >= 0) text = text[..index];
        }
        return text.Trim();
    }

    public static GachaPolicy Load(string bannersPath)
    {
        var policy = new GachaPolicy();
        if (!File.Exists(bannersPath)) return policy;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(bannersPath));
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
            {
                policy.Limited = ReadNames(root);
                return policy;
            }
            if (root.ValueKind != JsonValueKind.Object) return policy;
            if (root.TryGetProperty("limited", out var limited) && limited.ValueKind == JsonValueKind.Array)
                policy.Limited = ReadNames(limited);
            else if (root.TryGetProperty("names", out var names) && names.ValueKind == JsonValueKind.Array)
                policy.Limited = ReadNames(names);
            if (root.TryGetProperty("roles", out var roles) && roles.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in roles.EnumerateObject())
                {
                    var role = JsonSerializer.Deserialize<GachaRole>(property.Value.GetRawText(), JsonOptions);
                    if (role is not null) policy.Roles[property.Name] = role;
                }
            }
            if (root.TryGetProperty("rules", out var rules) && rules.ValueKind == JsonValueKind.Array)
                policy.Rules = JsonSerializer.Deserialize<List<GachaRule>>(rules.GetRawText(), JsonOptions) ?? [];
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // 规则文件损坏时按空名单处理（全部按常驻、不判定不歪），不阻止查看档案。
        }
        return policy;
    }

    private static List<string> ReadNames(JsonElement array)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) continue;
            var cleaned = Clean(item.GetString());
            if (cleaned.Length > 0) names.Add(cleaned);
        }
        return names.OrderBy(n => n, StringComparer.Ordinal).ToList();
    }

    public void Save(string bannersPath)
    {
        Limited = Limited.Select(Clean).Where(n => n.Length > 0).Distinct(StringComparer.Ordinal)
            .OrderBy(n => n, StringComparer.Ordinal).ToList();
        var directory = Path.GetDirectoryName(bannersPath)!;
        Directory.CreateDirectory(directory);
        var body = new Dictionary<string, object?>
        {
            ["limited"] = Limited,
            ["note"] = "出金命中这些角色名视为中 UP（不歪），其余算歪",
        };
        if (Roles.Count > 0) body["roles"] = Roles;
        if (Rules.Count > 0) body["rules"] = Rules;
        var temp = bannersPath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(body, JsonOptions));
        File.Move(temp, bannersPath, true);
    }

    /// <summary>移植自 AP-Url banners.classify_event：返回 (限定/常驻分类, 是否命中 UP, 是否歪)。</summary>
    public static (string Classification, bool Hit, bool Off) Classify(
        string name, string category, string poolName, string time, GachaPolicy? policy)
    {
        policy ??= new GachaPolicy();
        var cleaned = Clean(name);
        var legacy = new HashSet<string>(policy.Limited.Select(Clean), StringComparer.Ordinal);
        string classification;
        if (policy.Roles.TryGetValue(cleaned, out var role) && !string.IsNullOrWhiteSpace(role?.Classification))
            classification = role.Classification!;
        else
            classification = legacy.Contains(cleaned) ? "limited" : "standard";
        if (role?.StandardSince is { Length: > 0 } since && time.Length >= 10)
            classification = string.CompareOrdinal(time[..10], since) >= 0 ? "standard" : "limited";
        if (classification is not ("limited" or "standard" or "unknown")) classification = "unknown";

        var date = time.Length >= 10 ? time[..10] : time;
        var rules = policy.Rules.Where(rule =>
            rule.Category == category
            && (string.IsNullOrEmpty(rule.PoolName) || rule.PoolName == poolName)
            && (string.IsNullOrEmpty(rule.Start) || string.CompareOrdinal(date, rule.Start) >= 0)
            && (string.IsNullOrEmpty(rule.End) || string.CompareOrdinal(date, rule.End) <= 0)).ToList();
        var eligible = category is "弦定观测" or "羁点观测";
        var upNames = policy.Rules.Count > 0
            ? new HashSet<string>(rules.SelectMany(r => r.Up).Select(Clean), StringComparer.Ordinal)
            : legacy;
        var judged = eligible && upNames.Count > 0;
        var hit = judged && upNames.Contains(cleaned);
        return (classification, hit, judged && !hit);
    }
}
