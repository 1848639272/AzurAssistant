using System.IO;
using System.Net.Http;
using System.Windows;
using AzurAssistant.Platform;
using AzurAssistant.Runtime;

namespace AzurAssistant.UI;

public partial class MainWindow
{
    private AssistantUpdate? _updates;
    private GitHubReleaseClient? _releaseClient;
    private UpdatePackageStore? _packages;
    private AssistantRelease? _installed;
    private PendingUpdatePackage? _pending;
    private CancellationTokenSource? _updateCancellation;
    private Task? _updateOperation;
    private bool _updateLaunched;
    private Func<string, string, MessageBoxButton, MessageBoxImage, MessageBoxResult> _updateDialog = null!;
    private Func<string, bool> _startInstaller = null!;

    internal void AttachUpdates(AssistantUpdate updates, GitHubReleaseClient client, UpdatePackageStore packages,
        AssistantRelease installed, HttpClient http, string status,
        Func<string, string, MessageBoxButton, MessageBoxImage, MessageBoxResult>? dialog = null,
        Func<string, bool>? startInstaller = null)
    {
        _updates = updates;
        _releaseClient = client;
        _packages = packages;
        _installed = installed;
        _updateDialog = dialog ?? ((message, title, buttons, icon) => MessageBox.Show(this, message,
            $"蔚蓝助手 · {title}", buttons, icon, buttons == MessageBoxButton.YesNo ? MessageBoxResult.No : MessageBoxResult.OK));
        _startInstaller = startInstaller ?? (path => AssistantInstaller.TryStart(path, AppContext.BaseDirectory,
            message => ViewModel.SetUpdateStatus(true, message)));
        ViewModel.SetUpdateStatus(false, status);
        Closed += (_, _) => http.Dispose();
    }

    internal string InstallNoticePath { get; set; } = Path.Combine(AppContext.BaseDirectory, "first-launch-notice.pending");

    private void OnVersionNotes(object sender, RoutedEventArgs e) => ShowVersionNotes();
    private void ShowVersionNotes() => new VersionNotesWindow(this, ViewModel.EffectiveDarkMode).ShowDialog();

