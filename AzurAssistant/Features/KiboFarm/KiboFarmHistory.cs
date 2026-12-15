using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AzurAssistant.Features.KiboFarm;

/// <summary>单只奇波在星临图志扫描之后的累计速刷增量记录。</summary>
public sealed record KiboFarmHistoryEntry(
    int AddedCasts,
    DateTimeOffset UpdatedAt);

/// <summary>速刷历史快照（独立于星临图志扫描文件，单独保存并整体覆盖）。</summary>
public sealed record KiboFarmHistorySnapshot(
    int SchemaVersion,
    DateTimeOffset? AtlasScannedAt,
    DateTimeOffset UpdatedAt,
    Dictionary<string, KiboFarmHistoryEntry> Records)
{
    public const int CurrentSchema = 1;
}

/// <summary>速刷历史存储（单一 JSON 文件 `data/kibo-farm-history.json`，原子覆盖写入）。</summary>
public sealed class KiboFarmHistoryStore(string path)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly object _gate = new();
    public string FilePath { get; } = Path.GetFullPath(path);
    public string? Error { get; private set; }

    public KiboFarmHistorySnapshot? Load()
    {
        lock (_gate)
        {
            Error = null;
            if (!File.Exists(FilePath)) return null;
            try
            {
                var snapshot = JsonSerializer.Deserialize<KiboFarmHistorySnapshot>(File.ReadAllText(FilePath), JsonOptions);
                if (snapshot is null)
                {
                    Error = "速刷历史记录文件为空。";
                    return null;
                }
                return snapshot;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                Error = $"读取速刷历史记录失败：{ex.Message}";
                return null;
            }
        }
    }

    public bool Save(KiboFarmHistorySnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        lock (_gate)
        {
            Error = null;
            var dir = Path.GetDirectoryName(FilePath)!;
            var temp = FilePath + ".tmp";
            try
            {
                Directory.CreateDirectory(dir);
                File.WriteAllText(temp, JsonSerializer.Serialize(snapshot, JsonOptions));
                File.Move(temp, FilePath, overwrite: true);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                Error = $"保存速刷历史记录失败：{ex.Message}";
                try { if (File.Exists(temp)) File.Delete(temp); } catch { /* ignore cleanup failure */ }
                return false;
            }
        }
    }
}
