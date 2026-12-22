using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using AzurAssistant.Features.Routes;
using AzurAssistant.Game.Navigation;

namespace AzurAssistant.UI;

public partial class MainWindow
{
    private readonly HashSet<RoutePointDraft> _previewPoints = [];
    private RoutePreviewGeometry _previewGeometry = new([], []);
    private bool _previewQueued, _previewFit, _previewFocus, _previewUpdating;
    private sealed record PreviewMapChoice(NavigationMap Map)
    {
        public string Label => $"{Map.Name} · 层 {Map.Floor}";
    }

    private void InitializeRoutePreview()
    {
        ViewModel.PropertyChanged += OnRoutePreviewStateChanged;
        ViewModel.RecordedPoints.CollectionChanged += OnRoutePreviewPointsChanged;
        foreach (var point in ViewModel.RecordedPoints)
            if (_previewPoints.Add(point)) point.PropertyChanged += OnRoutePreviewPointChanged;
        RouteDraftPreview.PointSelected += index =>
        {
            if (ViewModel.IsRouteDraftOpen && ViewModel.CanChangeDraft && (uint)index < ViewModel.RecordedPoints.Count)
                ViewModel.SelectedDraftPoint = ViewModel.RecordedPoints[index];
        };
        Loaded += (_, _) => QueueRoutePreview(true);
        Closed += (_, _) =>
        {
            ViewModel.PropertyChanged -= OnRoutePreviewStateChanged;
            ViewModel.RecordedPoints.CollectionChanged -= OnRoutePreviewPointsChanged;
            foreach (var point in _previewPoints) point.PropertyChanged -= OnRoutePreviewPointChanged;
            _previewPoints.Clear();
        };
    }

    private void OnRoutePreviewStateChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName is nameof(MainViewModel.IsRouteDraftOpen)
            or nameof(MainViewModel.SelectedRoute) or nameof(MainViewModel.SelectedRoutePoints)) QueueRoutePreview(true);
        else if (e.PropertyName == nameof(MainViewModel.SelectedDraftPoint)) QueueRoutePreview(false, true);
    }
    private void OnRoutePreviewPointsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        foreach (var point in _previewPoints.Where(p => !ViewModel.RecordedPoints.Contains(p)).ToArray())
        { point.PropertyChanged -= OnRoutePreviewPointChanged; _previewPoints.Remove(point); }
        foreach (var point in ViewModel.RecordedPoints)
            if (_previewPoints.Add(point)) point.PropertyChanged += OnRoutePreviewPointChanged;
        QueueRoutePreview(true);
    }
    private void OnRoutePreviewPointChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(RoutePointDraft.Location) or nameof(RoutePointDraft.Number))
            QueueRoutePreview(false, e.PropertyName == nameof(RoutePointDraft.Location) && sender == ViewModel.SelectedDraftPoint);
    }
    private void QueueRoutePreview(bool fit, bool focus = false)
    {
        _previewFit |= fit;
        _previewFocus |= focus;
        if (_previewQueued) return;
        _previewQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            var shouldFit = _previewFit;
            var shouldFocus = _previewFocus;
            _previewQueued = _previewFit = _previewFocus = false;
            if (!_closing) RefreshRoutePreview(shouldFit, shouldFocus);
        }));
    }
    private void RefreshRoutePreview(bool fit, bool focus)
    {
        if (!IsLoaded) return;
        var drafts = ViewModel.IsRouteDraftOpen ? ViewModel.RecordedPoints.ToArray() : ViewModel.SelectedRoutePoints.ToArray();
        _previewGeometry = RoutePreviewGeometry.Build(drafts.Select(p => p.Point).ToArray(), ViewModel.PreviewFallbackMap, ViewModel.NavigationMaps);
        var maps = drafts.SelectMany(p => new[] { p.Point.Map ?? ViewModel.PreviewFallbackMap, p.Point.Landing?.Map })
            .Select(owner => RoutePreviewGeometry.Resolve(owner, ViewModel.NavigationMaps)).OfType<NavigationMap>()
            .Distinct().ToList();
        if (maps.Count == 0 && RoutePreviewGeometry.Resolve(ViewModel.PreviewFallbackMap, ViewModel.NavigationMaps) is { } fallback)
            maps.Add(fallback);
        var selectedIndex = ViewModel.SelectedDraftPoint is { } selected ? Array.IndexOf(drafts, selected) : -1;
        var selectedMap = selectedIndex < 0 ? null : _previewGeometry.Vertices.FirstOrDefault(v => v.Index == selectedIndex)?.Map
            ?? drafts[selectedIndex].Point.Map ?? ViewModel.PreviewFallbackMap;
        var previous = (RoutePreviewMapSelector.SelectedItem as PreviewMapChoice)?.Map;
        var active = focus && selectedMap is not null ? RoutePreviewGeometry.Resolve(selectedMap, maps) : null;
        active ??= maps.FirstOrDefault(m => m == previous) ?? maps.FirstOrDefault();
        _previewUpdating = true;
        try
        {
            RoutePreviewMapSelector.ItemsSource = maps.Select(m => new PreviewMapChoice(m)).ToArray();
            RoutePreviewMapSelector.SelectedItem = RoutePreviewMapSelector.Items.Cast<PreviewMapChoice>().FirstOrDefault(c => c.Map == active);
        }
        finally { _previewUpdating = false; }
        RenderRoutePreview(active, fit, selectedIndex >= 0 ? selectedIndex : null, focus);
    }
    private void RenderRoutePreview(NavigationMap? map, bool fit, int? selection, bool focus)
    {
        RouteDraftPreview.SetRoute(_previewGeometry, map, fit);
        RouteDraftPreview.Select(selection, focus && !fit);
        var count = map is null ? 0 : _previewGeometry.Vertices.Count(v => (v.Map.Id, v.Map.Floor, v.Map.CoordinateVersion) ==
            (map.Id, map.Floor, map.CoordinateVersion));
        RoutePreviewInfo.Text = map is null ? "选择路线或记录点位后显示预览" :
            $"{count} 个点位 · {(RouteDraftPreview.HasBackground ? "路线底图" : "坐标网格（暂无底图）")} · 滚轮缩放、拖动平移、双击适配";
    }
    private void OnRoutePreviewMapChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_previewUpdating) return;
        RenderRoutePreview((RoutePreviewMapSelector.SelectedItem as PreviewMapChoice)?.Map, true,
            ViewModel.SelectedDraftPoint is { } selected ? ViewModel.RecordedPoints.IndexOf(selected) : null, false);
    }
    private void OnFitRoutePreview(object sender, RoutedEventArgs e) => RouteDraftPreview.Fit();
    private async void OnLocateCurrentRoutePoint(object sender, RoutedEventArgs e) => await ViewModel.LocateCurrentPointAsync();
}
