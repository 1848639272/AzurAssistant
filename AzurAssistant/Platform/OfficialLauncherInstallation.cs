using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace AzurAssistant.Platform;

internal static class OfficialLauncherInstallation
{
    private const string Publisher = "上海蛮奈网络科技有限公司";
    private const string Uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

    // 旧版路径随启动器更新被移除。只采用本机对应安装记录，不搜索磁盘，也不改写用户设置。
    internal static string Resolve(string original)
    {
        if (string.IsNullOrWhiteSpace(original) || !Path.IsPathFullyQualified(original) ||
            !Path.GetFileName(original).Equals("launcher.exe", StringComparison.OrdinalIgnoreCase) ||
            File.Exists(original)) return original;
        try
        {
            var folder = Path.GetDirectoryName(original);
            if (folder is null || !Version.TryParse(Path.GetFileName(folder), out var oldVersion)) return original;
            var root = Path.GetDirectoryName(folder);
            if (root is null || root.StartsWith(@"\\", StringComparison.Ordinal)) return original;
            using var uninstall = Registry.LocalMachine.OpenSubKey(Uninstall);
            if (uninstall is null) return original;
            string? candidate = null;
            foreach (var key in uninstall.GetSubKeyNames())
            {
                if (!key.StartsWith("AzurPromilia_", StringComparison.OrdinalIgnoreCase)) continue;
                using var app = uninstall.OpenSubKey(key);
                if (app?.GetValue("DisplayName") as string != "蓝色星原：旅谣" ||
                    app.GetValue("Publisher") as string != Publisher ||
                    !string.Equals(app.GetValue("InstallLocation") as string, root, StringComparison.OrdinalIgnoreCase) ||
                    !Version.TryParse(app.GetValue("DisplayVersion") as string, out var version) || version <= oldVersion)
                    continue;
                var expected = Path.Combine(root, version.ToString(), "launcher.exe");
                if (!string.Equals(app.GetValue("DisplayIcon") as string, expected, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (candidate is not null && !string.Equals(candidate, expected, StringComparison.OrdinalIgnoreCase))
                    return original;
                candidate = expected;
            }
            if (candidate is not null && File.Exists(candidate) && IsOfficial(candidate)) return candidate;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { /* 不能核实安装来源时保持原有路径检查。 */ }
        return original;
    }

    // WinTrust 同时检查文件内容和签名。发布者必须来自刚验证的签名链，不依赖文件描述或图标。
    internal static unsafe bool IsOfficial(string path)
    {
        var policy = new Guid("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");
        fixed (char* name = path)
        {
            var file = new TrustFile { Size = (uint)sizeof(TrustFile), Path = name };
            var request = new TrustData
            {
                Size = (uint)sizeof(TrustData), Ui = 2, Choice = 1, File = &file, StateAction = 1,
                Flags = 0x1000 // WTD_CACHE_ONLY_URL_RETRIEVAL
            };
            try
            {
                if (WinVerifyTrust(-1, &policy, &request) != 0 || request.State == 0) return false;
                var data = WTHelperProvDataFromStateData(request.State);
                if (data == 0) return false;
                var signer = WTHelperGetProvSignerFromChain(data, 0, false, 0);
                if (signer == 0) return false;
                var cert = WTHelperGetProvCertFromChain(signer, 0);
                if (cert == null || cert->Context == 0) return false;
                var publisher = new StringBuilder(256);
                return CertGetNameStringW(cert->Context, 4, 0, 0, publisher, publisher.Capacity) > 1 &&
                    publisher.ToString() == Publisher;
            }
            finally
            {
                if (request.State != 0)
                {
                    request.StateAction = 2;
                    WinVerifyTrust(-1, &policy, &request);
                }
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct TrustFile { public uint Size; public char* Path; public nint Handle, Subject; }
    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct TrustData
    {
        public uint Size;
        public nint Policy, Client;
        public uint Ui, Revocation, Choice;
        public TrustFile* File;
        public uint StateAction;
        public nint State, Url;
        public uint Flags, Context;
        public nint SignatureSettings;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct ProviderCert { public uint Size; public nint Context; }

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern unsafe int WinVerifyTrust(nint window, Guid* policy, TrustData* request);
    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern nint WTHelperProvDataFromStateData(nint state);
    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern nint WTHelperGetProvSignerFromChain(nint data, uint signer, bool counter, uint index);
    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern unsafe ProviderCert* WTHelperGetProvCertFromChain(nint signer, uint index);
    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int CertGetNameStringW(nint cert, uint type, uint flags, nint parameter, StringBuilder name, int size);
}
