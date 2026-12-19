using System.Diagnostics;
using System.IO;
using System.Globalization;

namespace AzurAssistant.Platform;

public static class AssistantInstaller
{
    public static bool SupportsAutomaticInstall(string installer) =>
        FileVersionInfo.GetVersionInfo(installer).FileDescription?.TrimEnd() == "蔚蓝助手完整安装包（支持应用内更新）";

    public static bool TryStart(string installer, string installDirectory, Action<string> log,
        Func<ProcessStartInfo, bool>? startProcess = null, bool loginRepair = false)
    {
        try
        {
            if (!File.Exists(installer) || !Path.IsPathFullyQualified(installer) || !Path.IsPathFullyQualified(installDirectory))
                throw new IOException("安装包或安装目录无效。");
            var request = new ProcessStartInfo(installer) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(installer)! };
            request.ArgumentList.Add("/DIR=" + Path.GetFullPath(installDirectory));
            request.ArgumentList.Add("/WAITPID=" + Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
            if (loginRepair && !SupportsAutomaticInstall(installer))
                throw new IOException("安装包不支持自启动修复。");
            request.ArgumentList.Add(loginRepair ? "/LOGINREPAIR=1" : "/FROMUPDATE=1");
            if (SupportsAutomaticInstall(installer))
            {
                request.ArgumentList.Add("/SP-");
                request.ArgumentList.Add("/SILENT");
                request.ArgumentList.Add("/NORESTART");
                request.ArgumentList.Add("/NOCLOSEAPPLICATIONS");
            }
            var started = startProcess?.Invoke(request) ?? Process.Start(request) is not null;
            if (!started) log("安装程序未启动，当前窗口保持打开。");
            return started;
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException or ArgumentException)
        { log($"安装程序启动失败：{ex.Message}；当前窗口保持打开。"); return false; }
    }
}
