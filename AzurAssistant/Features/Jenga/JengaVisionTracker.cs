using System.Runtime.InteropServices;
using AzurAssistant.Contracts;
using AzurAssistant.Vision;
using OpenCvSharp;

namespace AzurAssistant.Features.Jenga;

/// <summary>
/// Pure traditional computer-vision tracker for 祖赞卡之梯 (Route A: zero ML models, zero totem templates).
/// Operates in half-resolution 960×540 space for speed while emitting 1920×1080 coordinates.
/// Combines camera-lift phase correlation, upper-band running median background modeling,
/// multi-tier HSV bird anchoring, shape-agnostic carried contour + ReceivingFaceTop estimation,
/// clipped-gradient DoF + center-surround objectness tower cold-start, and LK optical-flow + rigid affine sway tracking.
/// </summary>
public sealed class JengaVisionTracker : IJengaVisionTracker
{
    private const int HalfWidth = JengaLayout.ReferenceWidth / 2;   // 960
    private const int HalfHeight = JengaLayout.ReferenceHeight / 2; // 540

    private static readonly Rect UpperBandHalf = new(210, 0, 540, 350);
    private static readonly Rect BirdRegionHalf = new(210, 0, 540, 175);
    private static readonly Rect TowerRegionHalf = new(80, 270, 800, 245);
    private static readonly Rect LeftStripHalf = new(90, 130, 120, 210);
    private static readonly Rect RightStripHalf = new(740, 110, 120, 210);

    private static readonly (Scalar Lower, Scalar Upper)[] BirdYellowTiers =
    [
        (new Scalar(15, 80, 140), new Scalar(42, 255, 255)),
        (new Scalar(15, 55, 130), new Scalar(42, 255, 255)),
        (new Scalar(15, 50, 120), new Scalar(42, 255, 255))
    ];
    private static readonly Scalar WhitePlumageLower = new(0, 0, 175);
    private static readonly Scalar WhitePlumageUpper = new(179, 75, 255);

    private const int MaxBgFrames = 9;
    private const int MaxTowerBgFrames = 7;
    private const int MinBgSamplesForSubtraction = 4;
    private const double BgSampleIntervalSeconds = 0.12;
    private const double TowerBgSampleIntervalSeconds = 0.25;
    private const int GradientClip = 18;
    private const double TowerMotionConfirmedMinEnergy = 4.2;
    private const double TowerMotionConfirmMinDiff = 3.5;
    private const double TowerOpticalFlowMinEnergy = 3.5;

