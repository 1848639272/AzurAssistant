using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AzurAssistant.Runtime;

public sealed record UpdateSource(int SchemaVersion = 1, string GitHubRepository = "")
{
    public string MirrorDeltaResource { get; init; } = "";
    public bool IsConfigured => !string.IsNullOrEmpty(GitHubRepository);
    public void Validate()
    {
        if (SchemaVersion != 1 || GitHubRepository is null ||
            (IsConfigured && !Regex.IsMatch(GitHubRepository, @"\A[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+\z")))
            throw new InvalidDataException("GitHub 更新源配置无效。");
    }
}

public sealed record AssistantRelease : IComparable<AssistantRelease>
{
    public int SchemaVersion { get; init; } = 1;
    public string Product { get; init; } = "AzurAssistant";
    public string ProductVersion { get; init; } = "1.0.13";
    public long BuildNumber { get; init; }
    public string ReleaseId { get; init; } = "development";
    public string Architecture { get; init; } = "win-x64";
    public string InstallerFile { get; init; } = "";
    public string InstallerSha256 { get; init; } = "";
    public long InstallerSize { get; init; }
    private static (Version Core, int Stage, long Iteration, long Date) VersionKey(string value)
    {
        var match = Regex.Match(value ?? "", @"\Av?(\d+\.\d+\.\d+)(?:[-_]?(alpha|beta|rc)(?:[.-]?(\d+))?(?:[_-](\d{8}))?)?\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!match.Success || !Version.TryParse(match.Groups[1].Value, out var core)
            || !long.TryParse(match.Groups[3].Success ? match.Groups[3].Value : "0", out var iteration))
            throw new InvalidDataException("无法解析发布版本号：" + value);
        var stage = match.Groups[2].Value.ToLowerInvariant() switch { "alpha" => 0, "beta" => 1, "rc" => 2, _ => 3 };
        return (core, stage, iteration, match.Groups[4].Success ? long.Parse(match.Groups[4].Value, System.Globalization.CultureInfo.InvariantCulture) : 0);
    }
    // Packaged releases are tagged v{ProductVersion}.{BuildNumber}; other tag formats use their manifest.
    public static AssistantRelease? FromReleaseTag(string tag)
    {
        var end = tag.LastIndexOf('.');
        if (!tag.StartsWith('v') || end < 2 || !long.TryParse(tag.AsSpan(end + 1), out var build) || build <= 0) return null;
        var version = tag[1..end];
        try { _ = VersionKey(version); }
        catch (InvalidDataException) { return null; }
        return new() { ReleaseId = tag, ProductVersion = version, BuildNumber = build };
    }
    public int CompareTo(AssistantRelease? other)
    {
        if (other is null) return 1;
        var comparison = VersionKey(ProductVersion).CompareTo(VersionKey(other.ProductVersion));
        return comparison != 0 ? comparison : BuildNumber.CompareTo(other.BuildNumber);
    }
    public void Validate(bool installer = false)
    {
        if (SchemaVersion != 1 || Product != "AzurAssistant" || Architecture != "win-x64" || BuildNumber < 0
            || string.IsNullOrWhiteSpace(ProductVersion) || string.IsNullOrWhiteSpace(ReleaseId))
            throw new InvalidDataException("发布信息不兼容。");
        _ = VersionKey(ProductVersion);
        if (installer && (BuildNumber == 0 || string.IsNullOrEmpty(InstallerFile)
            || !Regex.IsMatch(InstallerFile, @"\AAzurAssistant-[A-Za-z0-9_.-]+-setup\.exe\z")
            || !Regex.IsMatch(InstallerSha256 ?? "", @"\A[0-9a-fA-F]{64}\z")
            || InstallerSize is <= 0 or > 2_000_000_000))
            throw new InvalidDataException("发布安装包信息无效。");
    }
}

public sealed record AvailableUpdate(AssistantRelease Release, Uri DownloadUri)
{
    internal DeltaOffer? Delta { get; init; }
}

