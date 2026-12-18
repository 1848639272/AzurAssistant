using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AzurAssistant.Features.KiboAtlas;

/// <summary>星临图志扫描结果持久化存储（单一 JSON 文件，原子写入）。</summary>
public sealed class KiboAtlasStore(string path)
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

    public KiboAtlasSnapshot? Load()
    {
        lock (_gate)
        {
            Error = null;
            if (!File.Exists(FilePath)) return null;
            try
            {
                var snapshot = JsonSerializer.Deserialize<KiboAtlasSnapshot>(File.ReadAllText(FilePath), JsonOptions);
                if (snapshot is null)
                {
                    Error = "星临图志记录文件为空。";
                    return null;
                }
                return snapshot;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                Error = $"读取星临图志记录失败：{ex.Message}";
                return null;
            }
        }
    }

    public bool Save(KiboAtlasSnapshot snapshot)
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
                Error = $"保存星临图志记录失败：{ex.Message}";
                try { if (File.Exists(temp)) File.Delete(temp); } catch { /* ignore cleanup failure */ }
                return false;
            }
        }
    }
}
