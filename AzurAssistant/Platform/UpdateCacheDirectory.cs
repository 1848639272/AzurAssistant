using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;

namespace AzurAssistant.Platform;

internal static class UpdateCacheDirectory
{
    private static readonly SecurityIdentifier Administrators = new("S-1-5-32-544");
    private static readonly SecurityIdentifier SystemAccount = new("S-1-5-18");
    private static readonly SecurityIdentifier OwnerRights = new("S-1-3-4");

    internal static void EnsureProtected(string instanceRoot)
    {
        // Program Files supplies the trusted parent. Owner Rights also restricts the implicit
        // WRITE_DAC right on children created by a token whose default owner is the interactive user.
        var policy = CreatePolicy();
        var instance = new DirectoryInfo(instanceRoot);
        var user = instance.Parent!;
        foreach (var dir in new[] { user.Parent!, user, instance })
        {
            CheckPath(dir.FullName);
            if (!dir.Exists) dir.Create(policy);
            CheckPath(dir.FullName);
            var acl = dir.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
            if (!IsTrusted(acl))
                throw new UnauthorizedAccessException("更新缓存目录未具有预期的管理员写入权限。");
        }
    }

    internal static DirectorySecurity CreatePolicy()
    {
        var policy = new DirectorySecurity();
        policy.SetSecurityDescriptorSddlForm("O:BAG:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;RC;;;OW)");
        return policy;
    }

    internal static bool IsTrusted(DirectorySecurity acl)
    {
        var owner = acl.GetOwner(typeof(SecurityIdentifier));
        var rules = acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
        return (Administrators.Equals(owner) || SystemAccount.Equals(owner)) && acl.AreAccessRulesProtected
            && rules.Length == 3 && HasRule(rules, Administrators, FileSystemRights.FullControl)
            && HasRule(rules, SystemAccount, FileSystemRights.FullControl)
            && HasRule(rules, OwnerRights, FileSystemRights.ReadPermissions);
    }

    internal static void CheckChild(FileSystemInfo item)
    {
        if (!item.Exists) return;
        FileSystemSecurity acl = item is DirectoryInfo dir
            ? dir.GetAccessControl(AccessControlSections.Access)
            : ((FileInfo)item).GetAccessControl(AccessControlSections.Access);
        var allowed = acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
        if (allowed.Length != 3 || !allowed.All(rule => rule.IsInherited && rule.AccessControlType == AccessControlType.Allow)
            || !allowed.Any(rule => Administrators.Equals(rule.IdentityReference) && rule.FileSystemRights == FileSystemRights.FullControl)
            || !allowed.Any(rule => SystemAccount.Equals(rule.IdentityReference) && rule.FileSystemRights == FileSystemRights.FullControl)
            || !allowed.Any(rule => OwnerRights.Equals(rule.IdentityReference)
                && (rule.FileSystemRights & ~FileSystemRights.Synchronize) == FileSystemRights.ReadPermissions))
            throw new UnauthorizedAccessException("更新缓存文件未继承预期权限。");
    }

    private static bool HasRule(FileSystemAccessRule[] rules, SecurityIdentifier sid, FileSystemRights rights) =>
        rules.Any(rule => sid.Equals(rule.IdentityReference) && rule.AccessControlType == AccessControlType.Allow
            && (rule.FileSystemRights & ~FileSystemRights.Synchronize) == (rights & ~FileSystemRights.Synchronize)
            && rule.InheritanceFlags == (InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit)
            && rule.PropagationFlags == PropagationFlags.None);

    internal static void CheckPath(string path)
    {
        for (var current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("更新缓存路径包含不受支持的重解析点。");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }
}
