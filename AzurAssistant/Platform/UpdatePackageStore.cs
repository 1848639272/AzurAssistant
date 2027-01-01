using System.IO;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using AzurAssistant.Runtime;

namespace AzurAssistant.Platform;

public sealed record UpdateDownloadProgress(long BytesReceived, long TotalBytes, double BytesPerSecond);
public sealed record PendingUpdatePackage(AssistantRelease Release, string InstallerPath)
{
    public bool Rebuilt { get; init; }
}

/// <summary>Owns verified installers. Its journal records only locally created package directories.</summary>
public sealed class UpdatePackageStore
{
    private const string Format = "AzurAssistant.UpdatePackages/1";
    private readonly string _root;
    private readonly bool _protected;
    internal Func<bool> RuntimeReady { get; init; } = DeltaRuntime.Available;
    private string JournalPath => Path.Combine(_root, "package-state.json");

    public UpdatePackageStore(string? directory = null, string? installDirectory = null)
        : this(directory ?? InstallationDirectory(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "AzurAssistant Update Cache"), installDirectory ?? AppContext.BaseDirectory), directory is null)
    {
    }

    internal UpdatePackageStore(string directory, bool enforcePermissions)
    {
        _protected = enforcePermissions;
        _root = Path.GetFullPath(directory);
    }

    internal static string InstallationDirectory(string cacheRoot, string installDirectory)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User?.Value ?? throw new UnauthorizedAccessException("无法识别当前 Windows 用户。");
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDirectory)).Replace('/', '\\');
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) path = @"\\" + path[8..];
        else if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) path = path[4..];
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())));
        return Path.Combine(cacheRoot, sid, key);
    }

    private sealed record Entry(Guid Id, AssistantRelease Release, bool Downloading = false, RebuiltImage? Image = null);
    private sealed record Journal(string Format, Entry? Active, Entry? Incoming, Entry[] Cleanup);
    private static Journal Empty => new(Format, null, null, []);

    public async Task<PendingUpdatePackage?> ReadPendingAsync(CancellationToken token = default) =>
        (await InspectAsync(null, token).ConfigureAwait(false)).Package;

    // Only an explicit install of the same unsuitable rebuilt file authorizes a replacement download.
    // A missing journal entry or a concurrent replacement must never start another download.
    internal async Task<(PendingUpdatePackage? Package, bool RetryFull)> InspectAsync(
        PendingUpdatePackage? expected, CancellationToken token)
    {
        using var gate = await LockAsync(false, token).ConfigureAwait(false);
        if (gate is null) return default;
        var state = Recover(Load());
        if (state.Active is not { } active) return default;
        var installingImage = active.Image is not null && Matches(active, expected);
        if (await ValidAsync(active, token).ConfigureAwait(false) && (!installingImage || RuntimeReady()))
            return (Package(active), false);
        Retire(state, active);
        return (null, installingImage);
    }

    public Task<PendingUpdatePackage> DownloadAsync(GitHubReleaseClient client, AvailableUpdate update,
        IProgress<UpdateDownloadProgress>? progress, CancellationToken token, PendingUpdatePackage? replace = null)
        => DownloadAsync(update, client.DownloadFileAsync, progress, token, replace);

    internal Task<PendingUpdatePackage> DownloadPreferredAsync(GitHubReleaseClient client, AvailableUpdate update,
        AssistantRelease installed, string root, IProgress<UpdateDownloadProgress>? progress, IProgress<string>? status,
        CancellationToken token, PendingUpdatePackage? replace = null)
        => DownloadAsync(update, client.DownloadFileAsync, progress, token, replace,
            update.Delta is { } offer ? new DeltaPlan(installed, root, status, _ => Task.FromResult(
                new DeltaSource(offer, (path, report, ct) => client.DownloadDeltaAsync(update, offer, path, report, ct)))) : null);

    internal async Task<PendingUpdatePackage> DownloadAsync(AvailableUpdate update,
        Func<AvailableUpdate, string, Action<UpdateDownloadProgress>?, CancellationToken, Task<string>> download,
        IProgress<UpdateDownloadProgress>? progress, CancellationToken token, PendingUpdatePackage? replace = null, DeltaPlan? delta = null)
    {
        update.Release.Validate(installer: true);
        using var gate = await LockAsync(true, token).ConfigureAwait(false);
        var state = Recover(Load());
        if (state.Active is { } old)
        {
            if (SameRelease(old.Release, update.Release))
            {
                if (await ValidAsync(old, token).ConfigureAwait(false) && (old.Image is null || RuntimeReady()))
                {
                    progress?.Report(new(old.Release.InstallerSize, old.Release.InstallerSize, 0));
                    return Package(old);
                }
                Retire(state, old);
                state = Load();
            }
            else if (!Matches(old, replace) || update.Release.CompareTo(old.Release) < 0)
                throw new IOException("待安装包已经改变，请重新检查更新。");
        }
        else if (replace is not null)
            throw new IOException("原待安装包已经移除，请重新检查更新。");

        var added = new Entry(Guid.NewGuid(), update.Release);
        var folder = Folder(added);
        if (Directory.Exists(folder) || File.Exists(folder)) throw new IOException("更新缓存目录发生冲突，请重试。");
        var staging = state with { Incoming = added with { Downloading = true } };
        Save(staging);
        try
        {
            Directory.CreateDirectory(folder);
            var image = delta is null ? null : await delta.TryBuildAsync(update.Release, folder, RuntimeReady,
                p => progress?.Report(p), token).ConfigureAwait(false);
            if (image is null)
                await download(update, folder, p => progress?.Report(p), token).ConfigureAwait(false);
            else added = added with { Image = image };
            token.ThrowIfCancellationRequested();
            var cleanup = state.Active is null ? state.Cleanup : [.. state.Cleanup, state.Active];
            var completed = new Journal(Format, added, null, cleanup);
            Save(completed);
        }
        catch
        {
            Recover(staging);
            throw;
        }
        // The new pointer is durable. A locked retired installer is retried by the next cache operation.
        Recover(Load());
        return Package(added);
    }

    public async Task<bool> DeleteAsync(PendingUpdatePackage package, CancellationToken token = default)
    {
        using var gate = await LockAsync(false, token).ConfigureAwait(false);
        if (gate is null) return false;
        var state = Recover(Load());
        if (state.Active is not { } active || !Matches(active, package)) return false;
        Retire(state, active);
        return true;
    }

    public async Task<bool> CleanupInstalledAsync(AssistantRelease installed, CancellationToken token = default)
    {
        installed.Validate();
        using var gate = await LockAsync(false, token).ConfigureAwait(false);
        if (gate is null) return false;
        var state = Recover(Load());
        var removed = state.Active is { } active && active.Release.CompareTo(installed) <= 0;
        if (removed) state = Retire(state, state.Active!);
        // The previous installer can still be running while launching its replacement.
        // Keep the journal across cancellation, failed deletion and subsequent restarts.
        for (var attempt = 0; attempt < 5 && state.Cleanup.Any(p => p.Release.CompareTo(installed) <= 0); attempt++)
        {
            await Task.Delay(150 << attempt, token).ConfigureAwait(false);
            state = Recover(state);
        }
        return removed;
    }

    private Journal Retire(Journal state, Entry entry)
    {
        var next = state with { Active = null, Cleanup = [.. state.Cleanup, entry] };
        Save(next);
        return Recover(next);
    }

    private string Folder(Entry entry) => Path.Combine(_root, "package-" + entry.Id.ToString("N"));
    private PendingUpdatePackage Package(Entry entry) => new(entry.Release, Path.Combine(Folder(entry), entry.Release.InstallerFile))
        { Rebuilt = entry.Image is not null };
    private bool Matches(Entry entry, PendingUpdatePackage? supplied) => supplied is not null
        && string.Equals(Package(entry).InstallerPath, supplied.InstallerPath, StringComparison.OrdinalIgnoreCase)
        && SameRelease(entry.Release, supplied.Release);
    private static bool SameRelease(AssistantRelease left, AssistantRelease right) =>
        left with { InstallerSha256 = "" } == right with { InstallerSha256 = "" }
        && string.Equals(left.InstallerSha256, right.InstallerSha256, StringComparison.OrdinalIgnoreCase);

    private async Task<bool> ValidAsync(Entry entry, CancellationToken token)
    {
        var path = Package(entry).InstallerPath;
        UpdateCacheDirectory.CheckPath(path);
        if (_protected)
        {
            UpdateCacheDirectory.CheckChild(new DirectoryInfo(Folder(entry)));
            UpdateCacheDirectory.CheckChild(new FileInfo(path));
        }
        try
        {
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 131_072,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (file.Length != (entry.Image?.Size ?? entry.Release.InstallerSize)) return false;
            var digest = await SHA256.HashDataAsync(file, token).ConfigureAwait(false);
            return Convert.ToHexString(digest).Equals(entry.Image?.Sha256 ?? entry.Release.InstallerSha256, StringComparison.OrdinalIgnoreCase);
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private async Task<FileStream?> LockAsync(bool create, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        UpdateCacheDirectory.CheckPath(_root);
        if (!create && !Directory.Exists(_root)) return null;
        if (_protected) UpdateCacheDirectory.EnsureProtected(_root);
        else Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "package-store.lock");
        UpdateCacheDirectory.CheckPath(path);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33)
            { await Task.Delay(100, token).ConfigureAwait(false); }
        }
    }

    private Journal Load()
    {
        UpdateCacheDirectory.CheckPath(JournalPath);
        if (!File.Exists(JournalPath)) return Empty;
        if (_protected) UpdateCacheDirectory.CheckChild(new FileInfo(JournalPath));
        using var file = File.OpenRead(JournalPath);
        if (file.Length is <= 0 or > 512_000) throw new InvalidDataException("更新缓存记录大小无效。");
        var state = JsonSerializer.Deserialize<Journal>(file);
        if (state?.Format != Format || state.Cleanup is null) throw new InvalidDataException("更新缓存记录格式无效。");
        var ids = new HashSet<Guid>();
        foreach (var entry in state.Cleanup.Append(state.Active).Append(state.Incoming))
        {
            if (entry is null) continue;
            if (entry.Id == Guid.Empty || !ids.Add(entry.Id) || entry.Release is null)
                throw new InvalidDataException("更新缓存记录包含无效安装包。");
            entry.Release.Validate(installer: true);
            if (entry.Image is { } image && !image.Valid) throw new InvalidDataException("重建包记录无效。");
        }
        if (state.Cleanup.Any(entry => entry is null)) throw new InvalidDataException("更新清理记录无效。");
        return state;
    }

    private void Save(Journal state)
    {
        var temporary = Path.Combine(_root, "state-" + Guid.NewGuid().ToString("N") + ".tmp");
        var created = false;
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                JsonSerializer.Serialize(file, state);
                file.Flush(true);
            }
            File.Move(temporary, JournalPath, true);
            created = false;
        }
        finally { if (created) File.Delete(temporary); }
    }

    private Journal Recover(Journal state)
    {
        if (state.Incoming is null && state.Cleanup.Length == 0) return state;
        var obsolete = state.Incoming is null ? state.Cleanup : [.. state.Cleanup, state.Incoming];
        var retained = new List<Entry>();
        foreach (var entry in obsolete)
        {
            try { RemoveFiles(entry); }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33) { retained.Add(entry); }
            catch (UnauthorizedAccessException) { retained.Add(entry); }
        }
        if (state.Incoming is null && retained.Count == obsolete.Length) return state;
        var recovered = state with { Incoming = null, Cleanup = retained.ToArray() };
        Save(recovered);
        return recovered;
    }

    private void RemoveFiles(Entry entry)
    {
        var folder = Folder(entry);
        var path = Package(entry).InstallerPath;
        UpdateCacheDirectory.CheckPath(folder);
        if (!Directory.Exists(folder)) return;
        if (entry.Downloading)
        {
            UpdateCacheDirectory.CheckPath(path + ".part");
            File.Delete(path + ".part");
            foreach (var name in new[] { "delta.zip.part", "delta.zip" })
            {
                var partial = Path.Combine(folder, name);
                UpdateCacheDirectory.CheckPath(partial);
                File.Delete(partial);
            }
        }
        UpdateCacheDirectory.CheckPath(path);
        File.Delete(path);
        // A user may have placed another file here. Never recursively remove package directories.
        if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
    }
}
