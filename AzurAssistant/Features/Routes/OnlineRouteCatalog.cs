using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AzurAssistant.Features.Routes;

internal sealed record OnlineRoute(string Name, string Description, string Map, string Category,
    string Author, int Steps, string Path, string Sha256)
{
    public string Summary => $"{Category}  ·  {Map}  ·  {Steps} 步  ·  {Author}";
    public bool Matches(string category, string text) =>
        (category == "全部" || category == Category) &&
        (Name.Contains(text, StringComparison.OrdinalIgnoreCase) ||
         Description.Contains(text, StringComparison.OrdinalIgnoreCase) ||
         Map.Contains(text, StringComparison.OrdinalIgnoreCase) ||
         Author.Contains(text, StringComparison.OrdinalIgnoreCase));
}

internal sealed class OnlineRouteCatalog(HttpClient client)
{
    internal const string Repository = "https://github.com/1848639272/AzurAssistant-Routes";
    private const string Source = "https://raw.githubusercontent.com/1848639272/AzurAssistant-Routes/main/";
    private const int MaxBytes = 2 * 1024 * 1024;
    private sealed record Index(int SchemaVersion, OnlineRoute[] Routes);

    internal async Task<OnlineRoute[]> LoadAsync(CancellationToken token)
    {
        var bytes = await GetAsync("index.json", token);
        var index = JsonSerializer.Deserialize<Index>(bytes, new JsonSerializerOptions
            { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, MaxDepth = 6 });
        if (index is not { SchemaVersion: 1, Routes.Length: <= 3000 })
            throw new InvalidDataException("路线索引格式无效，请稍后刷新。");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in index.Routes)
        {
            Validate(entry);
            if (!names.Add(entry.Name)) throw new InvalidDataException("仓库中有重复路线名，请联系维护者。");
        }
        return index.Routes;
    }

    private static void Validate(OnlineRoute item)
    {
        if (item is null || string.IsNullOrWhiteSpace(item.Name) || item.Name.Length > 80 ||
            item.Description is not { Length: <= 400 } || item.Map is not { Length: > 0 and <= 40 } ||
            item.Steps is < 1 or > 2000 || item.Path is not { Length: > 0 and < 300 } ||
            item.Author is null || !Regex.IsMatch(item.Author, @"\A[A-Za-z0-9-]{1,39}\z") ||
            item.Sha256 is not { Length: 64 } || !item.Sha256.All(Uri.IsHexDigit))
            throw new InvalidDataException("路线索引中有无效条目。");
        var parts = item.Path.Split('/');
        bool builtIn = item.Category == "助手内置";
        var directoryOk = builtIn
            ? parts.Length == 2 && parts[0] == item.Category && item.Author == "AzurAssistant"
            : item.Category is "采集" or "扫图" or "测试"
                && (parts.Length == 3 || parts.Length == 4 && parts[0] == "玩家路线")
                && parts[^3] == item.Category && parts[^2] == item.Author;
        if (!directoryOk || item.Name.StartsWith("【内置】", StringComparison.Ordinal) != builtIn ||
            parts[^1].Length <= 5 || !parts[^1].EndsWith(".json", StringComparison.Ordinal) ||
            parts[^1].IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidDataException("仓库路线的目录或文件名不合法。");
    }

    internal async Task<RouteDefinition> DownloadAsync(OnlineRoute item, RouteStore store, CancellationToken token)
    {
        Validate(item);
        var path = string.Join("/", item.Path.Split('/').Select(Uri.EscapeDataString));
        var bytes = await GetAsync(path, token);
        if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(item.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("文件与索引不一致，请刷新后再试。");
        token.ThrowIfCancellationRequested();
        var route = store.ReadBytes(bytes, out var mapName);
        route.RequireRunnable();
        if (mapName != item.Map || route.Name != item.Name || (route.Description ?? "") != item.Description || route.Points.Count != item.Steps)
            throw new InvalidDataException("路线内容与目录不一致，请刷新后再试。");
        return route;
    }

    private async Task<byte[]> GetAsync(string path, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        using var request = new HttpRequestMessage(HttpMethod.Get, Source + path);
        request.Headers.UserAgent.ParseAdd("AzurAssistant/1.0");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            throw new InvalidDataException("仓库尚未发布索引或此路线已移除，请稍后刷新。");
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > MaxBytes) throw new InvalidDataException("文件超过 2 MiB。");
        await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
        using var buffer = new MemoryStream();
        var chunk = new byte[16384];
        int read;
        while ((read = await stream.ReadAsync(chunk, deadline.Token)) > 0)
        {
            if (buffer.Length + read > MaxBytes) throw new InvalidDataException("文件超过 2 MiB。");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }
}
