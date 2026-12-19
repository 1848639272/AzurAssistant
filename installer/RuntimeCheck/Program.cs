using AzurAssistant.Platform;
using System;
using System.IO;
using System.Security.Principal;
using System.Windows;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length == 0)
        {
            var application = new Application();
            return application.Dispatcher.CheckAccess() ? 0 : 1;
        }
        if (args is not [var operation, var target, var installer]) return 2;
        try
        {
            var folder = Path.TrimEndingDirectorySeparator(target);
            var compat = Path.GetFileName(Environment.ProcessPath) == "RuntimeCheck-compat.exe";
            var executable = Path.Combine(folder, compat ? "AzurAssistant-compat.exe" : "AzurAssistant.exe");
            switch (operation)
            {
                case "inspect":
                case "prepare":
                    if (File.Exists(Path.Combine(folder, "payload-files.txt")))
                        LoginProgramDirectory.Validate(executable);
                    else LoginProgramDirectory.PrepareInstall(folder, create: operation == "prepare");
                    return 0;
                case "repair":
                    LoginProgramDirectory.VerifyRepair(folder, installer);
                    return 0;
                case "verify":
                    LoginProgramDirectory.Validate(executable);
                    return 0;
                case "enroll":
                case "undo":
                    using (var identity = WindowsIdentity.GetCurrent())
                    {
                        var tasks = new WindowsLoginTasks(identity.User!);
                        var startup = LoginStartup.ForInstallation(folder, compat, tasks, false);
                        if (operation == "undo")
                        {
                            LoginProgramDirectory.VerifyRepair(folder, installer, installed: true);
                            if (startup.Enabled) startup.SetEnabled(false);
                            RemoveStaged(folder);
                            return 0;
                        }
                        LoginProgramDirectory.VerifyRepair(folder, installer);
                        if (tasks.Read() is not null) throw new IOException("已有登录任务，请先在对应副本中关闭。");
                        try
                        {
                            foreach (var (source, targetFile) in Payload(folder))
                            {
                                Directory.CreateDirectory(Path.GetDirectoryName(targetFile)!);
                                File.Copy(source, targetFile, overwrite: false);
                            }
                            startup.SetEnabled(true);
                        }
                        catch
                        {
                            RemoveStaged(folder);
                            throw;
                        }
                        return 0;
                    }
                default: return 2;
            }
        }
        catch (LoginDirectoryPermissionsException) when (operation == "inspect")
        {
            try
            {
                File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "suggested.txt"),
                    LoginProgramDirectory.RepairTarget(target), System.Text.Encoding.UTF8);
                return 3;
            }
            catch { return 4; }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 4;
        }
    }
    // Only the temporary payload unpacked by Setup is eligible for deployment or rollback.
    private static IEnumerable<(string Source, string Target)> Payload(string folder)
    {
        var staging = Path.Combine(Directory.GetParent(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory))!.FullName, "{app}");
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var file in Directory.EnumerateFiles(staging, "*", options))
            yield return (file, Path.Combine(folder, Path.GetRelativePath(staging, file)));
    }

    private static void RemoveStaged(string folder)
    {
        foreach (var (source, target) in Payload(folder))
        {
            if (!File.Exists(target)) continue;
            using (var a = File.OpenRead(source))
            using (var b = File.OpenRead(target))
                if (a.Length != b.Length || !System.Security.Cryptography.SHA256.HashData(a)
                        .SequenceEqual(System.Security.Cryptography.SHA256.HashData(b))) continue;
            File.Delete(target);
        }
    }
}
