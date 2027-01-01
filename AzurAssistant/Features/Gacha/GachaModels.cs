using System.Text.Json.Serialization;

namespace AzurAssistant.Features.Gacha;

/// <summary>
/// 抽卡分析（移植自开源项目 33kurumi/AP-Url 的分析口径，MIT）。
/// 字段名沿用 AP-Url 的 records.json，便于直接读取它导出的本地档案。
/// </summary>
public sealed class GachaRecord
{
    [JsonPropertyName("pool_category")] public string PoolCategory { get; set; } = "";
    [JsonPropertyName("time")] public string Time { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("type")] public string Type { get; set; } = "";
    [JsonPropertyName("stars")] public int Stars { get; set; }
    [JsonPropertyName("pool_name")] public string PoolName { get; set; } = "";
    [JsonPropertyName("page")] public int Page { get; set; }
    [JsonPropertyName("row")] public int Row { get; set; }
    [JsonPropertyName("raw_name")] public string RawName { get; set; } = "";
    [JsonPropertyName("suspect")] public bool Suspect { get; set; }
    [JsonPropertyName("source")] public string Source { get; set; } = "json";
    [JsonPropertyName("position_verified")] public bool PositionVerified { get; set; }
    [JsonPropertyName("draw_index")] public int DrawIndex { get; set; }
    [JsonPropertyName("gold_conflict")] public bool GoldConflict { get; set; }
    [JsonPropertyName("rarity_unverified")] public bool RarityUnverified { get; set; }
    [JsonPropertyName("ocr_confidence")] public double OcrConfidence { get; set; } = 1.0;
    [JsonPropertyName("ocr_retries")] public int OcrRetries { get; set; }

    /// <summary>与 AP-Url 相同的指纹：时间 | 类型 | 名称 | 星级，用于增量导入去重。</summary>
    [JsonIgnore]
    public string Fingerprint => $"{Time}|{Type}|{Name}|{Stars}";

    /// <summary>星级有可靠证据（3/4/5 且没有被标记冲突或未核验）。</summary>
    [JsonIgnore]
    public bool KnownRarity => Stars is 3 or 4 or 5 && !GoldConflict && !RarityUnverified;

    [JsonIgnore]
    public DateTime? ParsedTime => DateTime.TryParseExact(Time, "yyyy-MM-dd HH:mm",
        System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var value) ? value : null;
}

/// <summary>一次识别扫描留下的质量状态（AP-Url scan_results 的每池条目）；只用于判断出金区间是否可信。</summary>
public sealed class GachaScanStatus
{
    [JsonPropertyName("complete")] public bool Complete { get; set; }
    [JsonPropertyName("view")] public string View { get; set; } = "";
    [JsonPropertyName("history_start_known")] public bool HistoryStartKnown { get; set; } = true;
    /// <summary>最近一次 OCR/导入留下的停止原因（last_page / overlap / empty / page_gap 等），便于诊断未完整扫描。</summary>
    [JsonPropertyName("reason")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Reason { get; set; }
}

public sealed class GachaArchive
{
    [JsonPropertyName("schema")] public string Schema { get; set; } = "azur-assistant-gacha";
    [JsonPropertyName("schema_version")] public int SchemaVersion { get; set; } = 1;
    [JsonPropertyName("uid")] public string Uid { get; set; } = "";
    [JsonPropertyName("exported_at")] public string ExportedAt { get; set; } = "";
    [JsonPropertyName("records")] public List<GachaRecord> Records { get; set; } = [];
    [JsonPropertyName("scan_results")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, GachaScanStatus>? ScanResults { get; set; }
    [JsonPropertyName("scan_preview")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ScanPreview { get; set; }
}

public static class GachaCategories
{
    /// <summary>左侧五个分类，顺序即 AP-Url / 游戏内从上到下。</summary>
    public static readonly IReadOnlyList<string> All = ["弦定观测", "羁点观测", "新手观测", "角色常驻", "灵子常驻"];
}

public sealed record GachaImportOutcome(int Added, int AlreadyPresent, int Total, IReadOnlyList<string> Errors);

public sealed record GachaImportPreview(string Uid, List<GachaRecord> Rows, List<string> Errors);
