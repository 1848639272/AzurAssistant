using System.IO;

namespace AzurAssistant.CloudGame;

/// <summary>Maintains the cloud diagnostics' own calendar-day and byte budgets throughout a cloud session.</summary>
internal sealed class CloudLogRetention : IDisposable
{
    internal const long CapacityBytes = 256L * 1024 * 1024;
    private static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(15);
    private readonly System.Threading.Timer _timer;
    private int _sweeping;

    public CloudLogRetention(string logDirectory, Action<string> log)
    {
        _timer = new System.Threading.Timer(_ =>
        {
            if (Interlocked.Exchange(ref _sweeping, 1) != 0) return;
            try
            {
                var deleted = Prune(logDirectory, DateTime.Today);
                if (deleted > 0) log($"已清理云游戏诊断文件 {deleted} 个");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The directory may be temporarily unavailable. The next sweep retries it.
            }
            finally { Volatile.Write(ref _sweeping, 0); }
        }, null, TimeSpan.Zero, SweepInterval);
    }

    public void Dispose() => _timer.Dispose();

    internal static int Prune(string logDirectory, DateTime today)
    {
        var logs = new DirectoryInfo(logDirectory);
        var cloud = new DirectoryInfo(Path.Combine(logs.FullName, "cloud"));
        if (!IsDirectory(logs) || !IsDirectory(cloud)) return 0;

        var cutoff = today.Date.AddDays(-6);
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        var files = cloud.EnumerateFiles("*", options).ToArray();
        var total = files.Sum(file => file.Length);
        if (total <= CapacityBytes && files.All(file => file.LastWriteTime >= cutoff)) return 0;

        var deleted = 0;
        foreach (var file in files.OrderBy(file => file.LastWriteTimeUtc).ThenBy(file => file.FullName, StringComparer.Ordinal))
        {
            if (file.LastWriteTime >= cutoff && total <= CapacityBytes) break;
            try
            {
                var size = file.Length;
                var modified = file.LastWriteTimeUtc;
                // A writer may have refreshed the daily CSV or replaced a path after enumeration.
                if (!StillInsideLogs(file.Directory!, logs)) continue;
                file.Refresh();
                if (!file.Exists) { total -= size; continue; }
                if ((file.Attributes & FileAttributes.ReparsePoint) != 0 || file.LastWriteTimeUtc != modified || file.Length != size) continue;
                file.Delete();
                total -= size;
                deleted++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Keep in-use files in the byte total and try them again next time.
            }
        }
        return deleted;
    }

    private static bool IsDirectory(DirectoryInfo directory) =>
        directory.Exists && (directory.Attributes & FileAttributes.ReparsePoint) == 0;

    private static bool StillInsideLogs(DirectoryInfo directory, DirectoryInfo logs)
    {
        for (DirectoryInfo? current = directory; current is not null; current = current.Parent)
        {
            current.Refresh();
            if (!IsDirectory(current)) return false;
            if (string.Equals(current.FullName, logs.FullName, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }
}
