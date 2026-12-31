using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using AzurAssistant.CloudGame;
using AzurAssistant.Runtime;

namespace AzurAssistant.UI;

/// <summary>
/// Cloud mode input: a shield while a task runs, and no home-page preview during manual play (each capture stalls the
/// page). Manual play in the panel: MainWindow.CloudPlay.cs.
/// </summary>
public partial class MainWindow
{
    private CapturePreviewService? _cloudPreview;
    private DispatcherTimer? _cloudInputTimer;
    /// <summary>A 一条龙 task or the self-test runs: manual input is blocked.</summary>
    private bool _cloudBusy;
    /// <summary>The real-time assist or a route recording runs: the user keeps playing (coexist mode).</summary>
    private bool _cloudCoexist;
    private string? _cloudCoexistKind;
    private bool _sawTakeover;
    private bool _cloudSelfTestRunning;
    private bool _previewPausedForPlay;
    private DateTime _lastRefocusLog;

    /// <summary>Nothing runs, so the global pause / stop keys are released for the game.</summary>
    internal bool CloudTaskHotkeysIdle => _cloud is not null && !_cloudBusy && !_cloudCoexist;
    internal event Action? CloudTaskHotkeysChanged;
    internal bool IsCloudShieldBlocking => _shield?.IsBlocking == true;

