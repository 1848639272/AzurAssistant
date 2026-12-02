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

    /// <summary>A hatchery pile without a stationed Kibo has no 「孵化效率」 label; the four hatch slots identify the page instead.</summary>
    public bool HatcheryWithoutStationedPet { get; init; } = true;

    /// <summary>Egg badge threshold: on the video stream a badge can score just under upstream's 0.85.</summary>
    public double? HatcheryBadgeThreshold { get; init; } = 0.75;

    /// <summary>The 「解锁豪华版游记」 button on both battle-pass tabs (no-claim evidence, never clicked).</summary>
    public bool DeluxeLockedButton { get; init; } = true;

    /// <summary>
    /// 家园中枢: output bubbles that reappear while the hatchery piles are processed can hide a card's label and name, so
    /// upstream stops on a card it never confirms. Collect the building outputs once more and check the piles again first.
    /// </summary>
    public bool HatcheryRecollect { get; init; } = true;

    /// <summary>「实时辅助识别记录」: records what upstream's real-time recognizer sees without changing an observation.</summary>
    internal Func<Features.Realtime.IRealtimeRecognizer, Vision.PpOcrReader, Game.Interaction.InteractionAssets,
        Features.Realtime.IRealtimeRecognizer>? WrapRealtimeRecognizer { get; init; }
}
