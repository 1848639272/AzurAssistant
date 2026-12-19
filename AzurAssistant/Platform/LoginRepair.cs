using AzurAssistant.Runtime;
using System.IO;
using System.Security.Principal;

namespace AzurAssistant.Platform;

// Repair always starts from a new protected directory and an independently verified official release.
internal sealed class LoginRepair(string directory) : IDisposable
{
    private string? _installer;
    private bool _launched;

    internal static async Task<LoginRepair> PrepareAsync(AssistantRelease installed, string target,
        IProgress<UpdateDownloadProgress> progress, CancellationToken token)
    {
        if (!ProcessPrivileges.IsShellUser() || !ProcessPrivileges.IsElevated(Environment.ProcessId))
            throw new InvalidOperationException("请使用当前登录的管理员账户修复。");
        installed.Validate();
        if (installed.BuildNumber <= 0 || installed.ReleaseId != $"v{installed.ProductVersion}.{installed.BuildNumber}")
            throw new IOException("仅正式安装包支持修复，请重新安装完整版本。");
        var source = new GitHubReleaseClient(new UpdateSource(GitHubRepository: "1848639272/AzurAssistant"));
        var package = await source.CheckAsync(installed.ReleaseId, token);
        if (package is null || package.Release.CompareTo(installed) != 0 || package.Release.ReleaseId != installed.ReleaseId)
            throw new InvalidDataException("未找到匹配此构建的官方安装包，未更改目录和登录项。");
        token.ThrowIfCancellationRequested();
        LoginProgramDirectory.CreateProtected(target);
        var repair = new LoginRepair(target);
        try
        {
            repair._installer = await source.DownloadFileAsync(package, target, progress.Report, token);
            using var user = WindowsIdentity.GetCurrent();
            File.WriteAllLines(Path.Combine(target, LoginProgramDirectory.RepairReceipt),
                [user.User!.Value, Path.GetFileName(repair._installer), package.Release.InstallerSha256, target]);
            return repair;
        }
        catch { repair.Dispose(); throw; }
    }

    internal bool Launch(Action<string> log)
    {
        if (_installer is null || _launched) return false;
        LoginProgramDirectory.VerifyRepair(directory, _installer);
        return _launched = AssistantInstaller.TryStart(_installer, directory, log, loginRepair: true);
    }

    public void Dispose()
    {
        if (_launched) return;
        try
        {
            File.Delete(Path.Combine(directory, LoginProgramDirectory.RepairReceipt));
            if (_installer != null) File.Delete(_installer);
            Directory.Delete(directory, recursive: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
