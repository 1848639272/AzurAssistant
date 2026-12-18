using System.IO;
using AzurAssistant.Runtime;

namespace AzurAssistant.CloudGame;

/// <summary>Only an installed build using the default root may import the former WebView2 profile.</summary>
internal sealed record CloudBrowserProfile(string Target, string? Legacy)
{
    internal static CloudBrowserProfile Resolve(string dataRoot, AssistantPaths paths)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataRoot));
        if (paths.Installed && (root.Equals(paths.UserDirectory, StringComparison.OrdinalIgnoreCase)
            || root.Equals(paths.ProgramDirectory, StringComparison.OrdinalIgnoreCase)))
            return new(CloudGameOptions.DataDirectory(paths.UserDirectory), CloudGameOptions.DataDirectory(paths.ProgramDirectory));
        return new(CloudGameOptions.DataDirectory(root), null);
    }

    internal async Task PrepareAsync(Action<string> log, CancellationToken token)
    {
        await EnsureDirectoryAsync(log, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        // Creating an existing directory says nothing about the current user's write permissions.
        var probe = Path.Combine(Target, $".write-{Guid.NewGuid():N}.tmp");
        using var file = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
    }

    private async Task EnsureDirectoryAsync(Action<string> log, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var parent = Path.GetDirectoryName(Target)!;
        Directory.CreateDirectory(parent);
        CheckDirectory(parent);
        var exists = TryGetAttributes(Target, out _);
        if (exists)
        {
            CheckDirectory(Target);
            // A profile is one unit. Never merge cookies or databases into a newer login.
            if (Directory.EnumerateFileSystemEntries(Target).Any()) return;
        }

        if (Legacy is not null)
        {
            CheckDirectory(Path.GetDirectoryName(Legacy)!);
            if (TryGetAttributes(Legacy, out var attributes))
            {
                if (attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    // A previous installation may already point directly at the new directory.
                    var link = new DirectoryInfo(Legacy).LinkTarget;
                    if (link is null || !Path.TrimEndingDirectorySeparator(Path.GetFullPath(link, Path.GetDirectoryName(Legacy)!))
                            .Equals(Target, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("旧云游戏目录是链接，未跟随。请核对链接目标并保留原登录数据。");
                }
                else if (Directory.EnumerateFileSystemEntries(Legacy).Any())
                {
                    await ImportAsync(parent, exists, log, token).ConfigureAwait(false);
                    return;
                }
            }
        }
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(Target);
        CheckDirectory(Target);
    }

    private async Task ImportAsync(string parent, bool emptyTarget, Action<string> log, CancellationToken token)
    {
        var stage = Path.Combine(parent, $".cloudgame-import-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stage);
        try
        {
            await CopyDirectoryAsync(Legacy!, stage, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            // Directory.Move cannot replace another profile. Only remove a still-empty target.
            if (emptyTarget)
            {
                CheckDirectory(Target);
                Directory.Delete(Target, recursive: false);
            }
            Directory.Move(stage, Target);
        }
        catch
        {
            try { Directory.Delete(stage, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { log($"云游戏迁移临时目录未清理，重试时会忽略该目录（{stage}）。"); }
            throw;
        }
        log("已复制旧版云游戏浏览器数据，原目录保留。");
    }

    private static async Task CopyDirectoryAsync(string source, string target, CancellationToken token)
    {
        CheckDirectory(source);
        CheckDirectory(target);
        foreach (var entry in Directory.EnumerateFileSystemEntries(source))
        {
            token.ThrowIfCancellationRequested();
            var attributes = File.GetAttributes(entry);
            if (attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("旧云游戏数据中含有链接，已停止迁移并保留原件。");
            var dest = Path.Combine(target, Path.GetFileName(entry));
            if (attributes.HasFlag(FileAttributes.Directory))
            {
                Directory.CreateDirectory(dest);
                await CopyDirectoryAsync(entry, dest, token).ConfigureAwait(false);
            }
            else
            {
                using var input = new FileStream(entry, FileMode.Open, FileAccess.Read, FileShare.Read);
                using var output = new FileStream(dest, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                await input.CopyToAsync(output, token).ConfigureAwait(false);
            }
        }
    }

    private static void CheckDirectory(string path)
    {
        var attributes = File.GetAttributes(path);
        if (!attributes.HasFlag(FileAttributes.Directory) || attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException($"需要普通文件夹，请检查目录或链接（{path}）。");
    }

    private static bool TryGetAttributes(string path, out FileAttributes attributes)
    {
        try { attributes = File.GetAttributes(path); return true; }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        { attributes = default; return false; }
    }
}
