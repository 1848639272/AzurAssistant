using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AzurAssistant.Runtime;

internal sealed record AssistantPaths(string ProgramDirectory, string UserDirectory, bool Installed)
{
    private static readonly Lazy<AssistantPaths> Paths = new(() => Resolve(AppContext.BaseDirectory,
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)));
    internal static AssistantPaths Current => Paths.Value;

    // Source builds historically keep editable libraries beside their own binaries.
    internal string LibraryDirectory => Installed ? UserDirectory : ProgramDirectory;
    internal string DefaultLogDirectory => Path.Combine(UserDirectory, "logs");
    internal const string SharedLogMarker = ".program-logs";

    internal static bool IsOrdinaryLogTree(string root)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var directory))
        {
            if (File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint)) return false;
            foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
            {
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
                if (entry is DirectoryInfo child) pending.Push(child.FullName);
            }
        }
        return true;
    }

    internal static AssistantPaths Resolve(string program, string localAppData)
    {
        program = Path.TrimEndingDirectorySeparator(Path.GetFullPath(program));
        if (File.Exists(Path.Combine(program, "payload-files.txt")))
        {
            if (!Path.IsPathFullyQualified(localAppData)) throw new IOException("无法确定当前用户的本地应用数据目录。");
            var data = Path.Combine(Path.GetFullPath(localAppData), "AzurAssistant");
            return new(program, data, true);
        }
        try
        {
            var release = Path.Combine(program, "release.json");
            if (File.Exists(release) && JsonSerializer.Deserialize<AssistantRelease>(File.ReadAllText(release))?.BuildNumber > 0)
                return new(program, program, false);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        for (var directory = new DirectoryInfo(program); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "AzurAssistant.sln"))) return new(program, directory.FullName, false);
        return new(program, program, false);
    }

    // Only the process holding the desktop instance mutex may import. Never overwrite a user's newer copy.
    internal void ImportLegacy(CancellationToken token)
    {
        if (!Installed || ProgramDirectory.Equals(UserDirectory, StringComparison.OrdinalIgnoreCase)) return;
        CheckDirectory(UserDirectory);
        var sourceId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ProgramDirectory.ToUpperInvariant())));
        var receipt = Path.Combine(UserDirectory, $".import-v1-{sourceId}.done");
        if (File.Exists(receipt)) return;
        CheckOrdinary(ProgramDirectory);
        foreach (var name in new[] { "settings.json", "commissions.json", "weekly-progress.json", "update-state.json" })
        {
            var source = Path.Combine(ProgramDirectory, name);
            if (Exists(source)) CopyMissing(source, Path.Combine(UserDirectory, name), token);
        }
        foreach (var name in new[] { "routes", "combat-templates", "logs" })
        {
            var source = Path.Combine(ProgramDirectory, name);
            if (!Exists(source)) continue;
            if (name == "logs")
            {
                // 只迁移旧版普通日志，其他用户选用的共享目录不属于旧版数据。
                try
                {
                    if (!IsOrdinaryLogTree(source) || File.Exists(Path.Combine(source, SharedLogMarker))) continue;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            }
            ImportDirectory(source, Path.Combine(UserDirectory, name), token);
        }
        token.ThrowIfCancellationRequested();
        using var done = new FileStream(receipt, FileMode.CreateNew, FileAccess.Write);
    }

    private static bool Exists(string path)
    {
        try { File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static void CheckOrdinary(string path)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException($"数据迁移遇到链接，未跟随链接。请检查 {path}");
    }

    private static void CheckDirectory(string path)
    {
        Directory.CreateDirectory(path);
        CheckOrdinary(path);
    }

    private static void ImportDirectory(string source, string target, CancellationToken token)
    {
        CheckOrdinary(source);
        CheckDirectory(target);
        foreach (var file in Directory.EnumerateFileSystemEntries(source))
        {
            token.ThrowIfCancellationRequested();
            var dest = Path.Combine(target, Path.GetFileName(file));
            if (File.GetAttributes(file).HasFlag(FileAttributes.Directory)) ImportDirectory(file, dest, token);
            else CopyMissing(file, dest, token);
        }
    }

    private static void CopyMissing(string source, string target, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        CheckOrdinary(source);
        if (Exists(target))
        {
            CheckOrdinary(target);
            if (Directory.Exists(target)) throw new IOException($"迁移目标为同名目录，请检查 {target}");
            return;
        }
        var temp = Path.Combine(Path.GetDirectoryName(target)!, $".import-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var input = File.OpenRead(source))
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
            {
                var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(81920);
                try
                {
                    int count;
                    while ((count = input.Read(buffer)) != 0)
                    {
                        token.ThrowIfCancellationRequested();
                        output.Write(buffer, 0, count);
                    }
                }
                finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer); }
                output.Flush(flushToDisk: true);
            }
            File.SetLastWriteTimeUtc(temp, File.GetLastWriteTimeUtc(source));
            File.Move(temp, target);
        }
        finally { File.Delete(temp); }
    }
}
