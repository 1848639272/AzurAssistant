using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text.Json;

namespace AzurAssistant.Runtime;

/// <summary>
/// 可选的「定位模型包」：按地图提供高度场 / 特征边（后续也可放配准描述子）。
///
/// <para>为什么单独做包：内置资产是按地图硬编码在 world-frames.json 里的，
/// 想换更精的配准数据（例如城市特征边修正、山谷高精度高度场）就得替换二进制；
/// 做成包以后可以从 GitHub Release 附件下载、校验、按地图覆盖，不动安装目录的结构。</para>
///
/// <para>包目录：<c>assets/locate-models/&lt;mapId&gt;/{manifest.json,*.bin}</c>；
/// manifest 只需 <c>{"schemaVersion":1,"name":"...","version":"...","files":["a.bin"]}</c>，
/// 文件缺失或校验失败都当作未安装，不影响内置数据。</para>
/// </summary>
public static class LocateModelPack
{
    public const string AssetName = "locate-model-pack.zip";
    public const string GitHubRepository = "1848639272/AzurAssistant";

    /// <summary>主仓库没有可下载附件时按顺序回退（本地开发用 fork 的 Release 自测）。</summary>
    private static readonly string[] Repositories =
    {
        "1848639272/AzurAssistant",
        "PYH0200717/AzurAssistant",
    };
    public const string ModelDirectoryName = "locate-models";

    /// <summary>断点续传用的临时文件；暂停时保留，继续时从已有字节续传。</summary>
    public static string PartialPath => Path.Combine(Path.GetTempPath(), "locate-model-pack.part");

    public static long PartialBytes => File.Exists(PartialPath) ? new FileInfo(PartialPath).Length : 0;

    public static string DirectoryPath => Path.Combine(AppContext.BaseDirectory, "assets", ModelDirectoryName);

    public sealed record Status(bool AnyInstalled, IReadOnlyList<string> MapIds, long Bytes, string? Error)
    {
        public string Describe()
        {
            if (Error is { Length: > 0 }) return Error;
            return AnyInstalled
                ? $"已安装：{string.Join("、", MapIds)}（{Bytes / 1024.0 / 1024.0:F1} MB）"
                : "未安装（使用内置资产）";
        }
    }

