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
    private const long CapacityBytes = 128L * 1024 * 1024;
    private const int MarkerRetentionDays = 3;
    private const long MarkerCapacityBytes = 128L * 1024 * 1024;
    private DateTimeOffset _nextMaintenance;
    private readonly record struct Artifact(FileInfo File, DateOnly Day, string Group, bool Diagnostic = false);
    private static readonly System.Text.RegularExpressions.Regex DiagnosticName = new(
        @"\A(?<stamp>[0-9]{4}-[0-9]{2}-[0-9]{2}-[0-9]{6}-[0-9]{3})(?:-[\p{L}\p{Nd}_.-]{1,40}){3}\.png(?:\.tmp)?\z",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.NonBacktracking);
    private long _sequence;
    private long _latestErrorId;
    internal long LatestErrorId => Interlocked.Read(ref _latestErrorId);
    public string DirectoryPath { get; }
    internal string? LocationWarning { get; init; }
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

    internal void WriteDiagnostic(string message) => Write(message, LogLevel.Info, false, true);

    internal void Write(string message, LogLevel level, bool isUserCancellation) => Write(message, level, isUserCancellation, false);

    private void Write(string message, LogLevel level, bool isUserCancellation, bool diagnosticOnly)
    {
        lock (_gate)
        {
            var now = _clock.GetLocalNow();
            var entry = new LogEntry(++_sequence, now, message.Replace('\r', ' ').Replace('\n', ' '), level, isUserCancellation)
            { TaskSource = _taskSource.Value };
            if (!diagnosticOnly)
            {
                _recent.Enqueue(entry);
                if (entry.Level == LogLevel.Error) Interlocked.Exchange(ref _latestErrorId, entry.Id);
                while (_recent.Count > 200) _recent.Dequeue();
            }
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

    public void Maintain() => Maintain(onlyIfDue: false);

    // UI refreshes frequently. Explicit saves and opening the log directory still force a sweep.
    internal void Maintain(bool onlyIfDue)
    {
        lock (_gate)
        {
            var now = _clock.GetLocalNow();
            var today = DateOnly.FromDateTime(now.DateTime);
            if (onlyIfDue && _lastCleanup == today && now < _nextMaintenance) return;
            try { Directory.CreateDirectory(DirectoryPath); Cleanup(today); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { StorageError = $"日志清理失败：{ex.Message}"; }
        }
    }

    private static bool Day(string value, out DateOnly day) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day);

    private void Cleanup(DateOnly today)
    {
        var oldestKept = today.AddDays(1 - RetentionDays);
        var root = new DirectoryInfo(DirectoryPath);
        if ((root.Attributes & FileAttributes.ReparsePoint) != 0) return;
        var ordinary = new List<Artifact>();
        foreach (var file in root.EnumerateFiles("AzurAssistant-*"))
        {
            if ((file.Attributes & FileAttributes.ReparsePoint) != 0) continue;
            var name = file.Name;
            var temporary = name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase);
            if (name.Length == 28 && name.EndsWith(".log", StringComparison.OrdinalIgnoreCase) && Day(name.Substring(14, 10), out var logDay))
                ordinary.Add(new(file, logDay, file.FullName));
            else if (name.StartsWith(DiagnosticScreenshotStore.FilePrefix, StringComparison.Ordinal))
            {
                var match = DiagnosticName.Match(name[DiagnosticScreenshotStore.FilePrefix.Length..]);
                if (match.Success && DateTime.TryParseExact(match.Groups["stamp"].Value, "yyyy-MM-dd-HHmmss-fff",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var stamp))
                {
                    var day = DateOnly.FromDateTime(stamp);
                    if (!temporary || day < oldestKept) ordinary.Add(new(file, day, file.FullName, Diagnostic: true));
                }
            }
            else if (name.StartsWith(FailureScreenshotStore.FilePrefix, StringComparison.Ordinal) &&
                name.Length > FailureScreenshotStore.FilePrefix.Length + 10 && name[FailureScreenshotStore.FilePrefix.Length + 10] == '-' &&
                (name.EndsWith(".png") || name.EndsWith(".json") || name.EndsWith(".png.tmp") || name.EndsWith(".json.tmp")) &&
                Day(name.Substring(FailureScreenshotStore.FilePrefix.Length, 10), out var imageDay) &&
                (!temporary || imageDay < oldestKept))
            {
                var path = temporary ? file.FullName[..^4] : file.FullName;
                ordinary.Add(new(file, imageDay, Path.ChangeExtension(path, null)));
            }
        }
        var total = Trim(ordinary, oldestKept, CapacityBytes);
        CleanMarkers(new DirectoryInfo(Path.Combine(root.FullName, "特殊标记")), today.AddDays(1 - MarkerRetentionDays));
        _lastCleanup = today;
        _nextMaintenance = _clock.GetLocalNow().AddSeconds(30);
        _bytesSinceCleanup = 0;
        _nextCleanupBytes = Math.Clamp(CapacityBytes - total + 1, 1, 64 * 1024);
    }

    private void CleanMarkers(DirectoryInfo markers, DateOnly oldestKept)
    {
        if (!markers.Exists || (markers.Attributes & FileAttributes.ReparsePoint) != 0) return;
        var images = new List<Artifact>();
        var expired = new List<DirectoryInfo>();
        foreach (var folder in markers.EnumerateDirectories())
        {
            if ((folder.Attributes & FileAttributes.ReparsePoint) != 0 || !Day(folder.Name, out var day)) continue;
            if (day < oldestKept) expired.Add(folder);
            foreach (var file in folder.EnumerateFiles())
            {
                if ((file.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                var match = MarkerPhoto.Match(file.Name);
                if (match.Success)
                {
                    var group = match.Groups["ordinal"].Length > 0
                        ? Path.Combine(folder.FullName, match.Groups["kind"].Value + match.Groups["ordinal"].Value)
                        : file.FullName;
                    images.Add(new(file, day, group));
                }
                else if (day < oldestKept && (file.Name is "特殊奇波.seq" or "神秘的蛋.seq" or "特殊奇波.seq.tmp" or "神秘的蛋.seq.tmp"
                    || file.Name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) && MarkerPhoto.IsMatch(file.Name[..^4])))
                    images.Add(new(file, day, file.FullName));
            }
        }
        Trim(images, oldestKept, MarkerCapacityBytes);
        foreach (var folder in expired)
            if (!folder.EnumerateFileSystemInfos().Any()) folder.Delete();
    }

    private long Trim(List<Artifact> files, DateOnly oldestKept, long capacity)
    {
        var total = files.Sum(item => item.File.Length);
        if (total <= capacity && files.All(item => item.Day >= oldestKept)) return total;
        // Expire by calendar day first, then reclaim transient diagnostics before failure evidence.
        var groups = files.OrderBy(item => item.Day >= oldestKept).ThenByDescending(item => item.Diagnostic)
            .ThenBy(item => item.Day).ThenBy(item => item.File.LastWriteTimeUtc)
            .GroupBy(item => item.Group, StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups)
        {
            var expired = group.First().Day < oldestKept;
            if (!expired && total <= capacity) break;
            // Defer active or busy files to the next sweep. Their size must not evict newer evidence.
            total -= group.Sum(entry => entry.File.Length);
            // The writer finalizes PNG before JSON. Leave the pair alone until both renames finish.
            if (!expired && group.First().File.Name.StartsWith(FailureScreenshotStore.FilePrefix, StringComparison.Ordinal)
                && (File.Exists(group.Key + ".json.tmp") || File.Exists(group.Key + ".png.tmp")))
                continue;
            var handles = new List<Microsoft.Win32.SafeHandles.SafeFileHandle>();
            try
            {
                // Reserve every member for deletion before touching the first of a pair.
                foreach (var entry in group)
                {
                    if (entry.File.IsReadOnly) throw new UnauthorizedAccessException(entry.File.Name);
                    handles.Add(File.OpenHandle(entry.File.FullName, FileMode.Open, FileAccess.Read, FileShare.Delete));
                }
                foreach (var entry in group) entry.File.Delete();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { StorageError = $"无法清理 {group.First().File.Name}：{ex.Message}"; }
            finally { foreach (var handle in handles) handle.Dispose(); }
        }
        return total;
    }
}
