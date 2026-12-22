using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AzurAssistant.Features.Gacha;

/// <summary>
/// JSON 抽卡记录导入：字段适配移植自 AP-Url 的 importer.py（支持 records / list / data / 按卡池分组等包裹结构，
/// 兼容 AP-Url 的 records.json 与 json-import-example 的写法），并沿用其「指纹计数」增量合并去重。
/// </summary>
public static partial class GachaImporter
{
    private sealed class ImportException(string message) : Exception(message);

    [GeneratedRegex(@"\(\s*([0-9]+)\s*星\s*\)")]
    private static partial Regex StarSuffixPattern();

    [GeneratedRegex(@"^(?:20\d{2})[-/.年](\d{1,2})[-/.月](\d{1,2})[日\sT]+(\d{1,2}):(\d{2})")]
    private static partial Regex CompactTimePattern();

    [GeneratedRegex(@"(Z|[+-]\d{2}:?\d{2})$")]
    private static partial Regex OffsetSuffixPattern();

    [GeneratedRegex(@"^\d{1,32}$")]
    private static partial Regex UidDigitsPattern();

    private sealed record RawRow(JsonElement Element, string ForcedCategory);
    private static readonly string[] NameKeys = ["name", "item_name", "character", "名称", "角色名"];
    private static readonly string[] ContainerKeys = ["records", "list", "items", "data", "result", "gacha_records", "抽卡记录"];

