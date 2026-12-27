using System.Runtime.InteropServices;

namespace AzurAssistant.CloudGame;

/// <summary>
/// Keep-alive during long automatic waits. The cloud server ends the stream (code 1020) about 5 minutes after the last
/// input, which long battles and loading screens can exceed. Mouse moves do not count as input; a short Alt press does,
/// and in the game Alt only shows the cursor while held.
/// </summary>
public sealed partial class CloudGameHost
{
    private static readonly TimeSpan KeepAliveAfter = TimeSpan.FromSeconds(90);
    /// <summary>Left Alt with its own modifier bit on key-down (the page checks modifier state on every event).</summary>
    internal static readonly CloudKey KeepAliveKey = new("Alt", "AltLeft", 18, Location: 1, Modifiers: 1);
    private System.Windows.Threading.DispatcherTimer? _keepAlive;
    private volatile bool _keepAliveBusy;
    /// <summary>True while the keep-alive key is down; task input re-observes instead of sending in between.</summary>
    internal bool KeepAliveBusy => _keepAliveBusy;

    private async Task KeepAliveTickAsync()
    {
        // A held navigation key (W) would be released by the input layer's blur/focus below; routes send input all the time anyway.
        // Never during a network pause: the gate holds the task.
        if (_keepAliveBusy || _core is null || !AutomationMode || IsSelfTestActive || !IsStreaming || IsHostHidden || MinimizedStreamStalled || NavigationKeyHeld
            || NetworkPaused) return;
        var last = LastAssistantInput;
        if (last is { } at && DateTimeOffset.Now - at < KeepAliveAfter) return;
        if (Viewport is null) return;
        _keepAliveBusy = true;
        try
        {
            // The page drops keys unless its input layer was just focused, as for every task key.
            await EnableKeyboardAsync();
            await KeyAsync("keyDown", KeepAliveKey);
            try { await Task.Delay(60); }
            finally { await KeyAsync("keyUp", KeepAliveKey); }
            NoteInput();
            var idle = last is { } before ? (DateTimeOffset.Now - before).TotalSeconds : 0;
            _log($"防挂机：任务已 {idle:0} 秒没有操作（例如在等战斗、加载或倒计时），短按一次 Alt（游戏里只会让鼠标短暂出现，不点击）");
        }
        catch (Exception ex) when (ex is InvalidOperationException or COMException) { _log($"防挂机操作失败：{ex.Message}"); }
        finally { _keepAliveBusy = false; }
    }

    private void InitializeKeepAlive()
    {
        _keepAlive = new System.Windows.Threading.DispatcherTimer(TimeSpan.FromSeconds(10),
            System.Windows.Threading.DispatcherPriority.Background, async (_, _) => await KeepAliveTickAsync(), _dispatcher!);
        _keepAlive.Start();
    }
}
