namespace AzurAssistant.Game.Navigation;

/// <summary>飞行卡墙后已离开受阻点（确认脱离）：把控制权交回上层（路线任务）下坐骑落地重置高度、重新起飞，
/// 再继续本次点位移动。不继承 NavigationException，避免被当作普通移动失败吞掉重试计数。</summary>
public sealed class FlightHeightResetRequested(string message, int step = -1, MapPosition? target = null)
    : Exception(message)
{
    /// <summary>本次成功脱离用的是飞行受阻序列的第几步（从 0 起）：上层据此做自动修正，下次到该点直接执行这一步。</summary>
    public int Step { get; } = step;
    /// <summary>本次移动的路线点位（自动修正的键）。</summary>
    public MapPosition? Target { get; } = target;
}

internal static class FlightGeometry
{
    internal const double FlightCruiseArrivalRadius = 30;
    private const double FlightCruiseStallPixels = 6, EscapeConfirmPixels = 15, EscapeProgressPixels = 25;
    internal static double MetersPerPixel(MapPosition position) => position.MapId switch
    {
        "101000" => 2500.0 / 8192,
        "200000" => 350.0 / 2048,
        _ => 2100.0 / 8192,
    };

    internal static bool ClearedCruiseObstacle(MapPosition blocked, MapPosition target, MapPosition fix, out bool passed)
    {
        passed = false;
        if (!blocked.SameMap(fix) || !blocked.SameMap(target)) return false;
        var initial = blocked.DistanceTo(target);
        if (initial <= FlightCruiseArrivalRadius) return false;
        var dx = (target.X - blocked.X) / initial;
        var dy = (target.Y - blocked.Y) / initial;
        var progress = (fix.X - blocked.X) * dx + (fix.Y - blocked.Y) * dy;
        var lateral = Math.Abs((fix.X - blocked.X) * dy - (fix.Y - blocked.Y) * dx);
        var distance = fix.DistanceTo(target);
        passed = progress >= initial && lateral <= FlightCruiseArrivalRadius;
        return passed || progress >= FlightCruiseStallPixels && distance <= FlightCruiseArrivalRadius
            || blocked.DistanceTo(fix) >= EscapeConfirmPixels && initial - distance >= EscapeProgressPixels;
    }
}