    private void ShowFirstInstallNotice()
    {
        if (!File.Exists(InstallNoticePath)) return;
        ShowVersionNotes();
        try { File.Delete(InstallNoticePath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ViewModel.SetUpdateStatus(false, $"首次启动状态未保存：{ex.Message}");
        }
    }

    private async void OnCheckUpdates(object sender, RoutedEventArgs e) => await CheckUpdatesAsync(automatic: false);
    private void OnCancelUpdate(object sender, RoutedEventArgs e) => _updateCancellation?.Cancel();
    private async void OnInstallDownloadedUpdate(object sender, RoutedEventArgs e) =>
        await RunUpdateOperationAsync("正在校验待安装的更新包…", InstallPendingAsync);

    private void SetPending(PendingUpdatePackage? package)
    {
        _pending = package;
        ViewModel.SetPendingVersion(package?.Release.ProductVersion);
    }

    internal Task RestoreDownloadedUpdateAsync() => RunUpdateOperationAsync(ViewModel.UpdateStatus, async token =>
    {
        await _packages!.CleanupInstalledAsync(_installed!, token);
        SetPending(await _packages.ReadPendingAsync(token));
        if (_pending is not null) ViewModel.SetUpdateStatus(true, $"v{_pending.Release.ProductVersion} 已下载，可随时安装。");
    }, reportDialog: false);

    private Task RunUpdateOperationAsync(string status, Func<CancellationToken, Task> action, bool reportDialog = true)
    {
        if (_packages is null || !ViewModel.CanCheckUpdates || _closing) return Task.CompletedTask;
        return _updateOperation = RunAsync();

        async Task RunAsync()
        {
            using var cancellation = new CancellationTokenSource();
            _updateCancellation = cancellation;
            ViewModel.SetUpdateStatus(true, status);
            try { await action(cancellation.Token); }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            { ViewModel.SetUpdateStatus(true, "操作已取消。"); }
            catch (Exception ex)
            {
                var message = ex is HttpRequestException or OperationCanceledException
                    ? "连接 GitHub 失败，请检查网络后重试。" : $"更新失败：{ex.Message}";
                ViewModel.SetUpdateStatus(true, message);
                if (!_closing && reportDialog) ShowUpdateMessage(message, warning: true);
            }
            finally
            {
                _updateCancellation = null;
                ViewModel.SetDownloadProgress(null);
                ViewModel.SetUpdateStatus(false, ViewModel.UpdateStatus);
            }
        }
    }

    internal Task CheckUpdatesAsync(bool automatic)
    {
        if (_updates is null)
        {
            if (!automatic && !_closing) MessageBox.Show(this, ViewModel.UpdateStatus, "蔚蓝助手 · 程序更新");
            return Task.CompletedTask;
        }
        if (automatic && !ViewModel.EffectiveAutoUpdate) return Task.CompletedTask;
        return RunUpdateOperationAsync("正在检查 GitHub 更新…", async token =>
        {
            var result = await _updates.CheckAsync(automatic, ViewModel.EffectiveAutoUpdate, token);
            token.ThrowIfCancellationRequested();
            if (automatic && !ViewModel.EffectiveAutoUpdate) return;
            ViewModel.SetUpdateStatus(true, result.Message);
            if (result.Update is not { } update)
            {
                if ((!automatic && result.Status != UpdateCheckStatus.Skipped) || result.Status == UpdateCheckStatus.Failed)
                    ShowUpdateMessage(result.Message, warning: result.Status == UpdateCheckStatus.Failed);
                return;
            }

            SetPending(await _packages!.ReadPendingAsync(token));
            token.ThrowIfCancellationRequested();
            if (automatic && !ViewModel.EffectiveAutoUpdate) return;
            var pending = _pending;
            var comparison = pending?.Release.CompareTo(update.Release);
            if (comparison > 0 || (comparison == 0 && string.Equals(pending!.Release.InstallerSha256,
                update.Release.InstallerSha256, StringComparison.OrdinalIgnoreCase)))
            {
                ViewModel.SetUpdateStatus(true, $"v{pending!.Release.ProductVersion} 已下载，可随时安装。");
                if (!automatic) ShowUpdateMessage(ViewModel.UpdateStatus);
                return;
            }

            var version = update.Release.ProductVersion;
            var priorVersion = pending?.Release.ProductVersion;
            if (pending is not null && version == priorVersion && update.Release.BuildNumber != pending.Release.BuildNumber)
            {
                version += $"（构建 {update.Release.BuildNumber}）";
                priorVersion += $"（构建 {pending.Release.BuildNumber}）";
            }
            string prompt = pending is null ? $"最新版本：v{version}\n\n是否下载安装包？"
                : $"v{version} 有新安装包。是否下载，并在校验成功后删除未安装的 v{priorVersion} 安装包？\n\n选择“否”会保留原安装包。";
            if (comparison == 0)
                prompt = $"v{version} 的同一构建重新发布了安装包。是否下载，并在校验成功后删除未安装的旧包？\n\n选择“否”会保留原安装包。";
            if (!ConfirmUpdate(prompt, "发现更新")) return;
            var downloading = true;
            var progress = new Progress<UpdateDownloadProgress>(value =>
            {
                if (downloading && !token.IsCancellationRequested && !_closing)
                    ViewModel.SetDownloadProgress(value);
            });
            try
            {
                ViewModel.SetDownloadProgress(new(0, update.Release.InstallerSize, 0));
                SetPending(await _packages.DownloadAsync(_releaseClient!, update, progress, token, replace: pending));
            }
            finally { downloading = false; ViewModel.SetDownloadProgress(null); }
            token.ThrowIfCancellationRequested();
            ViewModel.SetUpdateStatus(true, $"v{update.Release.ProductVersion} 已下载，可随时安装。");
            if (ConfirmUpdate($"v{update.Release.ProductVersion} 安装包已下载并校验通过。是否立即安装？\n\n安装会停止当前任务。选择“否”可稍后在设置中点击“安装更新”。", "下载完成"))
                await InstallPendingAsync(token);
        });
    }

    private async Task InstallPendingAsync(CancellationToken token)
    {
        var expected = _pending;
        PendingUpdatePackage? verified;
        try { verified = await _packages!.ReadPendingAsync(token); }
        catch (InvalidDataException) { SetPending(null); throw; }
        SetPending(verified);
        if (verified is null || expected?.Release != verified.Release || !_updates!.IsNewer(verified.Release))
        {
            ViewModel.SetUpdateStatus(true, "待安装包已变化，请重新检查更新。");
            return;
        }
        token.ThrowIfCancellationRequested();
        ViewModel.SetUpdateStatus(true, "校验通过，正在停止任务并启动安装程序…");
        _updateLaunched = await ViewModel.InstallUpdateAsync(() => !token.IsCancellationRequested && _startInstaller(verified.InstallerPath));
        if (_updateLaunched) _ = Dispatcher.InvokeAsync(Close);
        else if (!_closing)
        {
            ViewModel.SetUpdateStatus(true, "安装程序未启动。已保留安装包，可以稍后重试。");
            ShowUpdateMessage(ViewModel.UpdateStatus, warning: true);
        }
    }

    private bool ConfirmUpdate(string message, string title) =>
        _updateDialog(message, title, MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;

    private void ShowUpdateMessage(string message, bool warning = false) =>
        _updateDialog(message, "程序更新", MessageBoxButton.OK,
            warning ? MessageBoxImage.Warning : MessageBoxImage.Information);
}
