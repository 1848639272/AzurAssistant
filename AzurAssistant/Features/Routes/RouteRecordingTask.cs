using System.Threading.Channels;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;

namespace AzurAssistant.Features.Routes;

public sealed record RouteRecordingResult(RoutePoint? Point, string Message);

public interface IRouteRecordingTask : IGameTask
{
    void Finish();
    Task<RouteRecordingResult> RequestPointAsync(string? mapId = null, string? teleportId = null);
    Task<RouteRecordingResult> RequestPointAsync(string? mapId, string? teleportId, CancellationToken token)
        => RequestPointAsync(mapId, teleportId).WaitAsync(token);
}

/// <summary>Serializes observation, point capture and teleportation in the recording session.</summary>
public sealed class RouteRecordingTask(INavigationRecognizer recognizer, Action<NavigationStatus> report) : IRouteRecordingTask
{
    private sealed record Request(string? MapId, string? TeleportId, CancellationToken Cancellation, TaskCompletionSource<RouteRecordingResult> Reply);
    private readonly Channel<Request> _requests = Channel.CreateBounded<Request>(1);
    private readonly object _requestGate = new();
    public string Id => "route-recording";
    public string Name => "路线录制";
    public void Finish() => _requests.Writer.TryComplete();

    public Task<RouteRecordingResult> RequestPointAsync(string? mapId = null, string? teleportId = null)
        => RequestPointAsync(mapId, teleportId, CancellationToken.None);

    public Task<RouteRecordingResult> RequestPointAsync(string? mapId, string? teleportId, CancellationToken token)
    {
        if (token.IsCancellationRequested) return Task.FromCanceled<RouteRecordingResult>(token);
        var reply = new TaskCompletionSource<RouteRecordingResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = new Request(mapId, teleportId, token, reply);
        lock (_requestGate)
            if (!_requests.Writer.TryWrite(request)) reply.TrySetResult(new(null, "录制忙或已经结束。"));
        return CompleteRequestAsync(request);
    }

    private async Task<RouteRecordingResult> CompleteRequestAsync(Request request)
    {
        using var registration = request.Cancellation.Register(() =>
        {
            lock (_requestGate)
                if (_requests.Reader.TryPeek(out var pending) && ReferenceEquals(pending, request))
                    _requests.Reader.TryRead(out _);
            request.Reply.TrySetCanceled(request.Cancellation);
        });
        return await request.Reply.Task;
    }

    private Request? ReadRequest()
    {
        lock (_requestGate) return _requests.Reader.TryRead(out var request) ? request : null;
    }

    public async Task<TaskResult> ExecuteAsync(TaskContext context, CancellationToken token)
    {
        var session = new NavigationSession(context, recognizer,
            o => report(new(o.Position, o.Frame.CapturedAt, o.Diagnostic, o.FacingDegrees)));
        try
        {
            while (!_requests.Reader.Completion.IsCompleted)
            {
                token.ThrowIfCancellationRequested();
                if (ReadRequest() is not { } request)
                {
                    try
                    {
                        await session.WaitAsync(_ => true, "定位当前角色", token, timeoutSeconds: 2, stableMilliseconds: 0, minimapOnly: true);
                    }
                    catch (NavigationException ex)
                    {
                        // Opening a map or loading after a manual transfer temporarily removes the minimap.
                        report(new(null, DateTimeOffset.Now, ex.Message));
                    }
                    await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(100), token);
                    continue;
                }
                using var requestCancellation = CancellationTokenSource.CreateLinkedTokenSource(token, request.Cancellation);
                var requestToken = requestCancellation.Token;
                try
                {
                    requestToken.ThrowIfCancellationRequested();
                    RoutePoint point;
                    if (request.TeleportId is { } id)
                    {
                        var targetMap = recognizer.Maps.Single(m => m.Id == request.MapId);
                        var node = targetMap.Teleports.Single(t => t.Id == id);
                        await session.TeleportAsync(targetMap.Id, node.Id, requestToken);
                        var destination = recognizer.Maps.Single(m => m.Id == node.ArrivalMapId);
                        var landing = node.LandingX is { } x && node.LandingY is { } y
                            ? new RouteLanding(new(destination.Id, destination.Floor, destination.CoordinateVersion), x, y) : null;
                        point = new(node.Name, null, null, new(targetMap.Id, targetMap.Floor, targetMap.CoordinateVersion),
                            TeleportId: node.Id, Landing: landing);
                    }
                    else
                    {
                        var current = await session.WaitAsync(o => o.Page == NavigationPage.World && o.Position is not null && o.FacingDegrees is not null,
                            "记录当前地图、坐标与朝向", requestToken, 12, 350, NavigationStability.Facing);
                        var p = current.Position!;
                        point = new("", Math.Round(p.X, 2), Math.Round(p.Y, 2), new(p.MapId, p.Floor, p.CoordinateVersion), current.FacingDegrees);
                    }
                    request.Reply.TrySetResult(new(point, point.TeleportId is null ? "已记录当前点。" : "已确认传送落地，传送步骤已记录。"));
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                { request.Reply.TrySetCanceled(request.Cancellation); }
                catch (NavigationException ex) { request.Reply.TrySetResult(new(null, ex.Message)); }
                finally { request.Reply.TrySetResult(new(null, "录制操作已中止。")); }
            }
            return new(true, "路线录制已结束");
        }
        finally
        {
            Finish();
            while (ReadRequest() is { } pending) pending.Reply.TrySetResult(new(null, "路线录制已结束。"));
            context.Input.ReleaseAll();
        }
    }
}
