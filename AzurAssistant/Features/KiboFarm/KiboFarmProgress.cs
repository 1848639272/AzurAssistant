using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AzurAssistant.Features.KiboFarm;

/// <summary>
/// 星临图志速刷的断点进度（独立 JSON 文件 `data/kibo-farm-progress.json`）。
/// 普通模式记录下一个未完成组的起始栏位与该组已完成轮次；
/// 图鉴过滤模式不记位置（小屋每页的奇波会变动），只记上一组正在刷的奇波名与已打轮次：
/// 实际进度是「图鉴快照 + 速刷历史（按奇波名累计次数）」，续跑时重新扫描栏位自动跳过已满的奇波。
/// 正常跑完或改了区间后不再匹配，任务会忽略并清掉这条记录。
/// </summary>
public sealed record KiboFarmProgress(
    int SchemaVersion,
    int StartPage,
    int StartSlot,
    int EndPage,
    int EndSlot,
    int Rounds,
    int GroupStartPage,
    int GroupStartSlot,
    int CompletedRoundsInGroup,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<string>? GroupNames = null,
    bool? AtlasFilterEnabled = null)
{
    public const int CurrentSchema = 3;

    /// <summary>只接续模式、区间和轮次都相同的断点；旧格式缺少模式信息，保守从头定位。</summary>
    public bool Matches(int startPage, int startSlot, int endPage, int endSlot, int rounds, bool atlasFilterEnabled)
    {
        if (SchemaVersion != CurrentSchema || AtlasFilterEnabled != atlasFilterEnabled) return false;
        if (StartPage != startPage || StartSlot != startSlot || EndPage != endPage || EndSlot != endSlot || Rounds != rounds)
            return false;
        if (CompletedRoundsInGroup < 0 || CompletedRoundsInGroup > rounds) return false;
        if (atlasFilterEnabled) return GroupStartPage == 0 && GroupStartSlot == 0;
        if (GroupStartPage is < 1 or > KiboFarmPlan.MaxPage || GroupStartSlot is < 1 or > KiboFarmPlan.SlotsPerPage)
            return false;
        var groupStart = new KiboFarmPlan.FarmSlot(GroupStartPage, GroupStartSlot).GlobalIndex;
        return groupStart >= new KiboFarmPlan.FarmSlot(startPage, startSlot).GlobalIndex
            && groupStart <= new KiboFarmPlan.FarmSlot(endPage, endSlot).GlobalIndex;
    }
}

/// <summary>速刷断点存储（原子覆盖写入，模型同 <see cref="KiboFarmHistoryStore"/>）。</summary>
public sealed class KiboFarmProgressStore(string path)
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

    public KiboFarmProgress? Load()
    {
        lock (_gate)
        {
            Error = null;
            if (!File.Exists(FilePath)) return null;
            try
            {
                var progress = JsonSerializer.Deserialize<KiboFarmProgress>(File.ReadAllText(FilePath), JsonOptions);
                if (progress is null)
                {
                    Error = "速刷断点文件为空。";
                    return null;
                }
                return progress;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                Error = $"读取速刷断点失败：{ex.Message}";
                return null;
            }
        }
    }

    public bool Save(KiboFarmProgress progress)
    {
        ArgumentNullException.ThrowIfNull(progress);
        lock (_gate)
        {
            Error = null;
            var dir = Path.GetDirectoryName(FilePath)!;
            var temp = FilePath + ".tmp";
            try
            {
                Directory.CreateDirectory(dir);
                File.WriteAllText(temp, JsonSerializer.Serialize(progress, JsonOptions));
                File.Move(temp, FilePath, overwrite: true);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                Error = $"保存速刷断点失败：{ex.Message}";
                try { if (File.Exists(temp)) File.Delete(temp); } catch { /* ignore cleanup failure */ }
                return false;
            }
        }
    }

    /// <summary>删除断点文件；文件本来就不存在也算成功。</summary>
    public bool Clear()
    {
        lock (_gate)
        {
            Error = null;
            try
            {
                if (File.Exists(FilePath)) File.Delete(FilePath);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Error = $"清除速刷断点失败：{ex.Message}";
                return false;
            }
        }
    }
}