    private readonly Mat _kernel3 = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
    private readonly Mat _kernel5 = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(5, 5));
    private readonly Mat _kernel7 = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(7, 7));

    private Mat? _prevGrayHalf;
    private Mat? _prevLeftStrip32f;
    private Mat? _prevRightStrip32f;
    private int _cameraSettleRemaining;

    private readonly Queue<Mat> _bgRingBuffer = new();
    private Mat? _bgMedianBgr;
    private Mat? _bgMedian;
    private TimeSpan _lastBgSampleAt = TimeSpan.MinValue;
    private int _bgRebuildCounter;

    private readonly Queue<Mat> _towerBgRingBuffer = new();
    private Mat? _towerBgMedian;
    private TimeSpan _lastTowerBgSampleAt = TimeSpan.MinValue;
    private int _towerBgRebuildCounter;

    private int _successfulDrops;
    private int _consecutiveMisses;
    private double? _confirmedTowerCenterXHalf;
    private readonly List<(double X, double Y)> _recentMissSpotsHalf = [];
    private readonly List<(double X, double Y)> _blacklistedStaticSpotsHalf = [];
    private int _lkLockFrames;
    private double _lkMinXHalf;
    private double _lkMaxXHalf;
    private double _maxConfirmedSwayHalf;

    private double? _lastBirdXHalf;
    private double _lastCarriedAttachDxHalf;
    private double _lastCarriedAttachDyHalf;

    private Mat? _latestCarriedPatch;
    private Mat? _latestCarriedMask;
    private double _latestCarriedTopToFaceHalf;
    private double _latestCarriedSharpness;

    private Mat? _bestCarriedPatch;
    private Mat? _bestCarriedMask;
    private double _bestCarriedTopToFaceHalf;
    private double _bestCarriedSharpness;
    private double _bestCarriedQuality;

    private Mat? _pendingLandedTemplate;
    private Mat? _pendingLandedMask;
    private double _pendingLandedTopToFaceHalf;
    private int _pendingLandedTopCropHalf;
    private double _pendingLandedSharpness;

    private Mat? _activeTowerTemplate;
    private Mat? _activeTowerMask;
    private double _activeTowerTopToFaceHalf;
    private int _activeTowerTopCropHalf;
    private double _activeTowerSharpness;

    private JengaPiece? _lastTowerHalf;
    private Point2f[] _lkPoints = [];
    private int _lkFramesSinceReanchor;
    private bool _needTowerReacquire;
    private bool _activeTowerFromCarried;
    private int _reacquireFallbackFrames;
    private double? _previousTowerTopHalf;

    private byte[]? _preScoreMask;
    private int _preScoreWhiteCount;
    private byte[]? _preCounterMask;
    private int _preCounterWhiteCount;
    private double? _counterChangedAtSeconds;

    public unsafe JengaObservation Observe(FrameSnapshot frame)
    {
        if (frame.Width != JengaLayout.ReferenceWidth || frame.Height != JengaLayout.ReferenceHeight
            || frame.Pixels.Length != checked(frame.Width * frame.Height * 4))
            return new(null, null, null, false, 0, "invalid-frame");

        using var bgraHalf = new Mat();
        fixed (byte* origin = frame.Pixels.Span)
        {
            using var full = Mat.FromPixelData(frame.Height, frame.Width, MatType.CV_8UC4, (nint)origin);
            Cv2.Resize(full, bgraHalf, new Size(HalfWidth, HalfHeight), 0, 0, InterpolationFlags.Area);
        }

        using var bgrHalf = new Mat();
        using var grayHalf = new Mat();
        Cv2.CvtColor(bgraHalf, bgrHalf, ColorConversionCodes.BGRA2BGR);
        Cv2.CvtColor(bgraHalf, grayHalf, ColorConversionCodes.BGRA2GRAY);

        var cameraMoving = DetectCameraMotion(grayHalf);
        if (cameraMoving)
        {
            ClearBackgroundModel();
            _lkPoints = [];
            if (_lastTowerHalf is not null) _needTowerReacquire = true;
        }
        else
        {
            UpdateBackgroundModel(bgrHalf, grayHalf, frame.SystemTimestamp);
        }

        using var upperGray = new Mat(grayHalf, UpperBandHalf);
        using var upperSharp = ComputeClippedGradientEnergy(upperGray);

        var birdHalf = DetectBirdHalf(bgrHalf, upperGray, upperSharp);
        var birdTag = birdHalf is not null ? "ok" : "miss";
        JengaPiece? carriedHalf = null;
        var carriedTag = cameraMoving ? "skip" : birdHalf is null ? "no-bird" : "miss";
        var fgSharpness = 0.0;
        if (birdHalf is { } bird && !cameraMoving)
            carriedHalf = DetectCarriedHalf(bgrHalf, upperGray, upperSharp, bird, out fgSharpness, out carriedTag);

        var towerSource = cameraMoving ? "skip" : "missing";
        var towerHalf = cameraMoving ? null : DetectTowerHalf(bgrHalf, grayHalf, out towerSource);

        _prevGrayHalf?.Dispose();
        _prevGrayHalf = grayHalf.Clone();

        var birdFull = birdHalf is { } bh ? ScaleToFull(bh) : (JengaPiece?)null;
        var carriedFull = carriedHalf is { } ch ? ScaleToFull(ch) : (JengaPiece?)null;
        var towerFull = towerHalf is { } th ? ScaleToFull(th) : (JengaPiece?)null;
        var sourceTag = cameraMoving
            ? $"cam-moving(settle={_cameraSettleRemaining}) bg={_bgRingBuffer.Count}/{MaxBgFrames}"
            : $"bg={_bgRingBuffer.Count}/{MaxBgFrames} bird={birdTag} carried={carriedTag} tower={towerSource}";

        return new JengaObservation(birdFull, carriedFull, towerFull, cameraMoving, Math.Round(fgSharpness, 2), sourceTag);
    }

    public void CapturePreReleaseState(FrameSnapshot frame, JengaPiece carried)
    {
        if (frame.Width != JengaLayout.ReferenceWidth || frame.Height != JengaLayout.ReferenceHeight
            || frame.Pixels.Length != checked(frame.Width * frame.Height * 4))
            return;

        _preScoreMask = ExtractWhiteDigitMask(frame, JengaLayout.ScoreRegion, out _preScoreWhiteCount);
        _preCounterMask = ExtractWhiteDigitMask(frame, JengaLayout.CounterLeftRegion, out _preCounterWhiteCount);
        _counterChangedAtSeconds = null;

        _pendingLandedTemplate?.Dispose();
        _pendingLandedMask?.Dispose();
        _pendingLandedTemplate = null;
        _pendingLandedMask = null;
        _pendingLandedTopCropHalf = 0;

        var rawTopToFace = _bestCarriedPatch is not null && _bestCarriedTopToFaceHalf > 0
            ? _bestCarriedTopToFaceHalf
            : _latestCarriedTopToFaceHalf > 0
                ? _latestCarriedTopToFaceHalf
                : Math.Clamp((carried.ReceivingFaceTop - carried.Top) * 0.5, 0, carried.Height * 0.22);
        var srcPatch = _bestCarriedPatch is not null && _bestCarriedMask is not null ? _bestCarriedPatch : _latestCarriedPatch;
        var srcMask = _bestCarriedPatch is not null && _bestCarriedMask is not null ? _bestCarriedMask : _latestCarriedMask;
        var srcSharpness = _bestCarriedPatch is not null && _bestCarriedMask is not null ? _bestCarriedSharpness : _latestCarriedSharpness;
        if (srcPatch is not null && srcMask is not null)
        {
            // Trim the top 14% where the bird's white belly can overlap so post-Success matching locks onto the totem body.
            var cropTop = Math.Clamp((int)Math.Round(srcPatch.Rows * 0.14), 0, srcPatch.Rows / 4);
            var remainH = srcPatch.Rows - cropTop;
            if (remainH >= 20)
            {
                var cropRect = new Rect(0, cropTop, srcPatch.Cols, remainH);
                using var tplCrop = new Mat(srcPatch, cropRect);
                using var maskCrop = new Mat(srcMask, cropRect);
                _pendingLandedTemplate = tplCrop.Clone();
                _pendingLandedMask = maskCrop.Clone();
                _pendingLandedTopCropHalf = cropTop;
                _pendingLandedTopToFaceHalf = Math.Max(0.0, rawTopToFace - cropTop);
            }
            else
            {
                _pendingLandedTemplate = srcPatch.Clone();
                _pendingLandedMask = srcMask.Clone();
                _pendingLandedTopToFaceHalf = rawTopToFace;
            }
        }
        else
        {
            _pendingLandedTopToFaceHalf = rawTopToFace;
        }
        _pendingLandedSharpness = srcSharpness;
    }

    public JengaPlacementOutcome EvaluatePlacementOutcome(FrameSnapshot frame, double elapsedSinceReleaseSeconds, double missGraceSeconds)
    {
        if (frame.Width != JengaLayout.ReferenceWidth || frame.Height != JengaLayout.ReferenceHeight
            || frame.Pixels.Length != checked(frame.Width * frame.Height * 4))
            return JengaPlacementOutcome.Unknown;

        var scoreChanged = HasDigitRegionChanged(frame, JengaLayout.ScoreRegion, _preScoreMask, _preScoreWhiteCount, minXorPixels: 35, minWhiteCount: 20);
        if (scoreChanged) return JengaPlacementOutcome.Success;

        var counterChanged = HasDigitRegionChanged(frame, JengaLayout.CounterLeftRegion, _preCounterMask, _preCounterWhiteCount, minXorPixels: 25, minWhiteCount: 15);
        if (counterChanged)
        {
            _counterChangedAtSeconds ??= elapsedSinceReleaseSeconds;
            if (elapsedSinceReleaseSeconds - _counterChangedAtSeconds.Value >= missGraceSeconds)
                return JengaPlacementOutcome.Miss;
        }

        return JengaPlacementOutcome.Unknown;
    }

    public void NotifyPlacementOutcome(JengaPlacementOutcome outcome)
    {
        if (outcome == JengaPlacementOutcome.Success)
        {
            _successfulDrops++;
            _consecutiveMisses = 0;
            if (_lkLockFrames >= 12)
                _maxConfirmedSwayHalf = Math.Max(_maxConfirmedSwayHalf * 0.85, _lkMaxXHalf - _lkMinXHalf);
            _lkLockFrames = 0;
            _recentMissSpotsHalf.Clear();
            _blacklistedStaticSpotsHalf.Clear();
            if (_lastTowerHalf is { } lt)
            {
                var minCenter = HalfWidth * 0.5 - 40.0;
                var maxCenter = HalfWidth * 0.5 + 40.0;
                if (_successfulDrops <= 3 || _confirmedTowerCenterXHalf is not { } prev)
                {
                    var updatedCenter = _confirmedTowerCenterXHalf is { } p
                        ? 0.6 * p + 0.4 * lt.X
                        : lt.X;
                    _confirmedTowerCenterXHalf = Math.Clamp(updatedCenter, minCenter, maxCenter);
                }
                else
                {
                    _confirmedTowerCenterXHalf = Math.Clamp(0.90 * prev + 0.10 * lt.X, minCenter, maxCenter);
                }
            }

            if (_pendingLandedTemplate is not null && _pendingLandedMask is not null)
            {
                _activeTowerTemplate?.Dispose();
                _activeTowerMask?.Dispose();
                _activeTowerTemplate = _pendingLandedTemplate;
                _activeTowerMask = _pendingLandedMask;
                _activeTowerTopToFaceHalf = _pendingLandedTopToFaceHalf;
                _activeTowerTopCropHalf = _pendingLandedTopCropHalf;
                _activeTowerSharpness = _pendingLandedSharpness;
                _activeTowerFromCarried = true;
                _reacquireFallbackFrames = 0;
                _pendingLandedTemplate = null;
                _pendingLandedMask = null;
                _pendingLandedTopCropHalf = 0;
            }
            _previousTowerTopHalf = _lastTowerHalf?.Top;
            _needTowerReacquire = true;
            _lkPoints = [];
            ClearTowerBackgroundModel();
        }
        else
        {
            _pendingLandedTemplate?.Dispose();
            _pendingLandedMask?.Dispose();
            _pendingLandedTemplate = null;
            _pendingLandedMask = null;
            _pendingLandedTopCropHalf = 0;

            if (outcome == JengaPlacementOutcome.Miss)
            {
                _consecutiveMisses++;
                if (_lastTowerHalf is { } missTower)
                {
                    if (_recentMissSpotsHalf.Any(s => Math.Abs(missTower.X - s.X) <= 20.0 && Math.Abs(missTower.Top - s.Y) <= 24.0))
                        BlacklistStaticSpot(missTower.X, missTower.Top);
                    if (_recentMissSpotsHalf.Count >= 6) _recentMissSpotsHalf.RemoveAt(0);
                    _recentMissSpotsHalf.Add((missTower.X, missTower.Top));
                }
            }

            _lkLockFrames = 0;
            _lastTowerHalf = null;
            _activeTowerTemplate?.Dispose();
            _activeTowerTemplate = null;
            _activeTowerMask?.Dispose();
            _activeTowerMask = null;
            _activeTowerTopToFaceHalf = 0;
            _activeTowerTopCropHalf = 0;
            _activeTowerSharpness = 0;
            _activeTowerFromCarried = false;
            _reacquireFallbackFrames = 0;
            if (outcome != JengaPlacementOutcome.Miss || _consecutiveMisses >= 2)
                _previousTowerTopHalf = null;
            _needTowerReacquire = true;
            _lkPoints = [];
        }

        _latestCarriedPatch?.Dispose();
        _latestCarriedPatch = null;
        _latestCarriedMask?.Dispose();
        _latestCarriedMask = null;
        _latestCarriedTopToFaceHalf = 0;
        _latestCarriedSharpness = 0;
        _bestCarriedPatch?.Dispose();
        _bestCarriedPatch = null;
        _bestCarriedMask?.Dispose();
        _bestCarriedMask = null;
        _bestCarriedTopToFaceHalf = 0;
        _bestCarriedSharpness = 0;
        _bestCarriedQuality = 0;
        _lastBirdXHalf = null;
        _lastCarriedAttachDxHalf = 0;
        _lastCarriedAttachDyHalf = 0;

        _preScoreMask = null;
        _preCounterMask = null;
        _counterChangedAtSeconds = null;
    }

    public void Reset(bool clearLearned = false)
    {
        _prevGrayHalf?.Dispose();
        _prevGrayHalf = null;
        _prevLeftStrip32f?.Dispose();
        _prevLeftStrip32f = null;
        _prevRightStrip32f?.Dispose();
        _prevRightStrip32f = null;
        _cameraSettleRemaining = 0;

        ClearBackgroundModel();
        _lastBirdXHalf = null;
        _lastCarriedAttachDxHalf = 0;
        _lastCarriedAttachDyHalf = 0;

        _latestCarriedPatch?.Dispose();
        _latestCarriedPatch = null;
        _latestCarriedMask?.Dispose();
        _latestCarriedMask = null;
        _latestCarriedTopToFaceHalf = 0;
        _latestCarriedSharpness = 0;
        _bestCarriedPatch?.Dispose();
        _bestCarriedPatch = null;
        _bestCarriedMask?.Dispose();
        _bestCarriedMask = null;
        _bestCarriedTopToFaceHalf = 0;
        _bestCarriedSharpness = 0;
        _bestCarriedQuality = 0;

        _pendingLandedTemplate?.Dispose();
        _pendingLandedTemplate = null;
        _pendingLandedMask?.Dispose();
        _pendingLandedMask = null;
        _pendingLandedTopCropHalf = 0;

        _lkPoints = [];
        _lkFramesSinceReanchor = 0;
        _preScoreMask = null;
        _preCounterMask = null;
        _counterChangedAtSeconds = null;

        if (clearLearned)
        {
            _activeTowerTemplate?.Dispose();
            _activeTowerTemplate = null;
            _activeTowerMask?.Dispose();
            _activeTowerMask = null;
            _activeTowerTopToFaceHalf = 0;
            _activeTowerTopCropHalf = 0;
            _activeTowerSharpness = 0;
            _activeTowerFromCarried = false;
            _reacquireFallbackFrames = 0;
            _lastTowerHalf = null;
            _needTowerReacquire = false;
            _previousTowerTopHalf = null;
            _successfulDrops = 0;
            _consecutiveMisses = 0;
            _confirmedTowerCenterXHalf = null;
            _recentMissSpotsHalf.Clear();
            _blacklistedStaticSpotsHalf.Clear();
            _lkLockFrames = 0;
            _lkMinXHalf = 0;
            _lkMaxXHalf = 0;
            _maxConfirmedSwayHalf = 0;
        }
    }

    public void Dispose()
    {
        Reset(clearLearned: true);
        _kernel3.Dispose();
        _kernel5.Dispose();
        _kernel7.Dispose();
    }

    private bool DetectCameraMotion(Mat grayHalf)
    {
        var currLeft = ExtractZeroMeanFloatStrip(grayHalf, LeftStripHalf);
        var currRight = ExtractZeroMeanFloatStrip(grayHalf, RightStripHalf);

        var moved = false;
        if (_prevLeftStrip32f is not null && _prevRightStrip32f is not null)
        {
            using var noWindow = new Mat();
            var leftShift = Cv2.PhaseCorrelate(_prevLeftStrip32f, currLeft, noWindow, out var leftResp);
            var rightShift = Cv2.PhaseCorrelate(_prevRightStrip32f, currRight, noWindow, out var rightResp);

            double sumW = 0, sumDx = 0, sumDy = 0;
            if (leftResp >= 0.12)
            {
                sumW += leftResp;
                sumDx += leftShift.X * leftResp;
                sumDy += leftShift.Y * leftResp;
            }
            if (rightResp >= 0.12)
            {
                sumW += rightResp;
                sumDx += rightShift.X * rightResp;
                sumDy += rightShift.Y * rightResp;
            }
            if (sumW > 0)
            {
                var dx = sumDx / sumW;
                var dy = sumDy / sumW;
                if (Math.Abs(dy) > 0.9 || Math.Abs(dx) > 2.0)
                {
                    moved = true;
                    _cameraSettleRemaining = 2;
                }
            }
        }

        _prevLeftStrip32f?.Dispose();
        _prevLeftStrip32f = currLeft;
        _prevRightStrip32f?.Dispose();
        _prevRightStrip32f = currRight;

        if (moved) return true;
        if (_cameraSettleRemaining > 0)
        {
            _cameraSettleRemaining--;
            return true;
        }
        return false;
    }

    private static Mat ExtractZeroMeanFloatStrip(Mat grayHalf, Rect roi)
    {
        using var sub = new Mat(grayHalf, roi);
        var f = new Mat();
        sub.ConvertTo(f, MatType.CV_32FC1);
        var mean = Cv2.Mean(f);
        Cv2.Subtract(f, mean, f);
        return f;
    }

    private void ClearBackgroundModel()
    {
        while (_bgRingBuffer.Count > 0)
            _bgRingBuffer.Dequeue().Dispose();
        _bgMedianBgr?.Dispose();
        _bgMedianBgr = null;
        _bgMedian?.Dispose();
        _bgMedian = null;
        _lastBgSampleAt = TimeSpan.MinValue;
        _bgRebuildCounter = 0;

        ClearTowerBackgroundModel();
    }

    private void ClearTowerBackgroundModel()
    {
        while (_towerBgRingBuffer.Count > 0)
            _towerBgRingBuffer.Dequeue().Dispose();
        _towerBgMedian?.Dispose();
        _towerBgMedian = null;
        _lastTowerBgSampleAt = TimeSpan.MinValue;
        _towerBgRebuildCounter = 0;
    }

    private int GetTowerSearchHalfRadius(bool includeMissExpansion)
    {
        var baseRadius = _successfulDrops switch
        {
            <= 4 => 54,
            <= 7 => 115,
            <= 10 => 155,
            _ => 210
        };
        return includeMissExpansion && _consecutiveMisses >= 2 ? Math.Min(210, baseRadius + 40) : baseRadius;
    }

    private void UpdateBackgroundModel(Mat bgrHalf, Mat grayHalf, TimeSpan timestamp)
    {
        if (_bgRingBuffer.Count == 0 || timestamp - _lastBgSampleAt >= TimeSpan.FromSeconds(BgSampleIntervalSeconds))
        {
            using var upperBgr = new Mat(bgrHalf, UpperBandHalf);
            if (_bgRingBuffer.Count == MaxBgFrames)
                _bgRingBuffer.Dequeue().Dispose();
            _bgRingBuffer.Enqueue(upperBgr.Clone());
            _lastBgSampleAt = timestamp;
            _bgRebuildCounter++;

            if (_bgRingBuffer.Count >= MinBgSamplesForSubtraction
                && (_bgMedianBgr is null || _bgRingBuffer.Count < MaxBgFrames || (_bgRebuildCounter % 4) == 0))
            {
                _bgMedianBgr?.Dispose();
                _bgMedianBgr = BuildMedianMat(_bgRingBuffer, UpperBandHalf.Height, UpperBandHalf.Width, MaxBgFrames);
                _bgMedian?.Dispose();
                if (_bgMedianBgr is not null)
                {
                    _bgMedian = new Mat();
                    Cv2.CvtColor(_bgMedianBgr, _bgMedian, ColorConversionCodes.BGR2GRAY);
                }
                else
                {
                    _bgMedian = null;
                }
            }
        }

        if (_towerBgRingBuffer.Count == 0 || timestamp - _lastTowerBgSampleAt >= TimeSpan.FromSeconds(TowerBgSampleIntervalSeconds))
        {
            using var lower = new Mat(grayHalf, TowerRegionHalf);
            if (_towerBgRingBuffer.Count == MaxTowerBgFrames)
                _towerBgRingBuffer.Dequeue().Dispose();
            _towerBgRingBuffer.Enqueue(lower.Clone());
            _lastTowerBgSampleAt = timestamp;
            _towerBgRebuildCounter++;

            if (_towerBgRingBuffer.Count >= MinBgSamplesForSubtraction
                && (_towerBgMedian is null || _towerBgRingBuffer.Count < MaxTowerBgFrames || (_towerBgRebuildCounter % 4) == 0))
            {
                _towerBgMedian?.Dispose();
                _towerBgMedian = BuildMedianMat(_towerBgRingBuffer, TowerRegionHalf.Height, TowerRegionHalf.Width, MaxTowerBgFrames);
            }
        }
    }

    private static unsafe Mat? BuildMedianMat(Queue<Mat> buffer, int rows, int cols, int maxStack)
    {
        var frames = buffer.ToArray();
        var count = frames.Length;
        if (count == 0) return null;

        var type = frames[0].Type();
        var channels = frames[0].Channels();
        var rowBytes = cols * channels;
        var median = new Mat(rows, cols, type);
        var ptrs = new byte*[count];
        var srcSteps = new long[count];
        for (var i = 0; i < count; i++)
        {
            ptrs[i] = (byte*)frames[i].Data;
            srcSteps[i] = (long)frames[i].Step();
        }

        var dst = (byte*)median.Data;
        var dstStep = (long)median.Step();
        var mid = count / 2;
        Span<byte> buf = stackalloc byte[maxStack];
        for (var r = 0; r < rows; r++)
        {
            var dstRow = dst + r * dstStep;
            for (var c = 0; c < rowBytes; c++)
            {
                for (var k = 0; k < count; k++)
                    buf[k] = ptrs[k][r * srcSteps[k] + c];
                // Insertion sort over at most maxStack elements avoids LINQ/allocations per pixel.
                for (var i = 1; i < count; i++)
                {
                    var v = buf[i];
                    var j = i - 1;
                    while (j >= 0 && buf[j] > v)
                    {
                        buf[j + 1] = buf[j];
                        j--;
                    }
                    buf[j + 1] = v;
                }
                dstRow[c] = buf[mid];
            }
        }
        return median;
    }

    private static unsafe Mat ComputeMaxChannelAbsDiff(Mat aBgr, Mat bBgr)
    {
        using var diffBgr = new Mat();
        Cv2.Absdiff(aBgr, bBgr, diffBgr);
        var rows = diffBgr.Rows;
        var cols = diffBgr.Cols;
        var outMat = new Mat(rows, cols, MatType.CV_8UC1);
        var src = (byte*)diffBgr.Data;
        var srcStep = (int)diffBgr.Step();
        var dst = (byte*)outMat.Data;
        var dstStep = (int)outMat.Step();
        for (var r = 0; r < rows; r++)
        {
            var sRow = src + r * srcStep;
            var dRow = dst + r * dstStep;
            for (var c = 0; c < cols; c++)
            {
                var p = sRow + c * 3;
                dRow[c] = Math.Max(p[0], Math.Max(p[1], p[2]));
            }
        }
        return outMat;
    }

    private void BlacklistStaticSpot(double x, double y)
    {
        if (_blacklistedStaticSpotsHalf.Any(s => Math.Abs(s.X - x) <= 20.0 && Math.Abs(s.Y - y) <= 20.0))
            return;
        if (_blacklistedStaticSpotsHalf.Count >= 6)
            _blacklistedStaticSpotsHalf.RemoveAt(0);
        _blacklistedStaticSpotsHalf.Add((x, y));
    }

    private bool IsBlacklistedStaticSpot(double x, double y)
    {
        for (var i = 0; i < _blacklistedStaticSpotsHalf.Count; i++)
        {
            var s = _blacklistedStaticSpotsHalf[i];
            if (Math.Abs(x - s.X) <= 32.0 && Math.Abs(y - s.Y) <= 32.0)
                return true;
        }
        return false;
    }

    private JengaPiece? DetectBirdHalf(Mat bgrHalf, Mat upperGray, Mat upperSharp)
    {
        using var birdBgr = new Mat(bgrHalf, BirdRegionHalf);
        using var hsv = new Mat();
        Cv2.CvtColor(birdBgr, hsv, ColorConversionCodes.BGR2HSV);
        using var whiteMask = new Mat();
        Cv2.InRange(hsv, WhitePlumageLower, WhitePlumageUpper, whiteMask);

        var hasBg = _bgRingBuffer.Count >= MinBgSamplesForSubtraction && _bgMedian is not null;

        using var yellowMask = new Mat();
        using var labels = new Mat();
        using var stats = new Mat();
        using var centroids = new Mat();

        foreach (var (lower, upper) in BirdYellowTiers)
        {
            Cv2.InRange(hsv, lower, upper, yellowMask);
            Cv2.MorphologyEx(yellowMask, yellowMask, MorphTypes.Open, _kernel3);
            Cv2.MorphologyEx(yellowMask, yellowMask, MorphTypes.Close, _kernel3);

            var count = Cv2.ConnectedComponentsWithStats(yellowMask, labels, stats, centroids);
            if (count <= 1) continue;

            JengaPiece? bestPiece = null;
            var bestScore = double.NegativeInfinity;

            for (var i = 1; i < count; i++)
            {
                var area = stats.Get<int>(i, (int)ConnectedComponentsTypes.Area);
                var x = stats.Get<int>(i, (int)ConnectedComponentsTypes.Left);
                var y = stats.Get<int>(i, (int)ConnectedComponentsTypes.Top);
                var w = stats.Get<int>(i, (int)ConnectedComponentsTypes.Width);
                var h = stats.Get<int>(i, (int)ConnectedComponentsTypes.Height);

                if (area is < 12 or > 1800 || w is < 8 or > 60 || h is < 10 or > 48) continue;

                if (hasBg && _bgMedian is not null)
                {
                    var fgRect = new Rect(x, y, w, h);
                    using var currPatch = new Mat(upperGray, fgRect);
                    using var bgPatch = new Mat(_bgMedian, fgRect);
                    using var fgDiff = new Mat();
                    Cv2.Absdiff(currPatch, bgPatch, fgDiff);
                    if (Cv2.Mean(fgDiff).Val0 < 10.0) continue;
                }

                var wx0 = Math.Max(0, x - 18);
                var wx1 = Math.Min(BirdRegionHalf.Width, x + w + 18);
                var wy0 = Math.Max(0, y - 4);
                var wy1 = Math.Min(BirdRegionHalf.Height, y + h + 26);
                using var plumageRoi = new Mat(whiteMask, new Rect(wx0, wy0, wx1 - wx0, wy1 - wy0));
                var whiteRatio = Cv2.CountNonZero(plumageRoi) / (double)Math.Max(1, plumageRoi.Rows * plumageRoi.Cols);
                if (whiteRatio < 0.05) continue;

                var cx = x + w * 0.5;
                var bx0 = Math.Clamp((int)cx - 14, 0, upperSharp.Cols - 28);
                var by0 = Math.Clamp(y + h, 0, upperSharp.Rows - 36);
                using var belowRoi = new Mat(upperSharp, new Rect(bx0, by0, 28, 36));
                var belowSharp = Cv2.Mean(belowRoi).Val0;

                var absX = BirdRegionHalf.X + cx;
                var centerPenalty = Math.Abs(absX - HalfWidth * 0.5) * 0.04;
                var jumpPenalty = _lastBirdXHalf is { } prev ? Math.Min(40.0, Math.Abs(absX - prev) * 0.25) : 0.0;
                var score = whiteRatio * 100.0 + belowSharp * 3.0 + Math.Sqrt(area) - centerPenalty - jumpPenalty;

                if (score > bestScore)
                {
                    bestScore = score;
                    var absY = BirdRegionHalf.Y + y;
                    bestPiece = new JengaPiece(absX, absY, absY + h, w, absY, 0.0, Math.Clamp(whiteRatio * 2.5, 0.2, 1.0));
                }
            }

            if (bestPiece is { } found)
            {
                _lastBirdXHalf = found.X;
                return found;
            }
        }

        return null;
    }

    private JengaPiece? DetectCarriedHalf(Mat bgrHalf, Mat upperGray, Mat upperSharp, JengaPiece birdHalf, out double sharpness, out string carriedTag)
    {
        sharpness = 0;
        carriedTag = "roi-small";
        var roiX = Math.Clamp((int)Math.Round(birdHalf.X) - UpperBandHalf.X - 65, 0, UpperBandHalf.Width - 130);
        var roiY = Math.Clamp((int)Math.Round(birdHalf.Bottom) - UpperBandHalf.Y - 2, 0, UpperBandHalf.Height - 40);
        var roiW = Math.Min(130, UpperBandHalf.Width - roiX);
        var roiH = Math.Min(150, UpperBandHalf.Height - roiY);
        if (roiW < 36 || roiH < 45) return null;

        var roiRect = new Rect(roiX, roiY, roiW, roiH);
        using var grayRoi = new Mat(upperGray, roiRect);
        using var sharpRoi = new Mat(upperSharp, roiRect);
        using var mask = new Mat();

        string methodTag;
        if (_bgRingBuffer.Count >= MinBgSamplesForSubtraction && _bgMedianBgr is not null)
        {
            methodTag = "bg-sub";
            using var bgrRoi = new Mat(bgrHalf, new Rect(UpperBandHalf.X + roiX, UpperBandHalf.Y + roiY, roiW, roiH));
            using var bgBgrRoi = new Mat(_bgMedianBgr, roiRect);
            using var absDiff = ComputeMaxChannelAbsDiff(bgrRoi, bgBgrRoi);
            var medianDiff = ApproximateMedian(absDiff);
            var adaptThresh = Math.Clamp(medianDiff * 2.5 + 8.0, 14.0, 32.0);
            Cv2.Threshold(absDiff, mask, adaptThresh, 255, ThresholdTypes.Binary);

            using var movingMask = new Mat();
            Cv2.Threshold(absDiff, movingMask, adaptThresh * 0.50, 255, ThresholdTypes.Binary);
            using var sharpMask = new Mat();
            Cv2.Threshold(sharpRoi, sharpMask, 10, 255, ThresholdTypes.Binary);
            using var movingSharp = new Mat();
            Cv2.BitwiseAnd(sharpMask, movingMask, movingSharp);
            Cv2.BitwiseOr(mask, movingSharp, mask);
            Cv2.MorphologyEx(mask, mask, MorphTypes.Close, _kernel5);
            Cv2.MorphologyEx(mask, mask, MorphTypes.Open, _kernel3);
        }
        else
        {
            methodTag = "canny";
            using var edges = new Mat();
            Cv2.Canny(grayRoi, edges, 35, 110);
            using var sharpMask = new Mat();
            Cv2.Threshold(sharpRoi, sharpMask, 14, 255, ThresholdTypes.Binary);
            Cv2.BitwiseOr(edges, sharpMask, mask);
            Cv2.MorphologyEx(mask, mask, MorphTypes.Close, _kernel7);
        }

        // Suppress yellow bird wings and white belly fringe overlapping the top band of the carried totem ROI.
        var topH = Math.Min(24, roiH);
        using (var bgrTop = new Mat(bgrHalf, new Rect(UpperBandHalf.X + roiX, UpperBandHalf.Y + roiY, roiW, topH)))
        using (var hsvTop = new Mat())
        using (var yellowTop = new Mat())
        using (var maskTop = new Mat(mask, new Rect(0, 0, roiW, topH)))
        {
            Cv2.CvtColor(bgrTop, hsvTop, ColorConversionCodes.BGR2HSV);
            Cv2.InRange(hsvTop, BirdYellowTiers[2].Lower, BirdYellowTiers[2].Upper, yellowTop);
            Cv2.Dilate(yellowTop, yellowTop, _kernel3);
            maskTop.SetTo(Scalar.All(0), yellowTop);

            var whiteH = Math.Min(12, topH);
            using var hsvWhiteBand = new Mat(hsvTop, new Rect(0, 0, roiW, whiteH));
            using var whiteTop = new Mat();
            using var maskWhiteBand = new Mat(mask, new Rect(0, 0, roiW, whiteH));
            Cv2.InRange(hsvWhiteBand, new Scalar(0, 0, 185), new Scalar(179, 75, 255), whiteTop);
            maskWhiteBand.SetTo(Scalar.All(0), whiteTop);
        }

        RemoveFullWidthHorizontalBands(mask, maxOccupancyRatio: 0.78);

        Cv2.FindContours(mask, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        var birdLocalX = birdHalf.X - (UpperBandHalf.X + roiX);
        var alignedCandidates = new List<(Point[] Contour, Rect Box, double Area, double Cx, double Score)>();

        foreach (var contour in contours)
        {
            var box = Cv2.BoundingRect(contour);
            if (box.Y >= 120 || box.Width > 80 || box.Height > 118) continue;
            var area = Cv2.ContourArea(contour);
            if (area < 80) continue;
            var cx = box.X + box.Width * 0.5;
            var alignDist = Math.Abs(cx - birdLocalX);
            if (alignDist > 20.0) continue;

            using var boxSharp = new Mat(sharpRoi, box);
            var meanSharp = Cv2.Mean(boxSharp).Val0;
            var score = area + meanSharp * 35.0 - alignDist * 40.0;
            alignedCandidates.Add((contour, box, area, cx, score));
        }

        Point[]? primaryContour = null;
        Rect bestBox = default;
        var mergedContours = new List<Point[]>();
        double totalArea = 0;

        if (alignedCandidates.Count > 0)
        {
            var primaryIdx = 0;
            var primary = alignedCandidates[0];
            for (var i = 1; i < alignedCandidates.Count; i++)
            {
                if (alignedCandidates[i].Score > primary.Score)
                {
                    primary = alignedCandidates[i];
                    primaryIdx = i;
                }
            }
            primaryContour = primary.Contour;
            bestBox = primary.Box;
            totalArea = primary.Area;
            mergedContours.Add(primary.Contour);

            var mergedFlags = new bool[alignedCandidates.Count];
            mergedFlags[primaryIdx] = true;
            var changed = true;
            while (changed)
            {
                changed = false;
                for (var i = 0; i < alignedCandidates.Count; i++)
                {
                    if (mergedFlags[i]) continue;
                    var cand = alignedCandidates[i];
                    if (Math.Abs(cand.Cx - primary.Cx) > 16.0) continue;
                    if (cand.Box.Top > bestBox.Bottom + 8 || cand.Box.Bottom < bestBox.Top - 8) continue;
                    var minLeft = Math.Min(bestBox.Left, cand.Box.Left);
                    var minTop = Math.Min(bestBox.Top, cand.Box.Top);
                    var maxRight = Math.Max(bestBox.Right, cand.Box.Right);
                    var maxBottom = Math.Max(bestBox.Bottom, cand.Box.Bottom);
                    var mergedW = maxRight - minLeft;
                    var mergedH = maxBottom - minTop;
                    if (mergedW <= 80 && mergedH <= 118)
                    {
                        bestBox = new Rect(minLeft, minTop, mergedW, mergedH);
                        totalArea += cand.Area;
                        mergedContours.Add(cand.Contour);
                        mergedFlags[i] = true;
                        changed = true;
                    }
                }
            }
        }

        var fullBoxValid = primaryContour is not null
            && bestBox.Width is >= 28 and <= 80
            && bestBox.Height is >= 56 and <= 118
            && bestBox.Y <= 18
            && totalArea >= 400;

        if (!fullBoxValid)
        {
            var tracked = TryTrackCarriedWithTemplate(upperGray, upperSharp, birdHalf, out sharpness);
            if (tracked is not null)
            {
                carriedTag = "tpl-track";
                return tracked;
            }
            carriedTag = contours.Length == 0 ? $"no-contour({methodTag})" : $"no-contour(n={contours.Length})";
            return null;
        }

        using var contourMask = new Mat(roiH, roiW, MatType.CV_8UC1, Scalar.All(0));
        Cv2.DrawContours(contourMask, mergedContours, -1, Scalar.All(255), -1);
        var pieceBox = TrimToTorsoHorizontalBounds(contourMask, bestBox);
        if (pieceBox.Width < 26 || pieceBox.Height is < 56 or > 118)
        {
            var tracked = TryTrackCarriedWithTemplate(upperGray, upperSharp, birdHalf, out sharpness);
            if (tracked is not null)
            {
                carriedTag = "tpl-track";
                return tracked;
            }
            carriedTag = $"no-contour(n={contours.Length})";
            return null;
        }

        // Continuity anti-shrink/anti-bloat guard: avoid replacing a full-body lock with a clipped fragment or over-merged blob.
        if (_latestCarriedPatch is not null
            && _latestCarriedPatch.Rows is >= 70 and <= 116
            && (pieceBox.Height < _latestCarriedPatch.Rows * 0.78
                || pieceBox.Height > _latestCarriedPatch.Rows * 1.24
                || pieceBox.Width < _latestCarriedPatch.Cols * 0.72))
        {
            var tracked = TryTrackCarriedWithTemplate(upperGray, upperSharp, birdHalf, out var tplSharp);
            if (tracked is not null)
            {
                sharpness = tplSharp;
                carriedTag = "tpl-track";
                return tracked;
            }
        }

        carriedTag = methodTag;
        using var pieceMask = new Mat(contourMask, pieceBox);
        var topToFace = EstimateReceivingFaceOffset(pieceMask);

        using var pieceSharp = new Mat(sharpRoi, pieceBox);
        sharpness = Cv2.Mean(pieceSharp, pieceMask).Val0;

        using var highPassFull = ComputeHighPass(grayRoi);
        var (refinedX, refinedY) = RefineCarriedWithContinuityTemplate(highPassFull, pieceBox);

        // Update online carried high-pass template for next-frame continuity & post-release tower re-acquisition.
        using var piecePatch = new Mat(highPassFull, pieceBox);
        _latestCarriedPatch?.Dispose();
        _latestCarriedMask?.Dispose();
        _latestCarriedPatch = piecePatch.Clone();
        _latestCarriedMask = pieceMask.Clone();
        _latestCarriedTopToFaceHalf = topToFace;
        _latestCarriedSharpness = sharpness;

        if (bestBox.Y <= 14 && pieceBox.Height is >= 62 and <= 118 && pieceBox.Width >= 30)
        {
            var quality = pieceBox.Height * Math.Min(pieceBox.Width, 65) * Math.Clamp(sharpness / 10.0, 0.5, 1.5);
            if (_bestCarriedPatch is null || quality >= _bestCarriedQuality * 0.92)
            {
                _bestCarriedPatch?.Dispose();
                _bestCarriedMask?.Dispose();
                _bestCarriedPatch = piecePatch.Clone();
                _bestCarriedMask = pieceMask.Clone();
                _bestCarriedTopToFaceHalf = topToFace;
                _bestCarriedSharpness = sharpness;
                _bestCarriedQuality = quality;
            }
        }

        var absLeft = UpperBandHalf.X + roiX + refinedX;
        var absTop = UpperBandHalf.Y + roiY + refinedY;
        var absCenterX = absLeft + pieceBox.Width * 0.5;
        _lastCarriedAttachDxHalf = absCenterX - birdHalf.X;
        _lastCarriedAttachDyHalf = absTop - birdHalf.Bottom;
        return new JengaPiece(
            X: absCenterX,
            Top: absTop,
            Bottom: absTop + pieceBox.Height,
            Width: pieceBox.Width,
            ReceivingFaceTop: absTop + topToFace,
            AngleDeg: 0.0,
            Confidence: Math.Clamp(sharpness / 16.0, 0.35, 1.0));
    }

    private static unsafe Rect TrimToTorsoHorizontalBounds(Mat contourMask, Rect bestBox)
    {
        if (bestBox.Width <= 20 || bestBox.Height < 12)
            return bestBox;

        var midStart = bestBox.Height / 4;
        var midEnd = Math.Max(midStart + 1, (bestBox.Height * 3) / 4);
        var lefts = new List<int>(midEnd - midStart);
        var rights = new List<int>(midEnd - midStart);
        var data = (byte*)contourMask.Data;
        var step = (int)contourMask.Step();

        for (var r = midStart; r < midEnd; r++)
        {
            var row = data + (bestBox.Y + r) * step + bestBox.X;
            int left = -1, right = -1;
            for (var c = 0; c < bestBox.Width; c++)
            {
                if (row[c] == 0) continue;
                if (left < 0) left = bestBox.X + c;
                right = bestBox.X + c;
            }
            if (left >= 0)
            {
                lefts.Add(left);
                rights.Add(right);
            }
        }

        if (lefts.Count == 0) return bestBox;
        lefts.Sort();
        rights.Sort();
        var medLeft = lefts[lefts.Count / 2];
        var medRight = rights[rights.Count / 2];
        var trimLeft = Math.Clamp(medLeft - 4, bestBox.X, bestBox.Right - 20);
        var trimRight = Math.Clamp(medRight + 4, trimLeft + 20, bestBox.Right);
        var trimWidth = trimRight - trimLeft;
        return trimWidth >= 20 && trimWidth < bestBox.Width
            ? new Rect(trimLeft, bestBox.Y, trimWidth, bestBox.Height)
            : bestBox;
    }

    private JengaPiece? TryTrackCarriedWithTemplate(Mat upperGray, Mat upperSharp, JengaPiece birdHalf, out double sharpness)
    {
        sharpness = 0;
        if (_latestCarriedPatch is null || _latestCarriedMask is null) return null;

        var tw = _latestCarriedPatch.Cols;
        var th = _latestCarriedPatch.Rows;
        if (tw >= UpperBandHalf.Width || th >= UpperBandHalf.Height) return null;

        var estLeft = (int)Math.Round(birdHalf.X + _lastCarriedAttachDxHalf - tw * 0.5) - UpperBandHalf.X;
        var estTop = (int)Math.Round(birdHalf.Bottom + _lastCarriedAttachDyHalf) - UpperBandHalf.Y;
        const int pad = 20;
        var rx0 = Math.Clamp(estLeft - pad, 0, Math.Max(0, UpperBandHalf.Width - tw - 1));
        var ry0 = Math.Clamp(estTop - pad, 0, Math.Max(0, UpperBandHalf.Height - th - 1));
        var rx1 = Math.Min(UpperBandHalf.Width, estLeft + tw + pad);
        var ry1 = Math.Min(UpperBandHalf.Height, estTop + th + pad);
        if (rx1 - rx0 < tw + 2 || ry1 - ry0 < th + 2) return null;

        using var searchGray = new Mat(upperGray, new Rect(rx0, ry0, rx1 - rx0, ry1 - ry0));
        using var searchHigh = ComputeHighPass(searchGray);
        var loc = MaskedTemplateMatch(searchHigh, _latestCarriedPatch, _latestCarriedMask, out var score, out var scores);
        using (scores)
        {
            if (score < 0.52 || loc.X < 0) return null;
            var sharpRect = new Rect(rx0 + loc.X, ry0 + loc.Y, tw, th);
            using var matchedSharp = new Mat(upperSharp, sharpRect);
            sharpness = Cv2.Mean(matchedSharp, _latestCarriedMask).Val0;
            if (sharpness < 5.0) return null;

            var (subX, subY) = SubpixelPeak(scores, loc);
            var absLeft = UpperBandHalf.X + rx0 + subX;
            var absTop = UpperBandHalf.Y + ry0 + subY;
            var absCenterX = absLeft + tw * 0.5;
            _lastCarriedAttachDxHalf = absCenterX - birdHalf.X;
            _lastCarriedAttachDyHalf = absTop - birdHalf.Bottom;
            return new JengaPiece(
                X: absCenterX,
                Top: absTop,
                Bottom: absTop + th,
                Width: tw,
                ReceivingFaceTop: absTop + _latestCarriedTopToFaceHalf,
                AngleDeg: 0.0,
                Confidence: Math.Clamp(score, 0.45, 0.95));
        }
    }

    private (double X, double Y) RefineCarriedWithContinuityTemplate(Mat highPassRoi, Rect box)
    {
        if (_latestCarriedPatch is null || _latestCarriedMask is null
            || Math.Abs(_latestCarriedPatch.Cols - box.Width) > 10
            || Math.Abs(_latestCarriedPatch.Rows - box.Height) > 14)
            return (box.X, box.Y);

        var pad = 6;
        var sx0 = Math.Max(0, box.X - pad);
        var sy0 = Math.Max(0, box.Y - pad);
        var sx1 = Math.Min(highPassRoi.Cols, sx0 + _latestCarriedPatch.Cols + pad * 2);
        var sy1 = Math.Min(highPassRoi.Rows, sy0 + _latestCarriedPatch.Rows + pad * 2);
        if (sx1 - sx0 <= _latestCarriedPatch.Cols + 2 || sy1 - sy0 <= _latestCarriedPatch.Rows + 2)
            return (box.X, box.Y);

        using var search = new Mat(highPassRoi, new Rect(sx0, sy0, sx1 - sx0, sy1 - sy0));
        var bestLoc = MaskedTemplateMatch(search, _latestCarriedPatch, _latestCarriedMask, out var score, out var scores);
        using (scores)
        {
            if (score < 0.65 || bestLoc.X < 0) return (box.X, box.Y);
            var (subX, subY) = SubpixelPeak(scores, bestLoc);
            var rx = sx0 + subX;
            var ry = sy0 + subY;
            if (Math.Abs(rx - box.X) <= 6.0 && Math.Abs(ry - box.Y) <= 6.0)
                return (rx, ry);
        }
        return (box.X, box.Y);
    }

    private JengaPiece? DetectTowerHalf(Mat bgrHalf, Mat grayHalf, out string source)
    {
        using var towerBgr = new Mat(bgrHalf, TowerRegionHalf);
        using var towerGray = new Mat(grayHalf, TowerRegionHalf);

        // Path 1: Continuous LK optical flow + constrained rigid affine sway tracking.
        if (_lastTowerHalf is { } locked && !_needTowerReacquire && _prevGrayHalf is not null && _lkPoints.Length >= 6)
        {
            if (TryTrackTowerOpticalFlow(bgrHalf, grayHalf, towerGray, locked, out var tracked, out var staticLockDetected))
            {
                _lastTowerHalf = tracked;
                source = "lk-flow";
                return tracked;
            }
            _lkPoints = [];
            if (staticLockDetected)
            {
                _lastTowerHalf = null;
                _needTowerReacquire = true;
            }
        }

        // Path 2: Post-Success re-acquisition using just-placed masked high-pass totem template.
        if (_needTowerReacquire && _activeTowerTemplate is not null && _activeTowerMask is not null)
        {
            var reacquired = TryReacquireTowerWithTemplate(towerBgr, towerGray);
            if (reacquired is { } found)
            {
                _lastTowerHalf = found;
                _needTowerReacquire = false;
                _activeTowerFromCarried = false;
                _reacquireFallbackFrames = 0;
                _lkFramesSinceReanchor = 0;
                _lkLockFrames = 0;
                _lkMinXHalf = found.X;
                _lkMaxXHalf = found.X;
                SeedTowerOpticalFlowPoints(bgrHalf, grayHalf, found);
                source = "template-reacquire";
                return found;
            }
        }

        // Path 3: Shape-agnostic cold-start / fallback center-surround + DoF + symmetry search.
        var preserveCarriedTemplate = _needTowerReacquire
            && _activeTowerFromCarried
            && _activeTowerTemplate is not null
            && _reacquireFallbackFrames < 6;
        var coldStart = DetectTowerBySharpnessIntegral(towerBgr, towerGray, out var bestEnergy, out var bestDiff,
            overwriteTemplate: !preserveCarriedTemplate);
        var diffSuffix = bestDiff > 0.05 ? $",d={bestDiff:F1}" : string.Empty;
        if (coldStart is { } cold)
        {
            _lastTowerHalf = cold;
            if (preserveCarriedTemplate)
            {
                _reacquireFallbackFrames++;
                _needTowerReacquire = true;
                _lkPoints = [];
                source = $"obj-cs-hold({bestEnergy:F1}{diffSuffix})";
                return cold;
            }

            _needTowerReacquire = false;
            _activeTowerFromCarried = false;
            _reacquireFallbackFrames = 0;
            _lkFramesSinceReanchor = 0;
            _lkLockFrames = 0;
            _lkMinXHalf = cold.X;
            _lkMaxXHalf = cold.X;
            SeedTowerOpticalFlowPoints(bgrHalf, grayHalf, cold);
            source = $"obj-cs({bestEnergy:F1}{diffSuffix})";
            return cold;
        }

        source = $"obj-low({bestEnergy:F1}{diffSuffix})";
        return null;
    }

    private bool TryTrackTowerOpticalFlow(Mat bgrHalf, Mat currGrayHalf, Mat currTowerGray, JengaPiece locked,
        out JengaPiece updated, out bool staticLockDetected)
    {
        updated = default;
        staticLockDetected = false;
        if (_prevGrayHalf is not { } prevGray || _lkPoints.Length < 6) return false;

        var nextPts = Array.Empty<Point2f>();
        var backPts = Array.Empty<Point2f>();
        var lkWin = new Size(15, 15);
        var criteria = new TermCriteria(CriteriaTypes.Eps | CriteriaTypes.Count, 20, 0.03);

        Cv2.CalcOpticalFlowPyrLK(prevGray, currGrayHalf, _lkPoints, ref nextPts, out var fwdStatus, out _, lkWin, 2, criteria);
        Cv2.CalcOpticalFlowPyrLK(currGrayHalf, prevGray, nextPts, ref backPts, out var bwdStatus, out _, lkWin, 2, criteria);

        var srcList = new List<Point2f>(_lkPoints.Length);
        var dstList = new List<Point2f>(_lkPoints.Length);
        for (var i = 0; i < _lkPoints.Length; i++)
        {
            if (fwdStatus[i] == 0 || bwdStatus[i] == 0) continue;
            var fbErr = double.Hypot(_lkPoints[i].X - backPts[i].X, _lkPoints[i].Y - backPts[i].Y);
            if (fbErr >= 1.5) continue;
            srcList.Add(_lkPoints[i]);
            dstList.Add(nextPts[i]);
        }

        if (srcList.Count < 6) return false;

        using var srcMat = Mat.FromArray(srcList.ToArray());
        using var dstMat = Mat.FromArray(dstList.ToArray());
        using var inliers = new Mat();
        using var affine = Cv2.EstimateAffinePartial2D(srcMat, dstMat, inliers, RobustEstimationAlgorithms.RANSAC, 2.0);
        if (affine is null || affine.Empty()) return false;

        var a00 = affine.At<double>(0, 0);
        var a01 = affine.At<double>(0, 1);
        var a02 = affine.At<double>(0, 2);
        var a10 = affine.At<double>(1, 0);
        var a11 = affine.At<double>(1, 1);
        var a12 = affine.At<double>(1, 2);

        var scale = double.Hypot(a00, a10);
        var dThetaDeg = Math.Atan2(a10, a00) * (180.0 / Math.PI);
        if (scale is < 0.96 or > 1.04 || Math.Abs(dThetaDeg) > 12.0) return false;

        var oldCx = locked.X;
        var oldCy = locked.CenterY;
        var newCx = a00 * oldCx + a01 * oldCy + a02;
        var newCy = a10 * oldCx + a11 * oldCy + a12;
        var dx = newCx - oldCx;
        var dy = newCy - oldCy;
        if (Math.Abs(dx) > 22.0 || Math.Abs(dy) > 12.0) return false;

        var inlierCount = Cv2.CountNonZero(inliers);
        var inlierRatio = inlierCount / (double)srcList.Count;
        if (inlierRatio < 0.45) return false;

        var candidate = new JengaPiece(
            X: newCx,
            Top: locked.Top + dy,
            Bottom: locked.Bottom + dy,
            Width: locked.Width,
            ReceivingFaceTop: locked.ReceivingFaceTop + dy,
            AngleDeg: Math.Clamp(locked.AngleDeg + dThetaDeg, -25.0, 25.0),
            Confidence: Math.Clamp(inlierRatio, 0.3, 1.0));

        if (candidate.X < TowerRegionHalf.X || candidate.X > TowerRegionHalf.Right
            || candidate.Top < 290 || candidate.Top > 450 || candidate.Bottom > HalfHeight)
            return false;

        _lkLockFrames++;
        _lkMinXHalf = Math.Min(_lkMinXHalf, candidate.X);
        _lkMaxXHalf = Math.Max(_lkMaxXHalf, candidate.X);
        if ((_successfulDrops >= 6 || _maxConfirmedSwayHalf >= 14.0)
            && _lkLockFrames >= 34
            && (_lkMaxXHalf - _lkMinXHalf) < 3.0)
        {
            BlacklistStaticSpot(candidate.X, candidate.Top);
            staticLockDetected = true;
            return false;
        }

        _lkFramesSinceReanchor++;
        if (_lkFramesSinceReanchor >= 6 || inlierRatio < 0.65)
        {
            var chkX = Math.Clamp((int)Math.Round(candidate.X) - TowerRegionHalf.X - 28, 0, Math.Max(0, currTowerGray.Cols - 56));
            var chkY = Math.Clamp((int)Math.Round(candidate.Top) - TowerRegionHalf.Y, 0, Math.Max(0, currTowerGray.Rows - 44));
            var chkW = Math.Min(56, currTowerGray.Cols - chkX);
            var chkH = Math.Min(44, currTowerGray.Rows - chkY);
            if (chkW >= 24 && chkH >= 24)
            {
                using var chkGray = new Mat(currTowerGray, new Rect(chkX, chkY, chkW, chkH));
                using var chkEnergy = ComputeClippedGradientEnergy(chkGray);
                if (Cv2.Mean(chkEnergy).Val0 < TowerOpticalFlowMinEnergy) return false;
            }

            if (_activeTowerTemplate is not null && _activeTowerMask is not null
                && TryLocalTemplateReanchor(currTowerGray, candidate, out var reanchored))
                candidate = reanchored;
            SeedTowerOpticalFlowPoints(bgrHalf, currGrayHalf, candidate);
            _lkFramesSinceReanchor = 0;
        }
        else
        {
            var surviving = new List<Point2f>(inlierCount);
            for (var i = 0; i < srcList.Count; i++)
            {
                if (inliers.At<byte>(i) != 0)
                    surviving.Add(dstList[i]);
            }
            _lkPoints = surviving.ToArray();
        }

        updated = candidate;
        return true;
    }

    private bool TryLocalTemplateReanchor(Mat towerGray, JengaPiece estimate, out JengaPiece reanchored)
    {
        reanchored = estimate;
        if (_activeTowerTemplate is null || _activeTowerMask is null) return false;

        var tw = _activeTowerTemplate.Cols;
        var th = _activeTowerTemplate.Rows;
        var estLocalLeft = (int)Math.Round(estimate.X - tw * 0.5) - TowerRegionHalf.X;
        var estLocalTop = (int)Math.Round(estimate.Top + _activeTowerTopCropHalf) - TowerRegionHalf.Y;
        const int pad = 12;
        var rx0 = Math.Clamp(estLocalLeft - pad, 0, Math.Max(0, towerGray.Cols - tw - 1));
        var ry0 = Math.Clamp(estLocalTop - pad, 0, Math.Max(0, towerGray.Rows - th - 1));
        var rx1 = Math.Min(towerGray.Cols, estLocalLeft + tw + pad);
        var ry1 = Math.Min(towerGray.Rows, estLocalTop + th + pad);
        if (rx1 - rx0 < tw + 2 || ry1 - ry0 < th + 2) return false;

        using var subGray = new Mat(towerGray, new Rect(rx0, ry0, rx1 - rx0, ry1 - ry0));
        using var high = ComputeHighPass(subGray);
        using var rotTpl = RotateTemplate(_activeTowerTemplate, estimate.AngleDeg, InterpolationFlags.Linear);
        using var rotMask = RotateTemplate(_activeTowerMask, estimate.AngleDeg, InterpolationFlags.Nearest);

        var loc = MaskedTemplateMatch(high, rotTpl, rotMask, out var score, out var scores);
        using (scores)
        {
            if (score < 0.50 || loc.X < 0) return false;
            var (subX, subY) = SubpixelPeak(scores, loc);
            var absLeft = TowerRegionHalf.X + rx0 + subX;
            var croppedTop = TowerRegionHalf.Y + ry0 + subY;
            var absTop = croppedTop - _activeTowerTopCropHalf;
            reanchored = new JengaPiece(
                X: absLeft + tw * 0.5,
                Top: absTop,
                Bottom: croppedTop + th,
                Width: tw,
                ReceivingFaceTop: croppedTop + _activeTowerTopToFaceHalf,
                AngleDeg: estimate.AngleDeg,
                Confidence: Math.Clamp(score, 0.35, 1.0));
            return true;
        }
    }

    private JengaPiece? TryReacquireTowerWithTemplate(Mat towerBgr, Mat towerGray)
    {
        if (_activeTowerTemplate is null || _activeTowerMask is null) return null;
        var tw = _activeTowerTemplate.Cols;
        var th = _activeTowerTemplate.Rows;
        if (tw >= towerGray.Cols || th >= towerGray.Rows) return null;

        var searchMinX = 0;
        var searchMaxX = towerGray.Cols;
        if (_confirmedTowerCenterXHalf is { } confX)
        {
            var localConfX = confX - TowerRegionHalf.X;
            var reacquireRadius = GetTowerSearchHalfRadius(includeMissExpansion: false);
            searchMinX = Math.Clamp((int)Math.Round(localConfX - reacquireRadius), 0, Math.Max(0, towerGray.Cols - tw - 1));
            searchMaxX = Math.Clamp((int)Math.Round(localConfX + reacquireRadius), searchMinX + tw + 1, towerGray.Cols);
        }

        var searchMaxY = towerGray.Rows;
        if (_previousTowerTopHalf is { } prevTop)
        {
            var expectedMaxY = (int)Math.Round(prevTop - TowerRegionHalf.Y + 45 + th + _activeTowerTopCropHalf);
            searchMaxY = Math.Clamp(Math.Max(expectedMaxY, Math.Min(towerGray.Rows, 155 + th)), th + 4, towerGray.Rows);
        }

        using var searchGray = new Mat(towerGray, new Rect(searchMinX, 0, searchMaxX - searchMinX, searchMaxY));
        using var searchHigh = ComputeHighPass(searchGray);
        using var searchSharp = ComputeClippedGradientEnergy(searchGray);

        double bestScore = 0.0;
        double bestAngle = 0.0;
        double bestSubX = 0.0;
        double bestSubY = 0.0;
        Point bestIntLoc = new(-1, -1);

        int[] angles = [-15, -10, -5, 0, 5, 10, 15];
        foreach (var angle in angles)
        {
            using var rotTpl = angle == 0 ? _activeTowerTemplate.Clone() : RotateTemplate(_activeTowerTemplate, angle, InterpolationFlags.Linear);
            using var rotMask = angle == 0 ? _activeTowerMask.Clone() : RotateTemplate(_activeTowerMask, angle, InterpolationFlags.Nearest);
            var loc = MaskedTemplateMatch(searchHigh, rotTpl, rotMask, out var score, out var scores);
            using (scores)
            {
                if (score > bestScore && loc.X >= 0)
                {
                    bestScore = score;
                    bestAngle = angle;
                    bestIntLoc = loc;
                    (bestSubX, bestSubY) = SubpixelPeak(scores, loc);
                }
            }
        }

        if (bestScore < 0.45 || bestIntLoc.X < 0) return null;

        var checkRect = new Rect(
            Math.Clamp(bestIntLoc.X, 0, searchSharp.Cols - tw),
            Math.Clamp(bestIntLoc.Y, 0, searchSharp.Rows - th),
            tw,
            th);
        using var matchedSharp = new Mat(searchSharp, checkRect);
        var sharpMean = Cv2.Mean(matchedSharp).Val0;
        if (_activeTowerSharpness > 0 && sharpMean < 0.30 * _activeTowerSharpness)
            return null;

        var absLeft = TowerRegionHalf.X + searchMinX + bestSubX;
        var croppedTop = TowerRegionHalf.Y + bestSubY;
        var absTop = croppedTop - _activeTowerTopCropHalf;
        var matchCenterX = absLeft + tw * 0.5;

        // Gate 1: Y-range sanity & 2D static-spot blacklist (avoid locking high sky/HUD, static spires, or lower blocks).
        if (absTop < 290.0 || absTop > 430.0)
            return null;
        if (IsBlacklistedStaticSpot(matchCenterX, absTop))
            return null;
        if (_previousTowerTopHalf is { } prevTopY && prevTopY is >= 320.0 and <= 430.0 && Math.Abs(absTop - prevTopY) > 32.0)
            return null;

        // Gate 2 & Gate 3: Center-surround flank contrast, row-centered symmetry, and off-center motion check.
        var mx = Math.Clamp(searchMinX + bestIntLoc.X, 0, towerGray.Cols - 1);
        var my = Math.Clamp(bestIntLoc.Y, 0, towerGray.Rows - 1);
        var mw = Math.Min(tw, towerGray.Cols - mx);
        var mh = Math.Min(th, towerGray.Rows - my);
        if (!ValidateTowerMatchPatch(towerBgr, towerGray, matchedSharp, mx, my, mw, mh, sharpMean, matchCenterX))
            return null;

        return new JengaPiece(
            X: matchCenterX,
            Top: absTop,
            Bottom: croppedTop + th,
            Width: tw,
            ReceivingFaceTop: croppedTop + _activeTowerTopToFaceHalf,
            AngleDeg: bestAngle,
            Confidence: Math.Clamp(bestScore, 0.35, 1.0));
    }

    private unsafe bool ValidateTowerMatchPatch(Mat towerBgr, Mat towerGray, Mat matchedSharp, int mx, int my, int mw, int mh,
        double sharpMean, double matchCenterX)
    {
        if (mw < 8 || mh < 8) return false;

        var (symDetrend, _) = ComputeDetrendedRowSymmetry((byte*)towerGray.Data, (int)towerGray.Step(), mx, my, mw, mh);
        var symE = ComputeEnergyRowSymmetry((byte*)matchedSharp.Data, (int)matchedSharp.Step(), 0, 0, matchedSharp.Cols, matchedSharp.Rows);
        if (symDetrend < -0.25 && symE < -0.15) return false;

        var leftX0 = Math.Max(0, mx - 28);
        var leftX1 = Math.Max(leftX0, mx - 4);
        var rightX0 = Math.Min(towerBgr.Cols, mx + mw + 4);
        var rightX1 = Math.Min(towerBgr.Cols, mx + mw + 28);
        if (leftX1 > leftX0 && rightX1 > rightX0)
        {
            using var inBgr = new Mat(towerBgr, new Rect(mx, my, mw, mh));
            using var lfBgr = new Mat(towerBgr, new Rect(leftX0, my, leftX1 - leftX0, mh));
            using var rfBgr = new Mat(towerBgr, new Rect(rightX0, my, rightX1 - rightX0, mh));
            var inM = Cv2.Mean(inBgr);
            var lfM = Cv2.Mean(lfBgr);
            var rfM = Cv2.Mean(rfBgr);
            var dL = ColorDist(inM.Val0, inM.Val1, inM.Val2, lfM.Val0, lfM.Val1, lfM.Val2);
            var dR = ColorDist(inM.Val0, inM.Val1, inM.Val2, rfM.Val0, rfM.Val1, rfM.Val2);

            if (Math.Min(dL, dR) < 10.0)
            {
                using var lfGray = new Mat(towerGray, new Rect(leftX0, my, leftX1 - leftX0, mh));
                using var rfGray = new Mat(towerGray, new Rect(rightX0, my, rightX1 - rightX0, mh));
                using var lfSharp = ComputeClippedGradientEnergy(lfGray);
                using var rfSharp = ComputeClippedGradientEnergy(rfGray);
                var flankSharpMean = 0.5 * (Cv2.Mean(lfSharp).Val0 + Cv2.Mean(rfSharp).Val0);
                if (sharpMean - flankSharpMean < 2.0)
                    return false;
            }
        }

        if (_successfulDrops >= 5
            && _towerBgRingBuffer.Count >= MinBgSamplesForSubtraction
            && _towerBgMedian is not null
            && _confirmedTowerCenterXHalf is { } cx
            && Math.Abs(matchCenterX - cx) > 45.0)
        {
            var patchRect = new Rect(mx, my, mw, mh);
            using var currPatch = new Mat(towerGray, patchRect);
            using var bgPatch = new Mat(_towerBgMedian, patchRect);
            using var diff = new Mat();
            Cv2.Absdiff(currPatch, bgPatch, diff);
            if (Cv2.Mean(diff).Val0 < 3.0)
                return false;
        }

        return true;
    }

    private unsafe JengaPiece? DetectTowerBySharpnessIntegral(Mat towerBgr, Mat towerGray, out double bestMeanEnergy, out double bestMeanDiff,
        bool overwriteTemplate = true)
    {
        bestMeanEnergy = 0.0;
        bestMeanDiff = 0.0;
        const int winW = 54;
        const int winH = 48;
        const int flankGap = 4;
        const int flankW = 24;
        const int capGap = 2;
        const int capH = 22;
        var towerCols = towerGray.Cols;
        var towerRows = towerGray.Rows;
        if (towerCols <= winW + (flankGap + flankW) * 2 || towerRows <= winH + capGap + capH) return null;

        using var energy = ComputeClippedGradientEnergy(towerGray);
        // Suppress bottom-left (score/star) and bottom-right HUD cards before computing the integral energy map.
        if (towerRows > 175 && towerCols >= 110)
        {
            Cv2.Rectangle(energy, new Rect(0, 175, 110, towerRows - 175), Scalar.All(0), -1);
            Cv2.Rectangle(energy, new Rect(towerCols - 110, 175, 110, towerRows - 175), Scalar.All(0), -1);
        }

        var meanLuma = Cv2.Mean(towerGray).Val0;
        var glowThresh = Math.Max(205.0, meanLuma * 2.6);
        using var glowMask = new Mat();
        using var glowDilated = new Mat();
        using var glow32 = new Mat();
        using var iiGlow = new Mat();
        var useGlowIntegral = false;
        if (glowThresh < 252.0)
        {
            useGlowIntegral = true;
            glowMask.Create(towerRows, towerCols, MatType.CV_8UC1);
            var bgrPtrInit = (byte*)towerBgr.Data;
            var bgrStepInit = (int)towerBgr.Step();
            var glowPtrInit = (byte*)glowMask.Data;
            var glowStepInit = (int)glowMask.Step();
            for (var r = 0; r < towerRows; r++)
            {
                var bgrRow = bgrPtrInit + r * bgrStepInit;
                var gRow = glowPtrInit + r * glowStepInit;
                for (var c = 0; c < towerCols; c++)
                {
                    var p = bgrRow + c * 3;
                    var maxCh = Math.Max(p[0], Math.Max(p[1], p[2]));
                    gRow[c] = maxCh > glowThresh ? (byte)1 : (byte)0;
                }
            }

            glowMask.ConvertTo(glow32, MatType.CV_32FC1);
            Cv2.Integral(glow32, iiGlow, MatType.CV_64FC1);

            Cv2.Dilate(glowMask, glowDilated, _kernel3);
            var dilPtr = (byte*)glowDilated.Data;
            var dilStep = (int)glowDilated.Step();
            var eClampPtr = (byte*)energy.Data;
            var eClampStep = (int)energy.Step();
            for (var r = 0; r < towerRows; r++)
            {
                var dRow = dilPtr + r * dilStep;
                var eRow = eClampPtr + r * eClampStep;
                for (var c = 0; c < towerCols; c++)
                {
                    if (dRow[c] != 0 && eRow[c] > 2)
                        eRow[c] = 2;
                }
            }
        }

        using var occ = new Mat();
        Cv2.Threshold(energy, occ, 4, 1, ThresholdTypes.Binary);
        using var occ32 = new Mat();
        occ.ConvertTo(occ32, MatType.CV_32FC1);
        using var iiOcc = new Mat();
        Cv2.Integral(occ32, iiOcc, MatType.CV_64FC1);

        using var energy32 = new Mat();
        energy.ConvertTo(energy32, MatType.CV_32FC1);
        using var iiE = new Mat();
        Cv2.Integral(energy32, iiE, MatType.CV_64FC1);

        var bgrChannels = Cv2.Split(towerBgr);
        using var b32 = new Mat();
        using var g32 = new Mat();
        using var r32 = new Mat();
        using var iiB = new Mat();
        using var iiG = new Mat();
        using var iiR = new Mat();
        try
        {
            bgrChannels[0].ConvertTo(b32, MatType.CV_32FC1);
            bgrChannels[1].ConvertTo(g32, MatType.CV_32FC1);
            bgrChannels[2].ConvertTo(r32, MatType.CV_32FC1);
            Cv2.Integral(b32, iiB, MatType.CV_64FC1);
            Cv2.Integral(g32, iiG, MatType.CV_64FC1);
            Cv2.Integral(r32, iiR, MatType.CV_64FC1);
        }
        finally
        {
            foreach (var ch in bgrChannels)
                ch.Dispose();
        }

        // Compute motion difference integral when background model is established on higher swaying layers.
        using var towerDiff = new Mat();
        using var diff32 = new Mat();
        using var diffIntegral = new Mat();
        var useMotionBonus = _towerBgRingBuffer.Count >= MinBgSamplesForSubtraction && _towerBgMedian is not null && _successfulDrops >= 3;
        if (useMotionBonus)
        {
            Cv2.Absdiff(towerGray, _towerBgMedian!, towerDiff);
            towerDiff.ConvertTo(diff32, MatType.CV_32FC1);
            Cv2.Integral(diff32, diffIntegral, MatType.CV_64FC1);
        }

        var refEnergy = Math.Clamp(meanLuma / 11.0, 3.8, 9.5);
        var dofCap = refEnergy * 1.15;
        var minEnergyFloor = Math.Clamp(meanLuma / 24.0, 2.5, 5.0);
        var minDistinctness = Math.Max(10.0, meanLuma * 0.14);
        var scanMinEnergy = useMotionBonus ? minEnergyFloor * 0.75 : minEnergyFloor;
        var supportNorm = Math.Max(12.0, meanLuma * 0.35);

        var halfCenter = HalfWidth * 0.5;
        var priorCenterX = _confirmedTowerCenterXHalf ?? halfCenter;
        var isColdNarrow = _confirmedTowerCenterXHalf is null && _successfulDrops == 0 && _consecutiveMisses < 2;
        var minY = Math.Clamp(_successfulDrops <= 4 ? 56 : 46, capGap + capH, Math.Max(capGap + capH, towerRows - winH));
        var baseMaxY = _successfulDrops >= 5 ? 146 : 175;
        if (_successfulDrops >= 2 && _consecutiveMisses < 2 && _previousTowerTopHalf is { } prevTop)
        {
            var prevLocalY = (int)Math.Round(prevTop - TowerRegionHalf.Y);
            if (prevLocalY is >= 46 and <= 155)
            {
                baseMaxY = Math.Min(baseMaxY, prevLocalY + 42);
                if (_successfulDrops >= 3)
                    minY = Math.Max(minY, prevLocalY - 42);
            }
        }
        var maxY = Math.Max(minY, Math.Min(towerRows - winH - 4, baseMaxY));

        var flankMargin = flankGap + flankW;
        var maxValidX = towerCols - winW - flankMargin;
        int minX;
        int maxX;
        if (_confirmedTowerCenterXHalf is { } confX)
        {
            var halfRadius = GetTowerSearchHalfRadius(includeMissExpansion: true);
            var centerLocal = confX - TowerRegionHalf.X;
            minX = Math.Clamp((int)Math.Round(centerLocal - halfRadius), Math.Max(100, flankMargin), maxValidX);
            maxX = Math.Clamp((int)Math.Round(centerLocal + halfRadius - winW), minX, Math.Min(maxValidX, 700 - winW));
        }
        else if (isColdNarrow)
        {
            minX = Math.Clamp(310, flankMargin, maxValidX);
            maxX = Math.Max(minX, Math.Min(maxValidX, 490 - winW));
        }
        else
        {
            minX = Math.Clamp(100, flankMargin, maxValidX);
            maxX = Math.Max(minX, Math.Min(maxValidX, 700 - winW));
        }

        var eData = (double*)iiE.Data;
        var eStride = (int)(iiE.Step() / sizeof(double));
        var occData = (double*)iiOcc.Data;
        var occStride = (int)(iiOcc.Step() / sizeof(double));
        var glowData = useGlowIntegral ? (double*)iiGlow.Data : null;
        var glowStride = useGlowIntegral ? (int)(iiGlow.Step() / sizeof(double)) : 0;
        var bData = (double*)iiB.Data;
        var bStride = (int)(iiB.Step() / sizeof(double));
        var gData = (double*)iiG.Data;
        var gStride = (int)(iiG.Step() / sizeof(double));
        var rData = (double*)iiR.Data;
        var rStride = (int)(iiR.Step() / sizeof(double));
        var diffData = useMotionBonus ? (double*)diffIntegral.Data : null;
        var diffStride = useMotionBonus ? (int)(diffIntegral.Step() / sizeof(double)) : 0;
        var grayPtr = (byte*)towerGray.Data;
        var grayStep = (int)towerGray.Step();
        var eRawPtr = (byte*)energy.Data;
        var eRawStep = (int)energy.Step();

        var bestScore = double.NegativeInfinity;
        var bestObjDist = 0.0;
        int bestX = 0, bestY = 0;

        double HalfFlankColor(int x, int yy, int hh, out double minFlank)
        {
            var iB = BoxMean(bData, bStride, x, yy, winW, hh);
            var iG = BoxMean(gData, gStride, x, yy, winW, hh);
            var iR = BoxMean(rData, rStride, x, yy, winW, hh);
            var lx = x - flankGap - flankW;
            var rx = x + winW + flankGap;
            var lB = BoxMean(bData, bStride, lx, yy, flankW, hh);
            var lG = BoxMean(gData, gStride, lx, yy, flankW, hh);
            var lR = BoxMean(rData, rStride, lx, yy, flankW, hh);
            var rB = BoxMean(bData, bStride, rx, yy, flankW, hh);
            var rG = BoxMean(gData, gStride, rx, yy, flankW, hh);
            var rR = BoxMean(rData, rStride, rx, yy, flankW, hh);
            var dL = ColorDist(iB, iG, iR, lB, lG, lR);
            var dR = ColorDist(iB, iG, iR, rB, rG, rR);
            minFlank = Math.Min(dL, dR);
            return Math.Sqrt(dL * dR);
        }

        double EvaluateCandidate(int x, int y, out double outEnergy, out double outDiff, out double outObjDist)
        {
            outEnergy = 0.0;
            outDiff = 0.0;
            outObjDist = 0.0;

            var cx = TowerRegionHalf.X + x + winW * 0.5;
            if (IsBlacklistedStaticSpot(cx, TowerRegionHalf.Y + y))
                return double.NegativeInfinity;

            var meanEnergy = BoxMean(eData, eStride, x, y, winW, winH);
            if (meanEnergy < scanMinEnergy) return double.NegativeInfinity;

            var lx = x - flankGap - flankW;
            var rx = x + winW + flankGap;
            var halfH = winH / 2;
            var fcTop = HalfFlankColor(x, y, halfH, out var minTop);
            var fcBot = HalfFlankColor(x, y + halfH, winH - halfH, out var minBot);
            var flankColor = 0.55 * Math.Min(fcTop, fcBot) + 0.45 * 0.5 * (fcTop + fcBot);
            var avgMinFlank = 0.5 * (minTop + minBot);
            if (avgMinFlank < 8.0)
                flankColor *= avgMinFlank / 8.0;

            var iB = BoxMean(bData, bStride, x, y, winW, winH);
            var iG = BoxMean(gData, gStride, x, y, winW, winH);
            var iR = BoxMean(rData, rStride, x, y, winW, winH);
            var ty = y - capGap - capH;
            var tB = BoxMean(bData, bStride, x + 6, ty, winW - 12, capH);
            var tG = BoxMean(gData, gStride, x + 6, ty, winW - 12, capH);
            var tR = BoxMean(rData, rStride, x + 6, ty, winW - 12, capH);

            var dTop = ColorDist(iB, iG, iR, tB, tG, tR);
            var topColor = Math.Min(dTop, flankColor * 1.15);
            var colorCap = Math.Max(65.0, meanLuma * 1.10);
            var colorDist = Math.Min(0.72 * flankColor + 0.28 * topColor, colorCap);

            var eL = BoxMean(eData, eStride, lx, y, flankW, winH);
            var eR = BoxMean(eData, eStride, rx, y, flankW, winH);
            var eT = BoxMean(eData, eStride, x + 6, ty, winW - 12, capH);
            var effMe = Math.Min(meanEnergy, dofCap);
            var flankEExcess = Math.Max(0.0, effMe - 0.5 * (eL + eR));
            var topEExcess = Math.Max(0.0, effMe - eT);
            var dofDistE = (0.72 * flankEExcess + 0.28 * Math.Min(topEExcess, flankEExcess * 1.15)) * 8.0;

            var occIn = BoxMean(occData, occStride, x, y, winW, winH);
            var occL = BoxMean(occData, occStride, lx, y, flankW, winH);
            var occR = BoxMean(occData, occStride, rx, y, flankW, winH);
            var occT = BoxMean(occData, occStride, x + 6, ty, winW - 12, capH);
            var occFEx = Math.Max(0.0, occIn - 0.5 * (occL + occR));
            var occTEx = Math.Max(0.0, occIn - occT);
            var dofDistOcc = (0.72 * occFEx + 0.28 * Math.Min(occTEx, occFEx * 1.15)) * 85.0;
            var dofDist = Math.Max(dofDistE, dofDistOcc);

            var topClearW = 1.0;
            if (_successfulDrops >= 2)
            {
                var topRatio = eT / Math.Max(3.5, effMe);
                if (topRatio > 0.90)
                    topClearW = Math.Max(0.55, 1.0 - (topRatio - 0.90) * 1.1);
            }

            var glowW = 1.0;
            if (glowData is not null)
            {
                var glowFrac = BoxMean(glowData, glowStride, x, y, winW, winH);
                if (glowFrac > 0.12)
                    glowW = Math.Max(0.15, 1.0 - (glowFrac - 0.12) * 4.0);
            }

            var objDist = Math.Max(colorDist, dofDist) + 0.45 * Math.Min(colorDist, dofDist);
            var sharpW = Math.Clamp(
                (meanEnergy - minEnergyFloor * 0.6) / Math.Max(1.0, refEnergy - minEnergyFloor * 0.6),
                0.08,
                1.0);

            var (symDetrend, hVarRatio) = ComputeDetrendedRowSymmetry(grayPtr, grayStep, x, y, winW, winH);
            var symE = ComputeEnergyRowSymmetry(eRawPtr, eRawStep, x, y, winW, winH);
            var symStruct = 0.50 * symDetrend + 0.50 * symE;
            var symW = Math.Clamp(0.55 + 0.75 * symStruct, 0.35, 1.30);
            var hVarW = 0.65 + 0.35 * Math.Clamp((hVarRatio - 0.35) / 0.30, 0.0, 1.0);

            var supportW = 1.0;
            var by0 = y + winH;
            var bh = Math.Min(36, towerRows - by0);
            if (bh >= 12)
            {
                var bFc = HalfFlankColor(x, by0, bh, out _);
                var bE = Math.Min(BoxMean(eData, eStride, x + 4, by0, winW - 8, bh), dofCap);
                var bEL = BoxMean(eData, eStride, lx, by0, flankW, bh);
                var bER = BoxMean(eData, eStride, rx, by0, flankW, bh);
                var bDof = Math.Max(0.0, bE - 0.5 * (bEL + bER)) * 8.0;
                var bDist = Math.Max(bFc, bDof);
                var (belowSymD, _) = ComputeDetrendedRowSymmetry(grayPtr, grayStep, x, by0, winW, bh);
                var belowSymE = ComputeEnergyRowSymmetry(eRawPtr, eRawStep, x, by0, winW, bh);
                var belowSym = 0.50 * belowSymD + 0.50 * belowSymE;
                var cSup = 0.78 + 0.22 * Math.Clamp(bDist / supportNorm, 0.0, 1.0);
                var sSup = Math.Clamp(0.70 + 0.55 * belowSym, 0.50, 1.25);
                supportW = cSup * sSup;
            }

            var meanDiff = 0.0;
            var motionMult = 1.0;
            if (diffData is not null)
            {
                meanDiff = BoxMean(diffData, diffStride, x, y, winW, winH);
                motionMult = (_successfulDrops >= 6 || _maxConfirmedSwayHalf >= 14.0) && meanDiff < 2.0
                    ? 0.55 + 0.45 * (meanDiff / 2.0)
                    : 1.0 + 1.5 * Math.Clamp((meanDiff - 2.0) / 10.0, 0.0, 1.0);
            }

            var centerPrior = isColdNarrow
                ? Math.Max(0.60, 1.0 - 0.40 * Math.Abs(cx - priorCenterX) / 140.0)
                : _successfulDrops <= 4
                    ? Math.Max(0.65, 1.0 - 0.35 * Math.Abs(cx - priorCenterX) / 160.0)
                    : Math.Max(0.75, 1.0 - 0.25 * Math.Abs(cx - priorCenterX) / 250.0);
            var topBias = _successfulDrops >= 5
                ? 1.0 - 0.18 * ((double)(y - minY) / Math.Max(1, maxY - minY))
                : 1.0;

            outEnergy = meanEnergy;
            outDiff = meanDiff;
            outObjDist = objDist;
            return objDist * sharpW * topClearW * glowW * symW * hVarW * supportW * motionMult * centerPrior * topBias;
        }

        // Coarse pass (step 4).
        for (var y = minY; y <= maxY; y += 4)
        {
            for (var x = minX; x <= maxX; x += 4)
            {
                var weighted = EvaluateCandidate(x, y, out var meanEnergy, out var meanDiff, out var objDist);
                if (weighted > bestScore)
                {
                    bestScore = weighted;
                    bestMeanEnergy = meanEnergy;
                    bestMeanDiff = meanDiff;
                    bestObjDist = objDist;
                    bestX = x;
                    bestY = y;
                }
            }
        }

        // Fine pass (step 1 around coarse peak ±4).
        if (bestScore > double.NegativeInfinity)
        {
            var fineMinY = Math.Max(minY, bestY - 4);
            var fineMaxY = Math.Min(maxY, bestY + 4);
            var fineMinX = Math.Max(minX, bestX - 4);
            var fineMaxX = Math.Min(maxX, bestX + 4);
            for (var y = fineMinY; y <= fineMaxY; y++)
            {
                for (var x = fineMinX; x <= fineMaxX; x++)
                {
                    var weighted = EvaluateCandidate(x, y, out var meanEnergy, out var meanDiff, out var objDist);
                    if (weighted >= bestScore)
                    {
                        bestScore = weighted;
                        bestMeanEnergy = meanEnergy;
                        bestMeanDiff = meanDiff;
                        bestObjDist = objDist;
                        bestX = x;
                        bestY = y;
                    }
                }
            }
        }

        var motionConfirmed = useMotionBonus && bestMeanDiff >= TowerMotionConfirmMinDiff && bestScore >= 12.0;
        var minRequiredEnergy = motionConfirmed ? Math.Min(TowerMotionConfirmedMinEnergy, minEnergyFloor * 0.85) : minEnergyFloor;
        if (bestScore <= 0.0 || bestMeanEnergy < minRequiredEnergy || (!motionConfirmed && bestObjDist < minDistinctness))
            return null;

        // Upward top-edge snap using row-vs-flank foreground contrast (color + DoF excess).
        var scanX0 = Math.Max(0, bestX + 8);
        var scanX1 = Math.Min(towerCols, bestX + winW - 8);
        var lfX0 = Math.Max(0, bestX - flankGap - flankW);
        var lfX1 = Math.Max(lfX0 + 1, bestX - flankGap);
        var rfX0 = Math.Min(towerCols - 1, bestX + winW + flankGap);
        var rfX1 = Math.Min(towerCols, bestX + winW + flankGap + flankW);
        var scanMinR = Math.Max(0, bestY - 22);
        var scanMaxR = Math.Min(towerRows, bestY + winH);
        var bgrPtr = (byte*)towerBgr.Data;
        var bgrStep = (int)towerBgr.Step();

        var rowFg = new double[scanMaxR];
        var invIn = 1.0 / Math.Max(1, scanX1 - scanX0);
        var invLf = 1.0 / Math.Max(1, lfX1 - lfX0);
        var invRf = 1.0 / Math.Max(1, rfX1 - rfX0);
        for (var r = scanMinR; r < scanMaxR; r++)
        {
            var bgrRow = bgrPtr + r * bgrStep;
            var eRow = eRawPtr + r * eRawStep;
            double inB = 0, inG = 0, inR = 0, inE = 0;
            for (var c = scanX0; c < scanX1; c++)
            {
                var p = bgrRow + c * 3;
                inB += p[0]; inG += p[1]; inR += p[2]; inE += eRow[c];
            }
            double lfB = 0, lfG = 0, lfR = 0, lfE = 0;
            for (var c = lfX0; c < lfX1; c++)
            {
                var p = bgrRow + c * 3;
                lfB += p[0]; lfG += p[1]; lfR += p[2]; lfE += eRow[c];
            }
            double rfB = 0, rfG = 0, rfR = 0, rfE = 0;
            for (var c = rfX0; c < rfX1; c++)
            {
                var p = bgrRow + c * 3;
                rfB += p[0]; rfG += p[1]; rfR += p[2]; rfE += eRow[c];
            }
            inB *= invIn; inG *= invIn; inR *= invIn; inE *= invIn;
            lfB *= invLf; lfG *= invLf; lfR *= invLf; lfE *= invLf;
            rfB *= invRf; rfG *= invRf; rfR *= invRf; rfE *= invRf;
            var dL = ColorDist(inB, inG, inR, lfB, lfG, lfR);
            var dR = ColorDist(inB, inG, inR, rfB, rfG, rfR);
            var fc = Math.Sqrt(dL * dR);
            var de = Math.Max(0.0, Math.Min(inE, dofCap) - 0.5 * (lfE + rfE)) * 8.0;
            rowFg[r] = Math.Max(fc, de);
        }

        var coreCount = scanMaxR - bestY;
        var coreFg = 0.0;
        if (coreCount > 0)
        {
            var sorted = new double[coreCount];
            Array.Copy(rowFg, bestY, sorted, 0, coreCount);
            Array.Sort(sorted);
            coreFg = sorted[Math.Clamp((int)Math.Round((coreCount - 1) * 0.75), 0, coreCount - 1)];
        }

        var upperEnd = Math.Min(scanMaxR, bestY + winH / 2);
        var startRow = bestY;
        var peakRowFg = double.NegativeInfinity;
        for (var r = bestY; r < upperEnd; r++)
        {
            if (rowFg[r] > peakRowFg)
            {
                peakRowFg = rowFg[r];
                startRow = r;
            }
        }

        var snappedTopLocal = startRow;
        var threshRow = Math.Max(6.0, coreFg * 0.40);
        var gap = 0;
        for (var r = startRow; r >= scanMinR; r--)
        {
            if (rowFg[r] >= threshRow)
            {
                snappedTopLocal = r;
                gap = 0;
            }
            else if (++gap >= 3)
            {
                break;
            }
        }

        var bodyTop = Math.Clamp(snappedTopLocal + 6, 0, towerRows - 10);
        var bodyBot = Math.Min(towerRows, snappedTopLocal + 46);
        var estWidth = EstimateTowerBoundsHalf(towerBgr, energy, bestX + winW * 0.5, bodyTop, bodyBot, out var refinedCenterXLocal);

        var tplW = (int)Math.Clamp(Math.Round(estWidth), 42, 76);
        var tplH = Math.Min(48, towerGray.Rows - snappedTopLocal);
        var tplLeft = Math.Clamp((int)Math.Round(refinedCenterXLocal - tplW * 0.5), 0, towerGray.Cols - tplW);
        if (overwriteTemplate && tplW >= 24 && tplH >= 24)
        {
            using var tplGray = new Mat(towerGray, new Rect(tplLeft, snappedTopLocal, tplW, tplH));
            using var tplHigh = ComputeHighPass(tplGray);
            using var tplMask = new Mat(tplH, tplW, MatType.CV_8UC1, Scalar.All(255));
            _activeTowerTemplate?.Dispose();
            _activeTowerMask?.Dispose();
            _activeTowerTemplate = tplHigh.Clone();
            _activeTowerMask = tplMask.Clone();
            _activeTowerTopToFaceHalf = 0;
            _activeTowerTopCropHalf = 0;
            using var tplSharp = new Mat(energy, new Rect(tplLeft, snappedTopLocal, tplW, tplH));
            _activeTowerSharpness = Cv2.Mean(tplSharp).Val0;
        }

        var absTop = TowerRegionHalf.Y + snappedTopLocal;
        var absBottom = Math.Min(HalfHeight - 1, absTop + 52);
        return new JengaPiece(
            X: TowerRegionHalf.X + refinedCenterXLocal,
            Top: absTop,
            Bottom: absBottom,
            Width: estWidth,
            ReceivingFaceTop: absTop,
            AngleDeg: 0.0,
            Confidence: Math.Clamp(bestObjDist / 90.0, 0.35, 1.0));
    }

    private static unsafe double BoxMean(double* data, int stride, int x, int y, int w, int h)
    {
        var topRow = data + y * stride;
        var botRow = data + (y + h) * stride;
        var sum = botRow[x + w] - topRow[x + w] - botRow[x] + topRow[x];
        return sum / (w * h);
    }

    private static double ColorDist(double b1, double g1, double r1, double b2, double g2, double r2)
    {
        var db = b1 - b2;
        var dg = g1 - g2;
        var dr = r1 - r2;
        return Math.Sqrt(db * db + dg * dg + dr * dr);
    }

    private static unsafe (double SymDetrend, double HorizVarRatio) ComputeDetrendedRowSymmetry(byte* grayData, int grayStep, int x, int y, int w, int h)
    {
        var rows = (h + 1) / 2;
        var cols = (w + 1) / 2;
        var count = rows * cols;
        if (cols <= 2 || count <= 6) return (0.0, 0.0);

        Span<double> patch = count <= 1024 ? stackalloc double[count] : new double[count];
        double sum = 0.0;
        var idx = 0;
        for (var r = 0; r < h; r += 2)
        {
            var row = grayData + (y + r) * grayStep + x;
            for (var c = 0; c < w; c += 2)
            {
                var v = row[c];
                patch[idx++] = v;
                sum += v;
            }
        }

        var patchMean = sum / count;
        var mid = 0.5 * (cols - 1);
        double cNorm = 0.0;
        for (var c = 0; c < cols; c++)
        {
            var dc = c - mid;
            cNorm += dc * dc;
        }
        if (cNorm <= 1e-6) return (0.0, 0.0);

        Span<double> pd = cols <= 64 ? stackalloc double[cols] : new double[cols];
        double totVar = 0.0;
        double rowVar = 0.0;
        double dVar = 0.0;
        double cross = 0.0;
        for (var r = 0; r < rows; r++)
        {
            var rowOff = r * cols;
            double rowSum = 0.0;
            for (var c = 0; c < cols; c++)
                rowSum += patch[rowOff + c];
            var rowMean = rowSum / cols;

            double slopeNum = 0.0;
            for (var c = 0; c < cols; c++)
            {
                var v = patch[rowOff + c];
                var d = v - patchMean;
                totVar += d * d;
                var pr = v - rowMean;
                rowVar += pr * pr;
                slopeNum += pr * (c - mid);
            }

            var slope = slopeNum / cNorm;
            for (var c = 0; c < cols; c++)
                pd[c] = (patch[rowOff + c] - rowMean) - slope * (c - mid);

            for (var c = 0; c < cols; c++)
            {
                var a = pd[c];
                var b = pd[cols - 1 - c];
                dVar += a * a;
                cross += a * b;
            }
        }

        var hVarRatio = totVar > 1e-3 ? rowVar / totVar : 0.0;
        var symDetrend = dVar > 1e-3 ? cross / dVar : 0.0;
        return (symDetrend, hVarRatio);
    }

    private static unsafe double ComputeEnergyRowSymmetry(byte* energyData, int energyStep, int x, int y, int w, int h)
    {
        var rows = (h + 1) / 2;
        var cols = (w + 1) / 2;
        var count = rows * cols;
        if (cols <= 1 || count <= 4) return 0.0;

        Span<double> pr = cols <= 64 ? stackalloc double[cols] : new double[cols];
        double rowVar = 0.0;
        double cross = 0.0;
        for (var r = 0; r < h; r += 2)
        {
            var row = energyData + (y + r) * energyStep + x;
            double rowSum = 0.0;
            for (var c = 0; c < cols; c++)
                rowSum += row[c * 2];
            var rowMean = rowSum / cols;

            for (var c = 0; c < cols; c++)
            {
                var v = row[c * 2] - rowMean;
                pr[c] = v;
                rowVar += v * v;
            }
            for (var c = 0; c < cols; c++)
                cross += pr[c] * pr[cols - 1 - c];
        }

        return rowVar > 1e-3 ? cross / rowVar : 0.0;
    }

    private static unsafe double EstimateTowerBoundsHalf(Mat towerBgr, Mat energy, double centerXLocal, int rowTop, int rowBot,
        out double refinedCenterXLocal)
    {
        refinedCenterXLocal = centerXLocal;
        var energyCols = energy.Cols;
        var bandX0 = Math.Clamp((int)Math.Round(centerXLocal) - 48, 0, Math.Max(0, energyCols - 96));
        var bandX1 = Math.Min(energyCols, bandX0 + 96);
        var bandWidth = bandX1 - bandX0;
        var bandHeight = rowBot - rowTop;
        if (bandWidth < 44 || bandHeight < 8) return 56.0;

        var colB = new double[bandWidth];
        var colG = new double[bandWidth];
        var colR = new double[bandWidth];
        var colE = new double[bandWidth];
        var bgrPtr = (byte*)towerBgr.Data;
        var bgrStep = (int)towerBgr.Step();
        var ePtr = (byte*)energy.Data;
        var eStep = (int)energy.Step();
        for (var r = rowTop; r < rowBot; r++)
        {
            var bgrRow = bgrPtr + r * bgrStep + bandX0 * 3;
            var eRow = ePtr + r * eStep + bandX0;
            for (var c = 0; c < bandWidth; c++)
            {
                var p = bgrRow + c * 3;
                colB[c] += p[0];
                colG[c] += p[1];
                colR[c] += p[2];
                colE[c] += eRow[c];
            }
        }

        var invH = 1.0 / bandHeight;
        for (var c = 0; c < bandWidth; c++)
        {
            colB[c] *= invH;
            colG[c] *= invH;
            colR[c] *= invH;
            colE[c] *= invH;
        }

        var bgCount = Math.Min(12, bandWidth / 3);
        double bgLB = 0, bgLG = 0, bgLR = 0, bgLE = 0;
        double bgRB = 0, bgRG = 0, bgRR = 0, bgRE = 0;
        for (var c = 0; c < bgCount; c++)
        {
            bgLB += colB[c]; bgLG += colG[c]; bgLR += colR[c]; bgLE += colE[c];
            var rc = bandWidth - 1 - c;
            bgRB += colB[rc]; bgRG += colG[rc]; bgRR += colR[rc]; bgRE += colE[rc];
        }
        var invBg = 1.0 / Math.Max(1, bgCount);
        bgLB *= invBg; bgLG *= invBg; bgLR *= invBg;
        bgRB *= invBg; bgRG *= invBg; bgRR *= invBg;
        var bgE = 0.5 * (bgLE + bgRE) * invBg;

        var colFg = new double[bandWidth];
        for (var c = 0; c < bandWidth; c++)
        {
            var fc = Math.Min(
                ColorDist(colB[c], colG[c], colR[c], bgLB, bgLG, bgLR),
                ColorDist(colB[c], colG[c], colR[c], bgRB, bgRG, bgRR));
            var de = Math.Max(0.0, colE[c] - bgE) * 7.5;
            colFg[c] = Math.Max(fc, de);
        }

        var centerIdx = Math.Clamp((int)Math.Round(centerXLocal - bandX0), 0, bandWidth - 1);
        var coreStart = Math.Max(0, centerIdx - 12);
        var coreEnd = Math.Min(bandWidth, centerIdx + 13);
        var coreLen = coreEnd - coreStart;
        var coreSorted = new double[coreLen];
        Array.Copy(colFg, coreStart, coreSorted, 0, coreLen);
        Array.Sort(coreSorted);
        var coreC = coreSorted[Math.Clamp((int)Math.Round((coreLen - 1) * 0.75), 0, coreLen - 1)];

        var cThresh = Math.Max(6.0, coreC * 0.40);
        var minScanLeft = Math.Max(0, centerIdx - 38);
        var maxScanRight = Math.Min(bandWidth - 1, centerIdx + 38);

        var left = centerIdx;
        var silent = 0;
        for (var c = centerIdx; c >= minScanLeft; c--)
        {
            if (colFg[c] >= cThresh) { left = c; silent = 0; }
            else if (++silent >= 2) break;
        }

        var right = centerIdx;
        silent = 0;
        for (var c = centerIdx; c <= maxScanRight; c++)
        {
            if (colFg[c] >= cThresh) { right = c; silent = 0; }
            else if (++silent >= 2) break;
        }

        var estWidth = Math.Clamp(right - left + 1, 42.0, 76.0);
        refinedCenterXLocal = Math.Clamp(bandX0 + 0.5 * (left + right), centerXLocal - 8.0, centerXLocal + 8.0);
        return estWidth;
    }

    private unsafe void SeedTowerOpticalFlowPoints(Mat bgrHalf, Mat grayHalf, JengaPiece towerHalf)
    {
        var x = Math.Clamp((int)Math.Round(towerHalf.X - towerHalf.Width * 0.44), 0, HalfWidth - 20);
        var y = Math.Clamp((int)Math.Round(towerHalf.Top), 0, HalfHeight - 20);
        var w = Math.Min((int)Math.Round(towerHalf.Width * 0.88), HalfWidth - x);
        var h = Math.Min((int)Math.Round(Math.Max(48.0, towerHalf.Height)), HalfHeight - y);
        if (w < 16 || h < 16)
        {
            _lkPoints = [];
            return;
        }

        var roi = new Rect(x, y, w, h);
        using var patch = new Mat(grayHalf, roi);
        using var cornerMask = new Mat(h, w, MatType.CV_8UC1, Scalar.All(255));
        var patchLuma = Cv2.Mean(patch).Val0;
        var glowThresh = Math.Max(205.0, patchLuma * 2.6);
        if (glowThresh < 252.0)
        {
            using var bgrPatch = new Mat(bgrHalf, roi);
            using var glowMask = new Mat(h, w, MatType.CV_8UC1);
            var bgrPtr = (byte*)bgrPatch.Data;
            var bgrStep = (int)bgrPatch.Step();
            var glowPtr = (byte*)glowMask.Data;
            var glowStep = (int)glowMask.Step();
            for (var r = 0; r < h; r++)
            {
                var bRow = bgrPtr + r * bgrStep;
                var gRow = glowPtr + r * glowStep;
                for (var c = 0; c < w; c++)
                {
                    var p = bRow + c * 3;
                    gRow[c] = Math.Max(p[0], Math.Max(p[1], p[2])) > glowThresh ? (byte)255 : (byte)0;
                }
            }
            Cv2.Dilate(glowMask, glowMask, _kernel3);
            cornerMask.SetTo(Scalar.All(0), glowMask);
        }

        var pts = Cv2.GoodFeaturesToTrack(patch, maxCorners: 32, qualityLevel: 0.04, minDistance: 4.0, mask: cornerMask, blockSize: 3, useHarrisDetector: false, k: 0.04);
        if (pts.Length < 6)
        {
            using var noMask = new Mat();
            pts = Cv2.GoodFeaturesToTrack(patch, maxCorners: 32, qualityLevel: 0.04, minDistance: 4.0, mask: noMask, blockSize: 3, useHarrisDetector: false, k: 0.04);
        }
        for (var i = 0; i < pts.Length; i++)
            pts[i] = new Point2f(pts[i].X + x, pts[i].Y + y);
        _lkPoints = pts;
    }

    private static unsafe Mat ComputeClippedGradientEnergy(Mat gray8)
    {
        var rows = gray8.Rows;
        var cols = gray8.Cols;
        var energy = new Mat(rows, cols, MatType.CV_8UC1, Scalar.All(0));
        if (rows < 2 || cols < 2) return energy;

        var src = (byte*)gray8.Data;
        var dst = (byte*)energy.Data;
        var srcStep = (int)gray8.Step();
        var dstStep = (int)energy.Step();

        for (var r = 0; r < rows - 1; r++)
        {
            var rowCur = src + r * srcStep;
            var rowNext = src + (r + 1) * srcStep;
            var outRow = dst + r * dstStep;
            for (var c = 0; c < cols - 1; c++)
            {
                var p = rowCur[c];
                var gx = Math.Clamp(rowCur[c + 1] - p, -GradientClip, GradientClip);
                var gy = Math.Clamp(rowNext[c] - p, -GradientClip, GradientClip);
                outRow[c] = (byte)(Math.Abs(gx) + Math.Abs(gy));
            }
        }
        return energy;
    }

    private static Mat ComputeHighPass(Mat gray8)
    {
        using var grayF = new Mat();
        using var blurred = new Mat();
        gray8.ConvertTo(grayF, MatType.CV_32FC1);
        Cv2.GaussianBlur(grayF, blurred, new Size(0, 0), 6.0);
        var high = new Mat();
        Cv2.Subtract(grayF, blurred, high);
        Cv2.Min(high, 25.0, high);
        Cv2.Max(high, -25.0, high);
        return high;
    }

    private static Mat RotateTemplate(Mat src, double angleDeg, InterpolationFlags flags)
    {
        var center = new Point2f(src.Cols * 0.5f, src.Rows * 0.5f);
        using var rot = Cv2.GetRotationMatrix2D(center, angleDeg, 1.0);
        var dst = new Mat();
        Cv2.WarpAffine(src, dst, rot, src.Size(), flags, BorderTypes.Constant, Scalar.All(0));
        return dst;
    }

    private static Point MaskedTemplateMatch(Mat imageHigh, Mat templateHigh, Mat mask, out double score, out Mat scores)
    {
        scores = new Mat();
        score = 0;
        if (imageHigh.Cols < templateHigh.Cols || imageHigh.Rows < templateHigh.Rows)
            return new Point(-1, -1);

        Cv2.MatchTemplate(imageHigh, templateHigh, scores, TemplateMatchModes.CCorrNormed, mask);
        Cv2.PatchNaNs(scores, 0);
        using var invalid = new Mat();
        Cv2.Compare(scores, Scalar.All(1.0001), invalid, CmpTypes.GT);
        scores.SetTo(Scalar.All(0), invalid);
        Cv2.MinMaxLoc(scores, out _, out score, out _, out var loc);
        return loc;
    }

    private static (double X, double Y) SubpixelPeak(Mat scores, Point loc)
    {
        double dx = 0, dy = 0;
        if (loc.X > 0 && loc.X < scores.Cols - 1)
        {
            var l = scores.At<float>(loc.Y, loc.X - 1);
            var c = scores.At<float>(loc.Y, loc.X);
            var r = scores.At<float>(loc.Y, loc.X + 1);
            var denom = 2.0 * (l - 2.0 * c + r);
            if (Math.Abs(denom) > 1e-6) dx = Math.Clamp((l - r) / denom, -0.5, 0.5);
        }
        if (loc.Y > 0 && loc.Y < scores.Rows - 1)
        {
            var u = scores.At<float>(loc.Y - 1, loc.X);
            var c = scores.At<float>(loc.Y, loc.X);
            var d = scores.At<float>(loc.Y + 1, loc.X);
            var denom = 2.0 * (u - 2.0 * c + d);
            if (Math.Abs(denom) > 1e-6) dy = Math.Clamp((u - d) / denom, -0.5, 0.5);
        }
        return (loc.X + dx, loc.Y + dy);
    }

    private static unsafe double ApproximateMedian(Mat mat8)
    {
        Span<int> hist = stackalloc int[256];
        var rows = mat8.Rows;
        var cols = mat8.Cols;
        var step = (int)mat8.Step();
        var data = (byte*)mat8.Data;
        for (var r = 0; r < rows; r++)
        {
            var row = data + r * step;
            for (var c = 0; c < cols; c++)
                hist[row[c]]++;
        }
        var target = (rows * cols) / 2;
        var acc = 0;
        for (var i = 0; i < 256; i++)
        {
            acc += hist[i];
            if (acc >= target) return i;
        }
        return 0;
    }

    private static unsafe void RemoveFullWidthHorizontalBands(Mat mask, double maxOccupancyRatio)
    {
        var rows = mask.Rows;
        var cols = mask.Cols;
        var step = (int)mask.Step();
        var data = (byte*)mask.Data;
        var limit = (int)Math.Round(cols * maxOccupancyRatio);
        for (var r = 0; r < rows; r++)
        {
            var row = data + r * step;
            var nz = 0;
            for (var c = 0; c < cols; c++)
            {
                if (row[c] != 0) nz++;
            }
            if (nz > limit)
                new Span<byte>(row, cols).Clear();
        }
    }

    private static unsafe double EstimateReceivingFaceOffset(Mat pieceMask)
    {
        var rows = pieceMask.Rows;
        var cols = pieceMask.Cols;
        var step = (int)pieceMask.Step();
        var data = (byte*)pieceMask.Data;
        var widths = new int[rows];
        for (var r = 0; r < rows; r++)
        {
            var row = data + r * step;
            int left = -1, right = -1;
            for (var c = 0; c < cols; c++)
            {
                if (row[c] == 0) continue;
                if (left < 0) left = c;
                right = c;
            }
            widths[r] = left >= 0 ? right - left + 1 : 0;
        }

        var midStart = rows / 4;
        var midEnd = Math.Max(midStart + 1, (rows * 3) / 4);
        var midWidths = widths[midStart..midEnd].Where(w => w > 0).OrderBy(w => w).ToArray();
        if (midWidths.Length == 0) return 0;

        var torsoMedian = midWidths[midWidths.Length / 2];
        var reqWidth = torsoMedian * 0.65;
        for (var r = 0; r < rows - 1; r++)
        {
            if (widths[r] >= reqWidth && widths[r + 1] >= reqWidth)
                return Math.Clamp((double)r, 0, rows * 0.45);
        }
        return 0;
    }

    private static byte[] ExtractWhiteDigitMask(FrameSnapshot frame, PixelRegion region, out int whiteCount)
    {
        var pixels = frame.Pixels.Span;
        var stride = frame.Stride;
        var mask = new byte[region.Width * region.Height];
        var count = 0;
        for (var r = 0; r < region.Height; r++)
        {
            var rowOff = (region.Y + r) * stride;
            var dstOff = r * region.Width;
            for (var c = 0; c < region.Width; c++)
            {
                var p = rowOff + (region.X + c) * 4;
                int b = pixels[p], g = pixels[p + 1], rCh = pixels[p + 2];
                var min = Math.Min(b, Math.Min(g, rCh));
                var max = Math.Max(b, Math.Max(g, rCh));
                if (min >= 185 && max - min <= 55)
                {
                    mask[dstOff + c] = 1;
                    count++;
                }
            }
        }
        whiteCount = count;
        return mask;
    }

    private static bool HasDigitRegionChanged(FrameSnapshot frame, PixelRegion region, byte[]? preMask, int preWhiteCount,
        int minXorPixels, int minWhiteCount)
    {
        if (preMask is null || preMask.Length != region.Width * region.Height)
            return false;

        var currMask = ExtractWhiteDigitMask(frame, region, out var currWhiteCount);
        if (preWhiteCount < minWhiteCount)
            return currWhiteCount >= minXorPixels;

        var xorCount = 0;
        for (var i = 0; i < currMask.Length; i++)
        {
            if (currMask[i] != preMask[i]) xorCount++;
        }
        return xorCount >= minXorPixels || xorCount / (double)Math.Max(1, preWhiteCount) >= 0.12;
    }

    private static JengaPiece ScaleToFull(JengaPiece half) => new(
        X: half.X * 2.0,
        Top: half.Top * 2.0,
        Bottom: half.Bottom * 2.0,
        Width: half.Width * 2.0,
        ReceivingFaceTop: half.ReceivingFaceTop * 2.0,
        AngleDeg: half.AngleDeg,
        Confidence: half.Confidence);
}
