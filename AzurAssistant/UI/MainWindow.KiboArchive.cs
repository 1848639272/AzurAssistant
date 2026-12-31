using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AzurAssistant.Features.WorldMap;
using AzurAssistant.Runtime;

namespace AzurAssistant.UI;

public partial class MainWindow
{
    private DispatcherTimer? _kiboArchiveTimer;
    private IReadOnlyList<SpecialKiboArchive.Card> _kiboArchive = [];
    private bool _readingKiboArchive;
    private string? _kiboArchiveNotice;

    private void OnKiboArchiveLoaded(object sender, RoutedEventArgs e)
    {
        _kiboArchiveTimer ??= new DispatcherTimer(TimeSpan.FromSeconds(3), DispatcherPriority.Background,
            (_, _) => RefreshKiboArchive(), Dispatcher);
        SetKiboArchiveRefresh(KiboArchivePanel.IsVisible);
    }

    private void OnKiboArchiveUnloaded(object sender, RoutedEventArgs e) => _kiboArchiveTimer?.Stop();

    private void OnKiboArchiveVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
        => SetKiboArchiveRefresh((bool)e.NewValue);

    private void SetKiboArchiveRefresh(bool visible)
    {
        if (_kiboArchiveTimer is null) return;
        if (!visible) { _kiboArchiveTimer.Stop(); _archiveDay = null; return; }
        RefreshKiboArchive();
        _kiboArchiveTimer.Start();
    }

    private DateOnly? _archiveDay;
    private bool _showCaptureHistory;
    private void OnCaptureHistory(object sender, RoutedEventArgs e)
    {
        _showCaptureHistory = !_showCaptureHistory;
        ArchiveActions.Visibility = _showCaptureHistory ? Visibility.Collapsed : Visibility.Visible;
        ArchiveHeading.Text = _showCaptureHistory ? "捕捉历史" : "今日扫描记录";
        CaptureHistoryToggle.Content = _showCaptureHistory ? "返回今日" : "捕捉历史";
        _archiveDay = null;
        RefreshKiboArchive();
    }

    private async void RefreshKiboArchive()
    {
        if (!KiboArchivePanel.IsVisible || DataContext is not MainViewModel viewModel) return;
        var day = WorldMapStateStore.CaptureDay(DateTimeOffset.Now);
        var history = _showCaptureHistory;
        if (history && _archiveDay == day && !_readingKiboArchive) return;
        if (_readingKiboArchive) return;
        if (_archiveDay != day)
        {
            _archiveDay = day;
            _kiboArchiveNotice = null;
            _kiboArchive = [];
            KiboArchiveList.ItemsSource = _kiboArchive;
            KiboArchiveStatus.Text = history ? "正在读取捕捉历史…" : "正在读取今日记录…";
        }
        _readingKiboArchive = true;
        try
        {
            var root = viewModel.MarkerLogDirectory;
            var (cards,store) = await Task.Run(() =>
            {
                var state = new WorldMapStateStore();
                return (history ? SpecialKiboArchive.History(root,state) : SpecialKiboArchive.Today(root,day),state);
            }).ConfigureAwait(false);
            await Dispatcher.InvokeAsync(() =>
            {
                if (!KiboArchivePanel.IsVisible || history != _showCaptureHistory || day != WorldMapStateStore.CaptureDay(DateTimeOffset.Now)) return;
                if (history)
                {
                    KiboArchiveList.ItemsSource = cards;
                    KiboArchiveStatus.Text = $"今日捕获 {store.KiboCaptureCountOn(day)} 次 · 累计 {store.KiboCaptureCount} 次 · 可查明细 {cards.Count} 条（北京时间 04:00 换日）";
                    return;
                }
                ApplyTrackState(cards, store, day);
                if (!_kiboArchive.Select(card => (card.Stem, card.MapId, card.PoiId, card.Name))
                        .SequenceEqual(cards.Select(card => (card.Stem, card.MapId, card.PoiId, card.Name)))
                    || !_kiboArchive.SelectMany(card => card.Pictures).SequenceEqual(cards.SelectMany(card => card.Pictures)))
                {
                    _kiboArchive = cards;
                    KiboArchiveList.ItemsSource = cards;
                }
                else
                {
                    var freshByKey = cards.GroupBy(card => card.Day + "|" + card.Stem, StringComparer.Ordinal)
                        .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
                    foreach (var existing in _kiboArchive)
                    {
                        if (!freshByKey.TryGetValue(existing.Day + "|" + existing.Stem, out var fresh)) continue;
                        existing.SetTracked(fresh.IsTracked);
                        existing.SetArrived(fresh.IsArrived);
                        existing.SetResult(fresh.Result);
                    }
                }
                var summary = $"特殊奇波今日捕获 {store.KiboCaptureCountOn(day)} 次 · 今日记录 {cards.Count} 条 · 追踪中 {cards.Count(c => c.IsTracked && !c.IsArrived)} 条";
                KiboArchiveStatus.Text = _kiboArchiveNotice is null ? summary : summary + "\n" + _kiboArchiveNotice;
            });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (!Dispatcher.HasShutdownStarted)
                await Dispatcher.InvokeAsync(() => KiboArchiveStatus.Text = "暂时无法读取截图记录。");
        }
        catch (OperationCanceledException) when (Dispatcher.HasShutdownStarted) { }
        finally
        {
            if (!Dispatcher.HasShutdownStarted) await Dispatcher.InvokeAsync(() => _readingKiboArchive = false);
        }
    }