    public static GachaImportPreview Parse(string json, GachaMappings mappings, string targetUid = "", string defaultCategory = "")
    {
        ArgumentNullException.ThrowIfNull(json);
        ArgumentNullException.ThrowIfNull(mappings);
        var errors = new List<string>();
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            errors.Add($"JSON 解析失败：{ex.Message}");
            return new GachaImportPreview("", [], errors);
        }
        using (document)
        {
            List<RawRow> raw;
            string sourceUid;
            try
            {
                (raw, sourceUid) = Extract(document.RootElement);
            }
            catch (ImportException ex)
            {
                errors.Add(ex.Message);
                return new GachaImportPreview("", [], errors);
            }

            string uid;
            try
            {
                uid = string.IsNullOrWhiteSpace(targetUid) ? ValidUid(sourceUid) : ValidUid(targetUid);
            }
            catch (ImportException ex)
            {
                errors.Add(ex.Message);
                return new GachaImportPreview("", [], errors);
            }
            if (sourceUid.Length > 0 && uid != sourceUid)
            {
                errors.Add($"文件 UID {sourceUid} 与目标 UID {uid} 不一致，请切换到文件账号");
                return new GachaImportPreview(uid, [], errors);
            }
            if (raw.Count > 100000)
            {
                errors.Add("单次最多导入 100000 条，请拆分文件");
                return new GachaImportPreview(uid, [], errors);
            }

            var rows = new List<GachaRecord>();
            for (var index = 0; index < raw.Count; index++)
            {
                try
                {
                    var record = Normalize(raw[index].Element, mappings, uid, defaultCategory, raw[index].ForcedCategory);
                    var count = ParseCount(raw[index].Element);
                    if (rows.Count + count > 100000)
                        throw new ImportException("导入总量不超过 100000 条");
                    for (var i = 0; i < count; i++)
                        rows.Add(Clone(record));
                }
                catch (Exception ex) when (ex is ImportException or FormatException or OverflowException)
                {
                    errors.Add($"第 {index + 1} 条：{ex.Message}");
                }
            }
            return new GachaImportPreview(uid, rows, errors);
        }
    }

    /// <summary>同一进程内串行执行档案合并/保存，避免 OCR 采集、AP-Url 同步与手选导入互相覆盖。</summary>
    internal static readonly object MergeGate = new();

    /// <summary>把导入的行按 AP-Url 的指纹计数合并进档案：同池同指纹（时间|类型|名称|星级）先抵消旧记录，其余为新记录。</summary>
    public static GachaImportOutcome Merge(GachaStore store, string uid, IReadOnlyList<GachaRecord> rows, DateTimeOffset? now = null,
        bool persist = true)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(rows);
        uid = GachaStore.NormalizeUid(uid);
        lock (MergeGate)
        {
            return MergeCore(store, uid, rows, now, persist, out _);
        }
    }

    /// <summary>与 Merge 相同，但不落盘并把合并后的档案交回调用方；调用方须持有 <see cref="MergeGate"/> 统一保存。</summary>
    internal static GachaImportOutcome MergeInto(GachaStore store, string uid, IReadOnlyList<GachaRecord> rows,
        out GachaArchive archive, DateTimeOffset? now = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(rows);
        uid = GachaStore.NormalizeUid(uid);
        lock (MergeGate)
        {
            return MergeCore(store, uid, rows, now, persist: false, out archive);
        }
    }

    private static GachaImportOutcome MergeCore(GachaStore store, string uid, IReadOnlyList<GachaRecord> rows,
        DateTimeOffset? now, bool persist, out GachaArchive archive)
    {
        if (rows.Count == 0)
        {
            archive = store.Load(uid);
            return new GachaImportOutcome(0, 0, archive.Records.Count, []);
        }
        archive = store.Load(uid);
        var old = archive.Records;
        var fresh = new List<GachaRecord>();
        var skipped = 0;
        var order = new List<string>();
        var grouped = new Dictionary<string, List<GachaRecord>>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (!grouped.TryGetValue(row.PoolCategory, out var list))
            {
                grouped[row.PoolCategory] = list = [];
                order.Add(row.PoolCategory);
            }
            list.Add(row);
        }
        foreach (var pool in order)
        {
            var budget = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var record in old)
            {
                if (record.PoolCategory != pool) continue;
                var key = record.Fingerprint;
                budget[key] = budget.GetValueOrDefault(key) + 1;
            }
            foreach (var row in grouped[pool])
            {
                var key = row.Fingerprint;
                if (budget.GetValueOrDefault(key) > 0)
                {
                    budget[key]--;
                    skipped++;
                    continue;
                }
                fresh.Add(row);
            }
        }
        if (fresh.Count > 0)
        {
            archive.Records = [.. fresh, .. old];
            archive.Uid = uid;
            archive.ExportedAt = (now ?? DateTimeOffset.Now).ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);
            if (persist) store.Save(archive, uid);
        }
        return new GachaImportOutcome(fresh.Count, skipped, archive.Records.Count, []);
    }

    private static (List<RawRow> Rows, string Uid) Extract(JsonElement payload)
    {
        switch (payload.ValueKind)
        {
            case JsonValueKind.Array:
            {
                var rows = new List<RawRow>();
                var uids = new HashSet<string>(StringComparer.Ordinal);
                foreach (var item in payload.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var uid = Pick(item, "uid", "UID");
                    if (!string.IsNullOrWhiteSpace(uid)) uids.Add(ValidUid(uid));
                    rows.Add(new RawRow(item, ""));
                }
                if (uids.Count > 1) throw new ImportException("记录数组包含多个不同 UID，请分账号导入");
                return (rows, uids.FirstOrDefault() ?? "");
            }
            case JsonValueKind.Object:
            {
                var info = payload.TryGetProperty("info", out var infoElement) && infoElement.ValueKind == JsonValueKind.Object ? infoElement : default;
                var uid = Pick(payload, "uid", "UID", "账号");
                if (string.IsNullOrWhiteSpace(uid) && info.ValueKind == JsonValueKind.Object)
                    uid = Pick(info, "uid", "UID");
                uid = string.IsNullOrWhiteSpace(uid) ? "" : ValidUid(uid);
                foreach (var nameKey in NameKeys)
                    if (TryGetProperty(payload, nameKey, out _))
                        return ([new RawRow(payload, "")], uid);
                foreach (var containerKey in ContainerKeys)
                {
                    if (!TryGetProperty(payload, containerKey, out var child) || child.ValueKind == JsonValueKind.Null) continue;
                    var (rows, childUid) = Extract(child);
                    if (uid.Length > 0 && childUid.Length > 0 && uid != childUid)
                        throw new ImportException("文件包含多个不同 UID，不能混合导入");
                    return (rows, uid.Length > 0 ? uid : childUid);
                }
                var grouped = new List<RawRow>();
                foreach (var property in payload.EnumerateObject())
                {
                    if (property.Value.ValueKind != JsonValueKind.Array) continue;
                    foreach (var item in property.Value.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object) continue;
                        // 顶层键名（如「弦定观测」）作为没有分类字段的行的默认卡池分类。
                        grouped.Add(new RawRow(item, property.Name));
                    }
                }
                if (grouped.Count > 0) return (grouped, uid);
                throw new ImportException("没有找到记录数组；支持 records / list / data 等字段");
            }
            default:
                throw new ImportException("JSON 顶层应为对象或记录数组");
        }
    }

    private static GachaRecord Normalize(JsonElement entry, GachaMappings mappings, string uid, string defaultCategory, string forcedCategory = "")
    {
        if (entry.ValueKind != JsonValueKind.Object) throw new ImportException("记录应为 JSON 对象");
        var rowUid = Pick(entry, "uid", "UID");
        if (rowUid.Length > 0 && uid.Length > 0 && rowUid != uid) throw new ImportException("行 UID 与导入账号不一致");
        var rawName = NormalizeWidth(Pick(entry, "name", "item_name", "character", "名称", "角色名")).Trim();
        var (name, suffixStars) = SplitStars(rawName);
        if (name.Length == 0) throw new ImportException("缺少名称");

        var starText = Pick(entry, "stars", "rank_type", "rarity", "星级", "稀有度");
        var stars = starText.Length > 0 ? ParseStars(starText)
            : suffixStars is 3 or 4 or 5 ? suffixStars
            : mappings.ItemStars(name);
        if (stars is not (3 or 4 or 5)) throw new ImportException("星级必须是 3、4、5 或 R/SR/SSR");

        var poolName = Pick(entry, "pool_name", "banner_name", "卡池名称", "卡池").Trim();
        var category = Pick(entry, "pool_category", "category", "gacha_type", "卡池分类", "分类", "卡池类型");
        category = category.Length > 0 ? category.Trim() : forcedCategory.Trim().Length > 0 ? forcedCategory.Trim() : defaultCategory.Trim();
        if (mappings.IsCategory(category))
        {
            // 已经是五个分类之一。
        }
        else if (int.TryParse(category, out var categoryId) && mappings.CategoryForId(categoryId) is { } mapped)
        {
            category = mapped;
        }
        else if (mappings.CategoryForPoolName(poolName.Length > 0 ? poolName : category) is { } viaPool)
        {
            category = viaPool;
        }
        else
        {
            throw new ImportException("缺少或未知卡池分类，请在预览中指定默认分类");
        }

        var type = Pick(entry, "type", "item_type", "类型").Trim();
        if (type.Length == 0) type = mappings.LooksLikeCharacter(name) ? "角色" : "灵子";

        var time = ParseTime(Pick(entry, "time", "timestamp", "datetime", "date", "抽卡时间", "时间"))
            ?? throw new ImportException("无法识别时间，示例：2026-11-28 02:48");
        var page = ParseOptionalInt(Pick(entry, "page", "页码"));
        var row = ParseOptionalInt(Pick(entry, "row", "行号"));

        return new GachaRecord
        {
            PoolCategory = category,
            Time = time,
            Name = name,
            Type = type,
            Stars = stars,
            PoolName = poolName.Length > 0 ? poolName : mappings.PoolForCategory(category),
            Page = page,
            Row = row,
            RawName = rawName,
            Suspect = !mappings.IsKnownItem(name),
            Source = "json",
        };
    }

    private static GachaRecord Clone(GachaRecord source) => new()
    {
        PoolCategory = source.PoolCategory, Time = source.Time, Name = source.Name, Type = source.Type,
        Stars = source.Stars, PoolName = source.PoolName, Page = source.Page, Row = source.Row,
        RawName = source.RawName, Suspect = source.Suspect, Source = source.Source,
        PositionVerified = source.PositionVerified, DrawIndex = source.DrawIndex,
        GoldConflict = source.GoldConflict, RarityUnverified = source.RarityUnverified,
        OcrConfidence = source.OcrConfidence, OcrRetries = source.OcrRetries,
    };

    private static int ParseCount(JsonElement entry)
    {
        var text = Pick(entry, "count", "quantity", "数量");
        if (text.Length == 0) return 1;
        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var count) || count is < 1 or > 1000)
            throw new ImportException("单项数量需为 1～1000");
        return count;
    }

    private static int ParseOptionalInt(string text) =>
        int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : 0;

    internal static (string Name, int Stars) SplitStars(string text)
    {
        var normalized = NormalizeWidth(text).Trim();
        var match = StarSuffixPattern().Match(normalized);
        var stars = match.Success && int.TryParse(match.Groups[1].Value, out var value) ? value : 0;
        var name = match.Success ? StarSuffixPattern().Replace(normalized, "") : normalized;
        return (name.Trim(), stars);
    }

    internal static int ParseStars(string value)
    {
        var text = NormalizeWidth(value).Trim().ToUpperInvariant();
        switch (text)
        {
            case "SSR": return 5;
            case "SR": return 4;
            case "R": return 3;
        }
        if (text.Length > 0 && text.All(c => c is '★' or '⭐')) return text.Length;
        var digits = text.Replace("星", "").Replace("★", "").Replace("⭐", "");
        if (int.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out var stars) && stars is 3 or 4 or 5) return stars;
        throw new ImportException("星级必须是 3、4、5 或 R/SR/SSR");
    }

    internal static string? ParseTime(string value)
    {
        var text = NormalizeWidth(value).Trim();
        if (text.Length is 10 or 13 && text.All(char.IsDigit))
        {
            var stamp = long.Parse(text, CultureInfo.InvariantCulture);
            var dto = text.Length == 13
                ? DateTimeOffset.FromUnixTimeMilliseconds(stamp)
                : DateTimeOffset.FromUnixTimeSeconds(stamp);
            return dto.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        }
        if (OffsetSuffixPattern().IsMatch(text))
        {
            if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var withOffset))
                return withOffset.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        }
        else if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var plain))
        {
            return plain.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        }
        var match = CompactTimePattern().Match(text);
        if (match.Success
            && int.TryParse(match.Groups[1].Value, out var month)
            && int.TryParse(match.Groups[2].Value, out var day)
            && int.TryParse(match.Groups[3].Value, out var hour)
            && int.TryParse(match.Groups[4].Value, out var minute)
            && int.TryParse(text[..4], out var year))
        {
            try
            {
                return new DateTime(year, month, day, hour, minute, 0).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            }
            catch (ArgumentOutOfRangeException) { return null; }
        }
        return null;
    }

    private static string ValidUid(string? uid)
    {
        var text = (uid ?? "").Trim();
        if (text.Length > 0 && !UidDigitsPattern().IsMatch(text)) throw new ImportException("UID 只能包含 1～32 位数字");
        return text;
    }

    internal static string NormalizeWidth(string text) => text.Normalize(NormalizationForm.FormKC);

    private static string Pick(JsonElement row, params string[] keys)
    {
        if (row.ValueKind != JsonValueKind.Object) return "";
        foreach (var key in keys)
        {
            if (!TryGetProperty(row, key, out var value)) continue;
            var text = value.ValueKind switch
            {
                JsonValueKind.String => value.GetString() ?? "",
                JsonValueKind.Number => value.GetRawText(),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                _ => "",
            };
            if (!string.IsNullOrWhiteSpace(text)) return text;
        }
        return "";
    }

    private static bool TryGetProperty(JsonElement row, string key, out JsonElement value)
    {
        var target = FoldKey(key);
        foreach (var property in row.EnumerateObject())
        {
            if (FoldKey(property.Name) != target) continue;
            value = property.Value;
            return true;
        }
        value = default;
        return false;
    }

    private static string FoldKey(string key)
    {
        var builder = new StringBuilder(key.Length);
        foreach (var ch in key)
            if (ch is not ('_' or ' ' or '-' or '　')) builder.Append(char.ToLowerInvariant(ch));
        return builder.ToString();
    }
}
