using Microsoft.Win32;
using System.IO;
using System.Security.Principal;

namespace AzurAssistant.Platform;

// Only an explicit settings change may enroll a user. Neither settings import nor the old Run value grants consent.
internal sealed class LoginStartup(string directory, bool compatibility, Func<LoginTask?> read, Action<LoginTask?, bool> write,
    Func<bool> interactiveAdmin, Action<string> validate, Func<bool>? retireLegacy = null, bool refreshHost = false,
    string? noticePath = null, Func<string>? repairTarget = null)
{
    private const string Standard = "AzurAssistant.exe", Compat = "AzurAssistant-compat.exe";
    private static bool Equal(string? left, string? right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    internal static bool IsAssistant(string? path) => Equal(Path.GetFileName(path), Standard) || Equal(Path.GetFileName(path), Compat);

    internal static LoginStartup ForCurrentUser(bool refreshHost)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var tasks = new WindowsLoginTasks(identity.User ?? throw new InvalidOperationException("无法确认当前账户。"));
        var folder = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        return ForInstallation(folder, Equal(Path.GetFileName(Environment.ProcessPath), Compat), tasks, refreshHost);
    }

    internal static LoginStartup ForInstallation(string folder, bool compat, WindowsLoginTasks tasks, bool refreshHost) =>
        new(folder, compat, tasks.Read, tasks.Write,
            () => ProcessPrivileges.IsElevated(Environment.ProcessId) && ProcessPrivileges.IsShellUser(),
            LoginProgramDirectory.Validate, () => RetireLegacy(folder), refreshHost,
            Path.Combine(folder, "first-launch-notice.pending"),
            File.Exists(Path.Combine(folder, "payload-files.txt")) ? () => LoginProgramDirectory.RepairTarget(folder) : null);

    internal string? RepairFor(Exception error) =>
        LoginProgramDirectory.MayRepair(error, repairTarget is not null) ? repairTarget!() : null;

    private void RequireAcknowledged()
    {
        if (noticePath is null) return;
        try { _ = File.GetAttributes(noticePath); }
        catch (FileNotFoundException) { return; }
        throw new InvalidOperationException("请先在设置中打开并确认使用须知，再启用开机自启动。");
    }

    private static bool RetireLegacy(string folder)
    {
        const string keyName = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string name = "AzurAssistant";
        using var key = Registry.CurrentUser.OpenSubKey(keyName);
        var value = key?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
        var prefix = $"\"{Path.Combine(folder, "AzurAssistant-Login.exe")}\" ";
        if (!Equal(value, prefix + "--standard") && !Equal(value, prefix + "--compat")) return false;
        using var writable = Registry.CurrentUser.OpenSubKey(keyName, writable: true);
        if (writable is null || !Equal(value, writable.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string))
            return false;
        writable.DeleteValue(name, throwOnMissingValue: false);
        return true;
    }

    private string Target => Path.Combine(directory, compatibility ? Compat : Standard);
    private bool Owns(LoginTask task) => IsAssistant(task.Executable) &&
        Equal(Path.GetDirectoryName(task.Executable), Path.TrimEndingDirectorySeparator(directory));

    internal bool Enabled => read() is { Enabled: true } current && Owns(current);

    internal (bool Enabled, string? Notice) Initialize()
    {
        if (noticePath is not null && File.Exists(Path.Combine(directory, LoginProgramDirectory.RepairReceipt)))
        {
            try { LoginProgramDirectory.CleanupRepair(directory); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* Retry on next launch. */ }
        }
        var retired = retireLegacy?.Invoke() == true;
        var current = read();
        if (current is not { Enabled: true } || !Owns(current))
            return (false, retired ? "旧登录项已停用。如需免确认启动，请重新勾选。" : null);

        // Recheck the updated files even when setup selected the same host.
        if (interactiveAdmin())
        {
            try { validate(refreshHost ? Target : current.Executable); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                SetEnabled(false);
                return (false, "升级后程序目录未通过检查，已关闭开机自启动。" + ex.Message);
            }
            if (refreshHost && !Equal(current.Executable, Target)) Save(current);
        }
        return (true, null);
    }

    private void Save(LoginTask? previous)
    {
        var intended = new LoginTask(Target);
        try
        {
            write(intended, previous is not null);
            if (read() is not { Enabled: true } saved || !Equal(saved.Executable, Target))
                throw new IOException("未能确认 Windows 登录任务，请检查任务计划程序。");
        }
        catch
        {
            // Do not remove a different installation if ownership changed during readback.
            if (read() is { } actual && Equal(actual.Executable, Target))
                write(previous is not null && Owns(previous) ? previous : null, true);
            throw;
        }
    }

    internal bool SetEnabled(bool enable, Func<bool>? confirmEnable = null)
    {
        if (!interactiveAdmin())
            throw new InvalidOperationException("请用当前登录 Windows 的管理员账户设置开机自启动。");
        var previous = read();
        if (previous is not null && !Owns(previous))
        {
            if (!enable || !IsAssistant(previous.Executable) || File.Exists(previous.Executable))
                throw new InvalidOperationException("其他副本已设置开机自启动，请先在对应目录的助手中关闭。");
        }
        if (enable)
        {
            RequireAcknowledged();
            validate(Target);
            if (previous is { Enabled: true } && Equal(previous.Executable, Target)) return true;
            if (confirmEnable is not null)
            {
                if (!confirmEnable()) return false;
                if (read() != previous) throw new IOException("确认期间登录任务发生变化，请重新检查。");
                validate(Target);
            }
            Save(previous);
        }
        else if (previous is not null)
        {
            write(null, true);
            if (read() is not null) throw new IOException("登录任务未能删除，请检查任务计划程序。");
        }
        return true;
    }
}