    /// <summary>按 map-state.json 的追踪队列刷新每张卡片的「加入地图追踪 / 已在追踪队列」状态。</summary>
    private static void ApplyTrackState(IReadOnlyList<SpecialKiboArchive.Card> cards, WorldMapStateStore store, DateOnly day)
    {
        foreach (var card in cards)
        {
            if (!card.Trackable) continue;
            var region = ResolveRegion(card.MapId);
            if (region is null) { card.SetTracked(false); card.SetArrived(false); continue; }
            card.SetResult(store.KiboCaptureFor(region.Key, card.PoiId!, day));
            card.SetTracked(FindTrackedId(store, region.Key, card.PoiId!) is not null);
            card.SetArrived(store.IsTrackArrived(region.Key, card.PoiId!));
        }
    }

    /// <summary>扫描记录卡片上的「加入地图追踪」：加入/移出追踪队列，加入时同时打开该点位所在图层。</summary>
    private void OnKiboArchiveToggleTrack(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: SpecialKiboArchive.Card card }) return;
        if (!card.Trackable) { SetKiboArchiveNotice("这条记录没有匹配到固定刷新点，无法加入追踪。"); return; }
        var region = ResolveRegion(card.MapId);
        if (region is null) { SetKiboArchiveNotice("这条记录缺少地图信息，无法加入追踪。"); return; }
        var store = new WorldMapStateStore();
        var existing = FindTrackedId(store, region.Key, card.PoiId!);
        if (card.IsArrived)
        {
            var rePoints = WorldMapPoiLoader.Load(region);
            var rePoi = FindPoi(rePoints, card.PoiId!) ?? store.Markers(region.Key).Where(m => m.Id == card.PoiId).Select(WorldMapMarkerPoi.ToPoi).FirstOrDefault();
            if (rePoi is null) { SetKiboArchiveNotice($"地图点位数据里找不到「{card.Name}」对应的刷新点，可能地图数据已更新。"); return; }
            var reResult = store.AddIndividualTracked(region.Key, existing ?? rePoi.Id);
            if (reResult == "full") { SetKiboArchiveNotice($"追踪队列已满（上限 {WorldMapTracks.Limit} 个），请先在地图页移出一些点位。"); return; }
            store.ClearTrackArrived(region.Key, existing ?? rePoi.Id);
            store.EnableLayer(region.Key, rePoi.CategoryLabel, rePoints);
            card.SetArrived(false);
            card.SetTracked(true);
            SetKiboArchiveNotice($"已重新追踪「{card.Name}」（已在「{region.Name}」打开「{rePoi.CategoryLabel}」图层）。");
            return;
        }
        if (existing is not null)
        {
            store.RemoveTracked(region.Key, existing);
            card.SetTracked(false);
            SetKiboArchiveNotice($"已把「{card.Name}」移出地图追踪队列。");
            return;
        }
        var points = WorldMapPoiLoader.Load(region);
        var poi = FindPoi(points, card.PoiId!) ?? store.Markers(region.Key).Where(m => m.Id == card.PoiId).Select(WorldMapMarkerPoi.ToPoi).FirstOrDefault();
        if (poi is null) { SetKiboArchiveNotice($"地图点位数据里找不到「{card.Name}」对应的刷新点，可能地图数据已更新。"); return; }
        var result = store.ToggleTracked(region.Key, poi.Id);
        if (result == "added")
        {
            store.EnableLayer(region.Key, poi.CategoryLabel, points);
            card.SetTracked(true);
            SetKiboArchiveNotice($"已把「{card.Name}」加入地图追踪队列（已在「{region.Name}」打开「{poi.CategoryLabel}」图层）。");
        }
        else if (result == "full")
        {
            SetKiboArchiveNotice($"追踪队列已满（上限 {WorldMapTracks.Limit} 个），请先在地图页移出一些点位。");
        }
        else
        {
            card.SetTracked(store.IsTracked(region.Key, poi.Id));
            SetKiboArchiveNotice(store.Error is { } error ? "写入地图追踪失败：" + error : $"已更新「{card.Name}」的追踪状态。");
        }
    }

    private void SetKiboArchiveNotice(string message)
    {
        _kiboArchiveNotice = message;
        KiboArchiveStatus.Text = message;
    }

    private string? MarkerLogDirectory => (DataContext as MainViewModel)?.MarkerLogDirectory;

    /// <summary>「一键全部追踪」：把当前列表里所有能匹配到刷新点的扫描记录加入地图追踪队列（已在队列的跳过）。</summary>
    private void OnKiboArchiveTrackAll(object sender, RoutedEventArgs e)
    {
        if (_kiboArchive.Count == 0) { SetKiboArchiveNotice("暂无扫描记录可追踪。"); return; }
        var store = new WorldMapStateStore();
        var added = 0; var already = 0; var full = 0; var skipped = 0; var retracked = 0;
        foreach (var card in _kiboArchive)
        {
            if (!card.Trackable || card.Settlement is not null) { skipped++; continue; }
            var region = ResolveRegion(card.MapId);
            if (region is null || store.KiboCaptureFor(region.Key, card.PoiId!, DateOnly.FromDateTime(DateTime.Today)) is not null)
            { skipped++; continue; }
            var existing = FindTrackedId(store, region.Key, card.PoiId!);
            if (card.IsArrived)
            {
                var rePoints = WorldMapPoiLoader.Load(region);
                var rePoi = FindPoi(rePoints, card.PoiId!) ?? store.Markers(region.Key).Where(m => m.Id == card.PoiId).Select(WorldMapMarkerPoi.ToPoi).FirstOrDefault();
                if (rePoi is null) { skipped++; continue; }
                var reResult = store.AddIndividualTracked(region.Key, existing ?? rePoi.Id);
                if (reResult == "full") { full++; continue; }
                store.ClearTrackArrived(region.Key, existing ?? rePoi.Id);
                store.EnableLayer(region.Key, rePoi.CategoryLabel, rePoints);
                card.SetArrived(false);
                card.SetTracked(true);
                retracked++;
                continue;
            }
            if (existing is not null) { already++; card.SetTracked(true); continue; }
            var points = WorldMapPoiLoader.Load(region);
            var poi = FindPoi(points, card.PoiId!) ?? store.Markers(region.Key).Where(m => m.Id == card.PoiId).Select(WorldMapMarkerPoi.ToPoi).FirstOrDefault();
            if (poi is null) { skipped++; continue; }
            var result = store.ToggleTracked(region.Key, poi.Id);
            if (result == "added")
            {
                store.EnableLayer(region.Key, poi.CategoryLabel, points);
                card.SetTracked(true);
                added++;
            }
            else if (result == "full") full++;
            else skipped++;
        }
        var text = $"一键全部追踪：新增 {added} 个、已在队列 {already} 个";
        if (retracked > 0) text += $"、已完成重新追踪 {retracked} 个";
        if (full > 0) text += $"、队列已满未加入 {full} 个（上限 {WorldMapTracks.Limit}）";
        if (skipped > 0) text += $"、无法追踪 {skipped} 个";
        SetKiboArchiveNotice(text + "。");
    }

    /// <summary>卡片上的「完成追踪」：移出追踪队列、删掉对应地图标记与截图/索引记录。</summary>
    private void OnKiboArchiveCompleteOne(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: SpecialKiboArchive.Card card }) return;
        if (MarkerLogDirectory is not { } log) { SetKiboArchiveNotice("缺少用户目录，无法删除扫描记录。"); return; }
        var ok = SpecialKiboArchive.Complete(log, card, new WorldMapStateStore(), out var detail);
        SetKiboArchiveNotice(ok ? $"已完成「{card.Name}」追踪：{detail}。" : $"未能完成「{card.Name}」：{detail}。");
        RefreshKiboArchive();
    }

    /// <summary>「一键完成追踪」：完成当前列表里的全部扫描记录，并删除各自相关的追踪、地图标记与截图记录。</summary>
    private void OnKiboArchiveCompleteAll(object sender, RoutedEventArgs e)
    {
        if (_kiboArchive.Count == 0) { SetKiboArchiveNotice("暂无扫描记录可完成。"); return; }
        if (MarkerLogDirectory is not { } log) { SetKiboArchiveNotice("缺少用户目录，无法删除扫描记录。"); return; }
        var store = new WorldMapStateStore();
        var done = 0; var failed = 0; var preserved = 0; string? reason = null;
        foreach (var card in _kiboArchive.ToList())
        {
            if (card.Settlement is not null) { preserved++; continue; }
            if (SpecialKiboArchive.Complete(log, card, store, out var detail)) done++;
            else { failed++; reason ??= detail; }
        }
        var text = $"一键完成追踪：完成 {done} 条扫描记录";
        if (preserved > 0) text += $"，保留 {preserved} 条捕获结算";
        if (failed > 0) text += $"；{failed} 条未删除（{(string.IsNullOrEmpty(reason) ? "无对应记录" : reason)}）";
        SetKiboArchiveNotice(text + "。");
        RefreshKiboArchive();
    }

    private static WorldMapRegion? ResolveRegion(string? mapId) =>
        string.IsNullOrWhiteSpace(mapId) ? null : WorldMapRegion.ByMapId(mapId) ?? WorldMapRegion.ByKey(mapId);

    private static string? PoiKey(string id) =>
        string.IsNullOrWhiteSpace(id) ? null : id[(id.LastIndexOf(':') + 1)..];

    private static bool SamePoi(string left, string right) =>
        string.Equals(left, right, StringComparison.Ordinal)
        || (PoiKey(left) is { } key && key == PoiKey(right));

    private static string? FindTrackedId(WorldMapStateStore store, string regionKey, string poiId) =>
        store.Tracked(regionKey).FirstOrDefault(id => SamePoi(id, poiId));

    private static WorldMapPoi? FindPoi(IReadOnlyList<WorldMapPoi> points, string poiId) =>
        points.FirstOrDefault(poi => SamePoi(poi.Id, poiId));

    private void OnOpenKiboPicture(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { CommandParameter: string path }) return;
        try
        {
            if (!File.Exists(path)) { KiboArchiveStatus.Text = "这张截图已清理。"; return; }
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception)
        {
            KiboArchiveStatus.Text = "无法用系统图片查看器打开这张截图。";
        }
    }
}

public sealed class KiboThumbnailConverter : IValueConverter
{
    public object? Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not string path) return null;
        try
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var thumbnail = new BitmapImage();
            thumbnail.BeginInit();
            thumbnail.CacheOption = BitmapCacheOption.OnLoad;
            thumbnail.DecodePixelWidth = 180;
            thumbnail.StreamSource = stream;
            thumbnail.EndInit();
            thumbnail.Freeze();
            return thumbnail;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException
            or FileFormatException) { return null; }
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}
