using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text.Json;

namespace AzurAssistant.Runtime;

/// <summary>
/// 可选的「AI 视觉定位模型」：只下载推理模型本体（高度场/特征边已随安装包内置）。
///
/// <para>包目录：<c>assets/ai-model/</c>，manifest 需为
/// <c>{"schemaVersion":1,"name":"...","version":"...","files":["model.onnx", ...]}</c>，
/// 文件缺失视为未安装；不装就只影响「AI 视觉模型」这一项，其余识别方式照常。</para>
/// </summary>
public static class AiModelPack
{
    public const string AssetName = "ai-locate-model.zip";
    public const string GitHubRepository = "1848639272/AzurAssistant";

    /// <summary>主仓库没有附件时按顺序回退（本地开发用 fork 的 Release 自测）。</summary>
    private static readonly string[] Repositories =
    {
        "1848639272/AzurAssistant",
        "PYH0200717/AzurAssistant",
    };

    public const string ModelDirectoryName = "ai-model";

    public static string DirectoryPath => Path.Combine(AppContext.BaseDirectory, "assets", ModelDirectoryName);

    /// <summary>断点续传用的临时文件；暂停时保留，继续时从已有字节续传。</summary>
    public static string PartialPath => Path.Combine(Path.GetTempPath(), "ai-model-pack.part");

    public static long PartialBytes => File.Exists(PartialPath) ? new FileInfo(PartialPath).Length : 0;

    public sealed record Status(bool AnyInstalled, long Bytes, string? Error)
    {
        public string Describe()
        {
            if (Error is { Length: > 0 }) return Error;
            return AnyInstalled ? $"已安装（{Bytes / 1024.0 / 1024.0:F1} MB）" : "未安装（AI 选项不可用，其余识别方式照常）";
        }
    }

    /// <summary>扫描 <c>assets/ai-model/</c>：根目录有 manifest.json 且清单里的文件都在才算安装。</summary>
    public static Status Inspect()
    {
        try
        {
            var manifestPath = Path.Combine(DirectoryPath, "manifest.json");
            if (!File.Exists(manifestPath)) return new(false, 0, null);
            ModelManifest? manifest;
            try
            {
                manifest = JsonSerializer.Deserialize<ModelManifest>(File.ReadAllText(manifestPath), ManifestJson);
            }
            catch (Exception ex) when (ex is IOException or JsonException)
            {
                return new(false, 0, $"模型清单损坏：{ex.Message}");
            }
            if (manifest is null || manifest.SchemaVersion != 1 || manifest.Files.Length == 0)
            {
                return new(false, 0, "模型清单格式不对（缺 schemaVersion/files）");
            }
            long bytes = 0;
            foreach (var file in manifest.Files)
            {
                if (Path.GetFileName(file) != file) return new(false, 0, "模型清单里有非法路径");
                var path = Path.Combine(DirectoryPath, file);
                if (!File.Exists(path)) return new(false, 0, $"模型文件缺失：{file}");
                bytes += new FileInfo(path).Length;
            }
            return new(true, bytes, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(false, 0, $"模型目录扫描失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 从 GitHub Release 最新版下载 ai-locate-model.zip 并解压到模型目录。
    /// 返回 null 表示成功，否则是给用户看的错误原因。
    /// </summary>
    public static async Task<string?> DownloadAsync(IProgress<double>? progress, CancellationToken token)
    {
        try
        {
            var overrideUrl = Environment.GetEnvironmentVariable("AZUR_AI_MODEL_PACK_URL");
            if (!string.IsNullOrWhiteSpace(overrideUrl))
            {
                var cached = Path.Combine(Path.GetTempPath(), "ai-model-pack-override.zip");
                File.Copy(new Uri(overrideUrl).LocalPath, cached, overwrite: true);
                progress?.Report(100);
                return Install(cached);
            }

            using var http = new HttpClient(CreateHandler()) { Timeout = TimeSpan.FromMinutes(30) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("AzurAssistant/ai-model");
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
                ? $"网络不可达：证书链/代理拦截（{detail}）；可先用「从本地安装…」选 zip。"
                : $"网络不可达：{detail}";
        }
        catch (JsonException ex) { return $"GitHub 返回内容解析失败：{ex.Message}"; }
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
        catch (PlatformNotSupportedException) { }
        return handler;
    }

    private sealed record AssetInfo(string Repository, string Url, long Size);

    private static async Task<AssetInfo?> ResolveAssetAsync(HttpClient http, string repository, List<string> reasons, CancellationToken token)
    {
        using var latest = await http.GetAsync($"https://api.github.com/repos/{repository}/releases/latest", token);
        if (!latest.IsSuccessStatusCode)
        {
            reasons.Add((int)latest.StatusCode switch
            {
                404 => $"{repository}：还没有 AI 模型 Release",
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
    /// </summary>
    public static Task<string?> DownloadUrlAsync(string url, long size, IProgress<double>? progress, CancellationToken token)
        => DownloadAndInstallAsync(new HttpClient(CreateHandler()) { Timeout = TimeSpan.FromMinutes(30) }, "test", url, size, progress, token);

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
        var staging = Path.Combine(Path.GetTempPath(), $"ai-model-{Guid.NewGuid():N}");
        try
        {
            ZipFile.ExtractToDirectory(zipPath, staging, overwriteFiles: true);
            var root = new DirectoryInfo(staging);
            var manifestDir = FindManifestDirectory(root);
            if (manifestDir is null) return "模型包里没有 manifest.json（压缩包根目录或一层子目录下需要有它）。";
            Directory.CreateDirectory(DirectoryPath);
            foreach (var file in manifestDir.GetFiles())
            {
                file.CopyTo(Path.Combine(DirectoryPath, file.Name), overwrite: true);
            }
            var status = Inspect();
            return status.AnyInstalled ? null : status.Error ?? "模型包安装后不可用（清单/文件不完整）。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return $"安装 AI 模型失败：{ex.Message}";
        }
        finally
        {
            try { if (Directory.Exists(staging)) Directory.Delete(staging, true); } catch (IOException) { }
        }
    }

    private static DirectoryInfo? FindManifestDirectory(DirectoryInfo root)
    {
        if (File.Exists(Path.Combine(root.FullName, "manifest.json"))) return root;
        foreach (var child in root.GetDirectories())
        {
            if (File.Exists(Path.Combine(child.FullName, "manifest.json"))) return child;
        }
        return null;
    }

    private sealed record ModelManifest(int SchemaVersion, string Name, string Version, string[] Files);

    private static readonly JsonSerializerOptions ManifestJson = new() { PropertyNameCaseInsensitive = true };

    private static string RootMessage(Exception ex)
    {
        var message = ex.Message;
        for (var inner = ex.InnerException; inner is not null; inner = inner.InnerException) message = inner.Message;
        return message;
    }
}
