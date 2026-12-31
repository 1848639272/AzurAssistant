using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using AzurAssistant.Contracts;
using AzurAssistant.Features.Routes;
using AzurAssistant.Features.WorldMap;
using AzurAssistant.Game.Navigation;
using AzurAssistant.Game.Navigation.Terrain;
using AzurAssistant.Runtime;

namespace AzurAssistant.UI;

/// <summary>「地图」页：大地图浏览 + 实时定位 + 点位/搜索/追踪队列/图层/完成记录/路线/悬浮小地图。</summary>
public partial class MapPage : UserControl
{
    /// <summary>搜索/追踪列表的一行（同名点位合并成组，可展开看每一处）。</summary>
    private sealed class SearchRow
    {
        public required WorldMapPoi Poi { get; init; }
        public WorldMapSearchGroup? Group { get; init; }
        public string Label { get; init; } = "";
        public string Suffix { get; init; } = "";
        public bool IsQueueRow { get; init; }
        public bool Expandable { get; init; }
        public bool Expanded { get; init; }
        public bool Checkable { get; init; }
        public bool Checked { get; init; }
        public bool Strong { get; init; }
        public bool Muted { get; init; }
        public bool Indent { get; init; }
        public IReadOnlyList<string> CheckIds { get; init; } = [];
    }

    private static readonly Brush StrongRowBackground = FrozenBrush(Color.FromArgb(0x2E, 0xF2, 0xC4, 0x6D));
    private static readonly Brush TrackStrongBrush = FrozenBrush(Color.FromRgb(0xF2, 0xC4, 0x6D));

    private readonly WorldMapStateStore _store = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private readonly Dictionary<string, List<WorldMapPoi>> _allPois = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _allPoisRevision = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, WorldMapPoi>> _poiIndex = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _enabledLabels = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _layerGroupCategories = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CheckBox> _layerChecks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Button> _groupActions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TextBlock> _groupSummaries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TextBlock> _groupChevrons = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<CheckBox>> _groupRows = new(StringComparer.Ordinal);
    private readonly List<SearchRow> _searchRows = [];
    private readonly List<string> _searchPending = [];
    // 已勾选待加入的分组（GroupKey）。多奇波共用点位会同时属于多个物种分组，勾选状态必须按分组记，
    // 否则勾选「炎灼角羊」会把同点位的「尾火羊、焰羊羊」分组也显示成已勾选。
    private readonly HashSet<string> _searchPendingGroups = new(StringComparer.Ordinal);
    private readonly HashSet<string> _searchVisibleKinds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _searchKnownKinds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _searchExpanded = new(StringComparer.Ordinal);
    private readonly HashSet<string> _trackedExpanded = new(StringComparer.Ordinal);
    private List<WorldMapPoi> _searchMatches = [];
    private List<WorldMapSearchGroup> _searchVisibleGroups = [];
    private List<string> _searchPresentKinds = [];
    private IReadOnlyList<WorldMapRoute> _routes = [];
    private MiniMapWindow? _mini;
    private Window? _hookedWindow;
    private WorldMapRegion _region = WorldMapRegion.All[0];
    private string _searchQueryKey = "\0";
    private string? _observedRegionKey;
    private (double X, double Y)? _player;
    private double? _facing;
    private FrameSnapshot? _lastFrame, _playerFrame;
    private double _lastCountdownTick;
    private bool _syncingMiniThrough, _syncingHideDone, _syncingLayers, _syncingTrackOnly, _syncingTrackSingle, _syncingRangeRing, _syncingFollow;
    private bool _initialized, _polling, _dragging, _dragMoved, _viewReady;
    private volatile bool _externalStoreChange;
    private bool _subscribedStore;
    private bool _autoRegion = true;
    private bool _follow = true;
    private Point _dragLast;

    public MapPage()
    {
        InitializeComponent();
        IsVisibleChanged += OnIsVisibleChanged;
    }

    private MainViewModel? Model => DataContext as MainViewModel;
    private (double X, double Y)? PlayerInCurrentRegion => _observedRegionKey == _region.Key ? _player : null;

