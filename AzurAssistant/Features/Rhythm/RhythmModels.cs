using AzurAssistant.Contracts;

namespace AzurAssistant.Features.Rhythm;

public enum RhythmNoteColor { Blue, Pink, Purple }
public enum RhythmNoteKind { Tap, Hold }

/// <summary>A note seen in the reference frame. Hold notes carry both the head and the release end.</summary>
public sealed record RhythmNote(RhythmNoteColor Color, RhythmNoteKind Kind, double HeadX, double TailX, double Y,
    bool HeadClipped = false, bool TailClipped = false, bool TailVisible = true, int Segments = 1);

public interface IRhythmRecognizer
{
    IReadOnlyList<RhythmNote> Observe(FrameSnapshot frame);
}

public sealed record RhythmTiming
{
    /// <summary>Centre of the grey judgement ring in the 1920×1080 reference client area.</summary>
    public const int JudgeX = 587;
    public const int ReferenceWidth = 1920;
    public const int ReferenceHeight = 1080;

    /// <summary>Default note speed in reference pixels per second until multi-frame regression settles.</summary>
    public double DefaultSpeed { get; init; } = 720;
    public double PressLeadMilliseconds { get; init; } = 50;
    /// <summary>Minimum gap between consecutive hits so the game does not merge A/D taps into purple.</summary>
    public double MinHitIntervalMilliseconds { get; init; } = 60;
    /// <summary>A note further than this past the ring is given up instead of pressed late.</summary>
    public double MaxHitLatenessMilliseconds { get; init; } = 100;
    /// <summary>Minimum early release margin before an upcoming fitted note on the track.</summary>
    public double ConflictReleaseGapMilliseconds { get; init; } = 45;
    /// <summary>Only notes seen inside this clear region may start a new track.</summary>
    public double ClearTrackMinX { get; init; } = 1000;
    public double ClearTrackMaxX { get; init; } = 1400;
    public double TrackExpireMilliseconds { get; init; } = 800;
    public double MaxPredictionAgeMilliseconds { get; init; } = 650;
    public int MinFitSamples { get; init; } = 3;
    public double MinFitSpanMilliseconds { get; init; } = 80;
    /// <summary>A hold whose bar has not been observed for this long is released even without a visible tail.</summary>
    public double HoldLostMilliseconds { get; init; } = 350;

    public static RhythmTiming Default { get; } = new();
}
