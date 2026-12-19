using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Text;

namespace AzurAssistant.Platform;

// The scheduled process loads managed and native libraries before any application-level checks can run.
internal sealed class LoginDirectoryPermissionsException(string path) :
    UnauthorizedAccessException($"程序或上级目录的所有者或写入权限不符合开机自启动要求。检查位置：{path}");

internal static class LoginProgramDirectory
{
    private const string Administrators = "S-1-5-32-544", LocalSystem = "S-1-5-18";
    private const string TrustedInstaller = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
    private const int GenericWriteOrAll = 0x50000000;
    private const string ProgramAcl = "O:BAG:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;FRFX;;;BU)";

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint QueryDosDevice(string device, StringBuilder target, int capacity);

    internal static bool MayRepair(Exception error, bool installed) =>
        installed && error is LoginDirectoryPermissionsException;

    private static DirectoryInfo Local(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith('\\') || path.Contains('%')
            || path.Contains("$(", StringComparison.Ordinal) || path.Length <= 3 || path[1] != ':'
            || path.AsSpan(2).Contains(':') || path != Path.GetFullPath(path)
            || path.Split('\\').Any(part => part.EndsWith(' ') || part.EndsWith('.')))
            throw new IOException("开机自启动需要本地固定磁盘上的独立程序目录。");
        var device = new StringBuilder(1024);
        var drive = new DriveInfo(path[..2]);
        if (drive.DriveType != DriveType.Fixed || drive.DriveFormat is not ("NTFS" or "ReFS") ||
            QueryDosDevice(path[..2], device, device.Capacity) == 0 ||
            !device.ToString().StartsWith(@"\Device\HarddiskVolume", StringComparison.OrdinalIgnoreCase))
            throw new IOException("开机自启动需要支持权限保护的本地固定磁盘。");
        return new DirectoryInfo(path);
    }

    internal static void Validate(string executable)
    {
        var root = Local(Path.GetDirectoryName(executable) ?? "");
        var unsafePath = CheckParents(root);
        if (!Check(root, false)) unsafePath ??= root.FullName;
        foreach (var required in new[] { executable, Path.Combine(root.FullName, "AzurAssistant.dll"),
            Path.Combine(root.FullName, "AzurAssistant.deps.json"), Path.Combine(root.FullName, "AzurAssistant.runtimeconfig.json") })
        {
            if ((File.GetAttributes(required) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new IOException($"助手文件路径异常：{Path.GetFileName(required)}");
        }
        var pending = new Stack<DirectoryInfo>();
        pending.Push(root);
        while (pending.TryPop(out var next))
        {
            foreach (var entry in next.EnumerateFileSystemInfos())
            {
                if (!Check(entry, false)) unsafePath ??= entry.FullName;
                if (entry is DirectoryInfo child) pending.Push(child);
            }
        }
        // A missing file, junction or unreadable descriptor takes priority over a repairable ACL.
        if (unsafePath is not null) throw new LoginDirectoryPermissionsException(unsafePath);
    }

    private static string? CheckParents(DirectoryInfo root)
    {
        string? issue = null;
        for (var parent = root.Parent; parent is not null; parent = parent.Parent)
            if (!Check(parent, true)) issue ??= parent.FullName;
        return issue;
    }

    private static bool Check(FileSystemInfo item, bool ancestor)
    {
        if (File.GetAttributes(item.FullName).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException($"开机自启动不支持目录联接或符号链接：{item.FullName}");
        const AccessControlSections parts = AccessControlSections.Owner | AccessControlSections.Access;
        FileSystemSecurity access = item is DirectoryInfo folder
            ? folder.GetAccessControl(parts) : ((FileInfo)item).GetAccessControl(parts);
        return IsProtected(new RawSecurityDescriptor(access.GetSecurityDescriptorBinaryForm(), 0), ancestor,
            item is DirectoryInfo { Parent: null });
    }

    internal static string ChooseTarget(IEnumerable<string> candidates, Func<string, bool> eligible) =>
        candidates.FirstOrDefault(eligible) ?? throw new IOException("未找到受保护的新安装位置，请检查磁盘与目录权限。");

    internal static string RepairTarget(string original)
    {
        var volume = Local(original).Root.FullName;
        var program = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        return ChooseTarget(new[] { volume, program }.SelectMany(parent => new[] {
            Path.Combine(parent, "AzurAssistant"), Path.Combine(parent, "AzurAssistant-Login"),
            Path.Combine(parent, "AzurAssistant-" + Guid.NewGuid().ToString("N")[..8]) }), CanCreate);
    }

    private static bool CanCreate(string path)
    {
        try
        {
            var dir = Local(path);
            if (CheckParents(dir) != null) return false;
            try { File.GetAttributes(path); return false; }
            catch (FileNotFoundException) { return true; }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    // Apply the private DACL at creation. Never change an existing directory or a parent.
    internal static void PrepareInstall(string path, bool create)
    {
        var root = Local(path);
        if (root.Parent is null || !root.Parent.Exists)
            throw new LoginDirectoryPermissionsException(root.Parent?.FullName ?? path);
        if (CheckParents(root) is { } parent) throw new LoginDirectoryPermissionsException(parent);
        if (!root.Exists)
        {
            if (create) CreateProtected(path);
            return;
        }
        if (!Check(root, false) || root.EnumerateFileSystemInfos().Any())
            throw new LoginDirectoryPermissionsException(path);
    }

    internal static void CreateProtected(string path)
    {
        var dir = Local(path);
        if (CheckParents(dir) is { } parent) throw new LoginDirectoryPermissionsException(parent);
        if (!CanCreate(path)) throw new IOException($"安装目录已存在或无法创建：{path}");
        var security = new DirectorySecurity();
        security.SetSecurityDescriptorSddlForm(ProgramAcl);
        dir.Create(security);
        if (!Check(dir, false) || dir.EnumerateFileSystemInfos().Any())
            throw new IOException("创建的程序专用目录未通过权限或空目录检查。");
    }

    internal const string RepairReceipt = ".login-repair";

    internal static void VerifyRepair(string path, string installer, bool installed = false)
    {
        var dir = Local(path);
        if (CheckParents(dir) != null || !Check(dir, false) || !Check(new FileInfo(installer), false))
            throw new IOException("修复目录不受保护。");
        var receipt = Path.Combine(path, RepairReceipt);
        if (!Check(new FileInfo(receipt), false)) throw new IOException("修复请求不受保护。");
        var parts = File.ReadAllLines(receipt);
        using var user = System.Security.Principal.WindowsIdentity.GetCurrent();
        if (parts.Length != 4 || parts[0] != user.User?.Value ||
            !string.Equals(path, parts[3], StringComparison.OrdinalIgnoreCase) ||
            !System.Text.RegularExpressions.Regex.IsMatch(parts[1], @"\AAzurAssistant-[A-Za-z0-9_.-]+-setup\.exe\z") ||
            !string.Equals(Path.Combine(path, parts[1]), installer, StringComparison.OrdinalIgnoreCase) ||
            (!installed && dir.EnumerateFileSystemInfos().Count() != 2))
            throw new IOException("修复路径、账户或文件已改变。");
        using var file = File.OpenRead(installer);
        if (!Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(file)).Equals(parts[2], StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("修复安装包校验失败。");
    }

    internal static void CleanupRepair(string path)
    {
        var receipt = Path.Combine(path, RepairReceipt);
        if (!File.Exists(receipt)) return;
        Validate(Path.Combine(path, "AzurAssistant.exe"));
        var parts = File.ReadAllLines(receipt);
        if (parts.Length != 4 || !string.Equals(path, parts[3], StringComparison.OrdinalIgnoreCase) ||
            !System.Text.RegularExpressions.Regex.IsMatch(parts[1], @"\AAzurAssistant-[A-Za-z0-9_.-]+-setup\.exe\z")) return;
        var setup = Path.Combine(path, parts[1]);
        if (File.Exists(setup))
        {
            using (var stream = File.OpenRead(setup))
                if (!Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream)).Equals(parts[2], StringComparison.OrdinalIgnoreCase)) return;
            File.Delete(setup);
        }
        File.Delete(receipt);
    }

    internal static bool IsProtected(RawSecurityDescriptor acl, bool ancestor, bool volumeRoot = false)
    {
        if (acl.Owner?.Value is not (Administrators or LocalSystem or TrustedInstaller) ||
            acl.DiscretionaryAcl is null || !acl.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclPresent)) return false;
        // Creating an unrelated sibling is harmless. Renaming the directory or replacing any child isn't.
        var unsafeRights = FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership |
            FileSystemRights.DeleteSubdirectoriesAndFiles;
        if (!volumeRoot) unsafeRights |= FileSystemRights.Delete;
        if (!ancestor) unsafeRights |= FileSystemRights.Write;
        foreach (GenericAce ace in acl.DiscretionaryAcl)
        {
            if (ace.AceFlags.HasFlag(AceFlags.InheritOnly)) continue;
            if (ace is not QualifiedAce rule) return false;
            if (rule.AceQualifier == AceQualifier.AccessDenied) continue;
            if (rule.SecurityIdentifier.Value is Administrators or LocalSystem or TrustedInstaller) continue;
            if ((rule.AccessMask & (GenericWriteOrAll | (int)unsafeRights)) != 0) return false;
        }
        return true;
    }
}
