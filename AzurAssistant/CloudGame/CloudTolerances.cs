namespace AzurAssistant.CloudGame;

/// <summary>
/// Recognition and timing allowances for the video stream of the cloud game. Passed only in cloud mode; every upstream
/// recognizer and task that accepts it behaves exactly like the upstream release when it is null (local client mode).
/// </summary>
public sealed record CloudTolerances
{
    public static CloudTolerances Cloud { get; } = new();

    /// <summary>The small 「F1」 label vanishes in its tight OCR box; retry once in a slightly larger box.</summary>
    public bool WideAutoKeyRetry { get; init; } = true;

    /// <summary>Leaving any dungeon shows a loading screen of over 25 s; upstream allows the long wait after 往厄残影 only.</summary>
    public bool LongDungeonExit { get; init; } = true;

    /// <summary>Egg badge threshold: on the video stream a badge can score just under upstream's 0.85.</summary>
    public double? HatcheryBadgeThreshold { get; init; } = 0.75;

    /// <summary>The 「解锁豪华版游记」 button on both battle-pass tabs (no-claim evidence, never clicked).</summary>
    public bool DeluxeLockedButton { get; init; } = true;

    /// <summary>「进入游戏」 after 「开始旅程」: the cloud loading screen often exceeds upstream's 60 s.</summary>
    public TimeSpan EnterGameTimeout { get; init; } = TimeSpan.FromMinutes(3);

    /// <summary>
    /// A crisis list name that is not a known crisis name (the stream dropped a character) is re-read at 2x like a
    /// low-confidence one; the re-read is taken only when it is a known name.
    /// </summary>
    public bool CrisisNameReread { get; init; } = true;

    /// <summary>Saves a frame under logs/cloud with a tag and logs where (set by the app; null in offline tools).</summary>
    public Func<Contracts.FrameSnapshot, string, Action<string>, Task>? SaveDiagnosticFrame { get; init; }

    /// <summary>「实时辅助识别记录」: records what upstream's real-time recognizer sees without changing an observation.</summary>
    internal Func<Features.Realtime.IRealtimeRecognizer, Vision.PpOcrReader, Game.Interaction.InteractionAssets,
        Features.Realtime.IRealtimeRecognizer>? WrapRealtimeRecognizer { get; init; }
}
