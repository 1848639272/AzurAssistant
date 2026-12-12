using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Threading;
using AzurAssistant.Features.BossFarm;

namespace AzurAssistant.UI;

/// <summary>卡片里的一行：一只 Boss 的名字、颜色和坐标状态。</summary>
public sealed record BossPointRow(string Id, string Label, string Status, bool Recorded);

/// <summary>
/// 每日 Boss 速刷的界面入口：逐只录地图点位、录战位、启动与停止。
/// 点位清单每 2 秒对照一次 points.json，所以录完一只那张行会自己变成「已录」。
/// </summary>
public sealed partial class MainViewModel
{
    private readonly ObservableCollection<BossPointRow> _bossRows = [];
    private IReadOnlyList<BossFarmPoint> _bossPoints = [];
    private string _bossSignature = "";
    private string _bossPointsError = "";
    private bool _bossRowsLoaded;
    private DispatcherTimer? _bossTimer;

    /// <summary>点位清单（黄 → 红 → 蓝，就是运行顺序）；界面直接绑这一份。</summary>
    public ObservableCollection<BossPointRow> BossPointRows
    {
        get
        {
            if (!_bossRowsLoaded)
            {
                _bossRowsLoaded = true;
                RefreshBossRows();
                // 记录是后台任务，界面靠定时重读配置来反映"这只已录"。
                _bossTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
                _bossTimer.Tick += (_, _) => RefreshBossRows();
                _bossTimer.Start();
            }
            return _bossRows;
        }
    }

    public string BossMessage { get; private set; } = "按 黄 → 红 → 蓝 顺序，每个点打满当日剩余次数；红色和蓝色有入场动画会自动跳过。";

    public bool CanRunBossFarm => automation is not null;

    /// <summary>没有坐标的点位数量，给提示用。</summary>
    public int BossUnrecordedCount => _bossPoints.Count(p => !p.HasCoordinates);

    /// <summary>点位录制进度，例如「已录 3/27」。</summary>
    public string BossRecordSummary => _bossPoints.Count == 0
        ? "点位配置读取失败"
        : $"已录 {_bossPoints.Count(p => p.HasCoordinates)}/{_bossPoints.Count}";

    /// <summary>当前勾选的点位 Id 串（逗号分隔），留空表示全部。</summary>
    public string BossPointIds
    {
        get => Settings.BossPointIds;
        set
        {
            var text = (value ?? "").Trim();
            if (Settings.BossPointIds == text) return;
            SaveSettings(Settings with { BossPointIds = text });
            Notify(nameof(BossPointIds));
        }
    }

    private void SetBossMessage(string message)
    {
        BossMessage = message;
        Notify(nameof(BossMessage));
    }

    /// <summary>重读 points.json；只有坐标真的变了才重建列表，避免每 2 秒闪一下。</summary>
    private void RefreshBossRows()
    {
        IReadOnlyList<BossFarmPoint> points;
        try { points = BossFarmPoints.Load(); }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            if (_bossPointsError.Length > 0) return;
            _bossPointsError = "Boss 点位配置读取失败：" + ex.Message;
            _bossRows.Clear();
            _bossRows.Add(new BossPointRow("", "配置读取失败", _bossPointsError, false));
            Notify(nameof(BossRecordSummary));
            return;
        }
        _bossPointsError = "";
        var ordered = points.OrderBy(p => p.Priority).ThenBy(p => p.Id, StringComparer.Ordinal).ToList();
        var signature = string.Join("|", ordered.Select(p => $"{p.Id}:{p.X:0}:{p.Y:0}"));
        if (signature == _bossSignature) return;
        _bossSignature = signature;
        _bossPoints = ordered;
        _bossRows.Clear();
        for (var i = 0; i < ordered.Count; i++)
        {
            var point = ordered[i];
            _bossRows.Add(new BossPointRow(point.Id, $"{i + 1}. {ColorLabel(point.Color)} {point.Name}",
                point.HasCoordinates ? $"已录 X={point.X:0} Y={point.Y:0}" : "未录", point.HasCoordinates));
        }
        Notify(nameof(BossRecordSummary));
        Notify(nameof(BossUnrecordedCount));
    }

    private static string ColorLabel(string color) => color switch
    {
        "yellow" => "黄",
        "red" => "红",
        "blue" => "蓝",
        _ => "？",
    };

    /// <summary>逐只录地图点位：<paramref name="pointId"/> 就是那只 Boss 的 Id。</summary>
    public void RecordBossPoint(string pointId)
    {
        var point = _bossPoints.FirstOrDefault(p => p.Id == pointId);
        SetBossMessage(automation?.StartBossRecorder(pointId) == true
            ? $"正在等「{point?.Name ?? pointId}」：请按 M 打开地图，把鼠标停在它的图标上别动，停稳就自动写回配置。"
            : "无法启动记录，请先停止其它任务。");
    }

    /// <summary>录战位：站在要开打的位置启动，记下当前所在坐标。</summary>
    public void RecordBossSpot() => SetBossMessage(
        automation?.StartBossRecorder("spot") == true
            ? "已开始记录战位：站在要开打的位置不要移动，稍等日志出现「记录成功」。"
            : "无法启动记录，请先停止其它任务。");

    /// <summary>启动速刷：先拦下"没勾选"和"坐标没录"两种必然失败的情况。</summary>
    public void RunBossFarm()
    {
        if (_bossPointsError.Length > 0)
        {
            SetBossMessage(_bossPointsError);
            return;
        }
        // 这里只做"有没有勾选、坐标有没有录"的粗筛，地图与传送点的严格校验留给启动时做。
        var ids = (Settings.BossPointIds ?? "").Split([',', '，', ' ', ';'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var picked = ids.Length == 0
            ? _bossPoints.ToList()
            : _bossPoints.Where(p => ids.Contains(p.Id, StringComparer.OrdinalIgnoreCase)).ToList();
        if (picked.Count == 0)
        {
            SetBossMessage("没有勾选任何 Boss 点位，请先勾选至少一个。");
            return;
        }
        var unrecorded = picked.Where(p => !p.HasCoordinates).Select(p => p.Name).ToList();
        if (unrecorded.Count > 0)
        {
            SetBossMessage($"这些点位还没录地图坐标：{string.Join("、", unrecorded)}。请在列表里挨个点「录制」。");
            return;
        }
        SetBossMessage(automation?.StartBossFarm() == true
            ? $"正在运行每日 Boss 速刷，共 {picked.Count} 个点位。"
            : "无法启动速刷，请先停止其它任务。");
    }

    public void StopBossFarm()
    {
        if (automation?.StopAsync() is not { } stop) return;
        _ = stop;
        SetBossMessage("已请求停止。");
    }
}
