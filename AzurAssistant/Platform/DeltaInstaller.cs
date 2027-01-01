using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using AzurAssistant.Runtime;

namespace AzurAssistant.Platform;

internal sealed record RebuiltImage(long Size, string Sha256)
{
    internal bool Valid => Size is > 0 and <= 2_000_000_000 && DeltaOffer.ValidHash(Sha256);
}

internal sealed record DeltaSource(DeltaOffer Offer, Func<string, Action<UpdateDownloadProgress>, CancellationToken, Task> Download);

// Keep these file names and the minimum version in sync with RuntimeIssues in AzurAssistant.iss.
internal static class DeltaRuntime
{
    private static readonly string[] Libraries =
        ["msvcp140.dll", "msvcp140_1.dll", "vcruntime140.dll", "vcruntime140_1.dll"];
    private static readonly Version Minimum = new(14, 44, 0, 0);

    internal static bool Available() => Environment.Is64BitProcess && Check(name =>
    {
        var file = FileVersionInfo.GetVersionInfo(Path.Combine(Environment.SystemDirectory, name));
        return new Version(file.FileMajorPart, file.FileMinorPart, file.FileBuildPart, file.FilePrivatePart);
    });

    internal static bool Check(Func<string, Version?> readVersion)
    {
        try { return Libraries.All(name => readVersion(name) is { } version && version >= Minimum); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
            or System.ComponentModel.Win32Exception or NotSupportedException or System.Security.SecurityException)
        { return false; }
    }
}

