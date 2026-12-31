using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using AzurAssistant.Features.Routes;

namespace AzurAssistant.UI;

internal partial class OnlineRoutesWindow : Window
{
    private readonly MainViewModel _viewModel;
    private readonly HttpClient _client;
    private readonly OnlineRouteCatalog _catalog;
    private readonly CancellationTokenSource _lifetime = new();
    private sealed record Section(string Name, int Count);
    private static readonly string[] Categories = ["全部", "助手内置", "采集", "扫图", "测试"];
    private OnlineRoute[] _items = [];
    private bool _busy;
    private bool _closed;

    internal OnlineRoutesWindow(MainViewModel viewModel, HttpMessageHandler? transport = null)
    {
        InitializeComponent();
        _viewModel = viewModel;
        _client = new HttpClient(transport ?? new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        _catalog = new OnlineRouteCatalog(_client);
        UpdateCategories();
        Loaded += Refresh;
        Closed += (_, _) =>
        {
            _closed = true;
            _lifetime.Cancel();
            _client.Dispose();
            _lifetime.Dispose();
        };
    }

    private void OpenRepository(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(OnlineRouteCatalog.Repository) { UseShellExecute = true }); }
        catch (Win32Exception) { Status.Text = "无法打开浏览器。仓库地址为 " + OnlineRouteCatalog.Repository; }
    }

    private void SearchChanged(object sender, TextChangedEventArgs e) => Filter();
    private void FilterChanged(object sender, SelectionChangedEventArgs e) => Filter();

    private void UpdateCategories()
    {
        int selected = Math.Max(Category.SelectedIndex, 0);
        Category.ItemsSource = Categories.Select(name => new Section(name, _items.Count(r => r.Matches(name, "")))).ToArray();
        Category.SelectedIndex = selected;
    }

    private void Filter()
    {
        if (!IsInitialized || Category.SelectedItem is not Section category) return;
        var query = Search.Text.Trim();
        Hint.Visibility = Search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        var matches = _items.Where(r => r.Matches(category.Name, query)).ToArray();
        Results.ItemsSource = matches;
        Empty.Visibility = matches.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Empty.Text = _items.Length == 0 ? "仓库暂无路线。"
            : category.Count == 0 ? $"「{category.Name}」暂无路线，可通过「浏览与投稿」分享路线。"
            : "当前分类没有匹配的路线。";
        Status.Text = $"共 {matches.Length} 条路线";
        Results.SelectedIndex = matches.Length == 0 ? -1 : 0;
        if (matches.Length > 0) Results.ScrollIntoView(matches[0]);
        UpdateImport();
    }

    private static string LocalName(OnlineRoute entry) =>
        entry.Category == "助手内置" ? entry.Name["【内置】".Length..] + "（在线副本）" : entry.Name;

    private void SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateImport();

    private void UpdateImport()
    {
        if (Import is null) return;
        var route = Results.SelectedItem as OnlineRoute;
        bool exists = route != null && _viewModel.SavedRoutes.Any(r =>
            string.Equals(r.Name, LocalName(route), StringComparison.OrdinalIgnoreCase));
        Import.IsEnabled = !_busy && route != null && !exists;
        ImportLabel.Text = exists ? "已在路线库" : route?.Category == "助手内置" ? "导入为副本" : "导入路线";
        Import.ToolTip = route == null ? null : LocalName(route);
    }

    private async void Refresh(object sender, RoutedEventArgs e)
    {
        await ExecuteAsync("正在读取仓库…", async token =>
        {
            var items = await _catalog.LoadAsync(token);
            token.ThrowIfCancellationRequested();
            _items = items;
            UpdateCategories();
        });
    }

    private async void ImportRoute(object sender, RoutedEventArgs e)
    {
        if (Results.SelectedItem is not OnlineRoute item || !Import.IsEnabled) return;
        await ExecuteAsync("正在下载并校验路线…", async token =>
        {
            var route = await _catalog.DownloadAsync(item, _viewModel.LibraryForImport, token);
            token.ThrowIfCancellationRequested();
            var name = LocalName(item);
            _viewModel.ImportOnlineRoute(route with { Name = name });
            Status.Text = $"已导入「{name}」";
        });
    }

    private async Task ExecuteAsync(string status, Func<CancellationToken, Task> operation)
    {
        if (_busy || _closed) return;
        _busy = true;
        Status.Text = status;
        if (_items.Length == 0) Empty.Text = status;
        Search.IsEnabled = Category.IsEnabled = Results.IsEnabled = Reload.IsEnabled = false;
        UpdateImport();
        try { await operation(_lifetime.Token); }
        catch (Exception e) when (e is OperationCanceledException or HttpRequestException or IOException or
            UnauthorizedAccessException or InvalidDataException or JsonException or InvalidOperationException or ArgumentException)
        {
            if (_closed) return;
            Status.Text = e switch
            {
                OperationCanceledException => "访问仓库超时，请检查网络后刷新。",
                HttpRequestException => "暂时无法连接 GitHub，请检查网络后刷新。",
                JsonException => "路线或目录格式无效，请刷新后再试。",
                _ => e.Message
            };
            if (_items.Length == 0) Empty.Text = "未能读取路线，请稍后刷新。";
        }
        finally
        {
            _busy = false;
            if (!_closed)
            {
                Search.IsEnabled = Category.IsEnabled = Results.IsEnabled = Reload.IsEnabled = true;
                UpdateImport();
            }
        }
    }
}
