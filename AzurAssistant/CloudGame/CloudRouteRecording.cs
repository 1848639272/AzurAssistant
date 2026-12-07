using AzurAssistant.Contracts;
using AzurAssistant.Features.Routes;

namespace AzurAssistant.CloudGame;

/// <summary>
/// Upstream's route recording inside the coexist run: a teleport step is a takeover in automatic mode, and a new position
/// session starts at once when the game area changes, which is normal play while the user records.
/// </summary>
internal sealed class CloudRouteRecording(CloudGameHost host, Func<IRouteRecordingTask> create, Func<string?, string, string?> teleportName,
    Action<string> log) : IRouteRecordingTask
{
    private readonly Action<string> _log = CloudLog.WithPrefix(log);
    private readonly object _gate = new();
    private IRouteRecordingTask? _current;
    private TaskCompletionSource<IRouteRecordingTask> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _finished;

    public string Id => "route-recording";
    public string Name => "路线录制";

    public void Finish()
    {
        IRouteRecordingTask? current;
        lock (_gate) { _finished = true; current = _current; }
        current?.Finish();
        _ready.TrySetCanceled();
    }

    public async Task<RouteRecordingResult> RequestPointAsync(string? mapId = null, string? teleportId = null)
    {
        IRouteRecordingTask session;
        try { session = await _ready.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException) { return new(null, "录制正在重新开始定位，请再试一次。"); }
        if (teleportId is null) return await session.RequestPointAsync(mapId, teleportId);
        var target = teleportName(mapId, teleportId) ?? teleportId;
        await host.BeginTakeoverAsync($"正在传送到「{target}」并记录传送步骤，请稍候");
        RouteRecordingResult result = new(null, "传送步骤没有完成。");
        try { result = await session.RequestPointAsync(mapId, teleportId); }
        finally
        {
            var ok = result.Point is not null;
            await host.EndTakeoverAsync(ok ? $"传送步骤已记录（{target}），已交还控制，可以继续游玩" : $"传送步骤没有记录：{result.Message}（已交还控制）", ok);
        }
        return result;
    }

    public async Task<TaskResult> ExecuteAsync(TaskContext context, CancellationToken token)
    {
        var restarts = 0;
        while (true)
        {
            IRouteRecordingTask session;
            lock (_gate)
            {
                if (_finished) return new(true, "路线录制已结束");
                session = _current = create();
                if (_ready.Task.IsCompleted) _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            _ready.TrySetResult(session);
            try { return await session.ExecuteAsync(context, token); }
            catch (InputUnavailableException ex) when (!token.IsCancellationRequested && ++restarts <= 50)
            {
                // A layout switch changed the game area; the user keeps recording, so locate again in a new session.
                lock (_gate) _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _log($"路线录制：{ex.Message} 显示切换后重新开始定位（第 {restarts} 次）");
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(800), token);
            }
        }
    }
}
