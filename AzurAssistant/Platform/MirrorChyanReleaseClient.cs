using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using AzurAssistant.Runtime;

namespace AzurAssistant.Platform;

internal sealed class MirrorChyanReleaseClient(HttpClient api, HttpClient downloads, string deltaResource = "")
{
    private static readonly Uri Endpoint = new("https://mirrorchyan.com/api/resources/AzurAssistant/latest?os=win&arch=x64&channel=stable&user_agent=AzurAssistant_desktop");

    public async Task<AvailableUpdate?> CheckAsync(CancellationToken token) => await QueryAsync(null, token);

    internal async Task<AvailableUpdate> ResolveAsync(AssistantRelease expected, string key, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(key))
            throw new InvalidDataException("请填写自己的 Mirror酱 CDK 后重新检查更新，或选择 GitHub 下载。");
        var resolved = await QueryAsync(key.Trim(), token);
        if (resolved.Release.ReleaseId != expected.ReleaseId || expected.InstallerSize > 0 &&
            (expected.InstallerSize != resolved.Release.InstallerSize ||
             !string.Equals(expected.InstallerSha256, resolved.Release.InstallerSha256, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Mirror酱 上的最新版本已经变化，请重新检查更新。");
        return resolved;
    }

    private async Task<AvailableUpdate> QueryAsync(string? key, CancellationToken token, Uri? resource = null)
    {
        var endpoint = resource ?? Endpoint;
        var uri = key is null ? endpoint : new Uri(endpoint.AbsoluteUri + "&cdk=" + Uri.EscapeDataString(key));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.UserAgent.ParseAdd("AzurAssistant");
        using var response = await api.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        using var json = JsonDocument.Parse(await InstallerDownload.ReadLimitedAsync(response, 1_000_000, timeout.Token));
        var root = json.RootElement;
        if (!root.TryGetProperty("code", out var raw) || !raw.TryGetInt32(out var code))
            throw new InvalidDataException("Mirror酱 返回的版本信息无效。");
        if (code != 0 || !response.IsSuccessStatusCode)
            throw new InvalidDataException(code switch
            {
                7001 => "Mirror酱 CDK 已过期。",
                7002 => "Mirror酱 CDK 无效，请检查输入。",
                7003 => "Mirror酱 CDK 今日下载次数已用完。",
                7004 => "此 Mirror酱 CDK 不适用于蔚蓝助手。",
                7005 => "此 Mirror酱 CDK 已被停用。",
                8001 => "Mirror酱 当前没有匹配 Windows x64 的安装包。",
                8009 => "此 Mirror酱 测试 CDK 不支持实际下载。",
                _ => $"Mirror酱 请求失败（{(int)response.StatusCode} / {code}）。"
            });
        var data = root.GetProperty("data");
        var tag = data.GetProperty("version_name").GetString();
        var release = tag is null ? null : AssistantRelease.FromReleaseTag(tag);
        if (release is null) throw new InvalidDataException("Mirror酱 版本标签格式无效。");
        if (key is null) return new(release, Endpoint);
        if (!data.TryGetProperty("url", out var link) || !Uri.TryCreate(link.GetString(), UriKind.Absolute, out var url)
            || url.Scheme != Uri.UriSchemeHttps || !url.IsDefaultPort || url.UserInfo.Length != 0 || url.Fragment.Length != 0)
            throw new InvalidDataException("Mirror酱 未提供有效的下载地址，请检查 CDK 或改用 GitHub。");
        if (data.TryGetProperty("update_type", out var type) && type.GetString() != "full")
            throw new InvalidDataException("Mirror酱 返回的包不是完整安装包。");
        release = release with
        {
            InstallerFile = $"AzurAssistant-{release.ProductVersion}.{release.BuildNumber}-win-x64-setup.exe",
            InstallerSize = data.GetProperty("filesize").GetInt64(),
            InstallerSha256 = data.GetProperty("sha256").GetString() ?? ""
        };
        release.Validate(installer: true);
        return new(release, url);
    }

    // A separately configured resource serves our complete delta ZIP. Never interpret a generic diff as this format.
    private DeltaPlan? Plan(AssistantRelease? installed, AssistantRelease full, string key, IProgress<string>? status, string root)
    {
        if (installed is null || string.IsNullOrEmpty(deltaResource) || deltaResource.Length > 64 ||
            deltaResource.Equals("AzurAssistant", StringComparison.OrdinalIgnoreCase) ||
            !deltaResource.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) return null;
        var endpoint = new Uri(Endpoint.AbsoluteUri.Replace("/AzurAssistant/", "/" + deltaResource + "/"));
        return new(installed, root, status, async ct =>
        {
            var package = await QueryAsync(key.Trim(), ct, endpoint);
            if (package.Release.ReleaseId != full.ReleaseId) throw new InvalidDataException("镜像增量包版本不匹配。");
            // The mirror only reports the asset hash. The verified recipe must explicitly name this source build.
            var offer = new DeltaOffer(1, [installed.ReleaseId], full.InstallerFile.Replace("-setup.exe", "-delta.zip"),
                package.Release.InstallerSize, package.Release.InstallerSha256);
            return new DeltaSource(offer, (path, report, token) => InstallerDownload.SaveVerifiedAsync(downloads,
                package.DownloadUri, path, offer.Size, offer.Sha256, report, token));
        });
    }

    internal async Task<PendingUpdatePackage> DownloadAsync(UpdatePackageStore store, AssistantRelease expected,
        string key, IProgress<UpdateDownloadProgress> progress, CancellationToken token, PendingUpdatePackage? pending,
        AssistantRelease? installed = null, IProgress<string>? status = null, string? root = null)
    {
        var package = await ResolveAsync(expected, key, token);
        async Task<string> Save(AvailableUpdate item, string directory, Action<UpdateDownloadProgress>? report, CancellationToken ct)
        {
            try { return await InstallerDownload.SaveAsync(downloads, item, directory, report, ct); }
            catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.Gone)
            {
                var fresh = await ResolveAsync(expected, key, ct);
                if (fresh.Release.InstallerSize != item.Release.InstallerSize ||
                    !string.Equals(fresh.Release.InstallerSha256, item.Release.InstallerSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Mirror酱 安装包已变化，请重新检查更新。");
                return await InstallerDownload.SaveAsync(downloads, fresh, directory, report, ct);
            }
        }
        return await store.DownloadAsync(package, Save, progress, token, pending,
            Plan(installed, package.Release, key, status, root ?? AppContext.BaseDirectory));
    }
}
