using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Text;

namespace AzurAssistant.Platform;

// The scheduled process loads managed and native libraries before any application-level checks can run.
internal static class LoginProgramDirectory
{
    private const string Administrators = "S-1-5-32-544", LocalSystem = "S-1-5-18";
    private const string TrustedInstaller = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
    private const int GenericWriteOrAll = 0x50000000;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint QueryDosDevice(string device, StringBuilder target, int capacity);

    internal static void Validate(string executable)
    {
        var directory = Path.GetDirectoryName(executable)!;
        if (!Path.IsPathFullyQualified(executable) || executable.StartsWith('\\') || executable.Contains('%')
            || executable.Contains("$(", StringComparison.Ordinal) || directory.Length <= 3)
            throw new IOException("开机自启动需要本地固定磁盘上的独立程序目录。");
        var device = new StringBuilder(512);
        if (new DriveInfo(directory[..2]).DriveType != DriveType.Fixed ||
            QueryDosDevice(directory[..2], device, device.Capacity) == 0 ||
            !device.ToString().StartsWith(@"\Device\HarddiskVolume", StringComparison.OrdinalIgnoreCase))
            throw new IOException("开机自启动不支持网络盘、可移动盘或映射路径。");

        var root = new DirectoryInfo(directory);
        for (var parent = root.Parent; parent != null; parent = parent.Parent)
            Check(parent, ancestor: true);
        Check(root, ancestor: false);
        foreach (var required in new[] { executable, Path.Combine(directory, "AzurAssistant.dll"),
            Path.Combine(directory, "AzurAssistant.deps.json"), Path.Combine(directory, "AzurAssistant.runtimeconfig.json") })
            if (!File.Exists(required)) throw new IOException($"助手文件缺失，请修复安装：{Path.GetFileName(required)}");
        var pending = new Stack<DirectoryInfo>();
        pending.Push(root);
        while (pending.TryPop(out var next))
        {
            foreach (var entry in next.EnumerateFileSystemInfos())
            {
                Check(entry, ancestor: false);
                if (entry is DirectoryInfo child) pending.Push(child);
            }
        }
    }

    private static void Check(FileSystemInfo item, bool ancestor)
    {
        if (item.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException($"开机自启动不支持目录联接或符号链接：{item.FullName}");
        const AccessControlSections parts = AccessControlSections.Owner | AccessControlSections.Access;
        FileSystemSecurity access = item is DirectoryInfo folder
            ? folder.GetAccessControl(parts) : ((FileInfo)item).GetAccessControl(parts);
        if (!IsProtected(new RawSecurityDescriptor(access.GetSecurityDescriptorBinaryForm(), 0), ancestor,
            item is DirectoryInfo { Parent: null }))
            throw new UnauthorizedAccessException($"程序或上级目录允许普通用户更改。请安装到受保护的 Program Files 目录后重试。检查位置：{item.FullName}");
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
