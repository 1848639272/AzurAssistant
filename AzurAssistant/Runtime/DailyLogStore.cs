using System.Globalization;
using System.IO;
using System.Text;

namespace AzurAssistant.Runtime;

public enum LogLevel { Info, Warning, Error }

public sealed record LogEntry(long Id, DateTimeOffset Time, string Message, LogLevel Level = LogLevel.Info, bool IsUserCancellation = false)
{
    internal string? TaskSource { get; init; }
    public string LevelText => Level switch { LogLevel.Warning => "WARN", LogLevel.Error => "ERROR", _ => "INFO" };
    public override string ToString() => $"{Time:HH:mm:ss} [{LevelText}]   {Message}";
}

/// <summary>Small local log sink: daily UTF-8 files, bounded UI history, calendar-day retention.</summary>
public sealed class DailyLogStore
{
    private readonly object _gate = new();
    private readonly Queue<LogEntry> _recent = new();
    private readonly AsyncLocal<string?> _taskSource = new();
    private readonly TimeProvider _clock;
    private readonly StandardOutputLog _stdout;
    private DateOnly? _lastCleanup;
    private long _bytesSinceCleanup;
    private long _nextCleanupBytes = 64 * 1024;
    private static readonly System.Text.RegularExpressions.Regex MarkerPhoto = new(
        @"^(?<kind>特殊奇波|神秘的蛋)(?<ordinal>[零一二三四五六七八九十百千万亿]*)[0-9]{2}-[0-9]{2}-[0-9]{2}(?:-地图|-[0-9]+)?\.png$",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    private const long CapacityBytes = 256L * 1024 * 1024;
    private long _sequence;
    public string DirectoryPath { get; }
    public int RetentionDays { get; }
    public string? StorageError { get; private set; }

    public DailyLogStore(string directory, int retentionDays = 7, TimeProvider? clock = null, StandardOutputLog? stdout = null)
    {
        if (retentionDays < 1) throw new ArgumentOutOfRangeException(nameof(retentionDays));
        DirectoryPath = Path.GetFullPath(directory);
        RetentionDays = retentionDays;
        _clock = clock ?? TimeProvider.System;
        _stdout = stdout ?? StandardOutputLog.Shared;
    }

    public IReadOnlyList<LogEntry> ReadAfter(long id)
    {
        lock (_gate) return _recent.Where(entry => entry.Id > id).ToArray();
    }

    public void Write(string message) => Write(message, LogLevel.Info);

    public void Write(string message, LogLevel level) => Write(message, level, isUserCancellation: false);

    // The started operation inherits the source across awaits, without tagging unrelated UI activity.
    internal T WithTaskSource<T>(string source, Func<T> start)
    {
        var previous = _taskSource.Value;
        _taskSource.Value = source;
        try { return start(); }
        finally { _taskSource.Value = previous; }
    }

    internal void Write(string message, LogLevel level, bool isUserCancellation)
    {
        lock (_gate)
        {
            var now = _clock.GetLocalNow();
            var entry = new LogEntry(++_sequence, now, message.Replace('\r', ' ').Replace('\n', ' '), level, isUserCancellation)
            { TaskSource = _taskSource.Value };
            _recent.Enqueue(entry);
            while (_recent.Count > 200) _recent.Dequeue();
            var line = $"{now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture)} [PID {Environment.ProcessId}] [{entry.LevelText}] {entry.Message}";
            try
            {
                Directory.CreateDirectory(DirectoryPath);
                var today = DateOnly.FromDateTime(now.DateTime);
                var path = Path.Combine(DirectoryPath, $"AzurAssistant-{today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}.log");
                File.AppendAllText(path, line + Environment.NewLine, new UTF8Encoding(false));
                StorageError = null;
                _bytesSinceCleanup += Encoding.UTF8.GetByteCount(line) + Environment.NewLine.Length;
                if (_lastCleanup != today || _bytesSinceCleanup >= _nextCleanupBytes) Cleanup(today);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                StorageError = $"日志写入失败：{ex.Message}";
            }
            _stdout.WriteLine(line);
        }
    }

    public void Maintain()
    {
        lock (_gate)
        {
            var today = DateOnly.FromDateTime(_clock.GetLocalNow().DateTime);
            try { Directory.CreateDirectory(DirectoryPath); _lastCleanup = today; Cleanup(today); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { StorageError = $"日志清理失败：{ex.Message}"; }
        }
    }

    private void Cleanup(DateOnly today)
    {
        var oldestKept = today.AddDays(1 - RetentionDays);
        var candidates = new List<(FileInfo File, DateOnly Day)>();
        var root = new DirectoryInfo(DirectoryPath);
        if ((root.Attributes & FileAttributes.ReparsePoint) != 0) return;
        bool Day(string value, out DateOnly day) => DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day);
        foreach (var file in root.EnumerateFiles("AzurAssistant-*"))
        {
            if ((file.Attributes & FileAttributes.ReparsePoint) != 0) continue;
            var name = file.Name;
            if (name.Length == 28 && name.EndsWith(".log", StringComparison.OrdinalIgnoreCase) && Day(name.Substring(14, 10), out var logDay))
                candidates.Add((file, logDay));
            else if (name.StartsWith(FailureScreenshotStore.FilePrefix, StringComparison.Ordinal) &&
                name.Length > FailureScreenshotStore.FilePrefix.Length + 10 && name[FailureScreenshotStore.FilePrefix.Length + 10] == '-' &&
                (name.EndsWith(".png") || name.EndsWith(".json") || name.EndsWith(".png.tmp") || name.EndsWith(".json.tmp")) &&
                Day(name.Substring(FailureScreenshotStore.FilePrefix.Length, 10), out var imageDay))
                candidates.Add((file, imageDay));
        }
        var markers = new DirectoryInfo(Path.Combine(root.FullName, "特殊标记"));
        if (markers.Exists && (markers.Attributes & FileAttributes.ReparsePoint) == 0)
            foreach (var folder in markers.EnumerateDirectories())
            {
                if ((folder.Attributes & FileAttributes.ReparsePoint) != 0 || !Day(folder.Name, out var day)) continue;
                foreach (var file in folder.EnumerateFiles())
                {
                    if ((file.Attributes & FileAttributes.ReparsePoint) != 0 ||
                        !(file.Name.StartsWith("特殊奇波", StringComparison.Ordinal) || file.Name.StartsWith("神秘的蛋", StringComparison.Ordinal))) continue;
                    if (MarkerPhoto.Match(file.Name).Success) candidates.Add((file, day));
                    else if (day < oldestKept && (file.Name is "特殊奇波.seq" or "神秘的蛋.seq" or "特殊奇波.seq.tmp" or "神秘的蛋.seq.tmp"
                        || file.Name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) && MarkerPhoto.IsMatch(file.Name[..^4]))) file.Delete();
                }
            }
        // Evict both views of a numbered marker together when the shared log budget is exhausted.
        string GroupPath(FileInfo file)
        {
            var match = MarkerPhoto.Match(file.Name);
            return match.Success && match.Groups["ordinal"].Length > 0
                ? Path.Combine(file.DirectoryName!, match.Groups["kind"].Value + match.Groups["ordinal"].Value)
                : file.FullName;
        }
        var total = candidates.Sum(entry => entry.File.Length);
        var groups = candidates.OrderBy(entry => entry.Day).ThenBy(entry => entry.File.LastWriteTimeUtc)
            .GroupBy(entry => GroupPath(entry.File), StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups)
        {
            if (group.First().Day >= oldestKept && total <= CapacityBytes) break;
            foreach (var entry in group)
            {
                try
                {
                    var length = entry.File.Length;
                    entry.File.Delete();
                    total -= length;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { StorageError = $"无法清理 {entry.File.Name}：{ex.Message}"; }
            }
        }
        if (markers.Exists && (markers.Attributes & FileAttributes.ReparsePoint) == 0)
            foreach (var folder in markers.EnumerateDirectories())
                if ((folder.Attributes & FileAttributes.ReparsePoint) == 0 && Day(folder.Name, out var day) && day < oldestKept
                    && !folder.EnumerateFileSystemInfos().Any()) folder.Delete();
        _lastCleanup = today;
        _bytesSinceCleanup = 0;
        _nextCleanupBytes = Math.Clamp(CapacityBytes - total + 1, 1, 64 * 1024);
    }
}
