namespace AzurAssistant.Runtime;

/// <summary>运行时最近一次融合定位的结果快照（供界面只读展示）。</summary>
/// <param name="X">世界 x（米）。</param>
/// <param name="Y">世界 y（米，= 地面 + 离地高度）。</param>
/// <param name="Z">世界 z（米）。</param>
/// <param name="Yaw">朝向角（度，0 = 北，顺时针为正）。</param>
/// <param name="Pitch">俯仰角（度）。</param>
/// <param name="Height">离地高度（米）。</param>
/// <param name="Source">解算来源（例如"天际线+特征边"）。</param>
/// <param name="At">解算时刻（本地时间）。</param>
public sealed record LocalizationSnapshot(
    double X, double Y, double Z, double Yaw, double Pitch, double Height, string Source, DateTimeOffset At);

/// <summary>
/// 定位结果的单向出口：跟踪器往里写，界面只读。**界面不做任何本地解算**。
/// </summary>
/// <remarks>
/// 跟踪器活在任务上下文里，界面拿不到它的实例；用一个静态只读出口把最近一次结果递出来，
/// 页面只显示"运行时真实解出来的值"。没有结果时把原因（等坐标 / 被拒）一并带出来，
/// 免得界面只有一句"未定"却看不出卡在哪。
/// </remarks>
public static class LocalizationReadout
{
    private static readonly object Gate = new();
    private static LocalizationSnapshot? _current;
    private static string? _note;
    private static string? _mapId;

    /// <summary>最近一次成功的位姿；从未成功过时为 null。</summary>
    public static LocalizationSnapshot? Current
    {
        get { lock (Gate) return _current; }
    }

    /// <summary>最近一次解出位姿时用的地图 id（3D 地图的"自动"选项靠它选图）。</summary>
    public static string? MapId
    {
        get { lock (Gate) return _mapId; }
    }

    /// <summary>最近一次没有出解的原因（等小地图坐标 / 被拒 / 异常）。</summary>
    public static string? Note
    {
        get { lock (Gate) return _note; }
    }

    /// <summary>跟踪器确定当前地图时调用（供 3D 地图"自动"选项跟随）。</summary>
    public static void PublishMap(string mapId)
    {
        lock (Gate) _mapId = mapId;
    }

    /// <summary>跟踪器解出位姿时调用。</summary>
    public static void PublishPose(double x, double y, double z, double yaw, double pitch, double height, string source)
    {
        lock (Gate)
        {
            _current = new LocalizationSnapshot(x, y, z, yaw, pitch, height, source, DateTimeOffset.Now);
            _note = null;
        }
    }

    /// <summary>跟踪器没能解出位姿时调用（保留上一次成功的位姿，只更新原因）。</summary>
    public static void PublishNote(string note)
    {
        lock (Gate) _note = note;
    }

    /// <summary>会话结束/跟踪器释放时清空，避免界面显示过期位姿。</summary>
    public static void Clear()
    {
        lock (Gate)
        {
            _current = null;
            _note = null;
            _mapId = null;
        }
    }
}
