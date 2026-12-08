using AzurAssistant.Contracts;

namespace AzurAssistant.Features.Lockpick;

/// <summary>Calibrated reference-space geometry (1920×1080) for chest lockpicking.</summary>
public static class LockpickLayout
{
    public const int ReferenceWidth = 1920;
    public const int ReferenceHeight = 1080;

    public const int TrackTopY = 250;
    public const int TrackBottomY = 828;
    public const int KeyScanTopY = 248;
    public const int KeyScanBottomY = 832;

    public const int MarginLeftStartX = 1312;
    public const int MarginLeftEndX = 1315;
    public const int CoreStartX = 1318;
    public const int CoreEndX = 1333;
    public const int MarginRightStartX = 1335;
    public const int MarginRightEndX = 1338;
    public const int KeyRightStartX = 1345;
    public const int KeyRightEndX = 1382;

    public static ClientPoint SafeClickPoint { get; } = new(960, 540);
}

public readonly record struct LockpickTargetBar(int Top, int Bottom)
{
    public int Height => Bottom - Top + 1;
    public double Center => (Top + Bottom) * 0.5;
}

public sealed record LockpickObservation(
    double? KeyY,
    double KeyPeakScore,
    double KeyRunnerUpScore,
    IReadOnlyList<LockpickTargetBar> Bars);

public sealed record LockpickTiming
{
    public TimeSpan IdleProbeInterval { get; init; } = TimeSpan.FromMilliseconds(100);
    public double PressLeadMilliseconds { get; init; } = 35.0;
    public double MaxIntraFrameWaitMilliseconds { get; init; } = 24.0;
    public double BarEdgeInsetPixels { get; init; } = 4.0;
    public double SameBarSuppressMilliseconds { get; init; } = 350.0;
    public double SameBarMatchRadiusPixels { get; init; } = 28.0;
    public double MinGlobalClickGapMilliseconds { get; init; } = 80.0;
    public double VelocityWindowMilliseconds { get; init; } = 140.0;
    public double MaxValidSpeedPixelsPerSecond { get; init; } = 2800.0;
    public double MinMotionSpeedPixelsPerSecond { get; init; } = 25.0;
    public int BarLostConfirmFrames { get; init; } = 2;
    public int ExitConfirmMisses { get; init; } = 2;
    public double StaleFrameMilliseconds { get; init; } = 50.0;
    public double RefreshDeadlineMilliseconds { get; init; } = 20.0;
    public double RefreshBackoffMilliseconds { get; init; } = 500.0;

    public static LockpickTiming Default { get; } = new();
}

public sealed record LockpickQuickCheckEvidence(
    bool Passed,
    bool ValidDimensions,
    double TitleWhiteRatio,
    double PromptWhiteRatio,
    int BottomDiamondCount);

public sealed record LockpickTemplateEvidence(string Id, double Score, bool Hit);

public sealed record LockpickPageEvidence(
    bool PageHit,
    LockpickQuickCheckEvidence QuickCheck,
    IReadOnlyList<LockpickTemplateEvidence> Templates);

public interface ILockpickRecognizer
{
    LockpickObservation Observe(FrameSnapshot frame);
}

public interface ILockpickPageGate
{
    bool QuickCheck(FrameSnapshot frame);
    bool IsLockpickPage(FrameSnapshot frame);
    bool IsActiveFast(FrameSnapshot frame);
    LockpickPageEvidence Inspect(FrameSnapshot frame);
}
