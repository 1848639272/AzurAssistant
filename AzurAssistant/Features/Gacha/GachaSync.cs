using System.Diagnostics;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;

namespace AzurAssistant.Features.Gacha;

/// <summary>
/// AP-Url 数据目录自动同步设置（data/gacha/settings/auto-sync.json）。
/// ApUrlDataDir 保存规范化后的 data 目录绝对路径；开启 AutoSync 后，抽卡页会定时检查该目录并按指纹增量导入。
/// </summary>
public sealed class GachaSyncSettings
{
    [JsonPropertyName("ap_url_data_dir")] public string ApUrlDataDir { get; set; } = "";
    [JsonPropertyName("auto_sync")] public bool AutoSync { get; set; } = true;
    [JsonPropertyName("last_sync_at")] public string LastSyncAt { get; set; } = "";
}

/// <summary>一次 AP-Url 目录同步的结果：导入文件数、新增/已存在条数、首个有新增的账号、目录签名、是否复制了限定名单、错误。</summary>
public sealed record GachaSyncOutcome(
    int ImportedFiles,
    int Added,
    int AlreadyPresent,
    string? FirstAddedUid,
    string Signature,
    bool BannersCopied,
    IReadOnlyList<string> Errors);

/// <summary>
/// 把 AP-Url 的 data 目录（user/&lt;UID&gt;/records.json、settings/banners.json）同步进助手档案。
/// 与 AP-Url 原版导入口径一致：按 UID 目录导入、按指纹计数去重合并，重复同步不新增。
/// </summary>
public static class GachaSync
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>接受 AP-Url 的 data 目录、AP-Url 根目录（含 data 子目录）或助手数据目录；找不到 user 子目录返回 null。</summary>
    public static string? ResolveDataDir(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return null;
        string full;
        try { full = Path.GetFullPath(folder.Trim()); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
        if (Directory.Exists(Path.Combine(full, "user"))) return full;
        var inner = Path.Combine(full, "data");
        if (Directory.Exists(Path.Combine(inner, "user"))) return inner;
        return null;
    }

    /// <summary>
    /// 自动寻找 AP-Url 的 data 目录（不再弹目录选择框）：
    /// 已记住的目录 → 正在运行的 AP-Url 进程 → 卸载注册表里的安装位置 → 指定目录 → D/E/F/G 数据盘和常见工具目录里名字含 AP-Url 的文件夹。
    /// 找不到、或找到的目录还没有任何账号记录时返回空串。
    /// </summary>
    public static string DiscoverDataDir(string savedHint = "", IEnumerable<string>? extraRoots = null)
    {
        var saved = ResolveUsable(savedHint, requireAccount: false);
        if (saved is not null) return saved;

        if (extraRoots is not null)
        {
            foreach (var root in extraRoots)
            {
                var hit = ScanForApUrl(root);
                if (hit is not null) return hit;
            }
        }
        foreach (var folder in CandidateDirectoriesFromProcesses())
        {
            var hit = ResolveUsable(folder, requireAccount: true);
            if (hit is not null) return hit;
        }
        foreach (var folder in CandidateDirectoriesFromRegistry())
        {
            var hit = ResolveUsable(folder, requireAccount: true);
            if (hit is not null) return hit;
        }
        foreach (var root in DefaultScanRoots())
        {
            var hit = ScanForApUrl(root);
            if (hit is not null) return hit;
        }
        return "";
    }

    private static string? ResolveUsable(string folder, bool requireAccount)
    {
        if (string.IsNullOrWhiteSpace(folder)) return null;
        try
        {
            var dir = ResolveDataDir(folder);
            if (dir is null) return null;
            if (requireAccount && !HasAccountRecords(dir)) return null;
            return dir;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static bool HasAccountRecords(string dataDir)
    {
        var userRoot = Path.Combine(dataDir, "user");
        if (!Directory.Exists(userRoot)) return false;
        try
        {
            return Directory.EnumerateDirectories(userRoot).Any(directory => File.Exists(Path.Combine(directory, "records.json")));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static List<string> CandidateDirectoriesFromProcesses()
    {
        var results = new List<string>();
        try
        {
            foreach (var process in Process.GetProcesses())
            {
                using (process)
                {
                    var compact = process.ProcessName.Replace("-", "").Replace("_", "").ToLowerInvariant();
                    if (!compact.Contains("apurl", StringComparison.Ordinal)) continue;
                    try
                    {
                        var fileName = process.MainModule?.FileName;
                        var directory = string.IsNullOrEmpty(fileName) ? null : Path.GetDirectoryName(fileName);
                        if (!string.IsNullOrEmpty(directory)) results.Add(directory);
                    }
                    catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException or UnauthorizedAccessException) { }
                }
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception) { }
        return results;
    }

    private static List<string> CandidateDirectoriesFromRegistry()
    {
        var results = new List<string>();
        var locations = new (RegistryHive Hive, RegistryView View, string SubPath)[]
        {
            (RegistryHive.CurrentUser, RegistryView.Default, @"Software\Microsoft\Windows\CurrentVersion\Uninstall"),
            (RegistryHive.LocalMachine, RegistryView.Registry64, @"Software\Microsoft\Windows\CurrentVersion\Uninstall"),
            (RegistryHive.LocalMachine, RegistryView.Registry32, @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"),
        };
        foreach (var (hive, view, subPath) in locations)
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var uninstall = baseKey.OpenSubKey(subPath);
                if (uninstall is null) continue;
                foreach (var name in uninstall.GetSubKeyNames())
                {
                    try
                    {
                        using var item = uninstall.OpenSubKey(name);
                        if (item is null) continue;
                        var display = item.GetValue("DisplayName") as string ?? "";
                        if (!LooksLikeApUrlName(display)) continue;
                        var location = item.GetValue("InstallLocation") as string;
                        if (!string.IsNullOrWhiteSpace(location))
                        {
                            results.Add(location);
                            continue;
                        }
                        if (item.GetValue("DisplayIcon") is string icon && icon.Length > 0)
                        {
                            var directory = Path.GetDirectoryName(icon.Trim('"'));
                            if (!string.IsNullOrEmpty(directory)) results.Add(directory);
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or PlatformNotSupportedException) { }
        }
        return results;
    }

    private static List<string> DefaultScanRoots()
    {
        var roots = new List<string>();
        void Add(string? directory)
        {
            if (string.IsNullOrWhiteSpace(directory)) return;
            try { if (Directory.Exists(directory)) roots.Add(directory); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        var baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
        Add(Path.GetDirectoryName(baseDir));
        Add(baseDir);
        Add(Environment.CurrentDirectory);
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Add(Path.Combine(profile, "Downloads"));
        Add(Path.Combine(profile, "Desktop"));
        Add(Path.Combine(profile, "Documents"));
        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;
                // 工具/数据放在数据盘；不扫系统盘 C。
                if (char.ToUpperInvariant(drive.Name[0]) == 'C') continue;
                Add(drive.RootDirectory.FullName);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return roots.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static bool LooksLikeApUrlName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var compact = name.Replace("-", "").Replace("_", "").Replace(" ", "").ToLowerInvariant();
        return compact.Contains("apurl", StringComparison.Ordinal) || name.Contains("蓝色星原抽卡", StringComparison.Ordinal);
    }

    private static bool LooksLikeContainer(string name)
    {
        var lower = name.ToLowerInvariant();
        return lower is "games" or "mobilegames" or "tools" or "software" or "apps" or "my games" or "my gamers" or "gamers" or "ai" or "ai agent"
            || lower.Contains("game") || lower.Contains("tool") || name.Contains("游戏") || name.Contains("工具");
    }

    private static string? ScanForApUrl(string root)
    {
        var direct = ResolveUsable(root, requireAccount: true);
        if (direct is not null) return direct;
        try
        {
            foreach (var child in Directory.EnumerateDirectories(root))
            {
                var name = Path.GetFileName(child);
                if (name.StartsWith('.')) continue;
                if (LooksLikeApUrlName(name))
                {
                    var hit = ResolveUsable(child, requireAccount: true);
                    if (hit is not null) return hit;
                }
                if (!LooksLikeContainer(name)) continue;
                try
                {
                    foreach (var grand in Directory.EnumerateDirectories(child))
                    {
                        if (!LooksLikeApUrlName(Path.GetFileName(grand))) continue;
                        var hit = ResolveUsable(grand, requireAccount: true);
                        if (hit is not null) return hit;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return null;
    }

    /// <summary>
    /// 目录签名：各 UID 的 records.json 与 settings/banners.json 的长度 + 修改时间。
    /// 只在目录不存在或没有可同步文件时返回空串；源文件写入中导致的 IO 异常由调用方决定是否跳过本次检查。
    /// </summary>
    public static string ComputeSignature(string dataDir)
    {
        if (string.IsNullOrWhiteSpace(dataDir)) return "";
        var parts = new List<string>();
        var userRoot = Path.Combine(dataDir, "user");
        if (Directory.Exists(userRoot))
        {
            foreach (var folder in Directory.EnumerateDirectories(userRoot).OrderBy(d => d, StringComparer.Ordinal))
            {
                var name = Path.GetFileName(folder);
                if (name.StartsWith('.')) continue;
                var file = new FileInfo(Path.Combine(folder, "records.json"));
                if (file.Exists) parts.Add($"{name}|{file.Length}|{file.LastWriteTimeUtc.Ticks}");
            }
        }
        var banners = new FileInfo(Path.Combine(dataDir, "settings", "banners.json"));
        if (banners.Exists) parts.Add($"banners|{banners.Length}|{banners.LastWriteTimeUtc.Ticks}");
        return parts.Count == 0 ? "" : string.Join(";", parts);
    }

    public static GachaSyncSettings LoadSettings(string path)
    {
        try
        {
            if (!File.Exists(path)) return new GachaSyncSettings();
            var loaded = JsonSerializer.Deserialize<GachaSyncSettings>(File.ReadAllText(path), JsonOptions);
            if (loaded is null) return new GachaSyncSettings();
            loaded.ApUrlDataDir = (loaded.ApUrlDataDir ?? "").Trim();
            loaded.LastSyncAt = (loaded.LastSyncAt ?? "").Trim();
            return loaded;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // 设置文件损坏时按默认（未设置目录）处理，不阻止打开抽卡页。
            return new GachaSyncSettings();
        }
    }

    public static void SaveSettings(string path, GachaSyncSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(settings, JsonOptions));
        File.Move(temp, path, true);
    }

    /// <summary>
    /// 读取 dataDir 下全部 user/&lt;UID&gt;/records.json 并增量合并到助手档案；
    /// 助手还没有限定名单时复制 AP-Url 的 settings/banners.json。单文件失败只记入 Errors，不中断其它账号。
    /// </summary>
    public static GachaSyncOutcome Sync(GachaStore store, GachaMappings mappings, string dataDir, string currentUid = "")
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(mappings);
        var errors = new List<string>();
        var importedFiles = 0;
        var added = 0;
        var skipped = 0;
        var bannersCopied = false;
        string? firstAddedUid = null;
        if (string.IsNullOrWhiteSpace(dataDir))
            return new GachaSyncOutcome(0, 0, 0, null, "", false, errors);

        var banners = Path.Combine(dataDir, "settings", "banners.json");
        if (File.Exists(banners) && !File.Exists(store.BannersPath))
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(store.BannersPath)!);
                File.Copy(banners, store.BannersPath, true);
                bannersCopied = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                errors.Add($"banners.json：{ex.Message}");
            }
        }

        var userRoot = Path.Combine(dataDir, "user");
        List<string> directories;
        try
        {
            directories = Directory.Exists(userRoot)
                ? Directory.EnumerateDirectories(userRoot).OrderBy(d => d, StringComparer.OrdinalIgnoreCase).ToList()
                : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            errors.Add($"无法枚举 user 目录：{ex.Message}");
            return new GachaSyncOutcome(0, 0, 0, null, "", bannersCopied, errors);
        }

        foreach (var directory in directories)
        {
            var name = Path.GetFileName(directory);
            if (name.StartsWith('.')) continue;
            var file = Path.Combine(directory, "records.json");
            if (!File.Exists(file)) continue;
            // 目录名就是账号 UID（_local 表示没有 UID 的本地通用档案），与 AP-Url 的 store 布局一致。
            var targetUid = name == "_local" ? "" : name;
            string text;
            try { text = File.ReadAllText(file); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                errors.Add($"{name}：{ex.Message}");
                continue;
            }
            var preview = GachaImporter.Parse(text, mappings, targetUid);
            if (preview.Errors.Count > 0) errors.AddRange(preview.Errors.Take(2).Select(message => $"{name} {message}"));
            if (preview.Rows.Count == 0) continue;
            try
            {
                var target = preview.Uid.Length > 0 ? preview.Uid : currentUid;
                var outcome = GachaImporter.Merge(store, target, preview.Rows);
                importedFiles++;
                added += outcome.Added;
                skipped += outcome.AlreadyPresent;
                if (firstAddedUid is null && outcome.Added > 0) firstAddedUid = target;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
            {
                errors.Add($"{name}：{ex.Message}");
            }
        }

        string signature;
        try { signature = ComputeSignature(dataDir); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { signature = ""; }
        return new GachaSyncOutcome(importedFiles, added, skipped, firstAddedUid, signature, bannersCopied, errors);
    }
}
