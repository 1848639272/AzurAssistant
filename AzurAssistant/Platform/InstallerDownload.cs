using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using AzurAssistant.Runtime;

namespace AzurAssistant.Platform;

internal static class InstallerDownload
{
    internal static async Task<byte[]> ReadLimitedAsync(HttpResponseMessage response, int limit, CancellationToken token)
    {
        if (response.Content.Headers.ContentLength > limit) throw new InvalidDataException("更新响应过大。");
        await using var input = await response.Content.ReadAsStreamAsync(token);
        using var output = new MemoryStream();
        var buffer = new byte[16_384];
        int count;
        while ((count = await input.ReadAsync(buffer, token)) > 0)
        {
            if (output.Length + count > limit) throw new InvalidDataException("更新响应过大。");
            output.Write(buffer, 0, count);
        }
        return output.ToArray();
    }

    internal static async Task<string> SaveAsync(HttpClient http, AvailableUpdate update, string directory,
        Action<UpdateDownloadProgress>? progress, CancellationToken token)
    {
        update.Release.Validate(installer: true);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, update.Release.InstallerFile);
        return await SaveVerifiedAsync(http, update.DownloadUri, path, update.Release.InstallerSize,
            update.Release.InstallerSha256, progress, token);
    }

    internal static async Task<string> SaveVerifiedAsync(HttpClient http, Uri uri, string path, long size, string sha256,
        Action<UpdateDownloadProgress>? progress, CancellationToken token)
    {
        var partial = path + ".part";
        var ownedPartial = false;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(30));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd("AzurAssistant");
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is { } length && length != size)
                throw new InvalidDataException("安装包下载大小不匹配。");
            await using (var input = await response.Content.ReadAsStreamAsync(timeout.Token))
            await using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131_072, true))
            using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                ownedPartial = true;
                var buffer = new byte[131_072];
                long downloaded = 0;
                long lastBytes = 0;
                var clock = Stopwatch.StartNew();
                var lastTime = TimeSpan.Zero;
                var speed = 0d;
                void Report(bool complete)
                {
                    var now = clock.Elapsed;
                    var seconds = (now - lastTime).TotalSeconds;
                    if (!complete && seconds < .25) return;
                    if (downloaded > lastBytes) speed = (downloaded - lastBytes) / Math.Max(.001, seconds);
                    progress?.Invoke(new(downloaded, size, speed));
                    lastTime = now;
                    lastBytes = downloaded;
                }
                progress?.Invoke(new(0, size, 0));
                while (true)
                {
                    using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                    readTimeout.CancelAfter(TimeSpan.FromSeconds(30));
                    var count = await input.ReadAsync(buffer, readTimeout.Token);
                    if (count == 0) break;
                    downloaded += count;
                    if (downloaded > size) throw new InvalidDataException("安装包下载大小不匹配。");
                    hash.AppendData(buffer, 0, count);
                    await output.WriteAsync(buffer.AsMemory(0, count), timeout.Token);
                    if (downloaded < size) Report(false);
                }
                if (downloaded != size || !Convert.ToHexString(hash.GetHashAndReset())
                    .Equals(sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("安装包校验失败，请重新检查更新。");
                await output.FlushAsync(timeout.Token);
                output.Flush(flushToDisk: true);
                Report(true);
            }
            timeout.Token.ThrowIfCancellationRequested();
            File.Move(partial, path);
            ownedPartial = false;
            return path;
        }
        finally { if (ownedPartial) File.Delete(partial); }
    }
}