    private static Brush FrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    internal void Shutdown()
    {
        IsVisibleChanged -= OnIsVisibleChanged;
        _timer.Stop();
        _timer.Tick -= OnTick;
        UnhookWindowKeys();
        UnsubscribeStoreChanges();
        _mini?.Close();
        if (_initialized) WorldMapSweep.Shared.Flush();
    }

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible)
        {
            var wasInitialized = _initialized;
            EnsureInit();
            // 返回地图页时同步其他实例保存的状态。
            if (wasInitialized) RefreshFromStore();
            SubscribeStoreChanges();
            _timer.Start();
            HookWindowKeys();
        }
        else
        {
            WorldMapSweep.Shared.Flush();
            UnsubscribeStoreChanges();
            if (_mini is null) _timer.Stop();
            UnhookWindowKeys();
        }
    }

    private void SubscribeStoreChanges()
    {
        if (_subscribedStore) return;
        WorldMapStateStore.Saved += OnForeignStoreSaved;
        _subscribedStore = true;
    }

    private void UnsubscribeStoreChanges()
    {
        if (!_subscribedStore) return;
        WorldMapStateStore.Saved -= OnForeignStoreSaved;
        _subscribedStore = false;
    }

    /// <summary>其他实例保存后在下次轮询时刷新。</summary>
    private void OnForeignStoreSaved(WorldMapStateStore sender)
    {
        if (ReferenceEquals(sender, _store)) return;
        _externalStoreChange = true;
    }

    /// <summary>从磁盘重读地图状态并同步开关与画面。</summary>
    public void RefreshFromStore()
    {
        _externalStoreChange = false;
        _store.Reload();
        _enabledLabels.Clear();
        _syncingHideDone = true;
        try { HideDoneBox.IsChecked = _store.HideDone; } finally { _syncingHideDone = false; }
        _syncingTrackOnly = true;
        try { TrackOnlyBox.IsChecked = _store.TrackOnly; } finally { _syncingTrackOnly = false; }
        _syncingTrackSingle = true;
        try { TrackSingleBox.IsChecked = _store.TrackSingle; } finally { _syncingTrackSingle = false; }
        _syncingRangeRing = true;
        try { RangeRingBox.IsChecked = _store.RangeRing; } finally { _syncingRangeRing = false; }
        ApplyRangeRing();
        var selectedId = Canvas.Selected?.Id;
        var pois = AllPois(_region);
        EnsureEnabled(_region, pois);
        Canvas.SetCompleted(_store.Completed(_region.Key));
        ApplyVisible();
        BuildLayers(_region, pois);
        BuildRoutes(_region);
        if (selectedId is not null)
        {
            Canvas.SetSelected(pois.FirstOrDefault(p => p.Id == selectedId));
            if (Canvas.Selected is null) ClearSelection();
            else UpdateSelectionCard();
        }
        RefreshTracking();
        RefreshSearchFromQuery();
        _mini?.RefreshCompleted();
        _mini?.RefreshPois();
        _mini?.RefreshTracking();
        _mini?.RefreshRangeRing();
    }

    private void HookWindowKeys()
    {
        var window = Window.GetWindow(this);
        if (window is null || ReferenceEquals(window, _hookedWindow)) return;
        UnhookWindowKeys();
        _hookedWindow = window;
        window.PreviewKeyDown += OnWindowPreviewKeyDown;
    }

    private void UnhookWindowKeys()
    {
        if (_hookedWindow is not null) _hookedWindow.PreviewKeyDown -= OnWindowPreviewKeyDown;
        _hookedWindow = null;
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!IsVisible) return;
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
        }
    }

    private void EnsureInit()
    {
        if (_initialized) return;
        _initialized = true;
        // 初始化控件前重读队列与开关。
        _store.Reload();
        var choice = _store.RegionChoice;
        _autoRegion = choice == "auto";
        if (!_autoRegion && WorldMapRegion.ByKey(choice) is { } saved) _region = saved;
        var autoButton = new RadioButton
        {
            Content = "自动",
            GroupName = "MapRegion",
            Tag = "auto",
            Margin = new Thickness(0, 0, 10, 4),
            IsChecked = _autoRegion,
            ToolTip = "自动：跟随游戏画面小地图所在的地图切换；手动点其它地图则锁定该图",
        };
        autoButton.Checked += OnRegionChecked;
        RegionPanel.Children.Add(autoButton);
        foreach (var region in WorldMapRegion.All)
        {
            var button = new RadioButton
            {
                Content = region.Name,
                GroupName = "MapRegion",
                Tag = region.Key,
                Margin = new Thickness(0, 0, 10, 4),
                IsChecked = !_autoRegion && region.Key == _region.Key,
            };
            button.Checked += OnRegionChecked;
            RegionPanel.Children.Add(button);
        }
        try { _routes = WorldMapRouteLoader.LoadAll(); }
        catch { _routes = []; }
        _syncingHideDone = true;
        try { HideDoneBox.IsChecked = _store.HideDone; } finally { _syncingHideDone = false; }
        _syncingTrackOnly = true;
        try { TrackOnlyBox.IsChecked = _store.TrackOnly; } finally { _syncingTrackOnly = false; }
        _syncingTrackSingle = true;
        try { TrackSingleBox.IsChecked = _store.TrackSingle; } finally { _syncingTrackSingle = false; }
        _syncingRangeRing = true;
        try { RangeRingBox.IsChecked = _store.RangeRing; } finally { _syncingRangeRing = false; }
        ApplyRangeRing();
        Canvas.SetSweep(WorldMapSweep.Shared);
        ApplyRegion(_region, keepView: false);
        ApplySectionCollapsed();
        ApplySidebarState();
        _timer.Tick += OnTick;
        UpdateConnectState();
        UpdateSearchPlaceholder();
    }

    // ---------------- 折叠（搜索 / 图层 / 路线分区 + 地图工具侧栏） ----------------

    private void RefreshSectionChevrons()
    {
        SearchSectionChevron.Text = _store.IsSectionCollapsed("search") ? "▸" : "▾";
        LayersSectionChevron.Text = _store.IsSectionCollapsed("layers") ? "▸" : "▾";
        RoutesSectionChevron.Text = _store.IsSectionCollapsed("routes") ? "▸" : "▾";
    }

    /// <summary>按保存的折叠状态显示或隐藏三大块面板（默认全部展开）。</summary>
    private void ApplySectionCollapsed()
    {
        SearchSectionBody.Visibility = _store.IsSectionCollapsed("search") ? Visibility.Collapsed : Visibility.Visible;
        LayersSectionBody.Visibility = _store.IsSectionCollapsed("layers") ? Visibility.Collapsed : Visibility.Visible;
        RoutesSectionBody.Visibility = _store.IsSectionCollapsed("routes") ? Visibility.Collapsed : Visibility.Visible;
        RefreshSectionChevrons();
    }

    private void OnSectionToggleClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string section }) return;
        _store.ToggleSectionCollapsed(section);
        ApplySectionCollapsed();
    }

    private void OnToggleSidebar(object sender, RoutedEventArgs e)
    {
        _store.SetSidebarCollapsed(!_store.SidebarCollapsed);
        ApplySidebarState();
    }

    /// <summary>地图工具侧栏隐藏时整页留给地图，右上角按钮文字同步提示可恢复。</summary>
    private void ApplySidebarState()
    {
        var collapsed = _store.SidebarCollapsed;
        SidebarPanel.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
        SidebarColumn.Width = new GridLength(collapsed ? 0 : 300);
        SidebarGapColumn.Width = new GridLength(collapsed ? 0 : 12);
        SidebarToggleButton.Content = collapsed ? "▶ 侧栏" : "◀ 侧栏";
        SidebarToggleButton.ToolTip = collapsed ? "显示左侧工具侧栏" : "隐藏左侧工具侧栏，隐藏后地图占满整页";
    }

    private List<WorldMapPoi> AllPois(WorldMapRegion region)
    {
        if (_allPois.TryGetValue(region.Key, out var list) && _allPoisRevision.TryGetValue(region.Key, out var revision)
            && revision == _store.EggMarksRevision) return list;
        list = [];
        try { list.AddRange(WorldMapPoiLoader.Load(region)); }
        catch (Exception ex)
        {
            PositionText.Text = "加载点位失败：" + ex.Message;
        }
        foreach (var mark in _store.EggMarks(region.Key)) list.Add(WorldMapEggMarkPoi.ToPoi(mark));
        foreach (var marker in _store.Markers(region.Key)) list.Add(WorldMapMarkerPoi.ToPoi(marker));
        _allPois[region.Key] = list;
        _allPoisRevision[region.Key] = _store.EggMarksRevision;
        _poiIndex.Remove(region.Key);
        return list;
    }

    private Dictionary<string, WorldMapPoi> PoiIndex(WorldMapRegion region)
    {
        if (_poiIndex.TryGetValue(region.Key, out var map)) return map;
        map = new Dictionary<string, WorldMapPoi>(StringComparer.Ordinal);
        foreach (var poi in AllPois(region)) map[poi.Id] = poi;
        _poiIndex[region.Key] = map;
        return map;
    }

    private void EnsureEnabled(WorldMapRegion region, List<WorldMapPoi> pois)
    {
        if (_enabledLabels.ContainsKey(region.Key)) return;
        if (_store.Layers(region.Key) is { } saved)
        {
            _enabledLabels[region.Key] = new HashSet<string>(saved, StringComparer.Ordinal);
            return;
        }
        var enabled = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in pois.GroupBy(p => p.CategoryLabel))
            if (group.First().DefaultVisible) enabled.Add(group.Key);
        _enabledLabels[region.Key] = enabled;
    }

    private void ApplyRegion(WorldMapRegion region, bool keepView)
    {
        _region = region;
        var pois = AllPois(region);
        EnsureEnabled(region, pois);
        _searchPending.Clear();
        _searchPendingGroups.Clear();
        _searchExpanded.Clear();
        _trackedExpanded.Clear();
        _searchQueryKey = "\0";
        _searchKnownKinds.Clear();
        var completed = _store.Completed(region.Key);
        if (keepView) Canvas.SwitchRegionKeepView(region, completed);
        else Canvas.SetRegion(region, completed);
        _singleShownId = null;
        ApplyVisible();
        BuildLayers(region, pois);
        BuildRoutes(region);
        ClearSelection();
        UpdatePlayerVisual();
        RefreshTracking();
        RefreshSearchFromQuery();
        if (!keepView && _viewReady) Canvas.Fit(0.12);
    }

    // 两个窗口共用同一份状态。对方判定到达时不会触发外部实例重载。
    private int _shownTrackCount;

    private void ApplyVisible()
    {
        var key = _region.Key;
        _shownTrackCount = _store.Tracked(key).Count;
        var enabled = _enabledLabels.TryGetValue(key, out var set) ? set : [];
        var singleId = _store.TrackSingle ? ActiveTrackedPoi()?.Id : null;
        Canvas.SetPois(WorldMapTracks.VisiblePois(AllPois(_region), _store, key, enabled, singleId));
    }

    /// <summary>当前正在指向的追踪目标（与 RefreshTracking 同一套轮转规则）。</summary>
    private WorldMapPoi? ActiveTrackedPoi()
    {
        var key = _region.Key;
        var tracked = _store.Tracked(key);
        if (tracked.Count == 0) return null;
        var now = WorldMapTracks.Now;
        return WorldMapTracks.PickActive(tracked, AllPois(_region), PlayerInCurrentRegion, _region,
            _store.TrackCooldowns(key), now)?.Poi;
    }

    /// <summary>图层分组顺序与 APbetterMap 一致：传送 / 收集 / 玩法 / 生物 / 首领 / 任务 / 我的。</summary>
    private void BuildLayers(WorldMapRegion region, List<WorldMapPoi> pois)
    {
        LayersPanel.Children.Clear();
        _layerGroupCategories.Clear();
        _layerChecks.Clear();
        _groupActions.Clear();
        _groupSummaries.Clear();
        _groupChevrons.Clear();
        _groupRows.Clear();
        var enabled = _enabledLabels[region.Key];
        var completed = _store.Completed(region.Key);
        var byCategory = pois.GroupBy(p => p.CategoryLabel)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var grouped = WorldMapGroups.All.ToDictionary(g => g.Name, _ => new List<(string Label, List<WorldMapPoi> Points)>(), StringComparer.Ordinal);
        foreach (var pair in byCategory)
        {
            var category = WorldMapPoiLoader.CategoryOf(pair.Key);
            grouped[WorldMapGroups.Of(category).Name].Add((pair.Key, pair.Value));
        }
        foreach (var group in WorldMapGroups.All)
        {
            var rows = grouped[group.Name];
            if (rows.Count == 0) continue;
            _layerGroupCategories[group.Name] = rows.Select(r => r.Label).ToList();

            var groupCollapsed = _store.IsGroupCollapsed(group.Name);

            // 分组头：点标题折叠/展开组内清单；右侧独立「全开/全关」按钮整组开关（与 APbetterMap 同分组色）。
            var headerLayout = new Grid { HorizontalAlignment = HorizontalAlignment.Stretch };
            headerLayout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            headerLayout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var headerButton = new Button
            {
                Style = (Style)FindResource("GroupHeaderButton"),
                Tag = group.Name,
                Padding = new Thickness(8, 4, 8, 4),
                Margin = new Thickness(0),
                ToolTip = $"点标题折叠 / 展开「{group.Name}」分组的分类清单",
            };
            var headerRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var chevron = new TextBlock
            {
                Text = groupCollapsed ? "▸" : "▾", FontSize = 10, Foreground = (Brush)FindResource("Muted"),
                Width = 12, VerticalAlignment = VerticalAlignment.Center,
            };
            headerRow.Children.Add(chevron);
            var groupBrush = BrushFromHex(group.Color);
            headerRow.Children.Add(new TextBlock { Text = "●", Foreground = groupBrush, FontSize = 9.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 5, 0) });
            headerRow.Children.Add(new TextBlock { Text = group.Name, FontWeight = FontWeights.SemiBold, FontSize = 11.5, Foreground = groupBrush, VerticalAlignment = VerticalAlignment.Center });
            var summary = new TextBlock { Text = "", FontSize = 10, Foreground = (Brush)FindResource("Muted"), Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            headerRow.Children.Add(summary);
            headerButton.Content = headerRow;
            headerButton.Click += OnLayerGroupHeaderClick;
            Grid.SetColumn(headerButton, 0);
            headerLayout.Children.Add(headerButton);
            var action = new Button
            {
                Style = (Style)FindResource("TinyButton"),
                Tag = group.Name,
                Content = "全开",
                Margin = new Thickness(4, 0, 2, 0),
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = $"整组全开 / 全关「{group.Name}」",
            };
            action.Click += OnLayerGroupToggle;
            Grid.SetColumn(action, 1);
            headerLayout.Children.Add(action);
            LayersPanel.Children.Add(headerLayout);
            _groupActions[group.Name] = action;
            _groupSummaries[group.Name] = summary;
            _groupChevrons[group.Name] = chevron;
            var groupChecks = new List<CheckBox>();
            _groupRows[group.Name] = groupChecks;

            foreach (var (label, points) in rows)
            {
                var category = WorldMapPoiLoader.CategoryOf(label);
                var doneCount = points.Count(p => completed.Contains(p.Id));
                var content = new Grid();
                content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var icon = new Image
                {
                    Width = 18, Height = 18, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0),
                    Source = MapPinImage.Get(category.Icon, category.Color),
                };
                Grid.SetColumn(icon, 0);
                content.Children.Add(icon);
                var name = new TextBlock { Text = label, FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
                Grid.SetColumn(name, 1);
                content.Children.Add(name);
                var count = new TextBlock
                {
                    Text = $"{doneCount}/{points.Count}", FontSize = 10, Foreground = (Brush)FindResource("Muted"),
                    VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 4, 0),
                };
                Grid.SetColumn(count, 2);
                content.Children.Add(count);
                var check = new CheckBox
                {
                    Style = (Style)FindResource("LayerRow"),
                    Content = content,
                    Tag = label,
                    IsChecked = enabled.Contains(label),
                    Margin = new Thickness(12, 0, 0, 0),
                    ToolTip = $"{group.Name} · {label}：{doneCount}/{points.Count} 已完成",
                };
                check.Checked += OnLayerToggled;
                check.Unchecked += OnLayerToggled;
                if (groupCollapsed) check.Visibility = Visibility.Collapsed;
                LayersPanel.Children.Add(check);
                _layerChecks[label] = check;
                groupChecks.Add(check);
            }
        }
        RefreshLayerHeaderStates();
    }

    /// <summary>刷新各分组头的完成进度、全开/全关提示以及顶部图层计数（不重建控件）。</summary>
    private void RefreshLayerHeaderStates()
    {
        if (!_enabledLabels.TryGetValue(_region.Key, out var enabled)) return;
        var completed = _store.Completed(_region.Key);
        var stats = AllPois(_region).GroupBy(p => p.CategoryLabel)
            .ToDictionary(g => g.Key, g => (Total: g.Count(), Done: g.Count(p => completed.Contains(p.Id))), StringComparer.Ordinal);
        foreach (var (groupName, labels) in _layerGroupCategories)
        {
            var allOn = labels.Count > 0 && labels.All(enabled.Contains);
            if (_groupActions.TryGetValue(groupName, out var action)) action.Content = allOn ? "全关" : "全开";
            if (_groupSummaries.TryGetValue(groupName, out var summary))
            {
                var total = labels.Sum(l => stats.TryGetValue(l, out var s) ? s.Total : 0);
                var done = labels.Sum(l => stats.TryGetValue(l, out var s) ? s.Done : 0);
                summary.Text = $"{done}/{total}";
            }
        }
        LayersSummary.Text = $"{enabled.Count(stats.ContainsKey)}/{stats.Count} 类开启";
    }

    private static Brush BrushFromHex(string hex)
    {
        try { return (Brush)new BrushConverter().ConvertFromString(hex)!; }
        catch { return Brushes.Gray; }
    }

    // ---------------- 路线（APbetterMap .apbroute.json） ----------------

    private static double RouteLengthKm(WorldMapRoute route, WorldMapRegion region)
    {
        var pixels = 0.0;
        foreach (var stroke in route.Strokes)
            for (var i = 1; i < stroke.Points.Count; i++)
            {
                var a = stroke.Points[i - 1];
                var b = stroke.Points[i];
                pixels += Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y));
            }
        return pixels * region.MetersPerPixel / 1000.0;
    }

    private void BuildRoutes(WorldMapRegion region)
    {
        RoutesPanel.Children.Clear();
        var routes = _routes.Where(r => r.RegionKey == region.Key).ToList();
        RouteEmpty.Visibility = routes.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        var shown = _store.ShownRoutes(region.Key);
        var shownCount = routes.Count(r => shown.Contains(r.FileName));
        RoutesSummary.Text = routes.Count == 0 ? "暂无" : $"{routes.Count} 条" + (shownCount > 0 ? $" · 显示 {shownCount}" : "");
        foreach (var route in routes)
        {
            var row = new Grid { Margin = new Thickness(0, 0, 0, 5) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var km = RouteLengthKm(route, region);
            var text = new TextBlock { FontSize = 11, TextWrapping = TextWrapping.Wrap };
            text.Inlines.Add(new Run(route.Name));
            text.Inlines.Add(new Run($"\n{route.PointCount} 个点 · {route.Strokes.Count} 条 · 约 {km:0.0} km")
            {
                Foreground = (Brush)FindResource("Muted"),
                FontSize = 10,
            });
            var check = new CheckBox
            {
                Content = text,
                Tag = route,
                IsChecked = shown.Contains(route.FileName),
                ToolTip = string.IsNullOrWhiteSpace(route.Description) ? route.Name : route.Description,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0),
            };
            check.Checked += OnRouteToggled;
            check.Unchecked += OnRouteToggled;
            Grid.SetColumn(check, 0);
            row.Children.Add(check);
            var convert = new Button
            {
                Content = "转自动",
                Tag = route,
                Padding = new Thickness(7, 2, 7, 2),
                FontSize = 10,
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "生成蔚蓝助手自动路线（自动加飞行坐骑、定时切换角色触发扫描）并保存到路线库（在「路线运行」页运行/删除，不在地图上显示；可在弹框里勾选自动优化折线）",
            };
            convert.Click += OnConvertRoute;
            Grid.SetColumn(convert, 1);
            row.Children.Add(convert);
            RoutesPanel.Children.Add(row);
        }
        ApplyRoutes();
    }

    private void ApplyRoutes()
    {
        var shown = _store.ShownRoutes(_region.Key);
        var routes = _routes.Where(r => r.RegionKey == _region.Key).ToList();
        Canvas.SetRoutes(routes.Where(r => shown.Contains(r.FileName)).ToList());
        var shownCount = routes.Count(r => shown.Contains(r.FileName));
        RoutesSummary.Text = routes.Count == 0 ? "暂无" : $"{routes.Count} 条" + (shownCount > 0 ? $" · 显示 {shownCount}" : "");
        _mini?.RefreshRoutes();
    }

    private void OnRouteToggled(object sender, RoutedEventArgs e)
    {
        if (!_initialized) return;
        if (sender is not CheckBox { Tag: WorldMapRoute route } check) return;
        _store.SetRouteShown(route.RegionKey, route.FileName, check.IsChecked == true);
        ApplyRoutes();
        // 刚勾选显示路线时把视野缩放到能看全这条路线（同时关掉跟随，免得下一拍被拉回玩家位置）。
        if (check.IsChecked == true) FitShownRoutes();
    }

    /// <summary>缩放到刚好显示当前勾选的全部路线（勾选路线/转自动后调用）；跟随会抢镜头，所以同时关掉。</summary>
    private void FitShownRoutes()
    {
        if (!Canvas.FitRoutes(Canvas.Routes)) return;
        if (_follow) SetFollow(false);
    }

    private void OnConvertRoute(object sender, RoutedEventArgs e)
    {
        if (Model is not { } model || sender is not Button { Tag: WorldMapRoute route }) return;
        if (WorldMapRegion.ByKey(route.RegionKey) is not { } region) return;
        // 转自动确认弹框：默认不砍折线（原路线拐点原样保留）；勾选「自动优化」才按 10 米容差简化。
        var maxDev = WorldMapRouteLoader.OptimizeMaxDeviationMeters;
        var optimizeCheck = new CheckBox
        {
            Content = $"自动优化折线（精简拐点，原路线点偏离新折线最大 {maxDev:0.#} 米）",
            IsChecked = false,
        };
        var terrainCheck = new CheckBox
        {
            Content = "按3D室外地表升降（动态读取速度，球形扫描约束）",
            IsChecked = region.Tiles,
            IsEnabled = region.Tiles,
            Margin = new Thickness(0, 8, 0, 8),
        };
        TextBox NumberBox(string text) => new() { Text = text, Width = 64, Margin = new Thickness(8, 0, 0, 0) };
        var scanRadius = NumberBox("83");
        var groundRadius = NumberBox("60");
        var clearance = NumberBox("10");
        var takeoff = NumberBox("5");
        var terrainOptions = new StackPanel();
        void AddNumber(string label, TextBox box)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 3, 0, 3) };
            row.Children.Add(new TextBlock { Text = label, Width = 210, VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(box);
            terrainOptions.Children.Add(row);
        }
        AddNumber("扫描球半径 R（米，按游戏实测）", scanRadius);
        AddNumber("要求的预测地面覆盖半径（米）", groundRadius);
        AddNumber("高于地表走廊的净空（米）", clearance);
        AddNumber("传送后起飞的估计离地偏置（米）", takeoff);
        var manual = new CheckBox { Content = "手动设置固定覆盖要求", IsChecked = false, Margin = new Thickness(0, 6, 0, 0) };
        void UpdateTerrainOptions()
        {
            manual.Visibility = terrainCheck.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            terrainOptions.Visibility = terrainCheck.IsChecked == true && manual.IsChecked == true
                ? Visibility.Visible : Visibility.Collapsed;
        }
        manual.Checked += (_, _) => UpdateTerrainOptions();
        manual.Unchecked += (_, _) => UpdateTerrainOptions();
        terrainCheck.Checked += (_, _) => UpdateTerrainOptions();
        terrainCheck.Unchecked += (_, _) => UpdateTerrainOptions();
        UpdateTerrainOptions();
        var hint = new TextBlock
        {
            Text = $"将「{route.Name}」加入路线库。" + (region.Tiles
                ? "\n3D 模式会自动安排上升、下降和扫描点。陡坡处会加密扫描，局部覆盖可能缩小。高度按固定升降速度和按键时长估算，仅适用于室外地表。" : ""),
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 440,
            Margin = new Thickness(0, 0, 0, 12),
        };
        var panel = new StackPanel { Margin = new Thickness(20), MinWidth = 280 };
        panel.Children.Add(hint);
        panel.Children.Add(optimizeCheck);
        panel.Children.Add(terrainCheck);
        panel.Children.Add(manual);
        panel.Children.Add(terrainOptions);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        buttons.Children.Add(new Button { Content = "取消", IsCancel = true, MinWidth = 64, Margin = new Thickness(0, 0, 8, 0) });
        var confirm = new Button { Content = "确定", IsDefault = true, MinWidth = 64 };
        buttons.Children.Add(confirm);
        panel.Children.Add(buttons);
        var dialog = new Window
        {
            Owner = Window.GetWindow(this), Title = "转为自动路线", Content = panel,
            SizeToContent = SizeToContent.WidthAndHeight, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = FontFamily, FontSize = FontSize,
        };
        ThemePalette.Apply(dialog, model.EffectiveDarkMode);
        dialog.SetResourceReference(BackgroundProperty, "WindowBackground");
        dialog.SetResourceReference(ForegroundProperty, "Ink");
        TerrainFlightSettings? terrainSettings = null;
        confirm.Click += (_, _) =>
        {
            try
            {
                terrainSettings = null;
                if (terrainCheck.IsChecked == true && manual.IsChecked != true)
                    terrainSettings = new TerrainFlightSettings(AutomaticCoverage: true);
                else if (terrainCheck.IsChecked == true)
                {
                    double Number(TextBox box) => double.TryParse(box.Text,
                        System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value)
                        && double.IsFinite(value) ? value : throw new FormatException("参数需要填写有效数字。");
                    terrainSettings = new TerrainFlightSettings(ScanRadiusMeters: Number(scanRadius),
                        GroundRadiusMeters: Number(groundRadius), ClearanceMeters: Number(clearance),
                        TakeoffHeightMeters: Number(takeoff));
                    terrainSettings.Validate();
                    var maxHeight = FlightTerrainRoutePlanner.MaximumHeightDifference(terrainSettings.ScanRadiusMeters,
                        terrainSettings.GroundRadiusMeters + FlightTerrainRoutePlanner.ArrivalReserveMeters
                            + (optimizeCheck.IsChecked == true ? maxDev : 0));
                    if (terrainSettings.ClearanceMeters + FlightTerrainRoutePlanner.HeightEstimateReserveMeters >= maxHeight)
                        throw new FormatException("球形扫描高度预算不足，请减小地面覆盖半径或净空。");
                }
                dialog.DialogResult = true;
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException or System.IO.InvalidDataException)
            { MessageBox.Show(dialog, ex.Message, "地形参数", MessageBoxButton.OK, MessageBoxImage.Warning); }
        };
        if (dialog.ShowDialog() != true) return;
        var optimize = optimizeCheck.IsChecked == true;
        try
        {
            var store = new RouteStore(model.MapRoutesDirectory, model.NavigationMaps);
            RouteDefinition definition;
            try { (definition, _) = WorldMapRouteLoader.SaveAutoRoute(store, route, region, model.NavigationMaps, optimize, terrainSettings); }
            catch (System.IO.InvalidDataException gap) when (!optimize && terrainSettings?.AutomaticCoverage == true
                && gap.Data.Contains("CoverageGap"))
            {
                if (MessageBox.Show(Window.GetWindow(this),
                    gap.Message + $"\n\n是否开启「自动优化折线」重试并另存副本？将按 {maxDev:0.#} 米容差简化拐点，原图路线不变。",
                    "转为自动路线", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No)
                    != MessageBoxResult.Yes) return;
                optimize = true;
                (definition, _) = WorldMapRouteLoader.SaveAutoRoute(store, route, region, model.NavigationMaps, optimize, terrainSettings, saveCopy: true);
            }
            var teleport = definition.Points[0];
            var simplifyNote = optimize ? $"折线简化容差 {maxDev:0.#} 米" : "保留原折线拐点";
            var terrainLegs = definition.Points.Where(p => p.Terrain is not null).Select(p => p.Terrain!).ToArray();
            var terrainNote = terrainLegs.Length == 0 ? "" :
                $"\n已生成 {terrainLegs.Length} 段升降与扫描计划，沿线最小预测覆盖半径 {terrainLegs.Min(p => p.GroundRadiusMeters):0.#} 米。实际覆盖随高度和到点偏差变化。";
            if (terrainSettings?.AutomaticCoverage == true) simplifyNote += "，断崖处可局部绕行";
            MessageBox.Show(Window.GetWindow(this),
                $"已保存自动路线「{definition.Name}」，从 {teleport.Name} 传送出发。{terrainNote}\n{simplifyNote}，已避让标记的空气墙。\n\n可在「路线运行」中启动。",
                "转为自动路线", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(Window.GetWindow(this), "转换路线失败：" + ex.Message, "转为自动路线", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnImportRoute(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "导入 APbetterMap 路线",
            Filter = "APbetterMap 路线 (*.apbroute.json)|*.apbroute.json|JSON 文件 (*.json)|*.json|所有文件 (*.*)|*.*",
            Multiselect = true,
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        var ok = 0;
        var errors = new List<string>();
        foreach (var file in dialog.FileNames)
        {
            if (WorldMapRouteLoader.Import(file, out var imported, out var error) && imported is not null)
            {
                ok++;
                if (imported.RegionKey == _region.Key) _store.SetRouteShown(imported.RegionKey, imported.FileName, true);
            }
            else errors.Add($"{System.IO.Path.GetFileName(file)}：{error}");
        }
        try { _routes = WorldMapRouteLoader.LoadAll(); } catch { }
        BuildRoutes(_region);
        _mini?.RefreshRoutes();
        if (errors.Count > 0)
            MessageBox.Show(Window.GetWindow(this), $"已导入 {ok} 条，失败 {errors.Count} 条：\n" + string.Join("\n", errors),
                "导入路线", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    // ---------------- 悬浮小地图 ----------------

    private void OnToggleMini(object sender, RoutedEventArgs e)
    {
        if (_mini is not null) { _mini.Close(); return; }
        if (Model is not { } model) return;
        var window = new MiniMapWindow(_store, Window.GetWindow(this));
        _mini = window;
        window.TransparencyChanged += value =>
        {
            _syncingMiniThrough = true;
            try { MiniThroughBox.IsChecked = value; } finally { _syncingMiniThrough = false; }
        };
        window.RangeRingChanged += () =>
        {
            _syncingRangeRing = true;
            try { RangeRingBox.IsChecked = _store.RangeRing; } finally { _syncingRangeRing = false; }
            ApplyRangeRing();
        };
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_mini, window)) _mini = null;
            if (!IsVisible)
            {
                _timer.Stop();
                WorldMapSweep.Shared.Flush();
            }
            MiniButton.Content = "打开悬浮小地图";
            MiniThroughBox.IsEnabled = false;
            _syncingMiniThrough = true;
            try { MiniThroughBox.IsChecked = true; } finally { _syncingMiniThrough = false; }
        };
        MiniButton.Content = "关闭悬浮小地图";
        MiniThroughBox.IsEnabled = true;
        window.Show();
        _syncingMiniThrough = true;
        try { MiniThroughBox.IsChecked = window.IsTransparent; } finally { _syncingMiniThrough = false; }
        if (!model.Preview.IsRunning)
        {
            try { model.Preview.Start(); }
            catch (Exception ex) { PositionText.Text = "启动画面失败：" + ex.Message; }
        }
        UpdateConnectState();
    }

    private void OnMiniThroughChanged(object sender, RoutedEventArgs e)
    {
        if (_syncingMiniThrough) return;
        _mini?.SetTransparent(MiniThroughBox.IsChecked == true);
    }

    // ---------------- 区域与图层 ----------------

    private void OnRegionChecked(object sender, RoutedEventArgs e)
    {
        if (!_initialized) return;
        if (sender is not RadioButton { Tag: string key } button || button.IsChecked != true) return;
        if (key == "auto")
        {
            _autoRegion = true;
            _store.SetRegionChoice("auto");
            // 立即跟到最近一次识别到的地图（如果有），否则保持当前显示等下一次定位。
            if (_observedRegionKey is { } observed && WorldMapRegion.ByKey(observed) is { } detected && detected.Key != _region.Key)
                ApplyRegion(detected, keepView: false);
            return;
        }
        if (WorldMapRegion.ByKey(key) is { } region)
        {
            _autoRegion = false;
            _store.SetRegionChoice(region.Key);
            ApplyRegion(region, keepView: false);
        }
    }

    private void OnLayerToggled(object sender, RoutedEventArgs e)
    {
        if (!_initialized || _syncingLayers || sender is not CheckBox { Tag: string label } check) return;
        if (!_enabledLabels.TryGetValue(_region.Key, out var set))
            _enabledLabels[_region.Key] = set = new HashSet<string>(StringComparer.Ordinal);
        if (check.IsChecked == true) set.Add(label); else set.Remove(label);
        _store.SetLayers(_region.Key, set);
        ApplyVisible();
        RefreshLayerHeaderStates();
        _mini?.RefreshPois();
    }

    private void OnLayerGroupHeaderClick(object sender, RoutedEventArgs e)
    {
        if (!_initialized || sender is not Button { Tag: string groupName }) return;
        var collapsed = _store.ToggleGroupCollapsed(groupName);
        if (_groupRows.TryGetValue(groupName, out var rows))
            foreach (var row in rows) row.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
        if (_groupChevrons.TryGetValue(groupName, out var chevron)) chevron.Text = collapsed ? "▸" : "▾";
    }

    private void OnLayerGroupToggle(object sender, RoutedEventArgs e)
    {
        if (!_initialized || sender is not Button { Tag: string groupName }) return;
        if (!_layerGroupCategories.TryGetValue(groupName, out var labels) || labels.Count == 0) return;
        if (!_enabledLabels.TryGetValue(_region.Key, out var set)) return;
        var turnOn = !labels.All(set.Contains); // 已全开 -> 整组关闭；否则 -> 整组开启
        foreach (var label in labels)
        {
            if (turnOn) set.Add(label); else set.Remove(label);
        }
        _store.SetLayers(_region.Key, set);
        _syncingLayers = true;
        try
        {
            foreach (var label in labels)
                if (_layerChecks.TryGetValue(label, out var check)) check.IsChecked = turnOn;
        }
        finally { _syncingLayers = false; }
        ApplyVisible();
        RefreshLayerHeaderStates();
        _mini?.RefreshPois();
    }

    private void OnLayersAllOn(object sender, RoutedEventArgs e) => SetAllLayers(true);
    private void OnLayersAllOff(object sender, RoutedEventArgs e) => SetAllLayers(false);

    private void SetAllLayers(bool on)
    {
        if (!_initialized || !_enabledLabels.TryGetValue(_region.Key, out var set)) return;
        _syncingLayers = true;
        try
        {
            foreach (var (label, check) in _layerChecks)
            {
                if (on) set.Add(label); else set.Remove(label);
                check.IsChecked = on;
            }
        }
        finally { _syncingLayers = false; }
        _store.SetLayers(_region.Key, set);
        ApplyVisible();
        RefreshLayerHeaderStates();
        _mini?.RefreshPois();
    }

    private void OnHideDoneChanged(object sender, RoutedEventArgs e)
    {
        if (!_initialized || _syncingHideDone) return;
        _store.SetHideDone(HideDoneBox.IsChecked == true);
        ApplyVisible();
        _mini?.RefreshPois();
    }

    private void OnTrackOnlyChanged(object sender, RoutedEventArgs e)
    {
        if (!_initialized || _syncingTrackOnly) return;
        _store.SetTrackOnly(TrackOnlyBox.IsChecked == true);
        ApplyVisible();
        _mini?.RefreshPois();
    }

    private void OnTrackSingleChanged(object sender, RoutedEventArgs e)
    {
        if (!_initialized || _syncingTrackSingle) return;
        _store.SetTrackSingle(TrackSingleBox.IsChecked == true);
        ApplyVisible();
        RefreshTracking();
        _mini?.RefreshPois();
        _mini?.RefreshTracking();
    }

    /// <summary>把范围圈开关与半径同步到画布和文字，并同步给悬浮小地图。</summary>
    private void ApplyRangeRing()
    {
        RangeMetersText.Text = $"{_store.RangeMeters:0} 米";
        Canvas.SetRangeRing(_store.RangeRing, _store.RangeMeters);
        _mini?.RefreshRangeRing();
    }

    private void OnRangeRingChanged(object sender, RoutedEventArgs e)
    {
        if (!_initialized || _syncingRangeRing) return;
        _store.SetRangeRing(RangeRingBox.IsChecked == true);
        ApplyRangeRing();
    }

    private void OnRangeMinus(object sender, RoutedEventArgs e) => StepRange(-WorldMapStateStore.RangeStepMeters);

    private void OnRangePlus(object sender, RoutedEventArgs e) => StepRange(WorldMapStateStore.RangeStepMeters);

    private void StepRange(double delta)
    {
        _store.SetRangeMeters(_store.RangeMeters + delta);
        ApplyRangeRing();
    }

    // ---------------- 搜索与追踪队列（与 APbetterMap 搜索页同一套逻辑） ----------------

    private void UpdateSearchPlaceholder()
    {
        if (SearchPlaceholder is not null)
            SearchPlaceholder.Visibility = string.IsNullOrEmpty(SearchBox.Text) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        UpdateSearchPlaceholder();
        RefreshSearchFromQuery();
    }

    private void OnSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && _searchRows.Count > 0)
        {
            JumpToPoi(_searchRows[0].Poi);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            SearchBox.Text = "";
            ClearSelection();
            e.Handled = true;
        }
    }

    private double? DistanceMeters(WorldMapPoi poi)
    {
        if (PlayerInCurrentRegion is not { } player) return null;
        return Math.Sqrt((poi.X - player.X) * (poi.X - player.X) + (poi.Y - player.Y) * (poi.Y - player.Y)) * _region.MetersPerPixel;
    }

    private List<WorldMapPoi> OrderByDistance(IReadOnlyList<WorldMapPoi> points)
    {
        if (PlayerInCurrentRegion is null) return points.ToList();
        return points.OrderBy(p => DistanceMeters(p) ?? double.MaxValue).ToList();
    }

    private static string GroupKey(WorldMapSearchGroup group) => group.Name + "\u001F" + group.CategoryLabel;

    private static bool MatchesTerms(WorldMapPoi poi, string[] terms)
    {
        foreach (var term in terms)
        {
            if (poi.CategoryLabel.Contains(term, StringComparison.OrdinalIgnoreCase)) continue;
            var hit = false;
            foreach (var name in WorldMapSearch.SpeciesNames(poi))
            {
                if (!name.Contains(term, StringComparison.OrdinalIgnoreCase)) continue;
                hit = true;
                break;
            }
            if (!hit) return false;
        }
        return true;
    }

    /// <summary>搜索词/区域变化后重新查询、同步分类开关与列表；清空搜索词时切到追踪队列视图。</summary>
    private void RefreshSearchFromQuery()
    {
        if (!_initialized) return;
        var query = SearchBox.Text.Trim();
        if (query.Length == 0)
        {
            _searchMatches = [];
            _searchVisibleGroups = [];
            _searchPresentKinds = [];
            _searchQueryKey = "\0";
            _searchKnownKinds.Clear();
            _searchVisibleKinds.Clear();
            _searchPending.Clear();
            _searchPendingGroups.Clear();
            BuildQueueView();
            return;
        }
        var terms = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Take(6).ToArray();
        var posKnown = PlayerInCurrentRegion is not null;
        _searchMatches = AllPois(_region)
            .Where(p => WorldMapSearch.IsSearchable(p) && MatchesTerms(p, terms))
            .OrderByDescending(p => p.Name.StartsWith(query, StringComparison.OrdinalIgnoreCase)
                || p.CategoryLabel.StartsWith(query, StringComparison.OrdinalIgnoreCase))
            .ThenBy(p => posKnown ? DistanceMeters(p) ?? double.MaxValue : 0)
            .ThenBy(p => p.Name, StringComparer.Ordinal)
            .ToList();
        SyncKinds(query, _searchMatches);
        BuildSearchView();
    }

    /// <summary>结果里出现哪几类就摆哪几个分类开关；换搜索词恢复全选，新冒出的类默认显示。</summary>
    private void SyncKinds(string query, List<WorldMapPoi> matches)
    {
        _searchPresentKinds = matches.Select(p => p.CategoryLabel).Distinct(StringComparer.Ordinal)
            .OrderByDescending(k => matches.Count(p => p.CategoryLabel == k))
            .ThenBy(k => k, StringComparer.Ordinal).ToList();
        if (query != _searchQueryKey)
        {
            _searchQueryKey = query;
            _searchKnownKinds.Clear();
            _searchVisibleKinds.Clear();
            _searchExpanded.Clear();
        }
        foreach (var kind in _searchPresentKinds)
            if (_searchKnownKinds.Add(kind)) _searchVisibleKinds.Add(kind);
        _searchKnownKinds.IntersectWith(_searchPresentKinds);
        _searchVisibleKinds.IntersectWith(_searchPresentKinds);
        if (_searchVisibleKinds.Count == 0)
            foreach (var kind in _searchPresentKinds) _searchVisibleKinds.Add(kind);
    }

    private void BuildSearchKinds()
    {
        SearchKindsPanel.Children.Clear();
        if (_searchMatches.Count == 0 || _searchPresentKinds.Count == 0)
        {
            SearchKindsPanel.Visibility = Visibility.Collapsed;
            return;
        }
        SearchKindsPanel.Visibility = Visibility.Visible;
        var solo = _searchVisibleKinds.Count == 1 ? _searchVisibleKinds.First() : null;
        foreach (var kind in _searchPresentKinds)
        {
            var count = _searchMatches.Count(p => p.CategoryLabel == kind);
            var active = _searchVisibleKinds.Contains(kind);
            var button = new Button
            {
                Content = $"{kind} ({count})",
                Tag = kind,
                Style = (Style)FindResource("SearchKindButton"),
                ToolTip = active && solo == kind
                    ? $"当前只看「{kind}」，再点一下恢复全部分类"
                    : $"点一下只看「{kind}」",
            };
            StyleSearchKind(button, active);
            button.Click += OnSearchKindClick;
            SearchKindsPanel.Children.Add(button);
        }
    }

    private void StyleSearchKind(Button button, bool active)
    {
        button.Background = (Brush)FindResource(active ? "Accent" : "InputBackground");
        button.Foreground = (Brush)FindResource(active ? "AccentForeground" : "Ink");
        button.BorderBrush = (Brush)FindResource(active ? "Accent" : "InputBorderBrush");
    }

    private void OnSearchKindClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string kind }) return;
        // 与 APbetterMap 相同：点一下只看这一类；已经只剩它时再点一下恢复全部分类（不再把点的那类排除掉）。
        if (_searchVisibleKinds.Count == 1 && _searchVisibleKinds.Contains(kind))
        {
            _searchVisibleKinds.Clear();
            foreach (var present in _searchPresentKinds) _searchVisibleKinds.Add(present);
        }
        else
        {
            _searchVisibleKinds.Clear();
            _searchVisibleKinds.Add(kind);
        }
        BuildSearchView();
    }

    /// <summary>追踪队列视图（搜索框为空）：按物种折叠，勾选框点掉即移出队列。</summary>
    private void BuildQueueView()
    {
        _searchRows.Clear();
        _searchVisibleGroups = [];
        SearchKindsPanel.Visibility = Visibility.Collapsed;
        var key = _region.Key;
        var now = WorldMapTracks.Now;
        var trackedIds = _store.Tracked(key);
        var map = PoiIndex(_region);
        var trackedPois = new List<WorldMapPoi>();
        foreach (var id in trackedIds)
            if (map.TryGetValue(id, out var poi)) trackedPois.Add(poi);
        var cooldowns = _store.TrackCooldowns(key);
        var active = WorldMapTracks.PickActive(trackedIds, AllPois(_region), PlayerInCurrentRegion, _region, cooldowns, now);
        var activeId = active?.Poi.Id;
        var groups = WorldMapSearch.Group(trackedPois);

        var entries = new List<(WorldMapSearchGroup Group, List<WorldMapPoi> Ordered, bool ActiveHere, int Cooling, double? Distance, int Order)>();
        for (var i = 0; i < groups.Count; i++)
        {
            var group = groups[i];
            var ordered = OrderByDistance(group.Points);
            var activeHere = activeId is not null && group.Points.Any(p => p.Id == activeId);
            var cooling = group.Points.Count(p => WorldMapTracks.IsCooling(cooldowns, p, now));
            entries.Add((group, ordered, activeHere, cooling, DistanceMeters(ordered[0]), i));
        }
        // 当前指向的一组排最前，其余按最近一处的距离；量不出距离的排最后
        entries.Sort((a, b) =>
        {
            var c = a.ActiveHere == b.ActiveHere ? 0 : a.ActiveHere ? -1 : 1;
            if (c != 0) return c;
            c = (a.Distance is null).CompareTo(b.Distance is null);
            if (c != 0) return c;
            c = (a.Distance ?? 0).CompareTo(b.Distance ?? 0);
            return c != 0 ? c : a.Order.CompareTo(b.Order);
        });

        foreach (var (group, ordered, activeHere, cooling, distance, _) in entries)
        {
            var ids = group.Points.Select(p => p.Id).ToList();
            var expanded = _trackedExpanded.Contains(GroupKey(group)) && group.Count > 1;
            var allDone = group.Points.All(p => _store.IsCompleted(key, p.Id));
            var label = (group.Count > 1 ? (expanded ? "▾ " : "▸ ") : "") + group.Name;
            var suffix = group.CategoryLabel;
            if (group.Count > 1) suffix += $" · {group.Count}处";
            if (distance is { } d) suffix += $" · {d:0}米";
            if (activeHere) suffix += " · 指向中";
            else if (cooling == group.Count)
            {
                var ready = group.Points.Min(p => _store.TrackCooldownUntil(key, p.Id));
                var countdown = WorldMapTracks.FormatCountdown(ready - now);
                if (countdown.Length > 0) suffix += $" · {countdown}后可再追";
            }
            else if (cooling > 0) suffix += $" · {cooling}处冷却";
            if (allDone) suffix += " · 已完成";
            _searchRows.Add(new SearchRow
            {
                Poi = ordered[0],
                Group = group,
                Label = label,
                Suffix = suffix,
                IsQueueRow = true,
                Expandable = group.Count > 1,
                Expanded = expanded,
                Checkable = true,
                Checked = true,
                CheckIds = ids,
                Strong = activeHere,
                Muted = cooling == group.Count && !activeHere,
            });
            if (!expanded) continue;
            foreach (var point in ordered.Skip(1))
            {
                var childSuffix = group.CategoryLabel;
                if (DistanceMeters(point) is { } cd) childSuffix += $" · {cd:0}米";
                if (WorldMapTracks.IsCooling(cooldowns, point, now))
                {
                    var countdown = WorldMapTracks.FormatCountdown(_store.TrackCooldownUntil(key, point.Id) - now);
                    if (countdown.Length > 0) childSuffix += $" · {countdown}后可再追";
                }
                if (_store.IsCompleted(key, point.Id)) childSuffix += " · 已完成";
                _searchRows.Add(new SearchRow
                {
                    Poi = point,
                    Label = group.Name,
                    Suffix = childSuffix,
                    IsQueueRow = true,
                    Checkable = true,
                    Checked = true,
                    CheckIds = [point.Id],
                    Muted = WorldMapTracks.IsCooling(cooldowns, point, now),
                    Indent = true,
                });
            }
        }

        var coolingTotal = trackedPois.Count(p => WorldMapTracks.IsCooling(cooldowns, p, now));
        SearchSummary.Visibility = Visibility.Visible;
        SearchSummary.Text = $"追踪中 {trackedPois.Count} 个" + (coolingTotal > 0 ? $"（{coolingTotal} 冷却）" : "");
        SearchActionsPanel.Visibility = Visibility.Visible;
        SearchEmpty.Text = "还没有追踪目标 · 搜名称或分类，勾选后点「追踪选中」";
        SearchEmpty.Visibility = _searchRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SearchScroll.Visibility = _searchRows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        RenderSearchRows();
        UpdateSearchButtons();
    }

    /// <summary>搜索结果视图：同名点位合并成一行，行首勾选框先暂存，再点「追踪选中」入队。</summary>
    private void BuildSearchView()
    {
        _searchRows.Clear();
        SearchKindsPanel.Visibility = Visibility.Collapsed;
        BuildSearchKinds();
        var key = _region.Key;
        var now = WorldMapTracks.Now;
        var tracked = _store.Tracked(key);
        var trackedSet = new HashSet<string>(tracked, StringComparer.Ordinal);
        var cooldowns = _store.TrackCooldowns(key);
        var active = WorldMapTracks.PickActive(tracked, AllPois(_region), PlayerInCurrentRegion, _region, cooldowns, now);
        var activeId = active?.Poi.Id;

        var groups = WorldMapSearch.Group(_searchMatches)
            .Where(g => _searchVisibleKinds.Contains(g.CategoryLabel))
            .OrderBy(g => g.Points.Min(p => DistanceMeters(p) ?? double.MaxValue))
            .ThenBy(g => g.Name, StringComparer.Ordinal)
            .ThenBy(g => g.CategoryLabel, StringComparer.Ordinal)
            .ToList();
        _searchVisibleGroups = groups;
        // 只保留仍可见分组的勾选状态，再按分组重算待加入点位（共用点位不会连带勾选别的物种分组）
        var visibleKeys = new HashSet<string>(groups.Select(GroupKey), StringComparer.Ordinal);
        _searchPendingGroups.RemoveWhere(key => !visibleKeys.Contains(key));
        SyncPendingFromGroups();

        const int limit = 80;
        var shown = groups.Take(limit).ToList();
        foreach (var group in shown)
        {
            var ids = group.Points.Select(p => p.Id).ToList();
            var ordered = OrderByDistance(group.Points);
            var trackedCount = ids.Count(trackedSet.Contains);
            var queued = trackedCount == ids.Count;
            var staged = _searchPendingGroups.Contains(GroupKey(group));
            var cooling = group.Points.Count(p => WorldMapTracks.IsCooling(cooldowns, p, now));
            var activeHere = activeId is not null && ids.Contains(activeId);
            var allDone = group.Points.All(p => _store.IsCompleted(key, p.Id));
            var expanded = _searchExpanded.Contains(GroupKey(group)) && group.Count > 1;
            var label = (group.Count > 1 ? (expanded ? "▾ " : "▸ ") : "") + group.Name;
            var suffix = group.CategoryLabel;
            if (group.Count > 1) suffix += $" · {group.Count}处";
            if (DistanceMeters(ordered[0]) is { } distance) suffix += $" · {distance:0}米";
            if (activeHere) suffix += " · 指向中";
            else if (cooling == ids.Count)
            {
                var ready = ids.Min(id => _store.TrackCooldownUntil(key, id));
                var countdown = WorldMapTracks.FormatCountdown(ready - now);
                if (countdown.Length > 0) suffix += $" · {countdown}后可再追";
            }
            else if (cooling > 0) suffix += $" · {cooling}处冷却";
            if (!queued && staged) suffix += " · 已选待加入";
            if (allDone) suffix += " · 已完成";
            _searchRows.Add(new SearchRow
            {
                Poi = ordered[0],
                Group = group,
                Label = label,
                Suffix = suffix,
                Checkable = WorldMapTracks.IsTrackable(group.Points[0]),
                Checked = queued || staged,
                CheckIds = ids,
                Expandable = group.Count > 1,
                Expanded = expanded,
                Strong = activeHere,
                Muted = cooling == ids.Count && !activeHere,
            });
            if (!expanded) continue;
            foreach (var point in ordered.Skip(1))
            {
                var childSuffix = group.CategoryLabel;
                if (DistanceMeters(point) is { } cd) childSuffix += $" · {cd:0}米";
                if (_store.IsCompleted(key, point.Id)) childSuffix += " · 已完成";
                _searchRows.Add(new SearchRow
                {
                    Poi = point,
                    Label = group.Name,
                    Suffix = childSuffix,
                    Indent = true,
                });
            }
        }

        // 与 APbetterMap 一致：点数按筛选后的去重点位统计（同名多处的点位只算一个），不受分组拆名影响
        var visiblePoints = _searchMatches.Count(p => _searchVisibleKinds.Contains(p.CategoryLabel));
        var soloKind = _searchVisibleKinds.Count == 1 && _searchPresentKinds.Count > 1 ? _searchVisibleKinds.First() : null;
        SearchSummary.Visibility = Visibility.Visible;
        SearchSummary.Text = groups.Count > limit
            ? $"共 {groups.Count} 项（显示前 {limit} 项，请细化搜索）"
            : $"共 {groups.Count} 项" + (visiblePoints > groups.Count ? $" · {visiblePoints} 点" : "")
              + (soloKind is null ? "" : $" · 只看 {soloKind}");
        SearchActionsPanel.Visibility = Visibility.Visible;
        SearchEmpty.Text = groups.Count == 0 && _searchMatches.Count > 0
            ? "当前分类下没有点位，再点一下分类名恢复全部分类。"
            : "没有匹配的点位，换个关键词试试。";
        SearchEmpty.Visibility = _searchRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SearchScroll.Visibility = _searchRows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        RenderSearchRows();
        UpdateSearchButtons();
    }

    private static bool InsideCheckBox(DependencyObject? element)
    {
        while (element is not null)
        {
            if (element is CheckBox) return true;
            element = VisualTreeHelper.GetParent(element) ?? LogicalTreeHelper.GetParent(element);
        }
        return false;
    }

    private void RenderSearchRows()
    {
        var offset = SearchScroll.VerticalOffset;
        SearchList.Items.Clear();
        foreach (var row in _searchRows)
        {
            var border = new Border
            {
                Style = (Style)FindResource("SearchRow"),
                Tag = row,
            };
            if (row.Strong) border.Background = StrongRowBackground;
            border.MouseLeftButtonUp += (_, args) =>
            {
                // 勾选框自己处理点击（切换追踪/暂存），不要同时触发行跳转或展开
                if (args.OriginalSource is DependencyObject source && InsideCheckBox(source)) return;
                OnSearchRowClick(row);
                args.Handled = true;
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // 勾选框 / 缩进占位
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // 分类图钉图标
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var indent = row.Indent ? 14.0 : 0.0;
            if (row.Checkable)
            {
                var check = new CheckBox
                {
                    Tag = row,
                    IsChecked = row.Checked,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(indent, 0, 5, 0),
                    Focusable = false,
                    ToolTip = row.IsQueueRow ? "点掉即移出追踪队列" : "勾选后点「追踪选中」加入追踪队列",
                };
                check.Click += OnSearchRowCheckClick;
                Grid.SetColumn(check, 0);
                grid.Children.Add(check);
            }
            else if (indent > 0)
            {
                var spacer = new Border { Width = indent + 19, Height = 1 };
                Grid.SetColumn(spacer, 0);
                grid.Children.Add(spacer);
            }
            else
            {
                var spacer = new Border { Width = 19, Height = 1 };
                Grid.SetColumn(spacer, 0);
                grid.Children.Add(spacer);
            }

            var category = WorldMapPoiLoader.CategoryOf(row.Poi.CategoryLabel);
            var icon = new Image
            {
                Width = row.Indent ? 15 : 18,
                Height = row.Indent ? 15 : 18,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0),
                Source = MapPinImage.Get(category.Icon, category.Color),
            };
            Grid.SetColumn(icon, 1);
            grid.Children.Add(icon);

            var label = new TextBlock
            {
                Text = row.Label,
                FontSize = 11.5,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = row.Strong ? TrackStrongBrush : (Brush)FindResource(row.Muted ? "Muted" : "Ink"),
            };
            Grid.SetColumn(label, 2);
            grid.Children.Add(label);

            var suffix = new TextBlock
            {
                Text = row.Suffix,
                FontSize = 10,
                Foreground = row.Strong ? TrackStrongBrush : (Brush)FindResource("Muted"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 2, 0),
            };
            Grid.SetColumn(suffix, 3);
            grid.Children.Add(suffix);

            border.Child = grid;
            SearchList.Items.Add(border);
        }
        if (offset > 0)
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                if (offset > SearchScroll.ScrollableHeight) SearchScroll.ScrollToVerticalOffset(offset);
            }));
    }

    private void OnSearchRowClick(SearchRow row)
    {
        if (!_initialized) return;
        if (row.Expandable && row.Group is not null)
        {
            var key = GroupKey(row.Group);
            var set = row.IsQueueRow ? _trackedExpanded : _searchExpanded;
            if (!set.Remove(key)) set.Add(key);
            if (SearchBox.Text.Trim().Length == 0) BuildQueueView(); else BuildSearchView();
            return;
        }
        JumpToPoi(row.Poi);
    }

    private void JumpToPoi(WorldMapPoi poi)
    {
        SelectPoi(poi);
        Canvas.CenterOn(poi.X, poi.Y);
        Canvas.SetScale(Math.Max(Canvas.Scale, 0.5));
        SetFollow(false);
    }

    private void OnSearchRowCheckClick(object sender, RoutedEventArgs e)
    {
        if (!_initialized || sender is not CheckBox { Tag: SearchRow row } check) return;
        var key = _region.Key;
        var ids = row.CheckIds;
        if (ids.Count == 0) return;
        if (row.IsQueueRow)
        {
            if (check.IsChecked == true) { RefreshSearchAfterEdit(); return; }
            var tracked = _store.Tracked(key).ToList();
            var remove = new HashSet<string>(ids, StringComparer.Ordinal);
            tracked.RemoveAll(remove.Contains);
            var removedPois = ResolvePois(ids);
            _store.SetTracked(key, tracked);
            WorldMapTracks.RemoveSameSpeciesOtherRegions(_store, _region, removedPois);
            OnTrackingChanged();
            return;
        }
        // 搜索结果：勾选框先暂存，点「追踪选中」才提交
        if (!WorldMapTracks.IsTrackable(row.Poi))
        {
            RefreshSearchAfterEdit();
            return;
        }
        var current = _store.Tracked(key);
        var trackedSet = new HashSet<string>(current, StringComparer.Ordinal);
        var waiting = ids.Where(id => !trackedSet.Contains(id)).ToList();
        if (waiting.Count == 0)
        {
            // 已在队列里：取消勾选 = 整组移出队列
            var remove = new HashSet<string>(ids, StringComparer.Ordinal);
            var removedPois = ResolvePois(ids);
            _store.SetTracked(key, current.Where(id => !remove.Contains(id)));
            if (row.Group is not null) _searchPendingGroups.Remove(GroupKey(row.Group));
            WorldMapTracks.RemoveSameSpeciesOtherRegions(_store, _region, removedPois);
            OnTrackingChanged();
            return;
        }
        // 按分组记勾选：共用点位被别的物种分组引用时，不会连带把它们也显示成已勾选
        if (row.Group is not null)
        {
            var groupKey = GroupKey(row.Group);
            if (check.IsChecked == true) _searchPendingGroups.Add(groupKey);
            else _searchPendingGroups.Remove(groupKey);
        }
        SyncPendingFromGroups();
        RefreshSearchAfterEdit();
    }

    /// <summary>按已勾选的分组重算待加入追踪的点位 id（同一点位被多个分组引用时只算一次，已追踪的不算）。</summary>
    private void SyncPendingFromGroups()
    {
        var key = _region.Key;
        var tracked = new HashSet<string>(_store.Tracked(key), StringComparer.Ordinal);
        _searchPending.Clear();
        if (_searchPendingGroups.Count == 0) return;
        foreach (var group in _searchVisibleGroups)
        {
            if (!_searchPendingGroups.Contains(GroupKey(group))) continue;
            if (!WorldMapTracks.IsTrackable(group.Points[0])) continue;
            foreach (var point in group.Points)
                if (!tracked.Contains(point.Id) && !_searchPending.Contains(point.Id))
                    _searchPending.Add(point.Id);
        }
    }

    private void RefreshSearchAfterEdit()
    {
        if (!_initialized) return;
        if (SearchBox.Text.Trim().Length == 0) BuildQueueView(); else BuildSearchView();
    }

    /// <summary>当前地图的站点 id 还原成点位对象（手动增减追踪时用来按物种同步别的地图）。</summary>
    private List<WorldMapPoi> ResolvePois(IEnumerable<string> ids)
    {
        var map = PoiIndex(_region);
        var result = new List<WorldMapPoi>();
        foreach (var id in ids)
            if (map.TryGetValue(id, out var poi)) result.Add(poi);
        return result;
    }

    /// <summary>搜索结果里还能勾选的分组：可追踪且至少有一处尚未在追踪队列里。</summary>
    private List<WorldMapSearchGroup> SelectableGroups()
    {
        var tracked = new HashSet<string>(_store.Tracked(_region.Key), StringComparer.Ordinal);
        return _searchVisibleGroups
            .Where(g => WorldMapTracks.IsTrackable(g.Points[0]) && g.Points.Any(p => !tracked.Contains(p.Id)))
            .ToList();
    }

    private void OnAllSelectClick(object sender, RoutedEventArgs e)
    {
        if (!_initialized) return;
        var selectable = SelectableGroups();
        if (selectable.Count == 0) { UpdateSearchButtons(); return; }
        if (selectable.All(g => _searchPendingGroups.Contains(GroupKey(g))))
        {
            _searchPendingGroups.Clear();
        }
        else
        {
            foreach (var group in selectable) _searchPendingGroups.Add(GroupKey(group));
        }
        SyncPendingFromGroups();
        RefreshSearchAfterEdit();
    }

    private void OnTrackSelectedClick(object sender, RoutedEventArgs e)
    {
        if (!_initialized || _searchPending.Count == 0) return;
        var key = _region.Key;
        var tracked = _store.Tracked(key).ToList();
        var trackedSet = new HashSet<string>(tracked, StringComparer.Ordinal);
        var waiting = _searchPending.Where(id => !trackedSet.Contains(id)).ToList();
        var room = WorldMapTracks.Limit - tracked.Count;
        if (room <= 0)
        {
            PositionText.Text = $"追踪队列已满 {WorldMapTracks.Limit} 个，先清掉几个";
            return;
        }
        var added = waiting.Take(room).ToList();
        if (added.Count == 0)
        {
            _searchPending.Clear();
            _searchPendingGroups.Clear();
            RefreshSearchAfterEdit();
            return;
        }
        tracked.AddRange(added);
        _store.SetTracked(key, tracked);
        // 新加入追踪不清理别的地图同种点位（只在到达或手动移出时清理）
        // 超出上限没加进去的留在暂存里，界面如实显示还能提交几个
        var leftover = new HashSet<string>(waiting.Skip(added.Count), StringComparer.Ordinal);
        _searchPendingGroups.Clear();
        if (leftover.Count > 0)
            foreach (var group in _searchVisibleGroups)
                if (WorldMapTracks.IsTrackable(group.Points[0]) && group.Points.Any(p => leftover.Contains(p.Id)))
                    _searchPendingGroups.Add(GroupKey(group));
        SyncPendingFromGroups();
        OnTrackingChanged();
    }

    private void OnClearQueueClick(object sender, RoutedEventArgs e)
    {
        if (!_initialized) return;
        var key = _region.Key;
        var removedIds = _store.Tracked(key).ToList();
        if (removedIds.Count == 0) return;
        var removedPois = ResolvePois(removedIds);
        _store.SetTracked(key, []);
        WorldMapTracks.RemoveSameSpeciesOtherRegions(_store, _region, removedPois);
        _searchPending.Clear();
        _searchPendingGroups.Clear();
        OnTrackingChanged();
    }

    private void UpdateSearchButtons()
    {
        var query = SearchBox.Text.Trim();
        if (query.Length == 0)
        {
            AllSelectButton.Visibility = Visibility.Collapsed;
            TrackSelectedButton.Visibility = Visibility.Collapsed;
            ClearQueueButton.Visibility = Visibility.Visible;
            var count = _store.Tracked(_region.Key).Count;
            ClearQueueButton.IsEnabled = count > 0;
            ClearQueueButton.Content = count > 0 ? $"清空队列 ({count})" : "清空队列";
            return;
        }
        ClearQueueButton.Visibility = Visibility.Collapsed;
        AllSelectButton.Visibility = Visibility.Visible;
        TrackSelectedButton.Visibility = Visibility.Visible;
        var selectable = SelectableGroups();
        var allOn = selectable.Count > 0 && selectable.All(g => _searchPendingGroups.Contains(GroupKey(g)));
        AllSelectButton.Content = allOn ? "清空" : "全选";
        AllSelectButton.IsEnabled = selectable.Count > 0;
        TrackSelectedButton.Content = _searchPending.Count > 0 ? $"追踪选中 {_searchPending.Count}" : "追踪选中";
        TrackSelectedButton.IsEnabled = _searchPending.Count > 0;
    }

    // ---------------- 追踪：指向目标 / 到达冷却 / 地图渲染 ----------------

    private string? _singleShownId;

    private void RefreshTracking()
    {
        if (_externalStoreChange)
        {
            RefreshFromStore();
            return;
        }
        var key = _region.Key;
        var now = WorldMapTracks.Now;
        _store.PruneTrackCooldowns(key, now);
        var pois = AllPois(_region);
        var pos = PlayerInCurrentRegion;
        var single = _store.TrackSingle;
        var arrivalPlayer = _playerFrame is { } positionFrame && NavigationSession.Fresh(positionFrame, 2000)
            && Model?.Preview.Current.Frame is { } current && positionFrame.SameViewport(current) ? pos : null;
        var arrivedNow = WorldMapTracks.CheckArrival(_store, _region, arrivalPlayer, pois, now, out var arrived);
        if (arrivedNow)
            PositionText.Text = !_store.IsTracked(key, arrived!.Id)
                ? $"到达「{arrived.Name}」· 已结束该目标追踪"
                : $"到达「{arrived.Name}」· {WorldMapTracks.FormatCountdown(WorldMapTracks.CooldownSeconds)} 后可再追";
        var tracked = _store.Tracked(key);
        if (tracked.Count == 0)
        {
            Canvas.SetTracking(null, []);
            if (_singleShownId is not null || arrivedNow || tracked.Count != _shownTrackCount)
            {
                _singleShownId = null;
                ApplyVisible();
            }
            return;
        }
        var cooldowns = _store.TrackCooldowns(key);
        var active = WorldMapTracks.PickActive(tracked, pois, pos, _region, cooldowns, now);
        // 追踪单个：只画当前指向的那一个，已到达的冷却勾标也不留，避免地图上出现第二个点。
        Canvas.SetTracking(active, single ? [] : WorldMapTracks.Arrived(tracked, pois, cooldowns, now));
        if (single)
        {
            var id = active?.Poi.Id;
            if (id != _singleShownId || arrivedNow || tracked.Count != _shownTrackCount)
            {
                _singleShownId = id;
                ApplyVisible();
            }
        }
        else if (_singleShownId is not null || arrivedNow || tracked.Count != _shownTrackCount)
        {
            _singleShownId = null;
            ApplyVisible();
        }
    }

    private void OnTrackingChanged()
    {
        if (!_initialized) return;
        RefreshTracking();
        ApplyVisible();
        UpdateSelectionCard();
        RefreshSearchAfterEdit();
        _mini?.RefreshPois();
        _mini?.RefreshTracking();
    }

    private void OnToggleTrack(object sender, RoutedEventArgs e)
    {
        if (!_initialized || Canvas.Selected is not { } poi) return;
        if (!WorldMapTracks.IsTrackable(poi))
        {
            PositionText.Text = $"「{poi.Name}」属于{poi.CategoryLabel}，不参与方向追踪";
            return;
        }
        var action = _store.ToggleTracked(_region.Key, poi.Id);
        if (action == "full")
        {
            PositionText.Text = $"最多同时追踪 {WorldMapTracks.Limit} 个目标，先移出一个";
            return;
        }
        if (action == "removed")
            WorldMapTracks.RemoveSameSpeciesOtherRegions(_store, _region, [poi]);
        OnTrackingChanged();
    }

    // ---------------- 选中点位 ----------------

    private void SelectPoi(WorldMapPoi poi)
    {
        Canvas.SetSelected(poi);
        UpdateSelectionCard();
    }

    private void ClearSelection()
    {
        Canvas.SetSelected(null);
        UpdateSelectionCard();
    }

    private void UpdateSelectionCard()
    {
        if (Canvas.Selected is not { } poi)
        {
            SelectedCard.Visibility = Visibility.Collapsed;
            return;
        }
        SelectedCard.Visibility = Visibility.Visible;
        var category = WorldMapPoiLoader.CategoryOf(poi.CategoryLabel);
        SelectedIcon.Source = MapPinImage.Get(category.Icon, category.Color);
        SelectedName.Text = poi.Name;
        var text = $"{poi.CategoryLabel} · 坐标 ({poi.X:0}, {poi.Y:0})";
        if (!string.IsNullOrWhiteSpace(poi.Remark)) text += $" · 备注：{poi.Remark}";
        if (PlayerInCurrentRegion is { } p)
        {
            var meters = Math.Sqrt(Math.Pow(poi.X - p.X, 2) + Math.Pow(poi.Y - p.Y, 2)) * _region.MetersPerPixel;
            text += $" · 距当前位置 {meters:0} 米";
        }
        var done = _store.IsCompleted(_region.Key, poi.Id);
        if (done) text += " · 已完成";
        SelectedDetail.Text = text;
        DoneButton.Content = done ? "取消完成" : "标记完成";
        DeleteEggMarkButton.Visibility = WorldMapEggMarkPoi.IsEggMark(poi.Id) ? Visibility.Visible : Visibility.Collapsed;
        UpdateTrackButton(poi);
    }

    private void UpdateTrackButton(WorldMapPoi poi)
    {
        if (!WorldMapTracks.IsTrackable(poi))
        {
            TrackButton.Visibility = Visibility.Collapsed;
            return;
        }
        TrackButton.Visibility = Visibility.Visible;
        var key = _region.Key;
        var tracked = _store.Tracked(key);
        var now = WorldMapTracks.Now;
        var active = WorldMapTracks.PickActive(tracked, AllPois(_region), PlayerInCurrentRegion, _region,
            _store.TrackCooldowns(key), now);
        if (active is not null && active.Poi.Id == poi.Id)
            TrackButton.Content = "◎ 正在追踪";
        else if (tracked.Contains(poi.Id))
            TrackButton.Content = "✓ 移出队列";
        else
            TrackButton.Content = "◎ 加入追踪";
    }

    private void OnToggleDone(object sender, RoutedEventArgs e)
    {
        if (Canvas.Selected is not { } poi) return;
        _store.Toggle(_region.Key, poi.Id);
        Canvas.SetCompleted(_store.Completed(_region.Key));
        if (HideDoneBox.IsChecked == true) ApplyVisible();
        // 完成状态变化会改变分类完成数/总数（图层行与分组头），重建当前图层列表的计数部分。
        BuildLayers(_region, AllPois(_region));
        UpdateSelectionCard();
        RefreshSearchAfterEdit();
        _mini?.RefreshCompleted();
        _mini?.RefreshPois();
    }

    private void OnCenterSelected(object sender, RoutedEventArgs e)
    {
        if (Canvas.Selected is { } poi) Canvas.CenterOn(poi.X, poi.Y);
    }

    private void OnDeleteEggMark(object sender, RoutedEventArgs e)
    {
        if (!_initialized || Canvas.Selected is not { } poi || !WorldMapEggMarkPoi.IsEggMark(poi.Id)) return;
        if (!_store.DeleteEggMark(_region.Key, poi.Id)) return;
        ClearSelection();
        RefreshTracking();
        ApplyVisible();
        BuildLayers(_region, AllPois(_region));
        RefreshSearchAfterEdit();
        _mini?.RefreshCompleted();
        _mini?.RefreshPois();
        _mini?.RefreshTracking();
    }

    // ---------------- 画布交互 ----------------

    private void OnCanvasWheel(object sender, MouseWheelEventArgs e)
    {
        Canvas.ZoomAt(e.GetPosition(Canvas), e.Delta > 0 ? 1.25 : 0.8);
        // 手动缩放即接手视野：关掉跟随即时居中，否则每一拍定位都会把镜头挪回玩家、缩放的锚点也跟着乱跳。
        if (_follow) SetFollow(false);
        e.Handled = true;
    }

    private void OnCanvasDown(object sender, MouseButtonEventArgs e)
    {
        _dragging = true;
        _dragMoved = false;
        _dragLast = e.GetPosition(Canvas);
        Canvas.CaptureMouse();
        e.Handled = true;
    }

    private void OnCanvasMove(object sender, MouseEventArgs e)
    {
        if (!_dragging) return;
        var p = e.GetPosition(Canvas);
        var dx = p.X - _dragLast.X;
        var dy = p.Y - _dragLast.Y;
        if (dx == 0 && dy == 0) return;
        Canvas.PanByScreen(dx, dy);
        _dragLast = p;
        _dragMoved = true;
        if (_follow) SetFollow(false);
    }

    private void OnCanvasUp(object sender, MouseButtonEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        Canvas.ReleaseMouseCapture();
        if (_dragMoved) return;
        var hit = Canvas.HitTest(e.GetPosition(Canvas));
        if (hit is not null) SelectPoi(hit); else ClearSelection();
    }

    private void OnCanvasRightDown(object sender, MouseButtonEventArgs e)
    {
        ClearSelection();
        e.Handled = true;
    }

    private void OnCanvasSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_viewReady && Canvas.ActualWidth > 60 && Canvas.ActualHeight > 60)
        {
            _viewReady = true;
            Canvas.Fit(0.12);
            if (_follow && PlayerInCurrentRegion is { } p) Canvas.CenterOn(p.X, p.Y);
        }
        Canvas.InvalidateVisual();
    }

    // ---------------- 跟随与画面连接 ----------------

    private void OnFollowChanged(object sender, RoutedEventArgs e)
    {
        if (_syncingFollow) return;
        _follow = FollowBox.IsChecked == true;
        if (_follow && PlayerInCurrentRegion is { } p) Canvas.CenterOn(p.X, p.Y);
    }

    private void SetFollow(bool value)
    {
        _follow = value;
        _syncingFollow = true;
        try { FollowBox.IsChecked = value; } finally { _syncingFollow = false; }
    }

    private void OnRecenter(object sender, RoutedEventArgs e)
    {
        if (PlayerInCurrentRegion is { } p)
        {
            Canvas.CenterOn(p.X, p.Y);
            SetFollow(true);
        }
        else if (_observedRegionKey is { } key && WorldMapRegion.ByKey(key) is { } region && region.Key == _region.Key && _player is { } last)
        {
            Canvas.CenterOn(last.X, last.Y);
            SetFollow(true);
        }
    }

    private void OnClearTrack(object sender, RoutedEventArgs e)
    {
        Canvas.ClearTrack(_region.Key);
        PositionText.Text = WorldMapSweep.Shared.Error is { } error
            ? $"已清空「{_region.Name}」的轨迹，覆盖范围保存失败：{error}"
            : $"已清空「{_region.Name}」的移动轨迹和覆盖范围";
    }

    private void OnClearSweep(object sender, RoutedEventArgs e)
    {
        WorldMapSweep.Shared.Clear(_region.Key);
        PositionText.Text = $"已清空「{_region.Name}」的范围轨迹";
    }

    private void OnConnectClick(object sender, RoutedEventArgs e)
    {
        if (Model is not { } model) return;
        if (model.Preview.IsRunning) { _ = model.Preview.StopAsync(); return; }
        try { model.Preview.Start(); }
        catch (Exception ex) { PositionText.Text = "启动画面失败：" + ex.Message; }
    }

    private void UpdateConnectState()
    {
        var running = Model?.Preview.IsRunning == true;
        var label = running ? "停止画面" : "连接画面";
        if (!Equals(ConnectButton.Content, label)) ConnectButton.Content = label;
        if (!running) PositionText.Text = "未连接游戏画面：点「连接画面」开始定位";
    }

    // ---------------- 实时定位轮询 ----------------

    private async void OnTick(object? sender, EventArgs e)
    {
        if (Model is not { } model) return;
        if (_externalStoreChange && IsVisible) RefreshFromStore();
        var preview = model.Preview;
        UpdateConnectState();

        // 追踪冷却倒计时每秒走一次：地图箭头换目标、队列列表倒计时跟着跳秒
        var nowTick = Environment.TickCount64 / 1000.0;
        if (_initialized && nowTick - _lastCountdownTick >= 1.0)
        {
            _lastCountdownTick = nowTick;
            if (IsVisible && (_shownTrackCount > 0 || _store.Tracked(_region.Key).Count > 0))
            {
                RefreshTracking();
                if (SearchBox.Text.Trim().Length == 0) BuildQueueView();
                else if (Canvas.Selected is not null) UpdateSelectionCard();
            }
        }

        if (_polling || !preview.IsRunning) return;
        var frame = preview.Current.Frame;
        if (frame is null || ReferenceEquals(frame, _lastFrame)) return;
        _lastFrame = frame;
        var recognizer = model.MapNavigation;
        if (recognizer is null)
        {
            PositionText.Text = "导航识别器不可用";
            return;
        }
        _polling = true;
        try
        {
            var observation = await Task.Run(() => recognizer.ObserveMinimapAsync(frame, CancellationToken.None));
            if (_timer.IsEnabled && preview.IsRunning) ApplyObservation(observation);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { PositionText.Text = "定位失败：" + ex.Message; }
        finally { _polling = false; }
    }

    private void ApplyObservation(NavigationObservation observation)
    {
        if (observation.Position is not { } position || WorldMapRegion.ByMapId(position.MapId) is not { } region)
        {
            var diagnostic = string.IsNullOrWhiteSpace(observation.Diagnostic) ? "未识别到小地图" : observation.Diagnostic;
            PositionText.Text = "未定位：" + diagnostic;
            return;
        }
        _mini?.UpdatePosition(region, position.X, position.Y, observation.FacingDegrees);
        if (!IsVisible) return;
        if (region.Key != _observedRegionKey)
        {
            _observedRegionKey = region.Key;
            // 自动：跟随游戏定位切图（「自动」保持选中）；手动锁定某图时不自动切走。
            if (_autoRegion && _region.Key != region.Key) ApplyRegion(region, keepView: true);
        }
        var (cx, cy) = region.ToCanvas(position.X, position.Y);
        _facing = observation.FacingDegrees;
        _player = (cx, cy);
        _playerFrame = observation.Frame;
        Canvas.AddTrackPoint(region.Key, cx, cy);
        WorldMapFlightCoverage.SetRecordingEnabled(_store.RangeRing);
        if (WorldMapFlightCoverage.TryGetRadius(region.MapId, out var flightRadius))
            Canvas.SetRangeRing(_store.RangeRing && flightRadius is > 0, flightRadius ?? 0);
        else
        {
            Canvas.SetRangeRing(_store.RangeRing, _store.RangeMeters);
            if (_mini is null && _store.RangeRing) WorldMapSweep.Shared.Record(region.Key, cx, cy, _store.RangeMeters);
        }
        if (region.Key == _region.Key)
        {
            UpdatePlayerVisual();
            if (_follow)
            {
                // 跟随只负责把镜头移到玩家位置，不碰缩放：用户滚轮缩放到哪就保持在哪（以前每次定位都把缩放强制拉回 0.45，导致看不了整条路线）。
                Canvas.CenterOn(cx, cy);
            }
            RefreshTracking();
            if (IsVisible)
            {
                if (SearchBox.Text.Trim().Length == 0) BuildQueueView();
                else if (Canvas.Selected is not null) UpdateSelectionCard();
            }
        }
        var facing = _facing is { } f ? $" · 朝向 {f:0}°" : "";
        PositionText.Text = $"已定位：{region.Name} · ({position.X:0}, {position.Y:0}){facing}";
        if (Canvas.Selected is not null) UpdateSelectionCard();
    }

    private void UpdatePlayerVisual()
    {
        if (_observedRegionKey == _region.Key && _player is { } p) Canvas.SetPlayer(p, _facing);
        else Canvas.SetPlayer(null, null);
    }
}
