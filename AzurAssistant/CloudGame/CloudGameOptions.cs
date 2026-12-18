using System.IO;
using System.Text.Json;

namespace AzurAssistant.CloudGame;

/// <summary>Fixed configuration of the cloud game backend. Page-specific rules live in assets/cloud/page-rules.json.</summary>
public static class CloudGameOptions
{
    public const int ReferenceWidth = 1920;
    public const int ReferenceHeight = 1080;
    public const string SelfTestHost = "azur-selftest.local";
    public static string SelfTestUrl => $"https://{SelfTestHost}/selftest.html";

    // The page can round the stream independently on each axis while its CSS box stays at 1080p.
    internal const int StreamTolerance = 8;

    internal static bool HasReferenceAspect(double width, double height) =>
        width > 0 && height > 0 && Math.Abs(width / height - (double)ReferenceWidth / ReferenceHeight) <= 0.02;

    internal static bool IsFullSize(int width, int height) =>
        HasReferenceAspect(width, height) &&
        (width >= ReferenceWidth && height >= ReferenceHeight ||
         Math.Abs(width - ReferenceWidth) <= StreamTolerance && Math.Abs(height - ReferenceHeight) <= StreamTolerance);

    internal static bool IsFullStream(CloudGameElement? stream) =>
        stream is not null && IsFullSize(stream.Width, stream.Height) && HasReferenceAspect(stream.CssWidth, stream.CssHeight);

    internal static bool IsUsableFrame(int width, int height, CloudGameElement stream, bool locked) =>
        locked ? IsFullSize(width, height) && IsFullStream(stream)
            : HasReferenceAspect(width, height) && HasReferenceAspect(stream.Width, stream.Height)
                && HasReferenceAspect(stream.CssWidth, stream.CssHeight);

    /// <summary>Keeps Chromium painting, decoding and running timers while the assistant window is covered by other windows.</summary>
    public const string BrowserArguments =
        "--disable-features=CalculateNativeWinOcclusion " +
        "--disable-background-timer-throttling " +
        "--disable-renderer-backgrounding " +
        "--disable-backgrounding-occluded-windows " +
        "--autoplay-policy=no-user-gesture-required";

    public static string AssetDirectory => Path.Combine(AppContext.BaseDirectory, "assets", "cloud");

    /// <summary>Browser profile owned by the assistant; never the system Edge profile.</summary>
    public static string DataDirectory(string dataRoot) => Path.Combine(dataRoot, "cloudgame-data");
}

/// <param name="Resumable">A disconnect the assistant may re-enter after during a 一条龙 or route (time used up, risk
/// control and unknown texts are not).</param>
public sealed record CloudTextRule(string Text, string Reason, bool Resumable = false);

public sealed record CloudPageRules(
    int SchemaVersion,
    string CloudGameUrl,
    string[] TrustedOrigins,
    string[] GameElementIds,
    string DisconnectedClassPrefix,
    CloudTextRule[] Fatal,
    CloudTextRule[] Transient,
    CloudTextRule[] NotInGame,
    string[]? InputElementIds = null,
    CloudPageTexts? Page = null)
{
    /// <summary>
    /// The element the player's keyboard switch is attached to (first one present wins). The Welink SDK forwards
    /// keys only after this element gains focus or the mouse enters it, and stops when the mouse leaves it.
    /// </summary>
    public string[] KeyboardTargets => InputElementIds is { Length: > 0 } ids ? ids : ["gamePlayLayer", "WelinkGameVideo"];

    public static CloudPageRules Load()
    {
        var path = Path.Combine(CloudGameOptions.AssetDirectory, "page-rules.json");
        var rules = JsonSerializer.Deserialize<CloudPageRules>(File.ReadAllText(path))
            ?? throw new InvalidDataException("云游戏页面规则为空。");
        if (rules.SchemaVersion is not (1 or 2) || string.IsNullOrWhiteSpace(rules.CloudGameUrl) || rules.TrustedOrigins is not { Length: > 0 }
            || rules.GameElementIds is null || rules.Fatal is null || rules.Transient is null || rules.NotInGame is null)
            throw new InvalidDataException("云游戏页面规则格式不受支持：" + path);
        if (rules.Page is null) throw new InvalidDataException("云游戏页面规则缺少网页按钮规则（Page，规则版本 2）：" + path);
        return rules;
    }
}

/// <summary>Texts of the cloud web page itself, kept in page-rules.json so a page update only needs that file changed.</summary>
public sealed record CloudPageTexts(
    string[] ShopPaths,
    string[] LoginTexts,
    string[] LoginFormTexts,
    string[] StartTexts,
    string NodeDialogTitle,
    string NodeStartPattern,
    string[] TimeExhaustedTexts,
    string[] QueueTexts,
    string[] PaidQueueTexts,
    string[] QueueFailedTexts,
    string[] VerificationTexts,
    string[] DailyRewardTexts,
    string DailyRewardHint,
    string[] DismissTexts,
    string FloatingBallAlt,
    string ExitEntryText,
    string ExitDialogText,
    string[] ExitConfirmTexts,
    string[] DenyWords);
