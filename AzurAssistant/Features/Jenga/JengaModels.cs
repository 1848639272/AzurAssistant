using AzurAssistant.Contracts;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.Jenga;

/// <summary>Calibrated 1920×1080 reference-space layout for 祖赞卡之梯.</summary>
public static class JengaLayout
{
    public const int ReferenceWidth = 1920;
    public const int ReferenceHeight = 1080;

    /// <summary>Bottom-left rotating golden star next to the 5-digit score.</summary>
    public static PixelRegion StarRegion { get; } = new(48, 932, 90, 80);

    /// <summary>Top-left icon + title area ("祖赞卡之梯").</summary>
    public static PixelRegion TitleQuickRegion { get; } = new(46, 26, 178, 40);

    /// <summary>Bottom-left 5-digit score digits ("00000"), increments only on Perfect/Good.</summary>
    public static PixelRegion ScoreRegion { get; } = new(135, 948, 195, 48);

    /// <summary>Top-right current drop counter card (left of "/"), increments on every drop including Miss.</summary>
    public static PixelRegion CounterLeftRegion { get; } = new(1698, 102, 85, 68);

    /// <summary>Upper band where the yellow-and-white bird carries totems along the figure-eight orbit.</summary>
    public static PixelRegion BirdSearchRegion { get; } = new(420, 0, 1080, 460);

    /// <summary>Lower band covering the tower top across static start and high-layer sway.</summary>
    public static PixelRegion TowerSearchRegion { get; } = new(160, 540, 1600, 490);

    /// <summary>Left/right blurred scenery strips used to detect post-placement camera lift.</summary>
    public static PixelRegion LeftBackgroundStrip { get; } = new(180, 260, 240, 420);
    public static PixelRegion RightBackgroundStrip { get; } = new(1480, 220, 240, 420);
}

/// <summary>Observed piece geometry in 1920×1080 reference coordinates.</summary>
public readonly record struct JengaPiece(
    double X,
    double Top,
    double Bottom,
    double Width,
    double ReceivingFaceTop,
    double AngleDeg = 0.0,
    double Confidence = 1.0)
{
    public double Height => Bottom - Top;
    public double CenterY => (Top + Bottom) * 0.5;
}

/// <summary>Single-frame visual observation of the minigame scene.</summary>
public sealed record JengaObservation(
    JengaPiece? Bird,
    JengaPiece? Carried,
    JengaPiece? Tower,
    bool CameraMoving,
    double ForegroundSharpness,
    string SourceTag = "");

public enum JengaPlacementOutcome
{
    Unknown = 0,
    Success = 1,
    Miss = 2
}

/// <summary>Motion-predicted drop schedule evaluated against worst-case timing/flight/clock perturbations.</summary>
public readonly record struct JengaDropPlan(
    bool Ready,
    double DelaySeconds,
    double NominalOffsetPx,
    double WorstCaseErrorPx,
    double AllowedMarginPx,
    double FlightSeconds,
    double RelativeVelocityPxPerSec,
    double ScalePxPerUnit,
    bool IsPerfectBudget,
    string Reason)
{
    public static JengaDropPlan NotReady(string reason) =>
        new(false, 0, 0, double.PositiveInfinity, 0, 0, 0, 0, false, reason);
}

public sealed record JengaTiming
{
    public TimeSpan IdleProbeInterval { get; init; } = TimeSpan.FromMilliseconds(100);
    public int ExitConfirmMisses { get; init; } = 3;
    public double StaleFrameMilliseconds { get; init; } = 55.0;
    public double RefreshDeadlineMilliseconds { get; init; } = 20.0;
    public double RefreshBackoffMilliseconds { get; init; } = 400.0;

    /// <summary>Initial effective input + interpolation lead before online EMA calibration.</summary>
    public double InitialInputLeadMilliseconds { get; init; } = 45.0;
    public double MinInputLeadMilliseconds { get; init; } = 15.0;
    public double MaxInputLeadMilliseconds { get; init; } = 90.0;

    /// <summary>Only commit to a timed wait once the optimal release is within this horizon.</summary>
    public double CommitHorizonSeconds { get; init; } = 0.22;
    public double SearchHorizonSeconds { get; init; } = 0.36;

    /// <summary>Abort key press if OS scheduling overshoots the planned moment by more than this.</summary>
    public double LatePressDeadlineMilliseconds { get; init; } = 15.0;

    public double ShortObservationSpanSeconds { get; init; } = 0.55;
    public double FullObservationSpanSeconds { get; init; } = 1.40;
    public int ShortObservationMinSamples { get; init; } = 7;
    public int FullObservationMinSamples { get; init; } = 12;

    /// <summary>Try to satisfy tight Perfect error budget first; smoothly relax to Good after this wait.</summary>
    public double PerfectWaitTimeoutSeconds { get; init; } = 2.2;

    public double PostReleaseMinWaitSeconds { get; init; } = 0.35;
    public double PostReleaseMissGraceSeconds { get; init; } = 0.45;
    public double PostSuccessCameraSettleSeconds { get; init; } = 0.65;
    public double PostReleaseConfirmTimeoutSeconds { get; init; } = 2.60;
    public double TrackingLostResetSeconds { get; init; } = 4.20;
    public double MaxFrameAgeSeconds { get; init; } = 0.18;

    public static JengaTiming Default { get; } = new();
}

public sealed record JengaQuickCheckEvidence(
    bool Passed,
    bool ValidDimensions,
    double StarGoldRatio,
    double StarWhiteRatio,
    double TitleWhiteRatio);

public sealed record JengaTemplateEvidence(string Id, double Score, bool Hit);

public sealed record JengaPageEvidence(
    bool PageHit,
    JengaQuickCheckEvidence QuickCheck,
    IReadOnlyList<JengaTemplateEvidence> Templates);

public interface IJengaPageGate
{
    bool QuickCheck(FrameSnapshot frame);
    bool IsJengaPage(FrameSnapshot frame);
    bool IsActiveFast(FrameSnapshot frame);
    JengaPageEvidence Inspect(FrameSnapshot frame);
}

public interface IJengaVisionTracker : IDisposable
{
    JengaObservation Observe(FrameSnapshot frame);
    void CapturePreReleaseState(FrameSnapshot frame, JengaPiece carried);
    JengaPlacementOutcome EvaluatePlacementOutcome(FrameSnapshot frame, double elapsedSinceReleaseSeconds, double missGraceSeconds);
    void NotifyPlacementOutcome(JengaPlacementOutcome outcome);
    void Reset(bool clearLearned = false);
}

public interface IJengaMotionPredictor
{
    double CurrentInputLeadSeconds { get; }
    bool HasCalibratedOrbit { get; }
    string DiagnosticSummary => "";
    JengaDropPlan Update(JengaObservation observation, TimeSpan observedAt, TimeSpan now);
    void MarkReleased(TimeSpan releasedAt, JengaPiece releasedPiece);
    void NotifyPlacementOutcome(JengaPlacementOutcome outcome);
    void Reset(bool clearOrbit = false);
}
