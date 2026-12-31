using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace AzurAssistant.Runtime;

internal static class DiagnosticBundle
{
    private static readonly HashSet<string> TextTypes = new(StringComparer.OrdinalIgnoreCase)
        { ".log", ".txt", ".csv", ".json", ".jsonl", ".ndjson" };
    private static readonly HashSet<string> Images = new(StringComparer.OrdinalIgnoreCase)
        { ".png", ".jpg", ".jpeg", ".webp" };

    private static readonly Regex Secrets = new(
        """(?i)(["']?(?:cdk|mirrorchyan_?cdk|access_?token|refresh_?token|token|password|authorization|cookie|set-cookie|signature|api_?key)["']?\s*[:=]\s*["']?)(?:bearer\s+)?[^"'\s&,;]+""",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex UrlQuery = new(@"(https?://[^\s?""']+)\?[^\s""']+",
        RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);

    internal static (string Path, int Count, int Skipped) Create(string logs, string desktop, string mode,
        string display, DateTime now, CancellationToken token)
    {
        var endUtc = now.ToUniversalTime();
        var startUtc = endUtc.AddHours(-24);
        var root = new DirectoryInfo(logs);
        if (!root.Exists || root.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("日志目录不存在或为链接。");
        if (!Directory.Exists(desktop)) throw new IOException("找不到桌面目录。");
        var temp = Path.Combine(desktop, $"AzAs-{Guid.NewGuid():N}.tmp");
        var count = 0;
        var skipped = 0;
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var archive = new ZipArchive(file, ZipArchiveMode.Create, false, Encoding.UTF8))
            {
                var options = new EnumerationOptions
                {
                    RecurseSubdirectories = true, IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint
                };
                foreach (var item in root.EnumerateFiles("*", options))
                {
                    token.ThrowIfCancellationRequested();
                    var text = TextTypes.Contains(item.Extension);
                    if (item.LastWriteTimeUtc < startUtc || item.LastWriteTimeUtc > endUtc ||
                        (!text && !Images.Contains(item.Extension)) ||
                        item.Name.Equals("settings.json", StringComparison.OrdinalIgnoreCase))
                    { skipped++; continue; }
                    FileStream input;
                    try { input = item.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { skipped++; continue; }
                    using (input)
                    {
                        var name = "logs/" + Path.GetRelativePath(root.FullName, item.FullName).Replace('\\', '/');
                        if (text)
                        {
                            using var reader = new StreamReader(input, Encoding.UTF8, true);
                            using var lines = RecentLines(reader, item, startUtc, endUtc, token).GetEnumerator();
                            if (!lines.MoveNext()) { skipped++; continue; }
                            using var entry = archive.CreateEntry(name, CompressionLevel.Fastest).Open();
                            using var writer = new StreamWriter(entry, new UTF8Encoding(false));
                            do
                            {
                                writer.WriteLine(Secrets.Replace(UrlQuery.Replace(lines.Current, "$1?[已隐藏]"), "$1[已隐藏]"));
                            } while (lines.MoveNext());
                        }
                        else
                        {
                            using var entry = archive.CreateEntry(name, CompressionLevel.NoCompression).Open();
                            input.CopyTo(entry);
                        }
                        count++;
                    }
                }
                using var summary = new StreamWriter(archive.CreateEntry("系统环境.txt").Open(), Encoding.UTF8);
                summary.WriteLine($"生成时间 {now:yyyy-MM-dd HH:mm:ss zzz}");
                summary.WriteLine($"收集范围 最近 24 小时（{startUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss zzz} 至 {endUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss zzz}）");
                summary.WriteLine($"助手版本 {typeof(DiagnosticBundle).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion}");
                summary.WriteLine($"运行模式 {mode}");
                summary.WriteLine($"Windows {Environment.OSVersion.Version} / {RuntimeInformation.OSArchitecture}");
                summary.WriteLine($"运行时 {RuntimeInformation.FrameworkDescription} / {RuntimeInformation.ProcessArchitecture}");
                summary.WriteLine($"逻辑处理器 {Environment.ProcessorCount}，进程可用内存上限 {GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 1048576} MiB");
                summary.WriteLine($"显示环境 {display}");
                summary.WriteLine($"系统区域 {System.Globalization.CultureInfo.CurrentCulture.Name}");
                summary.WriteLine($"日志文件 {count}，跳过 {skipped}（不含不可访问目录和链接）");
            }
            token.ThrowIfCancellationRequested();
            var stem = Path.Combine(desktop, $"AzAs问题诊断_{now:yyyy-MM-dd}");
            for (var i = 1; ; i++)
            {
                var target = i == 1 ? stem + ".zip" : $"{stem}_{i}.zip";
                try { File.Move(temp, target); return (target, count, skipped); }
                catch (IOException) when (File.Exists(target)) { }
            }
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    // 按日追加的文件可能跨过窗口起点。主日志的异常堆栈随上一条记录保留或丢弃。
    private static IEnumerable<string> RecentLines(StreamReader reader, FileInfo file, DateTime startUtc,
        DateTime endUtc, CancellationToken token)
    {
        var log = file.Extension.Equals(".log", StringComparison.OrdinalIgnoreCase);
        var day = default(DateOnly);
        var network = file.Name.Length == 20 && file.Name.StartsWith("network-", StringComparison.OrdinalIgnoreCase)
            && file.Extension.Equals(".csv", StringComparison.OrdinalIgnoreCase)
            && DateOnly.TryParseExact(file.Name.AsSpan(8, 8), "yyyyMMdd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out day);
        string? header = null;
        var keep = true;
        while (reader.ReadLine() is { } line)
        {
            token.ThrowIfCancellationRequested();
            if (log && line.Length >= 30 && DateTimeOffset.TryParseExact(line.AsSpan(0, 30),
                "yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
            {
                keep = time.UtcDateTime >= startUtc && time.UtcDateTime <= endUtc;
            }
            else if (network)
            {
                if (line.StartsWith("时间,", StringComparison.Ordinal)) { header = line; continue; }
                if (line.Length > 10 && line[10] == ',' && TimeOnly.TryParseExact(line.AsSpan(0, 10),
                    "HH:mm:ss.f", CultureInfo.InvariantCulture, DateTimeStyles.None, out var clock))
                {
                    var utc = day.ToDateTime(clock, DateTimeKind.Local).ToUniversalTime();
                    keep = utc >= startUtc && utc <= endUtc;
                }
            }
            if (!keep) continue;
            if (header != null) { yield return header; header = null; }
            yield return line;
        }
    }
}
