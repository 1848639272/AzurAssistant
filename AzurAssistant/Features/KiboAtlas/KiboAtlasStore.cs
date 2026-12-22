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
                // 旧快照里被 OCR 截断的标题名（如「怯影之翼」只记成「怯」）按技能文本里的全名补全，
                // 这样速刷读到的完整名字、进度统计和未完成名单都能对上同一只奇波。
                var entries = snapshot.Entries.Select(KiboAtlasParser.WithFullSkillName).ToArray();
                if (entries.Length != snapshot.Entries.Count || entries.Where((e, i) => !ReferenceEquals(e, snapshot.Entries[i])).Any())
                    snapshot = snapshot with { Entries = entries };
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
