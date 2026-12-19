using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using AzurAssistant.CloudGame;

namespace AzurAssistant.UI;

/// <summary>The cloud game area. Never collapsed: a hidden browser stops painting and the task loses its frames.</summary>
public partial class CloudGamePanel : UserControl
{
    private static readonly Brush ErrorBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xC6, 0x28, 0x28)));
    private static readonly Brush PromptBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x8D, 0x5A, 0x00)));
    private readonly DispatcherTimer _timer;
    private CloudGameHost? _host;
    private Action<bool>? _saveMuted;
    private Func<Task>? _runDiagnostic;
    private Func<Task>? _runSelfTest;
    private Func<Task>? _runPlayLab;
    private Func<Task>? _runJumpTest;
    private Window? _window;
    private bool _busy;
    private bool _errorShown;
    private bool _fullscreen;

    /// <summary>Toolbar icons; the main window owns the layout.</summary>
    internal Action? CollapseRequested { get; set; }
    internal Action? AttentionRequested { get; set; }
    internal Action? FullscreenRequested { get; set; }
    /// <summary>The red banner text, or null when it goes away; full screen shows it elsewhere.</summary>
    internal event Action<string?>? ErrorBannerChanged;
    internal string? CurrentError => _errorShown ? BannerText.Text : null;

    public CloudGamePanel()
    {
        InitializeComponent();
        View.DefaultBackgroundColor = System.Drawing.Color.Black;
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background, (_, _) => RefreshStatus(), Dispatcher);
        Loaded += OnLoaded;
        Unloaded += (_, _) => _timer.Stop();
    }

    private static Brush Freeze(Brush brush) { brush.Freeze(); return brush; }

    internal void Attach(CloudGameHost host, bool lock1080p, bool muted, Action<bool> saveMuted, Func<Task> runDiagnostic, Func<Task> runSelfTest,
        Func<Task> runPlayLab, Func<Task> runJumpTest)
    {
        _host = host;
        _saveMuted = saveMuted;
        _runDiagnostic = runDiagnostic;
        _runSelfTest = runSelfTest;
        _runPlayLab = runPlayLab;
        _runJumpTest = runJumpTest;
        MuteButton.IsChecked = muted;
        host.FatalRaised += reason => Dispatcher.BeginInvoke(() =>
        {
            if (host.IsSelfTestActive) return;
            ShowBanner($"云游戏已断开：{reason}。正在运行的任务会停止。请在游戏页面处理后重新进入游戏。", error: true);
            AttentionRequested?.Invoke();
        });
        host.NoticeRaised += (message, error) => Dispatcher.BeginInvoke(() =>
        {
            if (host.IsSelfTestActive) return;
            ShowBanner(message, error);
            if (error) AttentionRequested?.Invoke();
        });
        _ = host.InitializeAsync(View, lock1080p, muted);
        _timer.Start();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_window is not null) return;
        _window = Window.GetWindow(this);
        if (_window is null) return;
        _window.StateChanged += (_, _) =>
        {
            UpdateHostVisibility();
            Dispatcher.BeginInvoke(LayoutBanner, DispatcherPriority.Loaded);
        };
        _window.IsVisibleChanged += (_, _) => { UpdateHostVisibility(); LayoutBanner(); };
        SizeChanged += (_, e) => { if (e.WidthChanged && _bannerOpen) LayoutBanner(); };
        _window.DpiChanged += (_, _) => Dispatcher.BeginInvoke(LayoutBanner, DispatcherPriority.Loaded);
        LayoutBanner();
    }

    private void UpdateHostVisibility()
    {
        if (_host is null || _window is null) return;
        var hidden = _window.WindowState == WindowState.Minimized || !_window.IsVisible;
        if (hidden == _host.IsHostMinimized) return;
        _host.IsHostMinimized = hidden;
        if (hidden) ShowBanner("云游戏窗口已最小化：云游戏画面会暂停，任务无法继续。云游戏模式下窗口可以被其他窗口遮挡，但请不要最小化。", error: true);
        else if (_errorShown && _host.FatalReason is null) HideBanner();
    }

    private void RefreshStatus()
    {
        if (_host is null) return;
        var s = _host.Status;
        var game = s.Game is { } g ? $" · 画面 {g.Width}×{g.Height}（{g.Kind}）" : "";
        var lockText = (s.InnerWidth > 0 ? $" · 网页 {s.InnerWidth:0}×{s.InnerHeight:0}" : "") +
            (_host.Is1080pApplied ? "（1080p 锁定中）" : _host.Lock1080p ? "（实际大小，任务时锁定 1080p）" : "（未锁定 1080p）");
        var visibility = s.Visibility == "hidden" ? " · 网页不可见！" : "";
        var pointer = _host.AutomationMode ? " · 自动任务运行中（手动操作已屏蔽）"
            : _host.CoexistMode ? " · 实时辅助运行中（可同时游玩）" + (_host.PointerLocked ? "，鼠标已锁定" : "") : _host.PointerLocked ? " · 鼠标已锁定（按 Esc 显示鼠标）" : "";
        StatusText.Text = $"状态：{s.Description}{game}{lockText} · 截图：{_host.CaptureMethod}{visibility}{pointer} · 转视角 ×{_host.MouseSensitivity:0.##}（{_host.MouseSensitivitySource}） · {_build}";
        RefreshNetwork();
        RefreshSimulation();
    }

    private bool _networkLineFailed;

    /// <summary>The network line, amber when fluctuating and red when severe.</summary>
    private void RefreshNetwork()
    {
        if (_host is null) return;
        string text;
        CloudNetworkTier tier;
        // A status line must never take the assistant down.
        try { (text, tier) = _host.Network.StatusLine(); }
        catch (Exception ex)
        {
            if (!_networkLineFailed) _host.Log($"网络状态栏出错（已隐藏，不影响任务）：{ex}");
            _networkLineFailed = true;
            (text, tier) = ("", CloudNetworkTier.Unknown);
        }
        if (_host.NetworkPaused && text.Length > 0) text = "任务已暂停 · " + text;
        NetworkText.Text = text;
        NetworkText.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (_host.NetworkPaused || tier == CloudNetworkTier.Severe) NetworkText.Foreground = ErrorBrush;
        else if (tier == CloudNetworkTier.Fluctuating) NetworkText.Foreground = PromptBrush;
        else NetworkText.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
    }

    /// <summary>Updates the toolbar icons and switches the full-screen presentation (no toolbar, banner or status line).</summary>
    internal void SetLayoutState(bool collapsed, bool fullscreen, string collapseKey, string fullscreenKey)
    {
        CollapseButton.Content = collapsed ? "" : "";
        CollapseButton.ToolTip = collapsed ? $"显示控制台（{collapseKey}）" : $"隐藏控制台（{collapseKey}）";
        FullscreenButton.Content = fullscreen ? "" : "";
        FullscreenButton.ToolTip = fullscreen ? $"退出全屏（{fullscreenKey}）" : $"全屏（{fullscreenKey}）";
        if (_fullscreen == fullscreen) return;
        _fullscreen = fullscreen;
        var shown = fullscreen ? Visibility.Collapsed : Visibility.Visible;
        Toolbar.Visibility = shown;
        StatusArea.Visibility = shown;
        SimulationBar.Visibility = fullscreen || SimulationButton.IsChecked != true ? Visibility.Collapsed : Visibility.Visible;
        LayoutBanner();
        ViewFrame.Margin = fullscreen ? new Thickness(0) : new Thickness(12, 0, 12, 0);
        if (fullscreen) Root.Background = Brushes.Black;
        else Root.SetResourceReference(Panel.BackgroundProperty, "SidebarBackground");
    }

    private string _build = "";
    private string? _logDirectory;

    internal void SetBuildInfo(string build, string logDirectory)
    {
        _build = build;
        _logDirectory = logDirectory;
        LogsButton.ToolTip = "打开这次运行写日志的文件夹：" + logDirectory;
    }

    private void OnOpenLogs(object sender, RoutedEventArgs e)
    {
        if (_logDirectory is null) return;
        try
        {
            System.IO.Directory.CreateDirectory(_logDirectory);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(_logDirectory) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        { ShowBanner("无法打开日志文件夹：" + ex.Message, error: false); }
    }

    private bool _bannerOpen;

    // Resize only the bottom edge. Track the actual addition so replacing a message
    // or resizing the window by hand never accumulates extra height.
    private int _addedPixels;
    private bool _arrangingBanner;

    private void LayoutBanner()
    {
        if (_arrangingBanner || _window is not { IsVisible: true } window ||
            window.WindowState == WindowState.Minimized || ActualWidth <= 0) return;

        _arrangingBanner = true;
        try
        {
            if (_fullscreen)
            {
                Banner.Visibility = Visibility.Collapsed;
                BannerSpace.Height = new GridLength(0);
                return;
            }
            var visible = _bannerOpen && BannerText.Text.Length > 0;
            Banner.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            var dpi = VisualTreeHelper.GetDpi(this).DpiScaleY;
            var added = 0;
            if (window.WindowState == WindowState.Normal && (visible || _addedPixels > 0))
            {
                var handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
                if (CloudNative.GetWindowRect(handle, out var bounds))
                {
                    var baseHeight = Math.Max((int)Math.Ceiling(window.MinHeight * dpi), bounds.Height - _addedPixels);
                    var monitor = CloudNative.MonitorFromWindow(handle, CloudNative.MonitorDefaultToNearest);
                    var info = new CloudNative.MonitorInfo { Size = System.Runtime.InteropServices.Marshal.SizeOf<CloudNative.MonitorInfo>() };
                    if (visible && CloudNative.GetMonitorInfo(monitor, ref info))
                    {
                        Banner.MaxHeight = double.PositiveInfinity;
                        Banner.Margin = new Thickness(12, 0, 12, 8);
                        Banner.Padding = new Thickness(12, 6, 12, 6);
                        Banner.Measure(new Size(ActualWidth, double.PositiveInfinity));
                        var needed = (int)Math.Ceiling(Banner.DesiredSize.Height * dpi);
                        if (bounds.Top + baseHeight + needed <= info.Work.Bottom) added = needed;
                    }
                    if (bounds.Height != baseHeight + added)
                    {
                        CloudNative.SetWindowPos(handle, 0, bounds.Left, bounds.Top, bounds.Width, baseHeight + added,
                            CloudNative.SwpNoZOrder | CloudNative.SwpNoOwnerZOrder | CloudNative.SwpNoActivate);
                        if (CloudNative.GetWindowRect(handle, out var actual))
                            added = Math.Max(0, actual.Height - baseHeight);
                    }
                    _addedPixels = added;
                }
            }

            // A maximized window or one on the work-area edge has no room to grow.
            // Keep the status row measured and temporarily show the message in it.
            var compact = visible && added == 0;
            BannerSpace.Height = new GridLength(added / dpi);
            StatusArea.Visibility = compact ? Visibility.Hidden : Visibility.Visible;
            Grid.SetRow(Banner, compact ? 3 : 4);
            if (compact)
            {
                Banner.Margin = new Thickness(12, 0, 12, 0);
                Banner.Padding = new Thickness(10, 0, 10, 0);
                Banner.MaxHeight = Math.Max(32, StatusArea.DesiredSize.Height);
            }
        }
        finally { _arrangingBanner = false; }
    }


    internal void ShowBanner(string text, bool error)
    {
        BannerText.Text = text;
        Banner.Background = error ? ErrorBrush : PromptBrush;
        _bannerOpen = true;
        var wasError = _errorShown;
        _errorShown = error;
        LayoutBanner();
        if (error || wasError) ErrorBannerChanged?.Invoke(error ? text : null);
    }

    internal void ShowPrompt(string? text)
    {
        if (text is null) { if (!_errorShown) HideBanner(); return; }
        if (!_errorShown) ShowBanner(text, error: false);
    }

    private void HideBanner()
    {
        _bannerOpen = false;
        LayoutBanner();
        var wasError = _errorShown;
        _errorShown = false;
        if (wasError) ErrorBannerChanged?.Invoke(null);
    }

    private void OnCollapse(object sender, RoutedEventArgs e) => CollapseRequested?.Invoke();
    private void OnFullscreen(object sender, RoutedEventArgs e) => FullscreenRequested?.Invoke();
    private async void OnPlayLab(object sender, RoutedEventArgs e) => await RunExclusiveAsync(_runPlayLab);
    private async void OnJumpTest(object sender, RoutedEventArgs e) => await RunExclusiveAsync(_runJumpTest);

    /// <summary>The game picture in physical screen pixels, or null when it is not laid out.</summary>
    internal CloudNative.Rect? ViewScreenRect()
    {
        if (!View.IsVisible || View.ActualWidth < 1 || View.ActualHeight < 1 || PresentationSource.FromVisual(View) is null) return null;
        var a = View.PointToScreen(new Point(0, 0));
        var b = View.PointToScreen(new Point(View.ActualWidth, View.ActualHeight));
        return new CloudNative.Rect { Left = (int)Math.Round(a.X), Top = (int)Math.Round(a.Y), Right = (int)Math.Round(b.X), Bottom = (int)Math.Round(b.Y) };
    }

    private void OnDismissBanner(object sender, RoutedEventArgs e) => HideBanner();

    private void OnSimulation(object sender, RoutedEventArgs e)
    {
        if (_host is null) return;
        var on = SimulationButton.IsChecked == true;
        _host.Simulator.SetActive(on);
        SimulationBar.Visibility = on && !_fullscreen ? Visibility.Visible : Visibility.Collapsed;
        RefreshSimulation();
    }

    private void OnSimulationEffect(object sender, RoutedEventArgs e)
    {
        if (_host is null || sender is not FrameworkElement { Tag: string tag }) return;
        var parts = tag.Split(':');
        if (!Enum.TryParse<CloudSimEffect>(parts[0], out var effect)) return;
        if (_host.Simulator.Start(effect, TimeSpan.FromSeconds(double.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture))) is { } refusal)
            ShowBanner("网络模拟：" + refusal, error: false);
        RefreshSimulation();
    }

    private void OnSimulationClear(object sender, RoutedEventArgs e)
    {
        _host?.Simulator.ClearEffects();
        RefreshSimulation();
    }

    private void OnRealDisconnectTest(object sender, RoutedEventArgs e)
    {
        if (_host is null) return;
        if (MessageBox.Show(Window.GetWindow(this)!,
                "真实断开测试会真的通过悬浮球「退出游戏」结束本次云游戏，然后由助手重新点「开始游戏」（只点免费按钮，可能要排队）、进入游戏，" +
                "并从中断的地方接着做。这算 1 次真实的自动重进（每次运行最多 2 次）。\n\n确定要做吗？", "蔚蓝助手 · 真实断开测试",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        if (_host.Simulator.RequestRealDisconnect() is { } refusal) ShowBanner("真实断开测试：" + refusal, error: false);
    }

    private void RefreshSimulation()
    {
        if (_host is null) return;
        var text = _host.Simulator.Describe();
        SimulationText.Text = text;
        SimulationText.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (SimulationButton.IsChecked != _host.Simulator.Active) SimulationButton.IsChecked = _host.Simulator.Active;
    }

    private async void OnReload(object sender, RoutedEventArgs e)
    {
        if (_host is null) return;
        if (_host.IsStreaming && MessageBox.Show(Window.GetWindow(this)!, "刷新页面会断开正在进行的云游戏，确定要刷新吗？", "蔚蓝助手",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        try { await _host.ReloadAsync(); }
        catch (InvalidOperationException ex) { ShowBanner(ex.Message, error: true); }
    }

    private void OnMute(object sender, RoutedEventArgs e)
    {
        var muted = MuteButton.IsChecked == true;
        _host?.SetMuted(muted);
        _saveMuted?.Invoke(muted);
    }

    private async void OnDiagnostic(object sender, RoutedEventArgs e) => await RunExclusiveAsync(_runDiagnostic);
    private async void OnSelfTest(object sender, RoutedEventArgs e) => await RunExclusiveAsync(_runSelfTest);

    private async void OnPageSnapshot(object sender, RoutedEventArgs e) => await RunExclusiveAsync(async () =>
    {
        if (_host is null) return;
        var path = await CloudPageSnapshot.SaveAsync(_host, "手动点击「网页快照」");
        ShowBanner(path is null ? "网页快照保存失败，详见日志。" : $"已保存网页快照：{path}", error: path is null);
    });

    private async Task RunExclusiveAsync(Func<Task>? action)
    {
        if (_busy || action is null) return;
        _busy = true;
        DiagnosticButton.IsEnabled = SelfTestButton.IsEnabled = ReloadButton.IsEnabled = PlayLabButton.IsEnabled = false;
        try { await action(); }
        finally
        {
            _busy = false;
            DiagnosticButton.IsEnabled = SelfTestButton.IsEnabled = ReloadButton.IsEnabled = PlayLabButton.IsEnabled = true;
        }
    }

    /// <summary>The panel centre in screen pixels, used to detect that another window covers the game.</summary>
    internal Point ViewCenterOnScreen() => View.PointToScreen(new Point(View.ActualWidth / 2, View.ActualHeight / 2));
}

/// <summary>Arranges its child at the largest centred 16:9 rectangle.</summary>
public sealed class AspectRatioBox : Decorator
{
    private static Size Fit(Size available)
    {
        var width = double.IsInfinity(available.Width) ? 960 : available.Width;
        var height = width * 9 / 16;
        if (!double.IsInfinity(available.Height) && height > available.Height) { height = available.Height; width = height * 16 / 9; }
        return new Size(Math.Max(0, Math.Floor(width)), Math.Max(0, Math.Floor(height)));
    }

    protected override Size MeasureOverride(Size constraint)
    {
        var size = Fit(constraint);
        Child?.Measure(size);
        return size;
    }

    protected override Size ArrangeOverride(Size arrangeSize)
    {
        var size = Fit(arrangeSize);
        Child?.Arrange(new Rect((arrangeSize.Width - size.Width) / 2, (arrangeSize.Height - size.Height) / 2, size.Width, size.Height));
        return arrangeSize;
    }
}
