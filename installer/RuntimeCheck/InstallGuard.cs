using System.IO;
using AzurAssistant.Platform;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Xml.Linq;

// Setup owns the temporary state. Only installations with an active logon task need a rollback copy.
internal sealed class InstallGuard(string root, string host, string work,
    Func<InstallGuard.Registration[]> read, Action<LoginTask> update, Action<string> validate,
    string account)
{
    internal sealed record Registration(string Sid, LoginTask Task);
    private sealed record Plan(string Root, string Host, Registration[] Tasks);
    private sealed record FileEntry(string Relative, string Hash);
    private const string Standard = "AzurAssistant.exe", Compatible = "AzurAssistant-compat.exe";
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    private string State => Path.Combine(work, "upgrade.json");
    private string Journal => Path.Combine(work, "rollback.txt");
    private string Target(string name) => Path.Combine(root, name);
    private static bool IsHost(string name) => name is Standard or Compatible;

    internal static InstallGuard Open(string root, string host)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new InvalidOperationException("无法确认 Windows 账户。");
        var tasks = new WindowsLoginTasks(user);
        return new(root, host, AppContext.BaseDirectory, () => ReadDirectory(root), task =>
        {
            if (!ProcessPrivileges.IsShellUser()) throw new IOException("请使用当前登录账户更新。");
            tasks.Write(task, update: true);
        }, LoginProgramDirectory.Validate, user.Value);
    }

    // Include hidden tasks and other accounts sharing this installation. Never modify another account.
    private static Registration[] ReadDirectory(string root)
    {
        dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true)!)!;
        service.Connect();
        dynamic tasks = service.GetFolder(@"\").GetTasks(1);
        var result = new List<Registration>();
        for (var i = 1; i <= (int)tasks.Count; i++)
        {
            dynamic registered = tasks[i];
            string name = registered.Name;
            const string prefix = "AzurAssistant-Login-";
            if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            string xml = registered.Xml;
            var parsed = ParseForDirectory(root, name[prefix.Length..], xml);
            if (parsed != null) result.Add(parsed);
        }
        return result.OrderBy(t => t.Sid, StringComparer.Ordinal).ToArray();
    }

    internal static Registration? ParseForDirectory(string root, string sid, string xml)
    {
        var actions = XElement.Parse(xml).Descendants().Where(x => x.Name.LocalName is "Command" or "WorkingDirectory");
        if (!actions.Any(x =>
        {
            var path = x.Value.Trim('"');
            if (!Path.IsPathFullyQualified(path)) return false;
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            return Paths.Equals(root, x.Name.LocalName == "Command" ? Path.GetDirectoryName(full) : full);
        })) return null;
        return new(sid, new WindowsLoginTasks(new SecurityIdentifier(sid)).Parse(xml));
    }

    private FileEntry[] Inventory() => File.ReadAllLines(Path.Combine(work, "RuntimeCheck.payload"))
        .Select(line => new FileEntry(line[65..], line[..64])).ToArray();

    private static void CheckFile(string file, string hash)
    {
        using var stream = File.OpenRead(file);
        if (Convert.ToHexString(SHA256.HashData(stream)) != hash)
            throw new InvalidDataException($"安装文件校验失败：{Path.GetFileName(file)}");
    }

    // Do not follow a directory junction or symbolic link while replacing the packaged files.
    private void CheckPaths(FileEntry[] files)
    {
        if (files.Length == 0 || !Path.IsPathFullyQualified(root) || !Paths.Equals(root, Path.GetFullPath(root)) ||
            Path.GetDirectoryName(root) is null) throw new IOException("安装目录无效。");
        var checkedPaths = new HashSet<string>(Paths);
        foreach (var file in files)
        {
            var path = Target(file.Relative);
            if (!Paths.Equals(path, Path.GetFullPath(path)) || Path.IsPathRooted(file.Relative))
                throw new IOException("安装文件名无效。");
            for (string? item = path; item != null && checkedPaths.Add(item); item = Path.GetDirectoryName(item))
            {
                try
                {
                    if (File.GetAttributes(item).HasFlag(FileAttributes.ReparsePoint))
                        throw new IOException("安装路径包含目录联接或符号链接。");
                }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
            }
        }
    }

    internal int Prepare()
    {
        Registration[] before;
        try { before = read(); }
        catch (Exception error) { Console.Error.WriteLine(error.Message); return 5; }
        var active = before.Where(t => t.Task.Enabled).ToArray();
        if (active.Length > 0)
        {
            try
            {
                validate(active[0].Task.Executable);
                if (active.Any(t => !File.Exists(t.Task.Executable))) return 6;
            }
            catch (Exception error) { Console.Error.WriteLine(error.Message); return 6; }
        }
        CheckPaths(Inventory());
        // A fresh directory may support opt-in later. Never change an existing directory's permissions.
        if (active.Length == 0 && !Directory.Exists(root))
        {
            try { LoginProgramDirectory.PrepareInstall(root, create: true); }
            catch (Exception error) when (error is UnauthorizedAccessException or IOException or NotSupportedException)
            {
                // Ordinary installation only needs the installer's writable-directory probe.
            }
        }
        File.WriteAllText(State, JsonSerializer.Serialize(new Plan(root, host, before)));
        return active.Length == 0 ? 0 : 10;
    }

    private Registration[] Original()
    {
        var saved = JsonSerializer.Deserialize<Plan>(File.ReadAllText(State));
        if (saved == null || !Paths.Equals(saved.Root, root) || saved.Host != host)
            throw new IOException("安装目标发生变化。");
        return saved.Tasks;
    }

    private void Confirm(Registration[] expected)
    {
        if (!read().SequenceEqual(expected)) throw new IOException("安装期间登录任务发生变化。");
    }

    private Registration[] Updated(Registration[] original) => original.Select(t =>
        t.Sid == account && t.Task.Enabled && !Paths.Equals(t.Task.Executable, Target(host))
            ? new Registration(account, new LoginTask(Target(host))) : t).ToArray();

    // Move the launchers first, so a login during installation cannot load a partial update.
    internal void Begin()
    {
        var original = Original();
        Confirm(original);
        validate(original.First(t => t.Task.Enabled).Task.Executable);
        var backup = Target(".upgrade-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(backup);
        var files = Inventory().OrderByDescending(f => IsHost(f.Relative)).ToArray();
        var existing = files.Where(f => File.Exists(Target(f.Relative))).ToArray();
        File.WriteAllLines(Journal, new[] { backup }.Concat(existing.Select(f => f.Relative)));
        foreach (var file in existing)
        {
            var dest = Path.Combine(backup, file.Relative);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Move(Target(file.Relative), dest);
        }
        File.WriteAllText(Path.Combine(work, "backup.complete"), "");
    }

    internal void Verify()
    {
        var original = Original();
        bool strict = original.Any(t => t.Task.Enabled);
        var files = Inventory();
        CheckPaths(files);
        foreach (var file in files)
            CheckFile(strict && IsHost(file.Relative) ? Path.Combine(work, "hosts", file.Relative) : Target(file.Relative), file.Hash);
        Confirm(original);
        if (!strict) return;

        var pending = Updated(original);
        // Check all dependencies and inherited permissions before exposing either launcher.
        validate(Target("AzurAssistant.dll"));
        foreach (var file in files.Where(f => IsHost(f.Relative)))
            File.Copy(Path.Combine(work, "hosts", file.Relative), Target(file.Relative));
        validate(Target(host));
        if (!pending.SequenceEqual(original))
        {
            Confirm(original);
            update(new LoginTask(Target(host)));
        }
        Confirm(pending);
    }

    internal void Finish(bool rollback)
    {
        if (!File.Exists(Journal)) return;
        var original = Original();
        var lines = File.ReadAllLines(Journal);
        var backup = lines[0];
        if (!Paths.Equals(Path.GetDirectoryName(backup), root) ||
            !Path.GetFileName(backup).StartsWith(".upgrade-", StringComparison.Ordinal) ||
            !Guid.TryParseExact(Path.GetFileName(backup)[".upgrade-".Length..], "N", out _) ||
            File.GetAttributes(backup).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("备份路径异常。");
        var existing = lines.Skip(1).ToHashSet(Paths);
        bool complete = File.Exists(Path.Combine(work, "backup.complete"));
        var files = Inventory();
        CheckPaths(files);
        CheckPaths(files.Select(f => new FileEntry(Path.Combine(Path.GetFileName(backup), f.Relative), f.Hash)).ToArray());
        foreach (var file in files.OrderBy(f => IsHost(f.Relative)))
        {
            var source = Path.Combine(backup, file.Relative);
            var path = Target(file.Relative);
            if (existing.Contains(file.Relative))
            {
                if (File.Exists(source))
                {
                    if (rollback) File.Move(source, path, overwrite: true);
                    else File.Delete(source);
                }
                else if (rollback && complete) throw new IOException("缺少备份文件。");
            }
            else if (rollback && complete && File.Exists(path))
            {
                // Only remove files declared by this package that did not exist before Begin.
                File.Delete(path);
            }
        }
        if (rollback)
        {
            var now = read();
            if (!now.SequenceEqual(original) && now.SequenceEqual(Updated(original)))
                update(original.Single(t => t.Sid == account).Task);
            Confirm(original);
            validate(original.First(t => t.Task.Enabled).Task.Executable);
        }
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = false,
            AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var subdir in Directory.EnumerateDirectories(backup, "*", options)
                     .OrderByDescending(x => x.Length))
            Directory.Delete(subdir);
        Directory.Delete(backup);
        File.Delete(Journal);
    }
}
