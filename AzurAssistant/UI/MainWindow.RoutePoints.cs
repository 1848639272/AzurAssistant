using System.ComponentModel;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace AzurAssistant.UI;

public partial class MainWindow
{
    private Window? _routePointWindow;
    private bool _routePointWindowDismissed;
    private bool _routePointLayoutPending;

    private void InitializeRoutePointWindow()
    {
        RouteEditTabs.SelectedItem = ViewModel.IsRouteDraftOpen ? RouteOptionsTab : RouteLocationTab;
        ViewModel.PropertyChanged += OnRoutePointStateChanged;
        Loaded += (_, _) => RefreshRoutePointWindow();
        StateChanged += (_, _) => RefreshRoutePointWindow();
        IsVisibleChanged += (_, _) => RefreshRoutePointWindow();
        LocationChanged += (_, _) => QueueRoutePointLayout();
        SizeChanged += (_, _) => QueueRoutePointLayout();
        DpiChanged += (_, _) => QueueRoutePointLayout();
        Closed += (_, _) =>
        {
            ViewModel.PropertyChanged -= OnRoutePointStateChanged;
            _routePointWindow?.Close();
        };
    }

    private void OnRoutePointStateChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.IsRouteDraftOpen))
            RouteEditTabs.SelectedItem = ViewModel.IsRouteDraftOpen ? RouteOptionsTab : RouteLocationTab;
        if (e.PropertyName is nameof(MainViewModel.IsRouteEditorPage) or nameof(MainViewModel.IsRouteDraftOpen))
            RefreshRoutePointWindow();
    }

    private void OnOpenRoutePointWindow(object sender, RoutedEventArgs e)
    {
        _routePointWindowDismissed = false;
        RefreshRoutePointWindow();
        _routePointWindow?.Activate();
    }

    private void RefreshRoutePointWindow()
    {
        if (!ViewModel.IsRouteDraftOpen) _routePointWindowDismissed = false;
        if (!IsLoaded || !IsVisible || _closing || WindowState == WindowState.Minimized
            || !ViewModel.IsRouteEditorPage || !ViewModel.IsRouteDraftOpen || _routePointWindowDismissed)
        {
            if (_routePointWindow?.IsVisible == true) _routePointWindow.Hide();
            return;
        }
        if (_routePointWindow?.IsVisible == true) return;
        if (_routePointWindow is null)
        {
            var list = new RoutePointList { Margin = new Thickness(12) };
            list.EnableDraftSelection();
            var pane = new Window
            {
                Title = "路线点位", Icon = Icon, FontFamily = FontFamily, FontSize = FontSize,
                DataContext = ViewModel, Content = list, Width = 344, Height = Height,
                MinWidth = 272, MinHeight = 320, UseLayoutRounding = true,
                WindowStartupLocation = WindowStartupLocation.Manual, ShowActivated = false,
                Left = Left + ActualWidth, Top = Top
            };
            pane.SetResourceReference(BackgroundProperty, "WindowBackground");
            pane.SetResourceReference(ForegroundProperty, "Ink");
            ThemePalette.Apply(pane, ViewModel.EffectiveDarkMode);
            pane.Closed += (_, _) =>
            {
                _routePointWindow = null;
                _routePointWindowDismissed = ViewModel.IsRouteDraftOpen;
            };
            _routePointWindow = pane;
        }
        LayoutRoutePointWindow(makeRoom: true);
        _routePointWindow.Show();
        LayoutRoutePointWindow(makeRoom: false);
    }

    private void QueueRoutePointLayout()
    {
        if (_routePointWindow?.IsVisible != true || _routePointLayoutPending) return;
        _routePointLayoutPending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            _routePointLayoutPending = false;
            if (_routePointWindow?.IsVisible == true) LayoutRoutePointWindow(makeRoom: false);
        }));
    }

    private void LayoutRoutePointWindow(bool makeRoom)
    {
        if (_routePointWindow is not { } pane) return;
        var main = new WindowInteropHelper(this).Handle;
        if (main == 0 || !CloudNative.GetWindowRect(main, out var rect)) return;
        var monitor = CloudNative.MonitorFromWindow(main, CloudNative.MonitorDefaultToNearest);
        var info = new CloudNative.MonitorInfo { Size = System.Runtime.InteropServices.Marshal.SizeOf<CloudNative.MonitorInfo>() };
        if (!CloudNative.GetMonitorInfo(monitor, ref info)) return;
        var work = info.Work;
        var dpi = VisualTreeHelper.GetDpi(this);
        var minPaneWidth = (int)Math.Ceiling(pane.MinWidth * dpi.DpiScaleX);
        var minMainWidth = (int)Math.Ceiling(MinWidth * dpi.DpiScaleX);
        var requestedPaneWidth = (int)Math.Ceiling(pane.Width * dpi.DpiScaleX);
        var paneWidth = Math.Min(work.Width, Math.Clamp(work.Width - minMainWidth, minPaneWidth,
            Math.Max(requestedPaneWidth, minPaneWidth)));
        var paneHeight = Math.Min(rect.Height, work.Height);
        var y = Math.Clamp(rect.Top, work.Top, work.Bottom - paneHeight);
        const uint positionFlags = CloudNative.SwpNoZOrder | CloudNative.SwpNoOwnerZOrder | CloudNative.SwpNoActivate;

        if (makeRoom && WindowState == WindowState.Normal && minMainWidth + paneWidth <= work.Width)
        {
            var mainWidth = Math.Min(rect.Width, work.Width - paneWidth);
            var x = Math.Clamp(rect.Left, work.Left, work.Right - mainWidth - paneWidth);
            if (x != rect.Left || mainWidth != rect.Width)
            {
                CloudNative.SetWindowPos(main, 0, x, rect.Top, mainWidth, rect.Height, positionFlags);
                if (!CloudNative.GetWindowRect(main, out rect)) return;
            }
        }
        var paneX = Math.Clamp(rect.Right, work.Left, work.Right - paneWidth);
        var handle = new WindowInteropHelper(pane).EnsureHandle();
        CloudNative.SetWindowPos(handle, 0, paneX, y, paneWidth, paneHeight, positionFlags);
    }
}
