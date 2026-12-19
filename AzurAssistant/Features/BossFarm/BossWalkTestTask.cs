using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;

namespace AzurAssistant.Features.BossFarm;

/// <summary>
/// 只测走位：对着一个已录坐标的点位，做「上坐骑 → 对准 → 飞过去 → 下坐骑」，不传送、不打怪。
/// 一分钟内就能看出方向对不对、会不会冲过头，避免每次都要跑整条链路才发现问题。
/// </summary>
public sealed class BossWalkTestTask(INavigationRecognizer recognizer, string pointId) : IGameTask
{
    public string Id => "boss-walk-test";
    public string Name => "走位测试";

    public async Task<TaskResult> ExecuteAsync(TaskContext context, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var point = BossFarmPoints.Load().FirstOrDefault(p => string.Equals(p.Id, pointId, StringComparison.OrdinalIgnoreCase));
        if (point is null) return new(false, $"点位 {pointId} 不在 points.json 里。");
        if (!point.HasCoordinates) return new(false, $"点位 {point.Name} 还没录坐标，先录一次再测。");
        var map = recognizer.Maps.FirstOrDefault(m => m.Id == point.MapId);
        if (map is null) return new(false, $"点位 {point.Name} 的地图 {point.MapId} 不在导航目录里。");
        var target = map.Position(point.X, point.Y);
        context.Log($"走位测试：目标「{point.Name}」 ({point.X:0}, {point.Y:0})");
        try
        {
            // 走位测试要按真实流程来：先传送到这个点位的传统节点，再走最后一段。
            // 实测长距离横穿城镇地形走不动（代码库没有寻路，只有"直线走 + 撞墙跳"），
            // 真实流程里这一段只有几十到几百像素。
            if (!string.IsNullOrWhiteSpace(point.TeleportId))
            {
                context.Log($"先传送到 {point.TeleportId}，再走最后一段");
                await new MapTeleporter(context, recognizer, new NavigationSession(context, recognizer))
                    .RunAsync(point.MapId, point.TeleportId, token);
            }
            await new BossFarmTask(recognizer, [point]).WalkOnlyAsync(map, target, context, token);
        }
        catch (NavigationException ex)
        {
            return new(false, "走位测试失败：" + ex.Message);
        }
        var session = new NavigationSession(context, recognizer);
        var world = await session.PrepareRouteAsync(token, map.Id);
        var remaining = world.Position is { } arrived ? arrived.DistanceTo(target) : double.NaN;
        var text = double.IsNaN(remaining)
            ? $"走位测试结束：到了但读不到最终坐标（目标 {point.Name}）"
            : $"走位测试结束：距「{point.Name}」还剩 {remaining:F1}";
        context.Log(text);
        return new(true, text);
    }
}
