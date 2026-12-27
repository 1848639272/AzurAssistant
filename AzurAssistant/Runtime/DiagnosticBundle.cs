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
                    if ((!text && !Images.Contains(item.Extension)) ||
                        item.Name.Equals("settings.json", StringComparison.OrdinalIgnoreCase))
                    { skipped++; continue; }
                    FileStream input;
                    try { input = item.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { skipped++; continue; }
                    using (input)
                    {
                        var name = "logs/" + Path.GetRelativePath(root.FullName, item.FullName).Replace('\\', '/');
                        using var entry = archive.CreateEntry(name, text ? CompressionLevel.Fastest : CompressionLevel.NoCompression).Open();
                        if (!text) { input.CopyTo(entry); }
                        else
                        {
                            using var reader = new StreamReader(input, Encoding.UTF8, true);
                            using var writer = new StreamWriter(entry, new UTF8Encoding(false));
                            while (reader.ReadLine() is { } line)
                            {
                                token.ThrowIfCancellationRequested();
                                writer.WriteLine(Secrets.Replace(UrlQuery.Replace(line, "$1?[已隐藏]"), "$1[已隐藏]"));
                            }
                        }
                        count++;
                    }
                }
                using var summary = new StreamWriter(archive.CreateEntry("系统环境.txt").Open(), Encoding.UTF8);
                summary.WriteLine($"生成时间 {now:yyyy-MM-dd HH:mm:ss zzz}");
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
}
