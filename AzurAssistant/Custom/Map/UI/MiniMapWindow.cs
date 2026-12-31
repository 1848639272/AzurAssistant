using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;

using AzurAssistant.Features.WorldMap;

namespace AzurAssistant.UI;

/// <summary>
/// 置顶悬浮地图，支持拖动、缩放、鼠标穿透和共享轨迹。

/// </summary>
internal sealed class MiniMapWindow : Window
{
    private sealed class MiniMapState
    {
        public double Left { get; set; } = double.NaN;
        public double Top { get; set; } = double.NaN;
        public double Width { get; set; } = 300;
        public double Height { get; set; } = 300;
        public double RadiusMeters { get; set; } = 90;
        public double Opacity { get; set; } = 0.85;

        public bool Transparent { get; set; }
    }

    private const double DefaultRadius = 90, MinRadius = 25, MaxRadius = 600;
    private const double MinOpacity = 0.3, MaxOpacity = 1.0, OpacityStep = 0.08;
    private const int MiniMapHotkeyId = 0x4D21;
    private const uint ModAlt = 0x0001, ModControl = 0x0002, ModNoRepeat = 0x4000;
    private const uint VirtualKeyM = 0x4D;
    private static readonly string StatePath = Path.Combine(
        AzurAssistant.Runtime.AssistantPaths.Current.UserDirectory, "data", "mini-map.json");
    private static readonly Brush FrameBackground = Frozen(Color.FromArgb(0xDC, 0x0B, 0x13, 0x15));
    private static readonly Brush FrameBorder = Frozen(Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF));
    private static readonly Brush HeaderBackground = Frozen(Color.FromArgb(0x40, 0x00, 0x00, 0x00));
    private static readonly Brush StatusBackground = Frozen(Color.FromArgb(0xA6, 0x0B, 0x13, 0x15));
    private static readonly Brush TextBrush = Frozen(Color.FromArgb(0xEE, 0xFF, 0xFF, 0xFF));

    private readonly WorldMapStateStore _store;
    private readonly Window? _owner;
    private readonly Grid _root = new();
    private readonly MapCanvas _canvas = new() { ClipToBounds = true };
    private readonly TextBlock _title = new() { FontSize = 11, Foreground = TextBrush, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(9, 0, 0, 0) };
    private readonly TextBlock _status = new() { FontSize = 10, Foreground = TextBrush, Text = "等待定位…" };
    private readonly Border _statusBox;

    private const string DefaultHint = "Ctrl+Alt+M 显示/隐藏 · 右键菜单 · 取消穿透后底部滑轨调透明度 · 滚轮缩放";
    private readonly TextBlock _hint = new() { FontSize = 9, Foreground = TextBrush, Text = DefaultHint };
    private readonly Border _hintBox;
    private Border? _opacityBar;
    private Slider? _opacitySlider;
    private TextBlock? _opacityLabel;
    private readonly DispatcherTimer _hintTimer = new() { Interval = TimeSpan.FromSeconds(6) };
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private readonly MiniMapState _state;
    private MenuItem _throughItem = null!;

    private MenuItem _rangeItem = null!;
    private MenuItem _rangeMinusItem = null!;
    private MenuItem _rangePlusItem = null!;
    private HwndSource? _source;
    private bool _hotkeyRegistered;
    private bool _hotkeyWarned;
    private readonly Dictionary<string, List<WorldMapPoi>> _allPois = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _allPoisRevision = new(StringComparer.Ordinal);
    private IReadOnlyList<WorldMapRoute> _allRoutes = [];
    private WorldMapRegion _region = WorldMapRegion.All[0];

    private (double X, double Y)? _player;
    private string? _singleShownId;

    private double _radiusMeters;
    private bool _regionReady, _transparent, _closing;
    private volatile bool _externalStoreChange;

    public event Action<bool>? TransparencyChanged;
    public event Action? RangeRingChanged;

    public MiniMapWindow(WorldMapStateStore store, Window? owner = null)
    {

        _store = store;
        _owner = owner;
        _state = LoadState();
        _transparent = _state.Transparent;
        _radiusMeters = Math.Clamp(_state.RadiusMeters, MinRadius, MaxRadius);

        Title = "悬浮小地图";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Width = Math.Clamp(_state.Width, 160, 600);
        Height = Math.Clamp(_state.Height, 160, 600);
        var work = SystemParameters.WorkArea;
        var left = double.IsNaN(_state.Left) ? work.Right - Width - 24 : _state.Left;
        var top = double.IsNaN(_state.Top) ? work.Top + 90 : _state.Top;
        Left = Math.Clamp(left, work.Left, Math.Max(work.Left, work.Right - Width));
        Top = Math.Clamp(top, work.Top, Math.Max(work.Top, work.Bottom - Height));
        if (left < work.Left || left > work.Right - 80 || top < work.Top || top > work.Bottom - 60)
        {
            Left = Math.Clamp(Left, work.Left, Math.Max(work.Left, work.Right - Width));
            Top = Math.Clamp(Top, work.Top, Math.Max(work.Top, work.Bottom - Height));
        }

        var frame = new Border
        {
            CornerRadius = new CornerRadius(10),
            Background = FrameBackground,
            BorderBrush = FrameBorder,
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
        };
        var layout = new Grid();
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(24) });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // ---- 顶栏：标题 + 关闭 ----
        var header = new Border { Background = HeaderBackground };
        var headerGrid = new Grid();
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerGrid.Children.Add(_title);
        var close = new Button
        {
            Content = "×",
            Width = 26,
            Height = 22,
            FontSize = 14,
            Padding = new Thickness(0),
            Focusable = false,
            Background = Brushes.Transparent,
            Foreground = TextBrush,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
            ToolTip = "关闭悬浮小地图",
        };
        close.Click += (_, _) => Close();
        Grid.SetColumn(close, 1);
        headerGrid.Children.Add(close);
        header.Child = headerGrid;
        Grid.SetRow(header, 0);
        layout.Children.Add(header);

        // ---- 地图画布 ----
        var canvasHost = new Grid { ClipToBounds = true };
        canvasHost.Children.Add(_canvas);
        _statusBox = new Border
        {
            Background = StatusBackground,
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(6, 2, 6, 2),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(6, 6, 0, 0),
            IsHitTestVisible = false,
            Child = _status,
        };
        canvasHost.Children.Add(_statusBox);
        _hintBox = new Border
        {
            Background = StatusBackground,
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(6, 2, 6, 2),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(6, 0, 0, 6),
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
            Child = _hint,
        };
        canvasHost.Children.Add(_hintBox);
        _hintTimer.Tick += (_, _) => { _hintTimer.Stop(); _hintBox.Visibility = Visibility.Collapsed; };
        var grip = new Thumb
        {
            Width = 16,
            Height = 16,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Cursor = Cursors.SizeNWSE,
            ToolTip = "拖动调整大小",
        };
        grip.Template = (ControlTemplate)XamlReader.Parse(
            """<ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" TargetType="Thumb"><Grid Background="Transparent"><Path Stroke="#CCFFFFFF" StrokeThickness="1.4" Data="M 12,2 L 2,12 M 12,7 L 7,12" HorizontalAlignment="Right" VerticalAlignment="Bottom" Margin="2"/></Grid></ControlTemplate>""");
        grip.DragDelta += OnResize;
        canvasHost.Children.Add(grip);
        Grid.SetRow(canvasHost, 1);
        layout.Children.Add(canvasHost);

        // ---- 底部透明度滑轨（鼠标穿透时隐藏，取消穿透后可拖动） ----
        var initialOpacity = Math.Clamp(_state.Opacity, MinOpacity, MaxOpacity);
        _opacitySlider = new Slider
        {
            Minimum = MinOpacity * 100,
            Maximum = MaxOpacity * 100,
            Value = Math.Round(initialOpacity * 100),
            SmallChange = 5,
            LargeChange = 10,
            IsMoveToPointEnabled = true,
            VerticalAlignment = VerticalAlignment.Center,
            Height = 16,
            Margin = new Thickness(4, 0, 4, 0),
            ToolTip = "拖动调节悬浮小地图不透明度（鼠标穿透时不可操作）",
        };
        _opacitySlider.ValueChanged += OnOpacitySliderChanged;
        _opacitySlider.PreviewMouseLeftButtonUp += (_, _) => SaveState();
        _opacitySlider.LostMouseCapture += (_, _) => SaveState();
        _opacityLabel = new TextBlock
        {
            FontSize = 10,
            Foreground = TextBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Width = 34,
            TextAlignment = TextAlignment.Right,
            Text = $"{initialOpacity * 100:0}%",
        };
        var opacityGrid = new Grid();
        opacityGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        opacityGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        opacityGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        opacityGrid.Children.Add(new TextBlock
        {
            Text = "透明度", FontSize = 10, Foreground = TextBrush,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 2, 0),
        });
        Grid.SetColumn(_opacitySlider, 1);
        opacityGrid.Children.Add(_opacitySlider);
        Grid.SetColumn(_opacityLabel, 2);
        opacityGrid.Children.Add(_opacityLabel);
        _opacityBar = new Border
        {
            Background = HeaderBackground,
            Child = opacityGrid,
            Visibility = _transparent ? Visibility.Collapsed : Visibility.Visible,
        };
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(_opacityBar, 2);
        layout.Children.Add(_opacityBar);
        frame.Child = layout;
        _root.Children.Add(frame);
        Content = _root;
        _root.Opacity = initialOpacity;

        // 右键菜单
        var menu = new ContextMenu();
        _throughItem = new MenuItem { Header = "鼠标穿透", IsCheckable = true, IsChecked = _transparent };
        _throughItem.Click += (_, _) => SetTransparent(_throughItem.IsChecked && _hotkeyRegistered);
        menu.Items.Add(_throughItem);

        var opacityReset = new MenuItem { Header = "复位不透明度 (85%)" };
        opacityReset.Click += (_, _) => SetOpacity(0.85);
        menu.Items.Add(opacityReset);
        menu.Items.Add(new Separator());
        _rangeItem = new MenuItem { Header = "范围轨迹", IsCheckable = true, IsChecked = _store.RangeRing };
        _rangeItem.Click += (_, _) => SetRangeRing(_rangeItem.IsChecked);
        menu.Items.Add(_rangeItem);
        _rangeMinusItem = new MenuItem { Header = "范围轨迹 − 5 米" };
        _rangeMinusItem.Click += (_, _) => StepRange(-WorldMapStateStore.RangeStepMeters);
        menu.Items.Add(_rangeMinusItem);
        _rangePlusItem = new MenuItem { Header = "范围轨迹 + 5 米" };
        _rangePlusItem.Click += (_, _) => StepRange(WorldMapStateStore.RangeStepMeters);
        menu.Items.Add(_rangePlusItem);
        var rangeClearItem = new MenuItem { Header = "清空本图范围轨迹" };
        rangeClearItem.Click += (_, _) =>
        {
            WorldMapSweep.Shared.Clear(_region.Key);
            ShowHint("已清空本图范围轨迹");
        };
        menu.Items.Add(rangeClearItem);
        var trackClearItem = new MenuItem { Header = "清空本图轨迹和覆盖范围（与地图页同步）" };
        trackClearItem.Click += (_, _) =>
        {
            _canvas.ClearTrack(_region.Key);
            ShowHint(WorldMapSweep.Shared.Error is { } error
                ? $"已清空本图轨迹，覆盖范围保存失败：{error}"
                : "已同步清空本图移动轨迹和覆盖范围");
        };
        menu.Items.Add(trackClearItem);
        menu.Items.Add(new Separator());
        var zoomIn = new MenuItem { Header = "放大" };
        zoomIn.Click += (_, _) => Zoom(0.82);
        menu.Items.Add(zoomIn);
        var zoomOut = new MenuItem { Header = "缩小" };
        zoomOut.Click += (_, _) => Zoom(1.22);
        menu.Items.Add(zoomOut);
        var zoomReset = new MenuItem { Header = "复位缩放" };
        zoomReset.Click += (_, _) => { _radiusMeters = DefaultRadius; ApplyView(); SaveState(); };
        menu.Items.Add(zoomReset);
        menu.Items.Add(new Separator());
        var hideItem = new MenuItem { Header = "隐藏（Ctrl+Alt+M 再显示）" };
        hideItem.Click += (_, _) => Hide();
        menu.Items.Add(hideItem);
        var closeItem = new MenuItem { Header = "关闭小地图" };
        closeItem.Click += (_, _) => Close();
        menu.Items.Add(closeItem);
        menu.Opened += (_, _) =>
        {
            hideItem.IsEnabled = _hotkeyRegistered;
            _throughItem.IsChecked = _transparent;

            _rangeItem.IsChecked = _store.RangeRing;
            _rangeMinusItem.Header = $"范围轨迹 − 5 米（当前 {_store.RangeMeters:0} 米）";
            _rangePlusItem.Header = $"范围轨迹 + 5 米（当前 {_store.RangeMeters:0} 米）";
        };
        _canvas.ContextMenu = menu;
        header.ContextMenu = menu;
        header.MouseLeftButtonDown += OnDragWindow;
        _canvas.MouseLeftButtonDown += OnDragWindow;
        PreviewMouseWheel += OnWheel;
        Loaded += OnLoaded;
        Closed += OnClosed;
        IsVisibleChanged += (_, _) => { if (IsVisible) ShowHint(); };
        if (_owner is not null) _owner.Closed += OnOwnerClosed;
        ApplyWindowStyle();

        // 初始视图：先按当前区域/半径显示（没有定位时也能看到地图、图标点位与路线）
        try { _allRoutes = WorldMapRouteLoader.LoadAll(); } catch { _allRoutes = []; }
        _canvas.SetRegion(_region, _store.Completed(_region.Key));
        _canvas.SetRangeRing(_store.RangeRing, _store.RangeMeters);
        _canvas.SetSweep(WorldMapSweep.Shared);
        ApplyPois();
        ApplyRoutes();
        UpdateTracking();
        _title.Text = "小地图 · " + _region.Name;
        _radiusMeters = Math.Clamp(_radiusMeters, MinRadius, MaxRadius);
    }

    private static Brush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _regionReady = true;
        _canvas.CenterOn(WorldMapRegion.CanvasSize / 2.0, WorldMapRegion.CanvasSize / 2.0);
        ApplyView();
        _canvas.SizeChanged += (_, _) => ApplyView();
        SizeChanged += (_, _) => ApplyView();
        ApplyWindowStyle();
        RegisterHotkey();
        _throughItem.IsEnabled = _hotkeyRegistered;
        if (!_hotkeyRegistered) SetTransparent(false);
        else ShowHint();
        WorldMapStateStore.Saved += OnForeignStoreSaved;
        _externalStoreChange = true;
        _timer.Tick += (_, _) => UpdateTracking();
        _timer.Start();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _closing = true;
        WorldMapStateStore.Saved -= OnForeignStoreSaved;
        _timer.Stop();
        _hintTimer.Stop();
        UnregisterHotkey();
        _canvas.SetSweep(null);
        WorldMapSweep.Shared.Flush();
        SaveState();
        if (_owner is not null) _owner.Closed -= OnOwnerClosed;
    }

    // ---------------- 全局快捷键（Ctrl+Alt+M 显示/隐藏） ----------------

    private void RegisterHotkey()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == 0) return;
        _source = HwndSource.FromHwnd(handle);
        _source?.AddHook(WndProc);
        _hotkeyRegistered = CloudNative.RegisterHotKey(handle, MiniMapHotkeyId, ModControl | ModAlt | ModNoRepeat, VirtualKeyM);
        if (!_hotkeyRegistered && !_hotkeyWarned)
        {
            _hotkeyWarned = true;
            ShowHint("Ctrl+Alt+M 被其它程序占用，可在右键菜单操作");
        }
    }

    private void UnregisterHotkey()
    {
        if (_source is not null)
        {
            _source.RemoveHook(WndProc);
            _source = null;
        }
        if (!_hotkeyRegistered) return;
        _hotkeyRegistered = false;
        var handle = new WindowInteropHelper(this).Handle;
        if (handle != 0) CloudNative.UnregisterHotKey(handle, MiniMapHotkeyId);
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == CloudNative.WmHotkey && wParam.ToInt32() == MiniMapHotkeyId)
        {
            handled = true;
            if (_transparent) SetTransparent(false);
            else if (IsVisible) Hide();
            else
            {
                Show();
                Topmost = true;
                ShowHint();
            }
        }
        return 0;
    }

    private void ShowHint(string? text = null)
    {
        _hint.Text = text ?? DefaultHint;
        _hintBox.Visibility = Visibility.Visible;
        _hintTimer.Stop();
        _hintTimer.Start();
    }

    private void OnOwnerClosed(object? sender, EventArgs e) => Close();

    private void SaveState()
    {
        try
        {
            if (double.IsNaN(Left) || double.IsNaN(Top)) return;
            _state.Left = Left;
            _state.Top = Top;
            _state.Width = Width;
            _state.Height = Height;
            _state.RadiusMeters = _radiusMeters;
            _state.Opacity = _root.Opacity;
            Directory.CreateDirectory(Path.GetDirectoryName(StatePath)!);
            var temp = StatePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(_state, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temp, StatePath, overwrite: true);
        }
        catch { /* 位置记忆失败不影响悬浮窗使用 */ }
    }

    private static MiniMapState LoadState()
    {
        try
        {
            if (File.Exists(StatePath))
                return JsonSerializer.Deserialize<MiniMapState>(File.ReadAllText(StatePath)) ?? new MiniMapState();
        }
        catch { }
        return new MiniMapState();
    }

    // ---------------- 鼠标穿透 / 窗口样式 ----------------

    public bool IsTransparent => _transparent;

    public void SetTransparent(bool value)
    {
        if (_transparent == value) return;
        _transparent = value;
        _state.Transparent = value;
        ApplyWindowStyle();
        ApplyTransparencyChrome();
        SaveState();
        TransparencyChanged?.Invoke(value);
        ShowHint(value
            ? "已开启鼠标穿透"
            : "已关闭鼠标穿透：可拖动窗口，底部滑轨调透明度");
    }

    private void ApplyTransparencyChrome()
    {
        if (_opacityBar is not null)
            _opacityBar.Visibility = _transparent ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ChangeOpacity(double delta) => SetOpacity(_root.Opacity + delta);

    private void SetOpacity(double value)
    {
        var v = Math.Clamp(Math.Round(value, 2), MinOpacity, MaxOpacity);
        if (Math.Abs(_root.Opacity - v) < 0.001) return;
        _root.Opacity = v;
        var percent = Math.Round(v * 100);
        if (_opacitySlider is not null && Math.Abs(_opacitySlider.Value - percent) > 0.01) _opacitySlider.Value = percent;
        if (_opacityLabel is not null) _opacityLabel.Text = $"{v * 100:0}%";
        SaveState();
    }

    private void OnOpacitySliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        var v = Math.Clamp(Math.Round(e.NewValue / 100.0, 2), MinOpacity, MaxOpacity);
        _root.Opacity = v;
        if (_opacityLabel is not null) _opacityLabel.Text = $"{v * 100:0}%";
    }

    private void ApplyWindowStyle()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == 0) return;
        var style = CloudNative.GetWindowLong(handle, CloudNative.GwlExStyle);
        style |= CloudNative.WsExToolWindow | CloudNative.WsExNoActivate;
        style = _transparent ? style | CloudNative.WsExTransparent : style & ~CloudNative.WsExTransparent;
        CloudNative.SetWindowLong(handle, CloudNative.GwlExStyle, style);

    }

    // ---------------- 拖动 / 缩放 / 大小 ----------------

    private void OnDragWindow(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        try
        {
            DragMove();
            SaveState();
            e.Handled = true;
        }
        catch (InvalidOperationException) { }
    }

    private void OnWheel(object sender, MouseWheelEventArgs e)
    {
        if (_transparent) return;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            ChangeOpacity(e.Delta > 0 ? OpacityStep : -OpacityStep);
        }
        else
        {
            Zoom(e.Delta > 0 ? 0.85 : 1.18);
        }
        e.Handled = true;
    }

    private void Zoom(double factor)
    {
        _radiusMeters = Math.Clamp(_radiusMeters * factor, MinRadius, MaxRadius);
        ApplyView();
        SaveState();
    }

    private void OnResize(object sender, DragDeltaEventArgs e)
    {
        Width = Math.Clamp(Width + e.HorizontalChange, 160, 600);
        Height = Math.Clamp(Height + e.VerticalChange, 160, 600);
        ApplyView();
        SaveState();
    }

    private void ApplyView()
    {
        if (!_regionReady || _canvas.ActualWidth < 40 || _canvas.ActualHeight < 40) return;
        // 悬浮窗尺寸小：图钉/追踪标记随窗口尺寸缩小（默认 300px 窗口约 12px 图钉，主地图为 21px）。
        var minSide = Math.Min(_canvas.ActualWidth, _canvas.ActualHeight);
        var pinSize = Math.Clamp(minSide / 24.0, 9.0, 17.0);
        _canvas.UiScale = pinSize / 21.0;
        var half = minSide / 2.0;
        var scale = half * _region.MetersPerPixel / Math.Max(MinRadius, _radiusMeters);
        _canvas.SetScale(scale);
        if (_player is { } p) _canvas.CenterOn(p.X, p.Y);
    }

    // ---------------- 路线与点位 ----------------

    /// <summary>地图页切换显示路线或导入路线后调用，重新读取显示集合。</summary>
    public void RefreshRoutes()
    {
        try { _allRoutes = WorldMapRouteLoader.LoadAll(); } catch { _allRoutes = []; }
        ApplyRoutes();
    }

    /// <summary>地图页标记/取消完成点位后调用。</summary>
    public void RefreshCompleted()
    {
        _canvas.SetCompleted(_store.Completed(_region.Key));
        ApplyPois();
    }

    /// <summary>地图页改动图层开关 / 隐藏已完成 / 只看追踪 / 追踪队列后调用，重算可见点位。</summary>
    public void RefreshPois() => ApplyPois();

    /// <summary>地图页改动追踪队列后调用，重算指向箭头与冷却勾标。</summary>
    public void RefreshTracking() => UpdateTracking();

    /// <summary>地图页改了范围圈开关或半径后调用，同步到小地图画布。</summary>
    public void RefreshRangeRing()
    {
        _canvas.SetRangeRing(_store.RangeRing, _store.RangeMeters);
        if (_rangeItem is not null) _rangeItem.IsChecked = _store.RangeRing;
    }

    private void SetRangeRing(bool value)
    {
        _store.SetRangeRing(value);
        RefreshRangeRing();
        RangeRingChanged?.Invoke();
        ShowHint(value ? $"已开启范围轨迹（半径 {_store.RangeMeters:0} 米）" : "已关闭范围轨迹");
    }

    private void StepRange(double delta)
    {
        _store.SetRangeMeters(_store.RangeMeters + delta);
        RefreshRangeRing();
        RangeRingChanged?.Invoke();
        ShowHint($"范围轨迹半径：{_store.RangeMeters:0} 米");
    }

    private List<WorldMapPoi> AllPois(WorldMapRegion region)
    {
        if (_allPois.TryGetValue(region.Key, out var list) && _allPoisRevision.TryGetValue(region.Key, out var revision)
            && revision == _store.EggMarksRevision) return list;
        list = [];
        try { list.AddRange(WorldMapPoiLoader.Load(region)); }
        catch { /* 保留用户标记 */ }
        foreach (var mark in _store.EggMarks(region.Key)) list.Add(WorldMapEggMarkPoi.ToPoi(mark));
        foreach (var marker in _store.Markers(region.Key)) list.Add(WorldMapMarkerPoi.ToPoi(marker));
        _allPois[region.Key] = list;
        _allPoisRevision[region.Key] = _store.EggMarksRevision;
        return list;
    }

    private HashSet<string> EnabledLabels(string regionKey, List<WorldMapPoi> points)
    {
        if (_store.Layers(regionKey) is { } saved) return new HashSet<string>(saved, StringComparer.Ordinal);
        var enabled = new HashSet<string>(StringComparer.Ordinal);
        foreach (var category in points.Select(p => p.CategoryLabel).Distinct(StringComparer.Ordinal))
            if (WorldMapPoiLoader.CategoryOf(category).DefaultVisible) enabled.Add(category);
        return enabled;
    }

    private int _shownTrackCount;

    private void ApplyPois()
    {
        var key = _region.Key;
        _shownTrackCount = _store.Tracked(key).Count;
        var all = AllPois(_region);
        var enabled = EnabledLabels(key, all);
        var singleId = _store.TrackSingle ? ActiveTrackedPoi()?.Id : null;
        _canvas.SetPois(WorldMapTracks.VisiblePois(all, _store, key, enabled, singleId));
    }

    private WorldMapPoi? ActiveTrackedPoi()
    {
        var key = _region.Key;
        var tracked = _store.Tracked(key);
        if (tracked.Count == 0) return null;
        var now = WorldMapTracks.Now;
        return WorldMapTracks.PickActive(tracked, AllPois(_region), _player, _region,
            _store.TrackCooldowns(key), now)?.Poi;
    }

    private int _refreshPending;
    private void OnForeignStoreSaved(WorldMapStateStore sender)
    {
        if (ReferenceEquals(sender, _store)) return;
        _externalStoreChange = true;
        if (Dispatcher.HasShutdownStarted || System.Threading.Interlocked.Exchange(ref _refreshPending, 1) != 0) return;
        Dispatcher.InvokeAsync(() =>
        {
            System.Threading.Interlocked.Exchange(ref _refreshPending, 0);
            if (_closing || !_regionReady) return;
            UpdateTracking(detectArrival: false);
            ApplyPois();
        }, DispatcherPriority.Background);
    }

    private void RefreshForeignStore()
    {
        if (!_externalStoreChange) return;
        _externalStoreChange = false;
        _store.Reload();
        RefreshCompleted();
        ApplyRoutes();
        RefreshRangeRing();
    }

    /// <summary>追踪视觉（当前指向目标 + 已到达冷却勾标）与地图页共用同一套规则。</summary>
    private void UpdateTracking(bool detectArrival = false)
    {
        RefreshForeignStore();
        var key = _region.Key;
        var now = WorldMapTracks.Now;
        var pois = AllPois(_region);
        _store.PruneTrackCooldowns(key, now);
        var arrivalPlayer = detectArrival ? _player : null;

        var arrivedNow = WorldMapTracks.CheckArrival(_store, _region, arrivalPlayer, pois, now, out _);
        var cooldowns = _store.TrackCooldowns(key);
        var tracked = _store.Tracked(key);
        var active = WorldMapTracks.PickActive(tracked, pois, _player, _region, cooldowns, now);
        var single = _store.TrackSingle;
        _canvas.SetTracking(active, single ? [] : WorldMapTracks.Arrived(tracked, pois, cooldowns, now));
        if (single)
        {
            var id = active?.Poi.Id;
            if (id != _singleShownId || arrivedNow || tracked.Count != _shownTrackCount)
            {
                _singleShownId = id;
                ApplyPois();
            }
        }
        else if (_singleShownId is not null || arrivedNow || tracked.Count != _shownTrackCount)
        {
            _singleShownId = null;
            ApplyPois();
        }
    }

    private void ApplyRoutes()
    {
        var shown = _store.ShownRoutes(_region.Key);
        var routes = _allRoutes.Where(r => r.RegionKey == _region.Key).ToList();
        _canvas.SetRoutes(routes.Where(r => shown.Contains(r.FileName)).ToList());
    }

    private void SwitchRegion(WorldMapRegion region)
    {
        _region = region;
        _player = null;
        _singleShownId = null;
        _canvas.SetPlayer(null, null);
        _canvas.SetRegion(region, _store.Completed(region.Key));
        ApplyPois();
        ApplyRoutes();
        UpdateTracking();
        _title.Text = "小地图 · " + region.Name;
    }

    /// <summary>在 UI 线程传入新的区域局部坐标，方向单位为度。</summary>
    public void UpdatePosition(WorldMapRegion region, double x, double y, double? facing = null)
    {
        if (_closing || !double.IsFinite(x) || !double.IsFinite(y)) return;
        RefreshForeignStore();
        if (region.Key != _region.Key) SwitchRegion(region);
        var (cx, cy) = region.ToCanvas(x, y);
        _player = (cx, cy);
        _canvas.SetPlayer(_player, facing);
        _canvas.AddTrackPoint(region.Key, cx, cy);
        RefreshRangeRing();
        if (_store.RangeRing) WorldMapSweep.Shared.Record(region.Key, cx, cy, _store.RangeMeters);
        else WorldMapSweep.Shared.Break(region.Key);
        UpdateTracking(detectArrival: true);
        ApplyView();
        _statusBox.Visibility = Visibility.Collapsed;
    }
}