    /// <summary>扫描包目录，返回安装状态（不抛异常）。</summary>
    public static Status Inspect()
    {
        try
        {
            if (!Directory.Exists(DirectoryPath)) return new(false, Array.Empty<string>(), 0, null);
            var maps = new List<string>();
            long bytes = 0;
            foreach (var dir in Directory.EnumerateDirectories(DirectoryPath))
            {
                var manifestPath = Path.Combine(dir, "manifest.json");
                if (!File.Exists(manifestPath)) continue;
                ModelManifest? manifest;
                try { manifest = JsonSerializer.Deserialize<ModelManifest>(File.ReadAllText(manifestPath), ManifestJson); }
                catch (Exception ex) when (ex is IOException or JsonException) { return new(false, Array.Empty<string>(), 0, $"模型包清单损坏：{ex.Message}"); }
                if (manifest is null || manifest.SchemaVersion != 1 || manifest.Files.Length == 0) continue;
                var complete = true;
                foreach (var file in manifest.Files)
                {
                    if (Path.GetFileName(file) != file) { complete = false; break; }
                    var path = Path.Combine(dir, file);
                    if (!File.Exists(path)) { complete = false; break; }
                    bytes += new FileInfo(path).Length;
                }
                if (complete) maps.Add(Path.GetFileName(dir));
            }
            return new(maps.Count > 0, maps, bytes, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(false, Array.Empty<string>(), 0, $"模型包扫描失败：{ex.Message}");
        }
    }

    /// <summary>某个地图在包里登记过的文件；没登记返回 null（用内置资产）。</summary>
    /// <param name="heightQuality">"high" 时优先用包里的 1 m 高度场（文件名含 heightfield-hi），没有就回落包里的常规高度场。</param>
    public static (string Heightfield, string FeatureEdges)? Resolve(string mapId, string heightQuality = "high")
    {
        var dir = Path.Combine(DirectoryPath, mapId);
        var manifestPath = Path.Combine(dir, "manifest.json");
        if (!File.Exists(manifestPath)) return null;
        try
        {
            var manifest = JsonSerializer.Deserialize<ModelManifest>(File.ReadAllText(manifestPath), ManifestJson);
            if (manifest is null || manifest.SchemaVersion != 1) return null;
            string? Find(params string[] roles) =>
                manifest.Files.FirstOrDefault(f => roles.Any(role => f.Contains(role, StringComparison.OrdinalIgnoreCase)));
            string? FindHeight() =>
                heightQuality != "fast"
                    ? manifest.Files.FirstOrDefault(f => f.Contains("heightfield", StringComparison.OrdinalIgnoreCase)
                                                         && f.Contains("hi", StringComparison.OrdinalIgnoreCase))
                      ?? Find("heightfield")
                    : Find("heightfield");
            string? FindEdges() => Find("feat-edge", "features", "feat-edges");
            var hf = FindHeight();
            var fe = FindEdges();
            if (hf is null || fe is null) return null;
            var hfPath = Path.Combine(dir, hf);
            var fePath = Path.Combine(dir, fe);
            return File.Exists(hfPath) && File.Exists(fePath) ? (hfPath, fePath) : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// 从 GitHub Release 最新版下载 locate-model-pack.zip 并解压到包目录。
    /// 返回 null 表示成功，否则是给用户看的错误原因。
    /// </summary>
    public static async Task<string?> DownloadAsync(IProgress<double>? progress, CancellationToken token)
    {
        try
        {
            // 本地自测：AZUR_LOCATE_PACK_URL 指向 file:/// 或 http(s) 上的 zip，跳过 GitHub 查询。
            var overrideUrl = Environment.GetEnvironmentVariable("AZUR_LOCATE_PACK_URL");
            if (!string.IsNullOrWhiteSpace(overrideUrl))
            {
                var cached = Path.Combine(Path.GetTempPath(), "locate-model-pack-override.zip");
                File.Copy(new Uri(overrideUrl).LocalPath, cached, overwrite: true);
                progress?.Report(100);
                return Install(cached);
            }

            using var http = new HttpClient(CreateHandler()) { Timeout = TimeSpan.FromMinutes(10) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("AzurAssistant/locate-model-pack");
            var reasons = new List<string>();
            foreach (var repository in Repositories)
            {
                var resolved = await ResolveAssetAsync(http, repository, reasons, token);
                if (resolved is not { } asset) continue;
                return await DownloadAndInstallAsync(http, asset.Repository, asset.Url, asset.Size, progress, token);
            }
            return string.Join("；", reasons);
        }
        catch (OperationCanceledException) { return "下载已取消。"; }
        catch (HttpRequestException ex)
        {
            var detail = RootMessage(ex);
            var ssl = ex.InnerException is System.Security.Authentication.AuthenticationException
                || detail.Contains("SSL", StringComparison.OrdinalIgnoreCase)
                || detail.Contains("schannel", StringComparison.OrdinalIgnoreCase)
                || detail.Contains("证书", StringComparison.Ordinal);
            return ssl
                ? $"网络不可达：证书链/代理拦截（{detail}）；可先用 AZUR_LOCATE_PACK_URL 指向本地 zip 自测。"
                : $"网络不可达：{detail}";
        }
        catch (JsonException ex)
        {
            return $"GitHub 返回内容解析失败：{ex.Message}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"读写本地文件失败：{ex.Message}";
        }
    }

    /// <summary>部分机器的 schannel 默认协议集握手失败（安全包中没有可用的凭证），这里显式给 TLS 1.2/1.3。</summary>
    private static HttpClientHandler CreateHandler()
    {
        var handler = new HttpClientHandler();
        try
        {
            handler.SslProtocols = System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13;
        }
        catch (PlatformNotSupportedException)
        {
            // 老系统不支持 TLS1.3 时退回默认。
        }
        return handler;
    }

    private sealed record AssetInfo(string Repository, string Url, long Size);

    /// <summary>在指定仓库找 locate-model-pack.zip 附件；找不到时把原因写进 reasons。</summary>
    private static async Task<AssetInfo?> ResolveAssetAsync(HttpClient http, string repository, List<string> reasons, CancellationToken token)
    {
        using var latest = await http.GetAsync($"https://api.github.com/repos/{repository}/releases/latest", token);
        if (!latest.IsSuccessStatusCode)
        {
            reasons.Add((int)latest.StatusCode switch
            {
                404 => $"{repository}：仓库还没有 Release",
                403 => $"{repository}：API 限流或私有仓库",
                _ => $"{repository}：HTTP {(int)latest.StatusCode}",
            });
            return null;
        }
        using var document = JsonDocument.Parse(await latest.Content.ReadAsStringAsync(token));
        if (!document.RootElement.TryGetProperty("assets", out var assets))
        {
            reasons.Add($"{repository}：最新版本没有附件");
            return null;
        }
        foreach (var asset in assets.EnumerateArray())
        {
            if (!string.Equals(asset.GetProperty("name").GetString(), AssetName, StringComparison.OrdinalIgnoreCase)) continue;
            var url = asset.GetProperty("browser_download_url").GetString();
            if (string.IsNullOrWhiteSpace(url))
            {
                reasons.Add($"{repository}：附件没有下载地址");
                return null;
            }
            var size = asset.TryGetProperty("size", out var sizeElement) ? sizeElement.GetInt64() : 0;
            return new AssetInfo(repository, url, size);
        }
        reasons.Add($"{repository}：最新版本里没有 {AssetName}");
        return null;
    }

    /// <summary>
    /// 下载附件并安装；支持断点续传：暂停后保留 <see cref="PartialPath"/>，下次从已有字节用 Range 续传。
    /// 进度按总大小报告（含已下载部分）。
    /// </summary>
    public static Task<string?> DownloadUrlAsync(string url, long size, IProgress<double>? progress, CancellationToken token)
    {
        var http = new HttpClient(CreateHandler()) { Timeout = TimeSpan.FromMinutes(10) };
        return DownloadAndInstallAsync(http, "test", url, size, progress, token);
    }

    private static async Task<string?> DownloadAndInstallAsync(HttpClient http, string repository, string url, long size, IProgress<double>? progress, CancellationToken token)
    {
        var partial = PartialPath;
        var start = File.Exists(partial) ? new FileInfo(partial).Length : 0;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (start > 0 && (size <= 0 || start < size))
            {
                request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(start, null);
            }
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if (!response.IsSuccessStatusCode) return $"下载失败（{repository}）：HTTP {(int)response.StatusCode}";
            var partialContent = response.StatusCode == System.Net.HttpStatusCode.PartialContent;
            var total = response.Content.Headers.ContentLength is { } length
                ? (partialContent ? start + length : length)
                : size;
            if (!partialContent) start = 0;
            await using (var source = await response.Content.ReadAsStreamAsync(token))
            await using (var target = new FileStream(partial, partialContent ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[81920];
                var copied = start;
                int read;
                while ((read = await source.ReadAsync(buffer, token)) > 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, read), token);
                    copied += read;
                    if (total > 0) progress?.Report(Math.Min(100, 100.0 * copied / total));
                }
            }
            var result = Install(partial);
            if (result is null) TryDelete(partial);
            return result;
        }
        catch (OperationCanceledException)
        {
            return "已暂停；点「继续」会从断点续传。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"读写本地文件失败：{ex.Message}";
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch (IOException) { }
    }

    /// <summary>从本地 zip 安装（网络不可用时的备选入口）。返回 null 表示成功。</summary>
    public static string? InstallFromFile(string zipPath)
    {
        if (!File.Exists(zipPath)) return $"找不到文件：{zipPath}";
        return Install(zipPath);
    }

    private static string? Install(string zipPath)
    {
        var staging = Path.Combine(Path.GetTempPath(), $"locate-model-{Guid.NewGuid():N}");
        try
        {
            ZipFile.ExtractToDirectory(zipPath, staging, overwriteFiles: true);
            // 包结构是 <mapId>/manifest.json + *.bin；也可能多套一层目录。
            var root = new DirectoryInfo(staging);
            var maps = CollectMapDirectories(root);
            if (maps.Count == 0) return "模型包解压后没有可用的地图数据（缺 <mapId>/manifest.json）。";
            Directory.CreateDirectory(DirectoryPath);
            foreach (var (mapId, source) in maps)
            {
                var target = Path.Combine(DirectoryPath, mapId);
                Directory.CreateDirectory(target);
                foreach (var file in source.GetFiles("*.bin"))
                {
                    file.CopyTo(Path.Combine(target, file.Name), overwrite: true);
                }
                foreach (var file in source.GetFiles("manifest.json"))
                {
                    file.CopyTo(Path.Combine(target, file.Name), overwrite: true);
                }
            }
            return Inspect().AnyInstalled ? null : "模型包解压后没有可用的地图数据（manifest/files 不完整）。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return $"安装模型包失败：{ex.Message}";
        }
        finally
        {
            try { if (Directory.Exists(staging)) Directory.Delete(staging, true); } catch (IOException) { }
        }
    }


    /// <summary>找 zip 里所有 <mapId>/manifest.json 目录（支持外面再套一层文件夹）。</summary>
    private static List<(string MapId, DirectoryInfo Source)> CollectMapDirectories(DirectoryInfo root)
    {
        var result = new List<(string, DirectoryInfo)>();
        void Scan(DirectoryInfo directory, int depth)
        {
            if (depth > 3) return;
            foreach (var child in directory.GetDirectories())
            {
                if (File.Exists(Path.Combine(child.FullName, "manifest.json")))
                {
                    result.Add((child.Name, child));
                }
                else
                {
                    Scan(child, depth + 1);
                }
            }
        }
        Scan(root, 0);
        return result;
    }

    private sealed record ModelManifest(int SchemaVersion, string Name, string Version, string[] Files);


    /// <summary>取最内层异常的文字，避免只显示 "see inner exception"。</summary>
    private static string RootMessage(Exception ex)
    {
        var current = ex;
        while (current.InnerException is { } inner) current = inner;
        return string.IsNullOrWhiteSpace(current.Message) ? ex.Message : current.Message;
    }

    private static readonly JsonSerializerOptions ManifestJson = new() { PropertyNameCaseInsensitive = true };
}
