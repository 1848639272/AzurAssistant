using System.Collections;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AzurAssistant.Runtime;

public sealed record DailyRouteChoice(string File, string Name, bool AutoPickup);

[JsonConverter(typeof(DailyRouteListConverter))]
public sealed class DailyRouteList(IEnumerable<DailyRouteChoice> entries) : IReadOnlyList<DailyRouteChoice>, IEquatable<DailyRouteList>
{
    private readonly DailyRouteChoice[] _entries = entries.ToArray();
    public int Count => _entries.Length;
    public DailyRouteChoice this[int index] => _entries[index];
    public IEnumerator<DailyRouteChoice> GetEnumerator() => ((IEnumerable<DailyRouteChoice>)_entries).GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    public bool Equals(DailyRouteList? other) => other is not null && _entries.SequenceEqual(other._entries);
    public override bool Equals(object? obj) => obj is DailyRouteList list && Equals(list);
    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var entry in _entries) hash.Add(entry);
        return hash.ToHashCode();
    }
}

public sealed class DailyRouteListConverter : JsonConverter<DailyRouteList>
{
    public override DailyRouteList Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
        new(JsonSerializer.Deserialize<DailyRouteChoice[]>(ref reader, options) ?? throw new JsonException("路线列表为空值。"));
    public override void Write(Utf8JsonWriter writer, DailyRouteList value, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(writer, value.ToArray(), options);
}

public static class GameModes
{
    public const string Local = "Local";
    public const string Cloud = "Cloud";
    public static bool IsCloud(string? mode) => string.Equals(mode, Cloud, StringComparison.OrdinalIgnoreCase);
}

public sealed record AssistantSettings
{
    public int SchemaVersion { get; init; } = 1;
    public string GameExecutablePath { get; init; } = "";
    public bool AutoConnect { get; init; }
    public bool AutoUpdate { get; init; }
    public bool UseMirrorChyan { get; init; }
    public string ProtectedMirrorKey { get; init; } = "";
    public bool AutoRunDaily { get; init; }
    public bool RandomInteractionDelay { get; init; }
    public bool LowPerformanceMode { get; init; }
    public bool ShowPreview { get; init; } = true;
    public bool ShowGameStatusBorder { get; init; } = true;
    public bool ShowGameStatusLog { get; init; }
    public int GameStatusLogScalePercent { get; init; } = 100;
    public bool CloseToTray { get; init; }
    public bool DarkMode { get; init; }
    public string PauseHotkey { get; init; } = "F9";
    public string StopHotkey { get; init; } = "F10";
    public bool LaunchGame { get; init; }
    public bool EnterGame { get; init; } = true;
    public bool CustomRoutes { get; init; }
    public DailyRouteList DailyRoutes { get; init; } = new([]);
    public bool ExitGame { get; init; }
    public int ExitGameDelaySeconds { get; init; }
    public bool CloseAssistantAfterExitGame { get; init; }
    public bool ClaimMail { get; init; }
    public bool Shop { get; init; }
    public bool HomeCakesOnly { get; init; }
    public bool HomeCollectHatched { get; init; }
    public bool HomeStartHatching { get; init; }
    public bool HomeCenter { get; init; }
    public bool ClaimActivity { get; init; }
    public bool ClaimBattlePass { get; init; }
    public bool DailyCommissions { get; init; }
    public bool WeeklyEchoes { get; init; }
    public bool CrisisRaids { get; init; }
    public bool StoryCommissions { get; init; }
    public string DailyTaskOrder { get; init; } = "";
    public bool AutoSkipDialogue { get; init; }
    public bool AutoPickup { get; init; }
    public PickupPreferences PickupAllowlist { get; init; } = PickupPreferences.AllEnabled;
    public bool AutoMining { get; init; }
    public bool AutoLogging { get; init; }
    public bool RealtimeFastMode { get; init; }
    public bool AutoTeleport { get; init; }
    public bool HideUid { get; init; }

    /// <summary>"Local" or "Cloud" (official web cloud game); applied on the next start.</summary>
    public string GameMode { get; init; } = GameModes.Local;
    /// <summary>A fixed 1920×1080 page viewport keeps the stream at the recognition reference size.</summary>
    public bool CloudLock1080p { get; init; } = true;
    public bool CloudGameMuted { get; init; }
    public int CloudPanelWidth { get; init; } = 640;
    public bool CloudSidebarCollapsed { get; init; }
    public string CloudCollapseHotkey { get; init; } = "F8";
    public string CloudFullscreenHotkey { get; init; } = "F11";
    /// <summary>Turn the camera from raw mouse input instead of the browser's locked movement.</summary>
    public bool CloudRawMouseFix { get; init; } = true;
    /// <summary>1 (or 0 = unset) turns as fast as Edge.</summary>
    public double CloudMouseSensitivity { get; init; }
    /// <summary>启动游戏 refuses below this many free minutes without a pass card; 0 = no check.</summary>
    public int CloudMinFreeMinutes { get; init; } = 30;
    /// <summary>"auto" (page worker with fallback) or "main" (the page's main thread).</summary>
    public string CloudCaptureMode { get; init; } = "auto";
    /// <summary>Saves hard frames (UID blacked out) to logs\cloud for offline replay.</summary>
    public bool CloudRealtimeSamples { get; init; } = true;
    /// <summary>Registered only while a recording draft is open.</summary>
    public string CloudRecordPointHotkey { get; init; } = "F7";
    public bool CloudNavigationSamples { get; init; } = true;
    public bool CloudNotifications { get; init; } = true;
    /// <summary>The assistant plays the sound itself, so do-not-disturb does not mute it.</summary>
    public bool CloudNotificationSound { get; init; } = true;

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsCloudMode => GameModes.IsCloud(GameMode);

    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasRealtimeSelection => HasRealtimeActions || HideUid;
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasRealtimeActions => AutoSkipDialogue || AutoPickup || AutoMining || AutoLogging || AutoTeleport;
}
