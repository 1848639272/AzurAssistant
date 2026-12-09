using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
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
        if (!visible) { _kiboArchiveTimer.Stop(); return; }
        RefreshKiboArchive();
        _kiboArchiveTimer.Start();
    }

    private async void RefreshKiboArchive()
    {
        if (_readingKiboArchive || !KiboArchivePanel.IsVisible || DataContext is not MainViewModel viewModel) return;
        _readingKiboArchive = true;
        try
        {
            var root = viewModel.MarkerLogDirectory;
            var cards = await Task.Run(() => SpecialKiboArchive.Read(root)).ConfigureAwait(false);
            await Dispatcher.InvokeAsync(() =>
            {
                if (!KiboArchivePanel.IsVisible) return;
                if (!_kiboArchive.SelectMany(card => card.Pictures).SequenceEqual(cards.SelectMany(card => card.Pictures)))
                {
                    _kiboArchive = cards;
                    KiboArchiveList.ItemsSource = cards;
                }
                KiboArchiveStatus.Text = cards.Count == 0 ? "暂无特殊奇波截图" : "";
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