internal sealed record DeltaOffer(int Format, string[] From, string File, long Size, string Sha256)
{
    internal bool ValidFor(AssistantRelease target) =>
        Format == 1 && From is { Length: > 0 and <= 16 } &&
        From.All(tag => tag is { Length: > 0 and <= 100 } && AssistantRelease.FromReleaseTag(tag) is { } prior &&
            prior.ReleaseId == $"v{prior.ProductVersion}.{prior.BuildNumber}" && prior.CompareTo(target) < 0) &&
        Size > 0 && Size < target.InstallerSize && File == target.InstallerFile.Replace("-setup.exe", "-delta.zip") &&
        ValidHash(Sha256);

    internal static bool ValidHash(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
}
public enum UpdateCheckStatus { NotConfigured, Skipped, Current, Available, Failed }
public sealed record UpdateCheckResult(UpdateCheckStatus Status, string Message, AvailableUpdate? Update = null);

/// <summary>Daily reminder persistence is separate from the user's preferences; manual checks always bypass it.</summary>
public sealed class AssistantUpdate(UpdateSource source, AssistantRelease installed,
    Func<CancellationToken, Task<AvailableUpdate?>> check, string statePath, Action<string> log,
    Func<DateOnly>? today = null)
{
    private bool _checking;
    public bool IsNewer(AssistantRelease candidate) => candidate.CompareTo(installed) > 0;
    public async Task<UpdateCheckResult> CheckAsync(bool automatic, bool enabled, CancellationToken token = default,
        Func<CancellationToken, Task<AvailableUpdate?>>? mirrorCheck = null)
    {
        if (_checking) return new(UpdateCheckStatus.Skipped, "正在检查更新。");
        _checking = true;
        try
        {
            source.Validate(); installed.Validate();
            var channel = mirrorCheck is null ? source.GitHubRepository : "MirrorChyan/AzurAssistant";
            if (mirrorCheck is null && !source.IsConfigured) return new(UpdateCheckStatus.NotConfigured, "尚未配置 GitHub 更新仓库。");
            if (automatic)
            {
                if (!enabled) return new(UpdateCheckStatus.Skipped, "自动更新已关闭。");
                var day = (today?.Invoke() ?? DateOnly.FromDateTime(DateTime.Now)).ToString("yyyy-MM-dd");
                if (File.Exists(statePath))
                {
                    var previous = JsonSerializer.Deserialize<DailyUpdateState>(File.ReadAllText(statePath))
                        ?? throw new InvalidDataException("自动检查记录为空。");
                    if (previous.SchemaVersion != 1) throw new InvalidDataException("自动检查记录版本不兼容。");
                    if (previous.Repository == channel && previous.LocalDate == day)
                        return new(UpdateCheckStatus.Skipped, "今天已经自动检查过更新。");
                }
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(statePath))!);
                File.WriteAllText(statePath + ".tmp", JsonSerializer.Serialize(new DailyUpdateState(1, channel, day)));
                File.Move(statePath + ".tmp", statePath, true);
            }
            var update = await (mirrorCheck ?? check)(token);
            if (update is null) return new(UpdateCheckStatus.Current, "暂无已发布的版本。");
            if (!IsNewer(update.Release)) return new(UpdateCheckStatus.Current, $"最新发布版本：v{update.Release.ProductVersion}。当前无需更新。");
            return new(UpdateCheckStatus.Available, "发现新版本。", update);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            var host = mirrorCheck is null ? "GitHub" : "Mirror酱";
            log($"连接 {host} 失败。");
            return new(UpdateCheckStatus.Failed, $"连接 {host} 失败，请检查网络后重试。");
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or JsonException or ArgumentException
            or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            log($"检查更新失败：{ex.Message}");
            return new(UpdateCheckStatus.Failed, $"检查更新失败：{ex.Message}");
        }
        finally { _checking = false; }
    }
    private sealed record DailyUpdateState(int SchemaVersion, string Repository, string LocalDate);
}
