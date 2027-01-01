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
        // 独立地图页接入前仅展示记录，避免写入无法管理的追踪队列。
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
                        existing.SetResult(fresh.Result);
                    }
                }
                KiboArchiveStatus.Text = $"特殊奇波今日捕获 {store.KiboCaptureCountOn(day)} 次 · 今日记录 {cards.Count} 条";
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
