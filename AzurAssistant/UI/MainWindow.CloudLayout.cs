using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace AzurAssistant.UI;

/// <summary>Independent cloud game window and its fullscreen presentation.</summary>
public partial class MainWindow
{
    private Window CloudWindow { get; set; } = null!;
    internal CloudGamePanel CloudGamePanel { get; private set; } = null!;
    private bool CloudWindowActive => CloudWindow.IsActive;
    private bool CloudWorkspaceActive => IsActive || CloudWindowActive;
    private bool _cloudCollapsed;
    private bool _cloudFullscreen;
    private bool _cloudGameParked;
    private bool _cloudRestorePending;
    private int _cloudSwitcherStyle;
    private WindowState _cloudRestoreState;
    private CloudNative.WindowPlacement _fullscreenPlacement;
    private bool _fullscreenWasMaximized;
    private WindowStyle _fullscreenStyle;
    private ResizeMode _fullscreenResize;
    internal string CloudLayoutName => _cloudFullscreen ? "fullscreen" : _cloudCollapsed ? "collapsed" : "normal";
    internal event Action<string>? CloudLayoutChanged;

    private void CreateCloudGameWindow()
    {
        var work = SystemParameters.WorkArea;
        CloudGamePanel = new CloudGamePanel();
        CloudWindow = new Window
        {
            Title = "蔚蓝助手 · 云游戏", Icon = Icon, Content = CloudGamePanel, DataContext = ViewModel,
            Width = Math.Min(1040, work.Width), Height = Math.Min(710, work.Height),
            MinWidth = Math.Min(400, work.Width), MinHeight = Math.Min(300, work.Height),
            Left = work.Right - Math.Min(1040, work.Width), Top = work.Top,
            WindowStartupLocation = WindowStartupLocation.Manual, ShowActivated = false
        };
        ThemePalette.Apply(CloudWindow, ViewModel.EffectiveDarkMode);
        ViewModel.ThemeChanged += dark =>
        {
            ThemePalette.Apply(CloudWindow, dark);
            if (_shield is not null) ThemePalette.Apply(_shield, dark);
        };
        // Keep both windows independent in the taskbar. Closing either uses the controller's orderly shutdown.
        CloudWindow.StateChanged += (_, _) =>
        {
            if (CloudWindow.WindowState == WindowState.Minimized) return;
            _cloudRestoreState = CloudWindow.WindowState;
            if (_cloudGameParked && !_closing) ReturnCloudToTaskbar();
            else if (_cloudRestorePending) SetCloudRestorePending(false);
        };
        CloudWindow.Closing += (_, e) =>
        {
            if (_closedCleanly) return;
            e.Cancel = true;
            if (!_closing) Dispatcher.BeginInvoke(Close);
        };
        Loaded += (_, _) => { CloudWindow.Show(); CloudWindow.ShowActivated = true; };
        Closed += (_, _) => CloudWindow.Close();
    }

    private void InitializeCloudLayout()
    {
        CloudGamePanel.CollapseRequested = ToggleCloudCollapsed;
        CloudGamePanel.FullscreenRequested = () => SetCloudFullscreen(!_cloudFullscreen);
        CloudGamePanel.AttentionRequested = FlashForAttention;
        CloudGamePanel.ErrorBannerChanged += text => _shield?.SetError(_cloudFullscreen ? text : null);
        Loaded += (_, _) =>
        {
            if (ViewModel.CloudSidebarCollapsedSetting) SetCloudCollapsed(true, save: false);
        };
        UpdateCloudLayoutUi();
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnCloudDisplayChanged;
        Closed += (_, _) => Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnCloudDisplayChanged;
        CloudWindow.DpiChanged += (_, _) => { if (_cloudFullscreen) Dispatcher.BeginInvoke(FitFullscreen, DispatcherPriority.Background); };
    }

