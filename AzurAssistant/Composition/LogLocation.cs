using System.Globalization;
using System.IO;
using System.Security;
using AzurAssistant.Platform;
using AzurAssistant.Runtime;

namespace AzurAssistant.Composition;

// 设置只记录偏好。本次运行的所有读写都使用启动时创建的 DailyLogStore。
internal sealed class LogLocation(AssistantPaths paths)
{
    internal DailyLogStore Open(bool program)
    {
        if (!program) return new DailyLogStore(paths.DefaultLogDirectory);
        try
        {
            var folder = Prepare(true);
            if (paths.Installed)
            {
                var marker = Path.Combine(folder, AssistantPaths.SharedLogMarker);
                if (!File.Exists(marker))
                {
                    using (new FileStream(marker, FileMode.CreateNew, FileAccess.Write)) { }
                    LoginProgramDirectory.Validate(Path.Combine(paths.ProgramDirectory, "AzurAssistant.exe"));
                }
            }
            return new DailyLogStore(folder);
        }
        catch (Exception ex) when (IsPathError(ex))
        {
            return new DailyLogStore(paths.DefaultLogDirectory)
            {
                LocationWarning = $"程序日志目录不可用，本次已回退到 {paths.DefaultLogDirectory}。{ex.Message}"
            };
        }
    }

    internal string? Check(bool program)
    {
        try { Prepare(program); return null; }
        catch (Exception ex) when (IsPathError(ex)) { return $"无法使用所选日志目录，原设置已保留。{ex.Message}"; }
    }

    private static bool IsPathError(Exception ex) => ex is IOException or UnauthorizedAccessException
        or SecurityException or ArgumentException or NotSupportedException or System.ComponentModel.Win32Exception;

    private string Prepare(bool program)
    {
        var folder = program ? Path.Combine(paths.ProgramDirectory, "logs") : paths.DefaultLogDirectory;
        var protect = program && paths.Installed;
        var exe = Path.Combine(paths.ProgramDirectory, "AzurAssistant.exe");
        if (protect) LoginProgramDirectory.Validate(exe);
        if (program && !Directory.Exists(paths.ProgramDirectory))
            throw new DirectoryNotFoundException("未找到助手程序目录。");
        // 先逐级检查再创建目录，拒绝链接及其下的写入，包括悬空链接。
        for (var dir = new DirectoryInfo(folder); dir is not null; dir = dir.Parent)
        {
            if (dir.LinkTarget is not null || dir.Exists && dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException($"日志路径不支持目录联接或符号链接：{dir.FullName}");
        }
        if (File.Exists(folder)) throw new IOException("目标位置已被同名文件占用。");
        Directory.CreateDirectory(folder);
        if (!protect && !AssistantPaths.IsOrdinaryLogTree(folder))
            throw new IOException("日志目录内存在目录联接或符号链接。");
        var today = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var daily = Path.Combine(folder, $"AzurAssistant-{today}.log");
        if (Directory.Exists(daily)) throw new IOException("当天日志文件名已被同名目录占用。");
        if (File.Exists(daily))
        {
            using var existing = new FileStream(daily, FileMode.Open, FileAccess.Write, FileShare.Read);
        }

        // 在真实位置验证新目录和文件的继承权限。既不修复权限，也不创建或修改登录任务。
        var probe = Path.Combine(folder, $".write-check-{Guid.NewGuid():N}.tmp");
        var nested = Path.Combine(probe, "check.tmp");
        Directory.CreateDirectory(probe);
        try
        {
            using (var stream = new FileStream(nested, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.WriteByte(0);
                stream.Flush(true);
            }
            if (protect)
            {
                var direct = probe + ".file";
                using (new FileStream(direct, FileMode.CreateNew, FileAccess.Write)) { }
                try { LoginProgramDirectory.Validate(exe); }
                finally { File.Delete(direct); }
            }
        }
        finally
        {
            try { File.Delete(nested); }
            finally { Directory.Delete(probe); }
        }
        return folder;
    }
}
