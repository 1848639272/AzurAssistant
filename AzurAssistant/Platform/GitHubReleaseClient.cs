using System.IO;
using System.Net.Http;
using System.Text.Json;
using AzurAssistant.Runtime;

namespace AzurAssistant.Platform;

/// <summary>Reads releases, validates the mandatory full installer and any optional delta asset.</summary>
public sealed class GitHubReleaseClient(UpdateSource source)
{
    private readonly HttpClient? _sharedClient;
    public GitHubReleaseClient(HttpClient http, UpdateSource source) : this(source) => _sharedClient = http;

    internal Func<Uri, CancellationToken, Task<HttpClient>> OpenNetworkAsync { get; init; } = CreateNetworkAsync;

    private static async Task<HttpClient> CreateNetworkAsync(Uri uri, CancellationToken token)
    {
        // Prefer the active Windows route. Keep environment-only proxy setups working when Windows chooses direct.
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("HTTPS_PROXY")) ||
            !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ALL_PROXY")))
        {
            try
            {
                var proxy = await Windows.Networking.Connectivity.NetworkInformation.GetProxyConfigurationAsync(uri).AsTask(token);
                if (proxy.CanConnectDirectly && proxy.ProxyUris.Count == 0)
                    return new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or UnauthorizedAccessException)
            {
                // WinHTTP can still resolve the system proxy when the connectivity query is unavailable.
                token.ThrowIfCancellationRequested();
            }
        }
        var handler = new WinHttpHandler
        {
            WindowsProxyUsePolicy = WindowsProxyUsePolicy.UseWinInetProxy,
            CookieUsePolicy = CookieUsePolicy.IgnoreCookies
        };
        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private HttpRequestMessage Request(Uri uri)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.UserAgent.ParseAdd("AzurAssistant/1.0.13");
        if (uri.Host == "api.github.com")
        {
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            request.Headers.Add("X-GitHub-Api-Version", "2026-03-10");
        }
        return request;
    }

    public Task<AvailableUpdate?> CheckAsync(CancellationToken token) => CheckAsync(null, token);

    internal async Task<AvailableUpdate?> CheckAsync(string? requiredTag, CancellationToken token)
    {
        source.Validate();
        if (!source.IsConfigured) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        token = timeout.Token;
        var query = requiredTag is null ? "?per_page=100" : "/tags/" + Uri.EscapeDataString(requiredTag);
        using var request = Request(new Uri($"https://api.github.com/repos/{source.GitHubRepository}/releases{query}"));
        using var ownedClient = _sharedClient is null ? await OpenNetworkAsync(request.RequestUri!, token) : null;
        var http = _sharedClient ?? ownedClient!;
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await InstallerDownload.ReadLimitedAsync(response, 4_000_000, token));
        AvailableUpdate? latest = null;
        IEnumerable<JsonElement> results = requiredTag is null ? document.RootElement.EnumerateArray() : [document.RootElement];
        var published = results.Where(r => !r.GetProperty("draft").GetBoolean()
            && (requiredTag is null || requiredTag == r.GetProperty("tag_name").GetString()))
            .Select(r => (Release: r, Ranked: AssistantRelease.FromReleaseTag(r.GetProperty("tag_name").GetString()!)))
            .OrderByDescending(r => r.Ranked);
        foreach (var (release, ranked) in published)
        {
            if (ranked is not null && latest is not null && ranked.CompareTo(latest.Release) <= 0) continue;
            var assets = release.GetProperty("assets").EnumerateArray().ToArray();
            var manifestAsset = assets.FirstOrDefault(a => a.GetProperty("name").GetString() == "release-manifest.json");
            if (manifestAsset.ValueKind == JsonValueKind.Undefined) continue;
            var tag = release.GetProperty("tag_name").GetString()!;
            var manifestUri = AssetUri(manifestAsset, tag);
            using var manifestRequest = Request(manifestUri);
            using var manifestResponse = await http.SendAsync(manifestRequest, HttpCompletionOption.ResponseHeadersRead, token);
            manifestResponse.EnsureSuccessStatusCode();
            using var metadata = JsonDocument.Parse(await InstallerDownload.ReadLimitedAsync(manifestResponse, 64_000, token));
            var manifest = metadata.RootElement.Deserialize<AssistantRelease>(JsonOptions)
                ?? throw new InvalidDataException("发布清单为空。");
            manifest.Validate(installer: true);
            if (manifest.ReleaseId != tag || ranked is not null && manifest.CompareTo(ranked) != 0) throw new InvalidDataException("发布标签与清单不匹配。");
            var installer = assets.FirstOrDefault(a => a.GetProperty("name").GetString() == manifest.InstallerFile);
            if (installer.ValueKind == JsonValueKind.Undefined || installer.GetProperty("size").GetInt64() != manifest.InstallerSize)
                throw new InvalidDataException("发布安装包缺失或大小不匹配。");
            if (latest is null || manifest.CompareTo(latest.Release) > 0)
                latest = new(manifest, AssetUri(installer, tag)) { Delta = ReadDelta(metadata.RootElement, assets, manifest) };
        }
        return latest;
    }

    private DeltaOffer? ReadDelta(JsonElement metadata, JsonElement[] assets, AssistantRelease target)
    {
        if (!metadata.TryGetProperty("Delta", out var element)) return null;
        try
        {
            var offer = element.Deserialize<DeltaOffer>(JsonOptions);
            if (offer is null || !offer.ValidFor(target)) return null;
            var asset = assets.Single(a => a.GetProperty("name").GetString() == offer.File);
            if (asset.GetProperty("size").GetInt64() != offer.Size) return null;
            _ = AssetUri(asset, target.ReleaseId);
            return offer;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or InvalidOperationException
            or FormatException or ArgumentException or KeyNotFoundException or OverflowException)
        { return null; }
    }

    internal async Task DownloadDeltaAsync(AvailableUpdate update, DeltaOffer offer, string path,
        Action<UpdateDownloadProgress> progress, CancellationToken token)
    {
        source.Validate();
        if (!source.IsConfigured || update.Delta != offer || !offer.ValidFor(update.Release))
            throw new InvalidDataException("增量包与发布清单不符。");
        var tag = Uri.EscapeDataString(update.Release.ReleaseId);
        var uri = new Uri($"https://github.com/{source.GitHubRepository}/releases/download/{tag}/{offer.File}");
        using var owned = _sharedClient is null ? await OpenNetworkAsync(uri, token) : null;
        await InstallerDownload.SaveVerifiedAsync(_sharedClient ?? owned!, uri, path, offer.Size, offer.Sha256, progress, token);
    }

    private Uri AssetUri(JsonElement asset, string tag)
    {
        var uri = new Uri(asset.GetProperty("browser_download_url").GetString()!, UriKind.Absolute);
        var expected = $"/{source.GitHubRepository}/releases/download/{Uri.EscapeDataString(tag)}/{Uri.EscapeDataString(asset.GetProperty("name").GetString()!)}";
        if (uri.Scheme != "https" || uri.Host != "github.com" || !uri.IsDefaultPort || uri.AbsolutePath != expected || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment) || !string.IsNullOrEmpty(uri.UserInfo))
            throw new InvalidDataException("发布文件地址不属于已配置的 GitHub 仓库。");
        return uri;
    }

    internal AvailableUpdate FullPackage(AssistantRelease target)
    {
        source.Validate();
        target.Validate(installer: true);
        if (!source.IsConfigured || target.ReleaseId != $"v{target.ProductVersion}.{target.BuildNumber}")
            throw new InvalidDataException("完整包来源不匹配，请重新检查更新。");
        var tag = Uri.EscapeDataString(target.ReleaseId);
        return new(target, new Uri($"https://github.com/{source.GitHubRepository}/releases/download/{tag}/{target.InstallerFile}"));
    }

    public Task<string> DownloadAsync(AvailableUpdate update, string directory, IProgress<double>? progress, CancellationToken token)
        => DownloadFileAsync(update, directory, value => progress?.Report(100d * value.BytesReceived / value.TotalBytes), token);

    internal async Task<string> DownloadFileAsync(AvailableUpdate update, string directory, Action<UpdateDownloadProgress>? progress, CancellationToken token)
    {
        source.Validate();
        if (!source.IsConfigured) throw new InvalidDataException("尚未配置更新仓库。");
        update.Release.Validate(installer: true);
        var expectedPath = $"/{source.GitHubRepository}/releases/download/{Uri.EscapeDataString(update.Release.ReleaseId)}/{Uri.EscapeDataString(update.Release.InstallerFile)}";
        if (update.DownloadUri.Scheme != "https" || update.DownloadUri.Host != "github.com" || !update.DownloadUri.IsDefaultPort || update.DownloadUri.AbsolutePath != expectedPath
            || !string.IsNullOrEmpty(update.DownloadUri.UserInfo) || !string.IsNullOrEmpty(update.DownloadUri.Query) || !string.IsNullOrEmpty(update.DownloadUri.Fragment))
            throw new InvalidDataException("安装包地址不属于已配置的 GitHub 仓库。");
        using var ownedClient = _sharedClient is null ? await OpenNetworkAsync(update.DownloadUri, token) : null;
        return await InstallerDownload.SaveAsync(_sharedClient ?? ownedClient!, update, directory, progress, token);
    }
}
