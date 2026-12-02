using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace AzurAssistant.UI;

/// <summary>
/// Cloud mode layouts: normal, collapsed (game panel only) and full screen. The browser is never hidden: a hidden
/// browser stops painting and a running task would lose its frames.
/// </summary>
public partial class MainWindow
{
    private const double CollapsedMinWidth = 480;
    private const double CollapsedMinHeight = 320;
    private bool _cloudCollapsed;
    private bool _cloudFullscreen;
    private FrameworkElement? _cloudSidebar;
    private FrameworkElement? _cloudPages;
    private double _normalMinWidth;
    private double _normalMinHeight;
    private GridLength _cloudPanelWidth;
    private CloudNative.WindowPlacement _fullscreenPlacement;
    private bool _fullscreenWasMaximized;
    private WindowStyle _fullscreenStyle;
    private ResizeMode _fullscreenResize;
    private Popup? _edgePopup;
    private DispatcherTimer? _edgeTimer;
    private DateTime? _edgeAwaySince;

    /// <summary>"normal", "collapsed" or "fullscreen"; used by the self-test and the play lab.</summary>
    internal string CloudLayoutName => _cloudFullscreen ? "fullscreen" : _cloudCollapsed ? "collapsed" : "normal";
    internal event Action<string>? CloudLayoutChanged;

    /// <summary>The sidebar and page area have no names, so they are found by column.</summary>
    private void InitializeCloudLayout()
    {
        _cloudSidebar = DailyDragSurface.Children.OfType<Border>().FirstOrDefault(b => Grid.GetColumn(b) == 0);
        _cloudPages = DailyDragSurface.Children.OfType<Grid>().FirstOrDefault(g => Grid.GetColumn(g) == 1);
        _normalMinWidth = MinWidth;
        _normalMinHeight = MinHeight;
        _cloudPanelWidth = CloudPanelColumn.Width;
        CloudGamePanel.CollapseRequested = () => ToggleCloudCollapsed();
        CloudGamePanel.FullscreenRequested = () => SetCloudFullscreen(!_cloudFullscreen);
        CloudGamePanel.ErrorBannerChanged += text => _shield?.SetError(_cloudFullscreen ? text : null);
        if (ViewModel.CloudSidebarCollapsedSetting) SetCloudCollapsed(true, save: false);
        UpdateCloudLayoutUi();
        Loaded += (_, _) => CreateEdgeIcon();
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnCloudDisplayChanged;
        Closed += (_, _) => Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnCloudDisplayChanged;
        DpiChanged += (_, _) => { if (_cloudFullscreen) Dispatcher.BeginInvoke(FitFullscreen, DispatcherPriority.Background); };
    }