    private void OnCloudDisplayChanged(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(() => { if (_cloudFullscreen) FitFullscreen(); _shield?.Refresh(); }, DispatcherPriority.Background);

    internal void ToggleCloudCollapsed() => SetCloudCollapsed(!_cloudCollapsed);

    private void SetCloudCollapsed(bool collapsed, bool save = true)
    {
        if (_closing || _cloud is null) return;
        if (collapsed && _cloudGameParked && (!TryShowTrayIcon() || !TryReserveConsoleShortcut())) return;
        _cloudCollapsed = collapsed;
        if (collapsed) Hide();
        else
        {
            Show();
            ReleaseConsoleShortcut();
            if (WindowState == WindowState.Minimized) WindowState = _restoreState;
            Activate();
            RemoveUnusedTrayIcon();
        }
        if (save) ViewModel.SaveCloudSidebarCollapsed(collapsed);
        UpdateCloudLayoutUi();
    }

    private void OnToggleCloudGame(object sender, RoutedEventArgs e)
    {
        if (_cloudGameParked || _cloudRestorePending) RestoreCloudGame();
        else ParkCloudGame();
    }

    // Keep the same visible HWND and browser. Ordinary minimization retains all stream and input guards.
    internal bool ParkCloudGame()
    {
        if (_closing || _cloud is null || !CloudWindow.IsVisible) return false;
        if (_cloudGameParked) return true;
        var handle = new WindowInteropHelper(CloudWindow).Handle;
        if (handle == 0) return false;
        var trayReady = TryShowTrayIcon();
        _cloudSwitcherStyle = CloudNative.GetWindowLong(handle, CloudNative.GwlExStyle);
        if (CloudWindow.WindowState != WindowState.Minimized)
        {
            _cloudRestoreState = CloudWindow.WindowState;
            CloudWindow.WindowState = WindowState.Minimized;
        }
        if (!trayReady || (!IsVisible && !TryReserveConsoleShortcut())) return false;
        if (CloudWindow.WindowState != WindowState.Minimized || _cloud.IsHostHidden ||
            !CloudNative.SetSwitcherStyle(handle, CloudNative.WsExToolWindow) || !CloudNative.SetTaskbarEntry(handle, false))
        {
            if (ReturnCloudToTaskbar())
                ViewModel.Report("无法从任务栏和窗口切换列表隐藏云游戏，已保留普通最小化。");
            else ViewModel.Report("任务栏入口暂时不可用，请在助手中点击「显示云游戏」。");
            return false;
        }
        _cloudGameParked = true;
        SetCloudRestorePending(false);
        LogCloud("云游戏已最小化至托盘，保留串流与停帧保护");
        return true;
    }

    private void SetCloudRestorePending(bool pending)
    {
        _cloudRestorePending = pending;
        ToggleCloudGameButton.Content = _cloudGameParked || pending ? "显示云游戏" : "隐藏云游戏";
    }

    // A stalled stream must never restore or activate the browser on its own.
    private bool ReturnCloudToTaskbar(bool stalled = false)
    {
        var handle = new WindowInteropHelper(CloudWindow).Handle;
        var restored = handle != 0 && CloudNative.SetSwitcherStyle(handle, _cloudSwitcherStyle);
        if (CloudWindow.ShowInTaskbar && handle != 0)
            restored &= CloudNative.SetTaskbarEntry(handle, true);
        var minimized = CloudWindow.WindowState == WindowState.Minimized;
        _cloudGameParked = !restored && minimized;
        SetCloudRestorePending(minimized && (stalled || !restored));
        if (!_cloudGameParked)
        {
            ReleaseConsoleShortcut();
            RemoveUnusedTrayIcon();
        }
        return restored;
    }

    internal void RestoreCloudGame()
    {
        if (_closing || _cloud is null) return;
        if (_cloudGameParked) ReturnCloudToTaskbar();
        if (CloudWindow.WindowState == WindowState.Minimized) CloudWindow.WindowState = _cloudRestoreState;
        if (_cloudFullscreen) FitFullscreen();
        CloudWindow.Activate();
    }

    private void UpdateCloudLayoutUi()
    {
        var keys = ViewModel.CloudHotkeys;
        CloudGamePanel.SetLayoutState(_cloudCollapsed, _cloudFullscreen, keys.Collapse.Text, keys.Fullscreen.Text);
        _shield?.SetError(_cloudFullscreen ? CloudGamePanel.CurrentError : null);
        _shield?.Refresh();
        CloudLayoutChanged?.Invoke(CloudLayoutName);
    }

    internal void SetCloudFullscreen(bool on)
    {
        if (on == _cloudFullscreen || _cloud is null || _cloudGameParked || CloudLayoutLockedForNavigation()) return;
        var handle = new WindowInteropHelper(CloudWindow).Handle;
        if (handle == 0) return;
        var gameFocused = IsGameFocused();
        if (on)
        {
            _fullscreenPlacement = new CloudNative.WindowPlacement { Length = System.Runtime.InteropServices.Marshal.SizeOf<CloudNative.WindowPlacement>() };
            CloudNative.GetWindowPlacement(handle, ref _fullscreenPlacement);
            _fullscreenWasMaximized = CloudWindow.WindowState == WindowState.Maximized;
            _fullscreenStyle = CloudWindow.WindowStyle;
            _fullscreenResize = CloudWindow.ResizeMode;
            // Chosen before the window changes size.
            var monitor = CloudNative.MonitorFromWindow(handle, CloudNative.MonitorDefaultToNearest);
            _cloudFullscreen = true;
            if (CloudWindow.WindowState == WindowState.Maximized) CloudWindow.WindowState = WindowState.Normal;
            CloudWindow.WindowStyle = WindowStyle.None;
            CloudWindow.ResizeMode = ResizeMode.NoResize;
            FitFullscreen(monitor);
            CloudNative.MarkFullscreen(handle, true);
            LogCloud("已进入全屏：窗口铺满当前显示器（包括任务栏位置）");
            UpdateCloudLayoutUi();
            _shield?.ShowToast($"按 {ViewModel.CloudHotkeys.Fullscreen.Text} 退出全屏", TimeSpan.FromSeconds(3));
        }
        else
        {
            _cloudFullscreen = false;
            CloudNative.MarkFullscreen(handle, false);
            CloudWindow.WindowStyle = _fullscreenStyle;
            CloudWindow.ResizeMode = _fullscreenResize;
            var placement = _fullscreenPlacement;
            placement.ShowCmd = _fullscreenWasMaximized ? CloudNative.SwShowMaximized : CloudNative.SwShowNormal;
            CloudNative.SetWindowPlacement(handle, ref placement);
            LogCloud("已退出全屏，窗口回到原来的位置");
            UpdateCloudLayoutUi();
        }
        RestoreGameFocus(gameFocused);
    }

    private void FitFullscreen() => FitFullscreen(0);

    private void FitFullscreen(nint monitor)
    {
        var handle = new WindowInteropHelper(CloudWindow).Handle;
        if (!_cloudFullscreen || _cloudGameParked || handle == 0) return;
        if (monitor == 0) monitor = CloudNative.MonitorFromWindow(handle, CloudNative.MonitorDefaultToNearest);
        var info = new CloudNative.MonitorInfo { Size = System.Runtime.InteropServices.Marshal.SizeOf<CloudNative.MonitorInfo>() };
        if (!CloudNative.GetMonitorInfo(monitor, ref info)) return;
        var m = info.Monitor;
        CloudNative.SetWindowPos(handle, 0, m.Left, m.Top, m.Width, m.Height,
            CloudNative.SwpNoZOrder | CloudNative.SwpNoOwnerZOrder | CloudNative.SwpFrameChanged | CloudNative.SwpNoActivate);
        _shield?.Refresh();
    }

    /// <summary>After a layout switch, give the keyboard back to the game if it had it, so play continues.</summary>
    private void RestoreGameFocus(bool gameFocused)
    {
        if (!gameFocused) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (IsGameFocused() || _cloud?.AutomationMode == true || !CloudWindowActive) return;
            CloudGamePanel.View.Focus();
            LogCloud("切换显示后，键盘焦点已还给游戏画面");
        }, DispatcherPriority.Input);
    }

}
