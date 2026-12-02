using AzurAssistant.Contracts;

namespace AzurAssistant.CloudGame;

/// <summary>Importance of a notification (Windows notification, sound, taskbar flash).</summary>
internal enum CloudNotifyKind { Info, Success, Warning, Critical }

internal sealed record CloudNotification(string Title, string Body, CloudNotifyKind Kind);

/// <summary>What the network pause gate and the run supervisor need from the host (docs/cloud-game-design.md): whether
/// a guarded run is active, the notification channel to the window, and a final release of the movement keys.</summary>
public sealed partial class CloudGameHost
{
    private int _networkGuards;

    /// <summary>True while a 一条龙, route or navigation test runs with the network pause gate.</summary>
    internal bool NetworkGuardActive => Volatile.Read(ref _networkGuards) > 0;
    internal void EnterNetworkGuard() => Interlocked.Increment(ref _networkGuards);
    internal void ExitNetworkGuard() => Interlocked.Decrement(ref _networkGuards);

    /// <summary>Raised (any thread) for a Windows notification; the window shows it with sound and a taskbar flash.</summary>
    internal event Action<CloudNotification>? NotificationRequested;

    internal void Notify(string title, string body, CloudNotifyKind kind)
    {
        _log($"通知（{kind switch { CloudNotifyKind.Critical => "重要", CloudNotifyKind.Warning => "提醒", CloudNotifyKind.Success => "完成", _ => "信息" }}）：{title}：{body}");
        NotificationRequested?.Invoke(new CloudNotification(title, body, kind));
    }

    private bool _simulationMark;

    /// <summary>The orange 「网络模拟中」 border and heading on the game picture (UI thread). The real-time assist keeps its own.</summary>
    internal void SetSimulationMark(bool on)
    {
        if (_dispatcher is { } dispatcher && !dispatcher.CheckAccess()) { dispatcher.InvokeAsync(() => SetSimulationMark(on)); return; }
        if (on == _simulationMark || CoexistMode) return;
        _simulationMark = on;
        SetStatusOverlay(on ? new CloudStatusOverlay("#E65100", "网络模拟中（测试用）", ["只模拟助手看到的效果，不限制真实网络"], 100) : null);
    }

    /// <summary>Releases the movement keys and the left button once more, held or not: a key-up sent while the network was
    /// down may never have reached the game server, and the character would keep running.</summary>
    internal void ReleaseMovementKeys()
    {
        if (!IsStreaming) return;
        DisarmKeyWatchdogs();
        PostRelease(calls =>
        {
            foreach (var key in new[] { GameKey.Forward, GameKey.Left, GameKey.Backward, GameKey.Right, GameKey.Jump })
                calls.Add(KeyUpCall(CloudKeyMap.For(key)));
            if (LastPointer is { } at) calls.Add(MouseReleaseCall(at.X, at.Y));
        });
    }
}
