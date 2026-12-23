using System.Diagnostics;
using AzurAssistant.Contracts;

namespace AzurAssistant.CloudGame;

/// <summary>Short steps and relative camera turns for cloud routes. Cloud
/// additions: the page releases a held key itself if the assistant stalls, and after a step or a turn outside a W hold
/// the call waits the measured input-to-picture latency so upstream's fixed waits start once the effect is visible.</summary>
internal sealed partial class CloudGameInput
{
    /// <summary>The page releases a short step by itself this long after its planned end.</summary>
    private static readonly TimeSpan StepWatchdogSlack = TimeSpan.FromMilliseconds(400);
    private long _turnEvents;
    private long _turns;

    public async Task HoldKeyAsync(FrameSnapshot frame, GameKey key, TimeSpan duration, CancellationToken token)
    {
        if (key is not (GameKey.Forward or GameKey.Left or GameKey.Backward or GameKey.Right)
            || duration < TimeSpan.FromMilliseconds(40) || duration > TimeSpan.FromSeconds(1))
            throw new ArgumentOutOfRangeException(nameof(duration), "云游戏短步只允许 WASD，时长 40–1000ms。");
        RequireNoHeldInput();
        RequireDrivenByAssistant("短步移动");
        token.ThrowIfCancellationRequested();
        Map(frame, new ClientPoint(0, 0), FrameSnapshot.NavigationInputMaxAge);
        var mapped = CloudKeyMap.For(key);
        await host.EnableKeyboardAsync();
        token.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_leftHeld || _heldKeys.Count > 0 || _continuous is not null) throw new InvalidOperationException("上一次云游戏输入尚未释放。");
            _heldKeys.Add(key);
        }
        host.NavigationKeyHeld = true;
        try
        {
            await host.ArmKeyWatchdogAsync(mapped, duration + StepWatchdogSlack);
            Task press;
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                if (!_heldKeys.Contains(key)) throw new ObservationInvalidatedException();
                press = host.KeyAsync("keyDown", mapped);
            }
            await press;
            host.NoteInput();
            var watch = Stopwatch.StartNew();
            while (watch.Elapsed < duration)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Clamp((duration - watch.Elapsed).TotalMilliseconds, 1, 25)), token);
                if (host.NetworkGuardActive && host.NetworkPaused) throw new ObservationInvalidatedException();
                lock (_gate) if (!_heldKeys.Contains(key)) throw new ObservationInvalidatedException();
                ValidateHeld(frame);
            }
        }
        catch (InputUnavailableException ex) when (ex is not ObservationInvalidatedException)
        {
            // A network pause (or 「网络重连中」) in a guarded run is like the user's pause: observe again and go on.
            if (host.NetworkGuardActive && (host.NetworkPaused || host.Status.Stage == CloudPageStage.Reconnecting))
            {
                host.Log("短步中串流暂停，已松开按键，恢复后重新观察");
                throw new ObservationInvalidatedException();
            }
            throw new InvalidOperationException("移动期间云游戏画面失效，已释放按键。", ex);
        }
        finally
        {
            bool release;
            lock (_gate) release = _heldKeys.Remove(key);
            host.NavigationKeyHeld = false;
            host.DisarmKeyWatchdogs();
            // After ReleaseAll (pause, stop) the key-up was already posted.
            if (release) await host.KeyAsync("keyUp", mapped);
        }
        await SettleAsync(token);
    }

    public async Task MovePointerRelativeAsync(FrameSnapshot frame, int horizontal, int vertical, CancellationToken token)
    {
        if (horizontal is < -240 or > 240 || vertical is < -240 or > 240 || (horizontal == 0 && vertical == 0))
            throw new ArgumentOutOfRangeException(nameof(horizontal), "单次相对鼠标移动必须在240单位内且非零。");
        RequireDrivenByAssistant("相对转向");
        token.ThrowIfCancellationRequested();
        Map(frame, new ClientPoint(0, 0), FrameSnapshot.NavigationInputMaxAge);
        bool holding;
        lock (_gate)
        {
            if (_leftHeld) throw new InvalidOperationException("鼠标按住时不能转向。");
            if (_continuous is { Key: not GameKey.Forward }) throw new InvalidOperationException("请先结束骑乘或升降操作。");
            holding = _continuous is not null;
        }
        var result = await host.AssistMoveAsync(horizontal, vertical);
        if (!result.Ok)
            throw new InvalidOperationException($"网页没有接受转向移动（{result.Reason ?? "未知原因"}，已派发 {result.Events} 个事件）。");
        host.NoteInput();
        var turns = Interlocked.Increment(ref _turns);
        Interlocked.Add(ref _turnEvents, result.Events);
        host.Log($"转向输入：dx={horizontal}{(vertical != 0 ? $"，dy={vertical}" : "")}（网页事件 {result.Events} 个，目标 {result.Target}" +
            $"{(holding ? "，按住 W 中" : $"，之后等 {host.Latency.Settle.TotalMilliseconds:0} 毫秒")}；本次运行第 {turns} 次）");
        if (!holding) await SettleAsync(token);
    }

    /// <summary>Short steps and turns belong to automatic runs (routes, navigation test, the recording takeover).</summary>
    private void RequireDrivenByAssistant(string what)
    {
        if (host.CoexistMode) throw new InvalidOperationException($"共存模式下（你在游玩时）助手不发送{what}。");
    }

    /// <summary>A held key is released when the page or the game area changes under it (same checks as the W hold).</summary>
    private void ValidateHeld(FrameSnapshot frame)
    {
        if (host.FatalReason is { } fatal) throw new InputUnavailableException("云游戏已中断：" + fatal);
        if (host.Status.Stage == CloudPageStage.Reconnecting) throw new InputUnavailableException("云游戏网络重连中，已松开按键。");
        if (host.IsHostHidden || host.MinimizedStreamStalled) throw new ObservationInvalidatedException();
        if (frame.ViewportVersion != host.ViewportVersion) throw new InputUnavailableException("云游戏画面区域已变化，已松开按键。");
    }

    /// <summary>Waits the measured input-to-picture latency (cloud only; see the class remarks).</summary>
    /// <remarks>Plus the extra wait while the network fluctuates (guarded runs only).</remarks>
    private Task SettleAsync(CancellationToken token) =>
        Task.Delay(host.Latency.Settle + (host.NetworkGuardActive ? host.Network.ExtraSettle() : TimeSpan.Zero), token);
}