// Rebuild the installer in the protected cache. Never patch a running installation.
internal sealed class DeltaPlan(AssistantRelease installed, string root, IProgress<string>? status,
    Func<CancellationToken, Task<DeltaSource>> resolve)
{
    private sealed record Block(long Offset, string Path, long Length, string Sha256);
    private sealed record Recipe(int Format, string Target, string FullSha256, string[] From,
        long ImageSize, string ImageSha256, Block[] Blocks);
    private static InvalidDataException BadPackage() => new("增量包与本地程序或目标版本不匹配。");

    internal async Task<RebuiltImage?> TryBuildAsync(AssistantRelease target, string directory, Func<bool> runtimeReady,
        Action<UpdateDownloadProgress> progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (installed.BuildNumber <= 0 || installed.ReleaseId != $"v{installed.ProductVersion}.{installed.BuildNumber}" ||
            target.ReleaseId != $"v{target.ProductVersion}.{target.BuildNumber}" || installed.CompareTo(target) >= 0)
            return null;
        if (!runtimeReady())
        {
            status?.Report("Visual C++ x64 运行库需要修复，正在下载完整包。");
            return null;
        }
        var zip = Path.Combine(directory, "delta.zip");
        var output = Path.Combine(directory, target.InstallerFile);
        try
        {
            var source = await resolve(token).ConfigureAwait(false);
            if (!source.Offer.ValidFor(target) || !source.Offer.From.Contains(installed.ReleaseId))
                return null;
            status?.Report("正在下载增量包…");
            await source.Download(zip, progress, token).ConfigureAwait(false);
            status?.Report("正在核对本地文件并重建安装包…");
            var image = await Task.Run(() => Build(target, zip, output + ".part", token), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            File.Delete(zip);
            File.Move(output + ".part", output);
            return image;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or JsonException or UnauthorizedAccessException
            or HttpRequestException or OperationCanceledException or ArgumentException or InvalidOperationException
            or FormatException or NotSupportedException or OverflowException or KeyNotFoundException or System.ComponentModel.Win32Exception)
        {
            token.ThrowIfCancellationRequested();
            // The caller owns this new directory under its package lock. Cancellation is handled by its journal.
            foreach (var file in new[] { zip + ".part", zip, output + ".part" })
            {
                UpdateCacheDirectory.CheckPath(file);
                File.Delete(file);
            }
            status?.Report("增量包不可用，已切换到完整包下载。");
            return null;
        }
    }

    private RebuiltImage Build(AssistantRelease target, string path, string output, CancellationToken token)
    {
        using var zip = ZipFile.OpenRead(path);
        if (zip.Entries.Count != 2 || zip.GetEntry("recipe.json") is not { Length: > 0 and <= 4_000_000 } metadata ||
            zip.GetEntry("data.bin") is not { } data) throw BadPackage();
        Recipe recipe;
        using (var reader = metadata.Open())
        {
            var bytes = new byte[(int)metadata.Length];
            reader.ReadExactly(bytes);
            if (reader.ReadByte() != -1) throw BadPackage();
            recipe = JsonSerializer.Deserialize<Recipe>(bytes) ?? throw BadPackage();
        }
        var image = new RebuiltImage(recipe.ImageSize, recipe.ImageSha256);
        if (recipe.Format != 1 || recipe.Target != target.ReleaseId || !image.Valid ||
            !string.Equals(recipe.FullSha256, target.InstallerSha256, StringComparison.OrdinalIgnoreCase) ||
            recipe.From is not { Length: > 0 and <= 16 } || !recipe.From.Contains(installed.ReleaseId) ||
            recipe.Blocks is not { Length: > 0 and <= 8192 }) throw BadPackage();

        var inventory = Path.Combine(root, "payload-files.txt");
        UpdateCacheDirectory.CheckPath(inventory);
        if (new FileInfo(inventory).Length is <= 0 or > 4_000_000) throw BadPackage();
        var managed = File.ReadLines(inventory).Select(p => p.Replace('\\', '/')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        long end = 0, reused = 0;
        foreach (var block in recipe.Blocks)
        {
            if (block is null || block.Offset < end || block.Length <= 0 || block.Length > image.Size - block.Offset ||
                !DeltaOffer.ValidHash(block.Sha256) || !SafeFile(block.Path, managed)) throw BadPackage();
            end = block.Offset + block.Length;
            reused += block.Length;
        }
        if (image.Size - reused != data.Length) throw BadPackage();
        var drive = new DriveInfo(Path.GetPathRoot(output)!);
        if (drive.AvailableFreeSpace < image.Size + 16 * 1024 * 1024) throw new IOException("更新缓存空间不足。");

        using var literal = data.Open();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(131072);
        try
        {
            using var destination = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            void Copy(Stream input, long length, IncrementalHash? fileHash = null)
            {
                while (length > 0)
                {
                    token.ThrowIfCancellationRequested();
                    int count = input.Read(buffer, 0, (int)Math.Min(length, buffer.Length));
                    if (count == 0) throw BadPackage();
                    fileHash?.AppendData(buffer, 0, count);
                    hash.AppendData(buffer, 0, count);
                    destination.Write(buffer, 0, count);
                    length -= count;
                }
            }

            using var fileHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var block in recipe.Blocks)
            {
                token.ThrowIfCancellationRequested();
                Copy(literal, block.Offset - destination.Position);
                var source = Path.Combine(root, block.Path);
                UpdateCacheDirectory.CheckPath(source);
                using var file = File.OpenRead(source);
                if (file.Length != block.Length) throw BadPackage();
                Copy(file, block.Length, fileHash);
                if (!Convert.ToHexString(fileHash.GetHashAndReset()).Equals(block.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw BadPackage();
            }
            Copy(literal, image.Size - destination.Position);
            if (literal.ReadByte() != -1 || !Convert.ToHexString(hash.GetHashAndReset()).Equals(image.Sha256, StringComparison.OrdinalIgnoreCase))
                throw BadPackage();
            destination.Flush(true);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }

        if (!AssistantInstaller.SupportsAutomaticInstall(output)) throw BadPackage();
        return image;
    }

    private static bool SafeFile(string? path, HashSet<string> managed)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 512 || !managed.Contains(path) ||
            path.Contains('\\') || path.Contains(':') || Path.IsPathRooted(path)) return false;
        var parts = path.Split('/');
        if (parts.Any(p => p.Length == 0 || p.EndsWith('.') || p.EndsWith(' ') || p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
            return false;
        return parts[0].ToLowerInvariant() is not ("logs" or "reports" or "routes" or "data" or "combat-templates" or
            "cloudgame-data" or "update-packages" or "settings.json" or "commissions.json" or "weekly-progress.json" or "update-state.json");
    }
}
