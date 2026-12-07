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
        _cloudCollapsed = collapsed;
        if (collapsed) Hide();
        else { Show(); if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal; Activate(); }
        if (save) ViewModel.SaveCloudSidebarCollapsed(collapsed);
        UpdateCloudLayoutUi();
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
        if (on == _cloudFullscreen || _cloud is null || CloudLayoutLockedForNavigation()) return;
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
        if (!_cloudFullscreen || handle == 0) return;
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
