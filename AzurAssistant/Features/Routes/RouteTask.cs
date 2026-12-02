using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;
using AzurAssistant.Game.Interaction;

namespace AzurAssistant.Features.Routes;

public sealed class RouteTask(INavigationRecognizer recognizer, RouteDefinition route,
    Action<NavigationStatus> report, IPickupRecognizer? pickup = null, bool autoPickup = false, bool lastResortJump = false) : IGameTask
{
    public string Id => "route-run";
    public string Name => "运行路线 · " + route.Name;
    public async Task<TaskResult> ExecuteAsync(TaskContext context, CancellationToken token)
    {
        var firstMap = route.Validate(recognizer.Maps);
        var session = new NavigationSession(context, recognizer, o => report(new(o.Position, o.Frame.CapturedAt, o.Diagnostic, o.FacingDegrees)));
        try
        {
            if (autoPickup && pickup is null) throw new NavigationException("自动拾取能力未装配，路线未启动。");
            var collector = autoPickup ? new NavigationPickup(context, session, pickup!) : null;
            CoordinateMover? mover = null;
            MapPosition? finalArrival = null;
            for (var i = 0; i < route.Points.Count; i++)
            {
                var point = route.Points[i];
                context.Log($"路线 {route.Name}：{i + 1}/{route.Points.Count}，{point.Name}");
                var map = point.Map is { } owner ? recognizer.Maps.Single(m => m.Id == owner.Id) : firstMap;
                if (point.TeleportId is { } id)
                {
                    await session.TeleportAsync(map.Id, id, token);
                    mover = null;
                    finalArrival = null;
                    if (collector is not null) await collector.CollectAsync(token);
                    continue;
                }
                if (mover is null)
                {
                    var start = await session.PrepareRouteAsync(token, map.Id);
                    mover = new CoordinateMover(context, session, start, collector, lastResortJump);
                }
                using var deadline = context.Execution.CreateDeadline(token);
                deadline.CancelAfter(TimeSpan.FromMinutes(3));
                var target = map.Position(point.X!.Value, point.Y!.Value);
                finalArrival = await mover.MoveAsync(target, deadline.Token, maximumDistance: double.PositiveInfinity,
                    confirmBlockedArrival: collector is null ? null : collector.ConfirmBlockedArrivalAsync);
                if (collector is not null && await collector.CollectAsync(deadline.Token))
                {
                    var landed = await session.LocateMinimapAsync("工具采集后确认点位", deadline.Token, 200, observationOnly: true);
                    if (landed.Position is not { } after || !after.SameMap(target) || after.DistanceTo(target) > 10)
                        throw new NavigationException("工具采集后的位置偏离当前点位，已停步。");
                    finalArrival = after;
                }
            }
            if (finalArrival is not null) await mover!.ConfirmArrivalAsync(finalArrival, token);
            return new(true, $"路线“{route.Name}”的 {route.Points.Count} 个点位已完成");
        }
        catch (NavigationException ex) { return new(false, ex.Message); }
        finally { context.Input.ReleaseAll(); }
    }
}
