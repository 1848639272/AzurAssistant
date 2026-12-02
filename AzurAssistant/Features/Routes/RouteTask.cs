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
            var collector = autoPickup ? new NavigationPickup(context, pickup!) : null;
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
                    continue;
                }
                if (mover is null)
                {
                    var start = await session.PrepareRouteAsync(token, map.Id);
                    mover = new CoordinateMover(context, session, start, lastResortJump);
                }
                using var deadline = context.Execution.CreateDeadline(token);
                deadline.CancelAfter(TimeSpan.FromMinutes(3));
                var target = map.Position(point.X!.Value, point.Y!.Value);
                while (true)
                {
                    var generation = context.Execution.Generation;
                    finalArrival = await mover.MoveAsync(target, deadline.Token, maximumDistance: double.PositiveInfinity);
                    if (collector is null) break;
                    try
                    {
                        if (context.Execution.Generation != generation) continue;
                        if (await collector.CollectAsync(deadline.Token))
                            finalArrival = await mover.ConfirmAfterToolAsync(target, deadline.Token);
                        break;
                    }
                    catch (ObservationInvalidatedException)
                    {
                        context.Input.ReleaseAll();
                        context.Log("重新确认坐标点后继续采集");
                    }
                }
            }
            if (finalArrival is not null) await mover!.ConfirmArrivalAsync(finalArrival, token);
            return new(true, $"路线“{route.Name}”的 {route.Points.Count} 个点位已完成");
        }
        catch (NavigationException ex) { return new(false, ex.Message); }
        finally { context.Input.ReleaseAll(); }
    }
}
