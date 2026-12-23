using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AzurAssistant.Features.Gacha;

/// <summary>概率说明页「概率提升对象」里的一张 UP 卡：名字、出率文本（如 100%）、卡片图相对路径。</summary>
public sealed class GachaUpInfo
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("rate")] public string Rate { get; set; } = "";
    [JsonPropertyName("image")] public string Image { get; set; } = "";
}

/// <summary>一个从游戏观测界面自动读取到的卡池：名称、类别、截图图标文件名、更新时间与概率说明 UP 名单。</summary>
public sealed class GachaBannerInfo
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("category")] public string Category { get; set; } = "";
    [JsonPropertyName("icon")] public string Icon { get; set; } = "";
    [JsonPropertyName("updated")] public string Updated { get; set; } = "";
    [JsonPropertyName("up5")] public List<GachaUpInfo> Up5 { get; set; } = [];
    [JsonPropertyName("up4")] public List<GachaUpInfo> Up4 { get; set; } = [];
}

/// <summary>
/// 自动读取到的卡池目录（data/gacha/settings/banner-catalog.json）。
/// assets/gacha/mappings.json 是随程序附带的离线静态表（只含第一期池名）；
/// 卡池轮换后新一期池名（如「一刃入鞘」）由采集时从游戏观测界面 OCR 读取并记录在这里，
/// 既用于补全 GachaMappings（池名纠错 / 池名反推分类），也用于在抽卡分析页展示当前卡池名称与截图图标。
/// </summary>
public sealed class GachaBannerCatalog
{
    public const int MaxEntries = 40;
    /// <summary>
    /// 还没经过观测主界面读到类别徽标、但先从概率说明页同步到 UP 数据的新卡池，类别先用这个占位；
    /// 下次在主界面读到类别徽标时由 Note(...) 更新为真实类别（已同步的 UP 名单保留）。
    /// </summary>
    public const string PendingCategory = "待确认";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    [JsonPropertyName("pools")] public List<GachaBannerInfo> Pools { get; set; } = [];

    public static GachaBannerCatalog Load(string path)
    {
        try
        {
            if (!File.Exists(path)) return new GachaBannerCatalog();
            var catalog = JsonSerializer.Deserialize<GachaBannerCatalog>(File.ReadAllText(path), JsonOptions) ?? new GachaBannerCatalog();
            catalog.Pools ??= [];
            catalog.Pools.RemoveAll(pool => pool is null || string.IsNullOrWhiteSpace(pool.Name) || string.IsNullOrWhiteSpace(pool.Category));
            foreach (var pool in catalog.Pools)
            {
                pool.Up5 ??= [];
                pool.Up4 ??= [];
                pool.Up5.RemoveAll(up => up is null || string.IsNullOrWhiteSpace(up.Name));
                pool.Up4.RemoveAll(up => up is null || string.IsNullOrWhiteSpace(up.Name));
            }
            return catalog;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // 目录文件损坏时按空目录处理：不影响已有档案与本次采集，采集成功后会重写。
            return new GachaBannerCatalog();
        }
    }

    /// <summary>按池名查找已有条目。</summary>
    public GachaBannerInfo? Find(string? name)
    {
        var key = (name ?? "").Trim();
        return key.Length == 0 ? null : Pools.FirstOrDefault(pool => string.Equals(pool.Name, key, StringComparison.Ordinal));
    }

    /// <summary>
    /// 记录/更新一个卡池（同名的旧条目先移除并放到最前，表示最近一次读取）。
    /// 保留该池已同步的「概率提升对象」UP 名单（不因重新读取卡池而丢失）。
    /// </summary>
    public GachaBannerInfo Note(string name, string category, string icon, string updated)
    {
        name = (name ?? "").Trim();
        category = (category ?? "").Trim();
        var old = Find(name);
        Pools.RemoveAll(pool => string.Equals(pool.Name, name, StringComparison.Ordinal));
        var info = new GachaBannerInfo { Name = name, Category = category, Icon = icon ?? "", Updated = updated ?? "" };
        if (old is not null)
        {
            info.Up5 = old.Up5 ?? [];
            info.Up4 = old.Up4 ?? [];
        }
        Pools.Insert(0, info);
        if (Pools.Count > MaxEntries) Pools.RemoveRange(MaxEntries, Pools.Count - MaxEntries);
        return info;
    }

    /// <summary>写入概率说明页读到的 UP 名单（池条目必须已存在；不修改既有的图标 / 类别）。找不到条目返回 null。</summary>
    public GachaBannerInfo? NoteProbability(string name, IReadOnlyList<GachaUpInfo> up5, IReadOnlyList<GachaUpInfo> up4, string updated)
    {
        var info = Find(name);
        if (info is null) return null;
        info.Up5 = [.. up5];
        info.Up4 = [.. up4];
        if (!string.IsNullOrEmpty(updated)) info.Updated = updated;
        return info;
    }

    public void Save(string path)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(this, JsonOptions));
        File.Move(temp, path, true);
    }
}
