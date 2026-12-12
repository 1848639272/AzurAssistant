using System.IO;
using AzurAssistant.Features.BossFarm;

namespace AzurAssistant.UI;

/// <summary>
/// 每日 Boss 速刷的界面入口：点位勾选、启动与停止，以及两个记录工具（战位 / 地图点位）。
/// 点位坐标还没录全时只提示不启动，避免跑到一半才失败。
/// </summary>
public sealed partial class MainViewModel
{
    /// <summary>点位清单：界面直接绑这一份；配置读不出来时留空并记下原因，不让主窗口起不来。</summary>
    public IReadOnlyList<BossFarmPoint> BossPoints { get; } = LoadBossPoints();

    private static string _bossPointsError = "";

    private static IReadOnlyList<BossFarmPoint> LoadBossPoints()
    {
        try { return BossFarmPoints.Load(); }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            _bossPointsError = "Boss 点位配置读取失败：" + ex.Message;
            return [];
        }
    }

    public string BossMessage { get; private set; } = "按 黄 → 红 → 蓝 顺序，每个点打满当日剩余次数；红色和蓝色有入场动画会自动跳过。";

    public bool CanRunBossFarm => automation is not null;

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
        Notify(nameof(CanRunBossFarm));
    }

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
            ? BossPoints.OrderBy(p => p.Priority).ToList()
            : BossPoints.Where(p => ids.Contains(p.Id, StringComparer.OrdinalIgnoreCase))
                .OrderBy(p => p.Priority).ToList();
        if (picked.Count == 0)
        {
            SetBossMessage("没有勾选任何 Boss 点位，请先勾选至少一个。");
            return;
        }
        var unrecorded = picked.Where(p => !p.HasCoordinates).Select(p => p.Name).ToList();
        if (unrecorded.Count > 0)
        {
            SetBossMessage($"这些点位还没录地图坐标：{string.Join("、", unrecorded)}。请先点「记录地图点位」在地图上逐个点一下。");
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

    /// <summary>记录战位：站在要开打的位置启动，程序记下当前地图坐标。</summary>
    public void RunBossRecorder(string? label) => SetBossMessage(
        automation?.StartBossRecorder(label) == true
            ? "已开始记录：请站在战位上不要移动，稍等日志出现「已记录」。"
            : "无法启动记录，请先停止其它任务。");
}
