using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using AzurAssistant.Platform;
using AzurAssistant.Runtime;

namespace AzurAssistant.UI;

public partial class MainWindow
{
    private AssistantUpdate? _updates;
    private GitHubReleaseClient? _releaseClient;
    private MirrorChyanReleaseClient? _mirror;
    private bool _loadingMirrorKey;
    private UpdatePackageStore? _packages;
    private AssistantRelease? _installed;
    private PendingUpdatePackage? _pending;
    private CancellationTokenSource? _updateCancellation;
    private Task? _updateOperation;
    private bool _updateLaunched;
    private bool _downloadsEnabled = true;
    private Action<string> _notifyBackgroundUpdate = null!;
    private Func<string, string, MessageBoxButton, MessageBoxImage, MessageBoxResult> _updateDialog = null!;
    private Func<string, bool> _startInstaller = null!;

    internal void AttachUpdates(AssistantUpdate updates, GitHubReleaseClient client, UpdatePackageStore packages,
        AssistantRelease installed, HttpClient http, string status,
        Func<string, string, MessageBoxButton, MessageBoxImage, MessageBoxResult>? dialog = null,
        Func<string, bool>? startInstaller = null, MirrorChyanReleaseClient? mirror = null,
        bool downloadsEnabled = true, Action<string>? notifyBackgroundUpdate = null)
    {
        _downloadsEnabled = downloadsEnabled;
        _notifyBackgroundUpdate = notifyBackgroundUpdate ?? ShowTrayUpdate;
        _updates = updates;
        _releaseClient = client;
        _packages = packages;
        _mirror = mirror;
        _installed = installed;
        _updateDialog = dialog ?? ((message, title, buttons, icon) => AssistantDialog.Show(this, message,
            $"蔚蓝助手 · {title}", buttons, icon, buttons == MessageBoxButton.YesNo ? MessageBoxResult.No : MessageBoxResult.OK));
        _startInstaller = startInstaller ?? (path => AssistantInstaller.TryStart(path, AppContext.BaseDirectory,
            message => ViewModel.SetUpdateStatus(true, message)));
        ViewModel.SetUpdateStatus(false, !_downloadsEnabled ? "源码版检查公开版本，通过本地开发目录更新。" :
            ViewModel.UseMirrorChyan ? $"Mirror酱 · 当前构建 {installed.BuildNumber}" : status);
        _loadingMirrorKey = true;
        try
        {
            if (_downloadsEnabled && !string.IsNullOrEmpty(ViewModel.ProtectedMirrorKey))
                MirrorKeyBox.Password = Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(ViewModel.ProtectedMirrorKey),
                    null, DataProtectionScope.CurrentUser));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        { ViewModel.SetUpdateStatus(false, "无法读取当前 Windows 用户的 Mirror酱 CDK，请重新填写。"); }
        finally { _loadingMirrorKey = false; }
        Closed += (_, _) => http.Dispose();
    }

    private void OnGetMirrorCdk(object sender, RoutedEventArgs e)
    {
        const string address = "https://mirrorchyan.com/zh/get-start";
        try { Process.Start(new ProcessStartInfo(address) { UseShellExecute = true }); }
        catch (Win32Exception) { AssistantDialog.Show(this, "无法打开默认浏览器。获取 CDK 的地址为 " + address, "蔚蓝助手"); }
    }

    private void OnMirrorKeyChanged(object sender, RoutedEventArgs e)
    {
        if (_loadingMirrorKey || _updates is null || !_downloadsEnabled) return;
        try
        {
            var key = MirrorKeyBox.Password.Trim();
            var encrypted = key.Length == 0 ? "" : Convert.ToBase64String(ProtectedData.Protect(
                Encoding.UTF8.GetBytes(key), null, DataProtectionScope.CurrentUser));
            if (!ViewModel.SaveMirrorKey(encrypted)) ViewModel.SetUpdateStatus(false, "Mirror酱 CDK 保存失败。");
        }
        catch (CryptographicException) { ViewModel.SetUpdateStatus(false, "Mirror酱 CDK 加密失败。"); }
    }

    internal string InstallNoticePath { get; set; } = Path.Combine(AppContext.BaseDirectory, "first-launch-notice.pending");

    private void OnUsageNotice(object sender, RoutedEventArgs e)
    {
        if (!ShowFirstInstallNotice()) ShowNotice(NoticePage.Usage);
    }
    private void OnVersionNotes(object sender, RoutedEventArgs e) => ShowNotice(NoticePage.Release);
    private void ShowNotice(NoticePage page) => new VersionNotesWindow(this, ViewModel.EffectiveDarkMode, page).ShowDialog();

    internal static string? SystemVersionWarning(Version current) =>
        current >= new Version(10, 0, 19041) ? null :
        $"当前 Windows 版本为 {current}，蔚蓝助手最低需要 Windows 10 2004（10.0.19041）。当前系统可能无法正常运行助手。";

    private bool ShowFirstInstallNotice()
    {
        if (!File.Exists(InstallNoticePath)) return false;
        if (SystemVersionWarning(Environment.OSVersion.Version) is { } warning)
            AssistantDialog.Show(this, warning, "系统兼容性提示", MessageBoxButton.OK, MessageBoxImage.Warning);
        ShowNotice(NoticePage.Usage);
        try { File.Delete(InstallNoticePath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ViewModel.SetUpdateStatus(false, $"首次启动状态未保存：{ex.Message}");
        }
        return true;
    }

    private bool _repairingLogin;

    private void OnCancelLoginRepair(object sender, RoutedEventArgs e)
    {
        if (_repairingLogin) _updateCancellation?.Cancel();
        ViewModel.CancelLoginRepair();
    }

    private async void OnRepairLogin(object sender, RoutedEventArgs e)
    {
        if (ViewModel.LoginRepairTarget is not { } target || _installed is null || _closing) return;
        if (ViewModel.CanStopTask) { ShowUpdateMessage("请先停止当前任务，再修复开机自启动。", true); return; }
        if (!ViewModel.CanCheckUpdates || _repairingLogin) return;
        _repairingLogin = true;
        try { await RunUpdateOperationAsync("正在获取并校验自启动修复安装包…", Repair); }
        finally { _repairingLogin = false; }

        async Task Repair(CancellationToken token)
        {
            var progress = new Progress<UpdateDownloadProgress>(value =>
            {
                if (!token.IsCancellationRequested && !_closing && _updateCancellation?.Token == token)
                    ViewModel.SetDownloadProgress(value);
            });
            using var repair = await LoginRepair.PrepareAsync(_installed, target, progress, token);
            token.ThrowIfCancellationRequested();
            if (_closing || ViewModel.CanStopTask || ViewModel.LoginRepairTarget != target) return;
            _updateLaunched = await ViewModel.InstallUpdateAsync(() => !token.IsCancellationRequested &&
                repair.Launch(message => ViewModel.SetUpdateStatus(true, message)));
            if (_updateLaunched) _ = Dispatcher.InvokeAsync(Close);
            else if (!_closing && !token.IsCancellationRequested) ShowUpdateMessage("未启动修复安装，开机自启动未启用。", true);
        }
    }

    private async void OnCheckUpdates(object sender, RoutedEventArgs e)
    {
        if (_updateOperation is { IsCompleted: false } current) await current;
        if (!_closing) await CheckUpdatesAsync(automatic: false);
    }

    private void DismissStartupUpdate(object sender, RoutedEventArgs e) => StartupUpdateNotice.Visibility = Visibility.Collapsed;

    private void OpenUpdateSettings(object sender, RoutedEventArgs e) => OpenUpdateSettings();

    private void OpenUpdateSettings()
    {
        if (_closing) return;
        StartupUpdateNotice.Visibility = Visibility.Collapsed;
        ViewModel.Navigate("settings");
    }

    private void AnnounceStartupUpdate(string message)
    {
        StartupUpdateText.Text = message;
        StartupUpdateNotice.Visibility = Visibility.Visible;
        if (!IsActive || WindowState == WindowState.Minimized || ViewModel.CanStopTask)
            _notifyBackgroundUpdate(message);
    }
    private void OnCancelUpdate(object sender, RoutedEventArgs e) => _updateCancellation?.Cancel();
    private async void OnInstallDownloadedUpdate(object sender, RoutedEventArgs e) =>
        await RunUpdateOperationAsync("正在校验待安装的更新包…", InstallPendingAsync);

    private void SetPending(PendingUpdatePackage? package)
    {
        _pending = package;
        ViewModel.SetPendingVersion(package?.Release.ProductVersion);
    }

    internal Task RestoreDownloadedUpdateAsync() => !_downloadsEnabled ? Task.CompletedTask : RunUpdateOperationAsync(ViewModel.UpdateStatus, async token =>
    {
        await _packages!.CleanupInstalledAsync(_installed!, token);
        SetPending(await _packages.ReadPendingAsync(token));
        if (_pending is not null) ViewModel.SetUpdateStatus(false, $"v{_pending.Release.ProductVersion} 已下载，可随时安装。");
    }, reportDialog: false, background: true);

    private Task RunUpdateOperationAsync(string status, Func<CancellationToken, Task> action, bool reportDialog = true, bool background = false)
    {
        if (_packages is null || _updateCancellation is not null || !ViewModel.CanCheckUpdates || _closing) return Task.CompletedTask;
        return _updateOperation = RunAsync();

        async Task RunAsync()
        {
            using var cancellation = new CancellationTokenSource();
            _updateCancellation = cancellation;
            ViewModel.SetUpdateStatus(!background, status);
            try { await action(cancellation.Token); }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            { ViewModel.SetUpdateStatus(!background, "操作已取消。"); }
            catch (Exception ex)
            {
                var message = ex is HttpRequestException or OperationCanceledException
                    ? "连接更新源失败，请检查网络后重试。" : $"更新失败：{ex.Message}";
                ViewModel.SetUpdateStatus(!background, message);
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
            if (!automatic && !_closing) AssistantDialog.Show(this, ViewModel.UpdateStatus, "蔚蓝助手 · 程序更新");
            return Task.CompletedTask;
        }
        if (automatic && !ViewModel.EffectiveAutoUpdate) return Task.CompletedTask;
        var mirror = ViewModel.UseMirrorChyan ? _mirror : null;
        return RunUpdateOperationAsync($"正在检查 {(mirror is null ? "GitHub" : "Mirror酱")} 更新…", async token =>
        {
            var result = await _updates.CheckAsync(automatic, ViewModel.EffectiveAutoUpdate, token, mirror is null ? null : mirror.CheckAsync);
            token.ThrowIfCancellationRequested();
            if (automatic && !ViewModel.EffectiveAutoUpdate) return;
            var message = result.Update is { } available
                ? $"发现新版本 v{available.Release.ProductVersion}。" + (_downloadsEnabled ? "" : "源码版通过本地开发目录更新。")
                : result.Message;
            ViewModel.SetUpdateStatus(!automatic, message);
            if (automatic)
            {
                if (!_closing && result.Status == UpdateCheckStatus.Available)
                    AnnounceStartupUpdate(message);
                return;
            }
            if (!_downloadsEnabled)
            {
                ShowUpdateMessage(message, warning: result.Status == UpdateCheckStatus.Failed);
                return;
            }
            StartupUpdateNotice.Visibility = Visibility.Collapsed;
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
            if (comparison > 0 || (comparison == 0 && (mirror is not null || string.Equals(pending!.Release.InstallerSha256,
                update.Release.InstallerSha256, StringComparison.OrdinalIgnoreCase))))
            {
                ViewModel.SetUpdateStatus(true, $"v{pending!.Release.ProductVersion} 已下载，可随时安装。");
                if (!automatic) ShowUpdateMessage(ViewModel.UpdateStatus);
                return;
            }

            var version = update.Release.ProductVersion;
            if (mirror is not null && string.IsNullOrWhiteSpace(MirrorKeyBox.Password))
            {
                var hint = $"最新版本：v{version}。请填写自己的 Mirror酱 CDK 后重新检查更新，或选择 GitHub 下载。";
                ViewModel.SetUpdateStatus(true, hint);
                ShowUpdateMessage(hint);
                return;
            }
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
            if (update.Delta?.From.Contains(_installed!.ReleaseId) == true)
                prompt += _packages.RuntimeReady()
                    ? $"\n\n优先下载增量包（{update.Delta.Size / 1048576d:F1} MiB），校验或重建失败时自动下载完整包（{update.Release.InstallerSize / 1048576d:F1} MiB）。"
                    : $"\n\nVisual C++ x64 运行库缺失、版本过低或无法核实，将下载完整包（{update.Release.InstallerSize / 1048576d:F1} MiB）。";
            if (!ConfirmUpdate(prompt, "发现更新")) return;
            var downloading = true;
            var status = new Progress<string>(text =>
            {
                if (downloading && !token.IsCancellationRequested && !_closing) ViewModel.SetUpdateStatus(true, text);
            });
            var progress = new Progress<UpdateDownloadProgress>(value =>
            {
                if (downloading && !token.IsCancellationRequested && !_closing)
                    ViewModel.SetDownloadProgress(value);
            });
            try
            {
                if (mirror is null) ViewModel.SetDownloadProgress(new(0, update.Release.InstallerSize, 0));
                else ViewModel.SetUpdateStatus(true, "正在向 Mirror酱 获取下载地址…");
                SetPending(mirror is null
                    ? await _packages.DownloadPreferredAsync(_releaseClient!, update, _installed!, AppContext.BaseDirectory, progress, status, token, pending)
                    : await mirror.DownloadAsync(_packages, update.Release, MirrorKeyBox.Password, progress, token, pending, _installed, status));
            }
            finally { downloading = false; ViewModel.SetDownloadProgress(null); }
            token.ThrowIfCancellationRequested();
            ViewModel.SetUpdateStatus(true, $"v{update.Release.ProductVersion} 已下载，可随时安装。");
            var installHint = AssistantInstaller.SupportsAutomaticInstall(_pending!.InstallerPath)
                ? "安装会停止当前任务并显示安装进度，完成后自动重新打开助手。"
                : "安装会停止当前任务并打开安装向导。";
            var kind = _pending.Rebuilt ? "增量包已还原为安装包" : "完整安装包已下载";
            if (ConfirmUpdate($"v{update.Release.ProductVersion} {kind}并校验通过。是否立即安装？\n\n{installHint}\n选择“否”可稍后在设置中点击“安装更新”。", "下载完成"))
                await InstallPendingAsync(token);
        }, reportDialog: !automatic, background: automatic);
    }

    private async Task InstallPendingAsync(CancellationToken token)
    {
        var expected = _pending;
        PendingUpdatePackage? verified;
        try
        {
            var read = await _packages!.InspectAsync(expected, token);
            if (read.RetryFull && expected is not null && _updates!.IsNewer(expected.Release))
            {
                SetPending(null);
                ViewModel.SetUpdateStatus(true, "增量包不再适用，正在下载完整包…");
                var downloading = true;
                var progress = new Progress<UpdateDownloadProgress>(value =>
                {
                    if (downloading && !token.IsCancellationRequested && !_closing) ViewModel.SetDownloadProgress(value);
                });
                try
                {
                    var full = ViewModel.UseMirrorChyan && _mirror is not null
                        ? await _mirror.DownloadAsync(_packages, expected.Release, MirrorKeyBox.Password, progress, token, null)
                        : await _packages.DownloadAsync(_releaseClient!, _releaseClient!.FullPackage(expected.Release), progress, token);
                    SetPending(full);
                    read = await _packages.InspectAsync(full, token);
                }
                finally { downloading = false; ViewModel.SetDownloadProgress(null); }
            }
            verified = read.Package;
        }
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