    private void OnCloudDisplayChanged(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(() => { if (_cloudFullscreen) FitFullscreen(); _shield?.Refresh(); }, DispatcherPriority.Background);

    internal void ToggleCloudCollapsed()
    {
        if (CloudLayoutLockedForNavigation()) return;
        if (_cloudFullscreen)
        {
            _shield?.ShowToast($"全屏时不能收起或展开侧栏，请先按 {ViewModel.CloudHotkeys.Fullscreen.Text} 退出全屏", TimeSpan.FromSeconds(3));
            return;
        }
        SetCloudCollapsed(!_cloudCollapsed);
    }

    private void SetCloudCollapsed(bool collapsed, bool save = true)
    {
        if (!IsCloudMode && _cloud is null) return;
        var gameFocused = IsGameFocused();
        _cloudCollapsed = collapsed;
        ApplyCloudColumns();
        if (save)
        {
            ViewModel.SaveCloudSidebarCollapsed(collapsed);
            LogCloud(collapsed ? "已收起侧栏：只显示游戏画面" : "已展开侧栏");
        }
        UpdateCloudLayoutUi();
        RestoreGameFocus(gameFocused);
    }

    private void ApplyCloudColumns()
    {
        var columns = DailyDragSurface.ColumnDefinitions;
        var hide = _cloudCollapsed || _cloudFullscreen;
        if (hide)
        {
            if (CloudPanelColumn.Width.IsAbsolute)
                _cloudPanelWidth = new GridLength(CloudPanelColumn.ActualWidth > 0 ? CloudPanelColumn.ActualWidth : CloudPanelColumn.Width.Value);
            columns[0].Width = new GridLength(0);
            columns[1].Width = new GridLength(0);
            CloudSplitterColumn.Width = new GridLength(0);
            CloudPanelColumn.MinWidth = 0;
            CloudPanelColumn.Width = new GridLength(1, GridUnitType.Star);
            if (_cloudSidebar is not null) _cloudSidebar.Visibility = Visibility.Collapsed;
            if (_cloudPages is not null) _cloudPages.Visibility = Visibility.Collapsed;
            CloudPanelSplitter.Visibility = Visibility.Collapsed;
            MinWidth = _cloudFullscreen ? 0 : CollapsedMinWidth;
            MinHeight = _cloudFullscreen ? 0 : CollapsedMinHeight;
        }
        else
        {
            columns[0].Width = new GridLength(206);
            columns[1].Width = new GridLength(1, GridUnitType.Star);
            CloudSplitterColumn.Width = new GridLength(6);
            CloudPanelColumn.MinWidth = 400;
            CloudPanelColumn.Width = _cloudPanelWidth;
            if (_cloudSidebar is not null) _cloudSidebar.Visibility = Visibility.Visible;
            if (_cloudPages is not null) _cloudPages.Visibility = Visibility.Visible;
            CloudPanelSplitter.Visibility = Visibility.Visible;
            MinWidth = _normalMinWidth;
            MinHeight = _normalMinHeight;
            if (WindowState == WindowState.Normal && IsLoaded)
            {
                var work = SystemParameters.WorkArea;
                if (Width < MinWidth) Width = Math.Min(MinWidth, work.Width);
                if (Height < MinHeight) Height = Math.Min(MinHeight, work.Height);
                if (Left + Width > work.Right) Left = Math.Max(work.Left, work.Right - Width);
                if (Top + Height > work.Bottom) Top = Math.Max(work.Top, work.Bottom - Height);
            }
        }
    }

    private void UpdateCloudLayoutUi()
    {
        var keys = ViewModel.CloudHotkeys;
        CloudGamePanel.SetLayoutState(_cloudCollapsed, _cloudFullscreen, keys.Collapse.Text, keys.Fullscreen.Text);
        if (_edgePopup?.Child is Button edge) edge.ToolTip = $"展开侧栏（{keys.Collapse.Text}）";
        _shield?.SetError(_cloudFullscreen ? CloudGamePanel.CurrentError : null);
        _shield?.Refresh();
        CloudLayoutChanged?.Invoke(CloudLayoutName);
    }

    internal void SetCloudFullscreen(bool on)
    {
        if (on == _cloudFullscreen || _cloud is null || CloudLayoutLockedForNavigation()) return;
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == 0) return;
        var gameFocused = IsGameFocused();
        if (on)
        {
            _fullscreenPlacement = new CloudNative.WindowPlacement { Length = System.Runtime.InteropServices.Marshal.SizeOf<CloudNative.WindowPlacement>() };
            CloudNative.GetWindowPlacement(handle, ref _fullscreenPlacement);
            _fullscreenWasMaximized = WindowState == WindowState.Maximized;
            _fullscreenStyle = WindowStyle;
            _fullscreenResize = ResizeMode;
            // Chosen before the window changes size.
            var monitor = CloudNative.MonitorFromWindow(handle, CloudNative.MonitorDefaultToNearest);
            _cloudFullscreen = true;
            if (WindowState == WindowState.Maximized) WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            ApplyCloudColumns();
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
            WindowStyle = _fullscreenStyle;
            ResizeMode = _fullscreenResize;
            ApplyCloudColumns();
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
        var handle = new WindowInteropHelper(this).Handle;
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
            if (IsGameFocused() || _cloud?.AutomationMode == true || !IsActive) return;
            CloudGamePanel.View.Focus();
            LogCloud("切换显示后，键盘焦点已还给游戏画面");
        }, DispatcherPriority.Input);
    }

    private void CreateEdgeIcon()
    {
        var button = new Button
        {
            Content = "", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 14,
            Width = 26, Height = 72, Padding = new Thickness(0), Cursor = Cursors.Hand,
            ToolTip = $"展开侧栏（{ViewModel.CloudHotkeys.Collapse.Text}）"
        };
        System.Windows.Automation.AutomationProperties.SetName(button, "展开侧栏");
        button.Click += (_, _) => { CloseEdgeIcon(); if (!CloudLayoutLockedForNavigation()) SetCloudCollapsed(false); };
        _edgePopup = new Popup
        {
            PlacementTarget = DailyDragSurface, Placement = PlacementMode.Relative, AllowsTransparency = true,
            StaysOpen = true, Child = button, Focusable = false
        };
        // The browser is a separate native window, so its mouse moves never reach WPF; read the cursor instead.
        _edgeTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Background, (_, _) => UpdateEdgeIcon(), Dispatcher);
        _edgeTimer.Start();
    }

    private void UpdateEdgeIcon()
    {
        if (_edgePopup is null) return;
        var wanted = _cloudCollapsed && !_cloudFullscreen && IsActive && WindowState != WindowState.Minimized && IsVisible
            && CloudNative.IsCursorShowing() && PresentationSource.FromVisual(DailyDragSurface) is not null;
        if (!wanted) { CloseEdgeIcon(); return; }
        CloudNative.GetCursorPos(out var cursor);
        var topLeft = DailyDragSurface.PointToScreen(new Point(0, 0));
        var bottomRight = DailyDragSurface.PointToScreen(new Point(DailyDragSurface.ActualWidth, DailyDragSurface.ActualHeight));
        var nearEdge = cursor.X >= topLeft.X - 1 && cursor.X <= topLeft.X + 3 && cursor.Y >= topLeft.Y && cursor.Y <= bottomRight.Y;
        if (nearEdge)
        {
            _edgeAwaySince = null;
            if (!_edgePopup.IsOpen)
            {
                _edgePopup.HorizontalOffset = 0;
                _edgePopup.VerticalOffset = Math.Max(0, (DailyDragSurface.ActualHeight - 72) / 2);
                _edgePopup.IsOpen = true;
            }
            return;
        }
        if (!_edgePopup.IsOpen) return;
        if (_edgePopup.Child.IsMouseOver) { _edgeAwaySince = null; return; }
        _edgeAwaySince ??= DateTime.UtcNow;
        if (DateTime.UtcNow - _edgeAwaySince.Value > TimeSpan.FromSeconds(1)) CloseEdgeIcon();
    }

    private void CloseEdgeIcon()
    {
        if (_edgePopup is { IsOpen: true }) _edgePopup.IsOpen = false;
        _edgeAwaySince = null;
    }
}