    private void InitializeCloudInput(CloudGameHost host, CapturePreviewService? preview)
    {
        _cloudPreview = preview;
        InitializeCloudPlay(host);
        host.ControlModeChanged += _ => UpdateCloudBusy();
        CloudWindow.SourceInitialized += (_, _) => host.WindowDpiScale = System.Windows.Media.VisualTreeHelper.GetDpi(CloudWindow).DpiScaleX;
        CloudWindow.DpiChanged += (_, e) => host.WindowDpiScale = e.NewDpi.DpiScaleX;
        CloudWindow.Activated += (_, _) => host.SetWindowActive(true);
        CloudWindow.Deactivated += (_, _) => host.SetWindowActive(false);
        InitializeCloudRecording(host);
        _cloudInputTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Normal, (_, _) => CloudInputTick(), Dispatcher);
        _cloudInputTimer.Start();
    }

    /// <summary>Polled, so the shield follows whatever way a task ended.</summary>
    private void CloudInputTick()
    {
        if (_cloud is null || _closing) return;
        UpdateCloudBusy();
        SyncRecordHotkey();
        if (_cloudGameParked && !_cloudRestorePending && _cloud.MinimizedStreamStalled)
        {
            var message = ReturnCloudToTaskbar(stalled: true)
                ? "最小化后云游戏画面停止更新，已恢复任务栏入口，也可在助手中点击「显示云游戏」检查。"
                : "最小化后云游戏画面停止更新，任务栏入口暂时不可用，请在助手中点击「显示云游戏」检查。";
            LogCloud(message);
            ViewModel.Report(message);
        }
        _cloud.SetWindowActive(CloudWindowActive && CloudWindow.WindowState != WindowState.Minimized);
        RefreshCloudCursorClip();
        if (_cloudBusy)
        {
            if (!_cloud.AutomationMode && !_cloud.SelfTestHoldsMode) _ = SafeAutomationAsync(true);
            // The self-test's coexist part plays the user: keyboard stays in the game like in a real coexist run.
            if (IsGameFocused() && !SelfTestCoexist) MoveKeyboardOutOfGame("任务运行中浏览器又拿到了键盘焦点");
            _previewPausedForPlay = false;
        }
        else if (_cloudCoexist)
        {
            // The preview is the real-time assist's frame feed, so it keeps running; drop automatic mode left by an ended run.
            if (_cloud.AutomationMode) _ = SafeControlModeAsync(CloudControlMode.Coexist);
            _previewPausedForPlay = false;
        }
        else
        {
            if (_cloud.ControlMode != CloudControlMode.Manual) _ = SafeControlModeAsync(CloudControlMode.Manual);
            if (IsGameFocused() && _cloudPreview is { IsRunning: true } preview && !_previewPausedForPlay)
            {
                _previewPausedForPlay = true;
                _ = preview.StopAsync();
                LogCloud("你正在手动操作游戏画面，已暂停首页的画面预览（预览截图会让网页短暂卡顿）；运行任务时会自动重新开始");
            }
        }
        _shield?.Refresh();
        RefreshCloudStatusOverlay();
    }

    /// <summary>The self-test is checking coexist mode: no shield, exactly as during a real-time assist run.</summary>
    private bool SelfTestCoexist => _cloudSelfTestRunning && _cloud is { CoexistMode: true, SelfTestHoldsMode: true };

    private Task SafeAutomationAsync(bool on) => SafeControlModeAsync(on ? CloudControlMode.Automation : CloudControlMode.Manual);

    private async Task SafeControlModeAsync(CloudControlMode mode)
    {
        try { await _cloud!.SetControlModeAsync(mode); }
        catch (InvalidOperationException) { }
    }

    private void UpdateCloudBusy()
    {
        if (_cloud is null) return;
        var realtime = ViewModel.IsRealtimeRunning && !_cloudSelfTestRunning;
        // Route recording runs next to manual play, except during a takeover.
        var recording = ViewModel.IsRouteRecordingRunning && !_cloudSelfTestRunning;
        var takeover = _cloud.Takeover;
        var takeoverEnded = _sawTakeover && takeover is null;
        _sawTakeover = takeover is not null;
        var coexistKind = takeover is not null ? null : realtime ? "realtime" : recording ? "recording" : null;
        var coexist = coexistKind is not null;
        var busy = ViewModel.IsAnyTaskRunning && !coexist || _cloudSelfTestRunning;
        if (coexistKind != _cloudCoexistKind)
        {
            var previous = _cloudCoexistKind;
            _cloudCoexistKind = coexistKind;
            _cloudCoexist = coexist;
            // A takeover inside a recording is not the end of the coexist run (its own notices are on the picture).
            if (takeover is null && !takeoverEnded) OnCloudCoexistChanged(coexistKind ?? previous, coexist);
            CloudTaskHotkeysChanged?.Invoke();
        }
        var blocking = busy && !SelfTestCoexist || _cloud.AutomationMode;
        if (_shield is not null && blocking != _shield.IsBlocking)
        {
            if (blocking)
            {
                _shield.SetBlocking(true, takeover is not null
                    ? $"🔒 助手接管：{takeover} · 按 {ViewModel.EffectiveStopHotkey} 停止录制"
                    : $"🔒 自动任务运行中，手动操作已屏蔽 · 按 {ViewModel.EffectiveStopHotkey} 停止");
                MoveKeyboardOutOfGame(null);
            }
            else if (SelfTestCoexist) _shield.SetBlocking(false, "");
            else if (coexistKind == "recording")
            {
                _shield.SetBlocking(false, "");
                _shield.ShowToast("已交还控制，可以继续游玩", TimeSpan.FromSeconds(3));
            }
            else
            {
                _shield.SetBlocking(false, "");
                _shield.ShowToast("任务已结束，可以继续游玩：点一下游戏画面即可", TimeSpan.FromSeconds(4));
                LogCloud("任务已结束，已撤掉屏蔽，可以继续手动游玩");
            }
        }
        if (busy == _cloudBusy) return;
        _cloudBusy = busy;
        CloudTaskHotkeysChanged?.Invoke();
    }

    /// <summary>Keeps keys away from the game while a task runs; the task's own input goes through CDP and is unaffected.</summary>
    private void MoveKeyboardOutOfGame(string? reason)
    {
        if (!IsGameFocused()) return;
        Keyboard.ClearFocus();
        var handle = new WindowInteropHelper(CloudWindow).Handle;
        if (CloudWindowActive && handle != 0) SetFocus(handle);
        if (reason is not null && DateTime.UtcNow - _lastRefocusLog > TimeSpan.FromSeconds(10))
        {
            _lastRefocusLog = DateTime.UtcNow;
            LogCloud($"{reason}，已移回助手界面");
        }
    }

    /// <summary>Also checks Win32 focus: WPF does not always see focus in the browser's out-of-process window.</summary>
    private bool IsGameFocused()
    {
        if (CloudGamePanel.View.IsKeyboardFocusWithin) return true;
        if (!CloudWindowActive || _cloud is null || _cloud.SurfaceHandle == 0) return false;
        var focus = CloudNative.ForegroundFocus();
        return focus != 0 && (focus == _cloud.SurfaceHandle || CloudNative.IsChild(_cloud.SurfaceHandle, focus));
    }

    private CloudInputShield? _shield;

    /// <summary>The shield over the game picture: blocks manual input while a task runs and shows short notices.</summary>
    private void InitializeCloudShield()
    {
        Loaded += (_, _) =>
        {
            _shield = new CloudInputShield(CloudWindow) { Target = CloudGamePanel.ViewScreenRect };
            ThemePalette.Apply(_shield, ViewModel.EffectiveDarkMode);
        };
        CloudWindow.LocationChanged += (_, _) => _shield?.Refresh();
        CloudWindow.SizeChanged += (_, _) => _shield?.Refresh();
        CloudWindow.StateChanged += (_, _) => _shield?.Refresh();
        CloudGamePanel.View.SizeChanged += (_, _) => _shield?.Refresh();
    }

    [DllImport("user32.dll")] private static extern nint SetFocus(nint window);
}
