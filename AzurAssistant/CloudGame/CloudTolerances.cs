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

    /// <summary>
    /// Routes only. When slow minimap reads end the W hold before upstream's blocked check can jump, try upstream's own
    /// step-over (W + double jump) once before the "three stalled recoveries" stop.
    /// </summary>
    public bool LastResortJump { get; init; } = true;

    /// <summary>The loading screen after a teleport can outlast upstream's 60 s on the cloud machine; a limit, not a wait.</summary>
    public TimeSpan? TeleportArrivalTimeout { get; init; } = TimeSpan.FromMinutes(3);

    /// <summary>The cloud game's loading screen often outlasts upstream's 12 s before a route's first 「确认传送起点」; a limit, not a wait.</summary>
    public TimeSpan? StartConfirmTimeout { get; init; } = TimeSpan.FromSeconds(90);

    /// <summary>「实时辅助识别记录」: records what upstream's real-time recognizer sees without changing an observation.</summary>
    internal Func<Features.Realtime.IRealtimeRecognizer, Vision.PpOcrReader, Game.Interaction.InteractionAssets,
        Features.Realtime.IRealtimeRecognizer>? WrapRealtimeRecognizer { get; init; }

    /// <summary>
    /// 「导航识别记录」: records what upstream's navigation recognizer sees and applies the cloud-only readings of the
    /// minimap facing arrow and the movement-mode notice.
    /// </summary>
    internal Func<Game.Navigation.INavigationRecognizer, Vision.PpOcrReader, Game.Navigation.INavigationRecognizer>? WrapNavigationRecognizer { get; init; }

    /// <summary>Claims a commission confirmed before a disconnect (by kind and crisis type); null starts from 0 like upstream.</summary>
    internal Func<Features.Commissions.CommissionKind, string?, int>? PriorCommissionClaims { get; init; }
}
