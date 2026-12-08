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
/// clipped-gradient DoF integral-image tower cold-start, and LK optical-flow + rigid affine sway tracking.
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
    private const double TowerColdStartMinEnergy = 5.5;
    private const double TowerMotionConfirmedMinEnergy = 4.2;
    private const double TowerMotionConfirmMinDiff = 3.5;
    private const double TowerOpticalFlowMinEnergy = 4.2;

    private readonly Mat _kernel3 = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
    private readonly Mat _kernel5 = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(5, 5));
    private readonly Mat _kernel7 = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(7, 7));

    private Mat? _prevGrayHalf;
    private Mat? _prevLeftStrip32f;
    private Mat? _prevRightStrip32f;
    private int _cameraSettleRemaining;

    private readonly Queue<Mat> _bgRingBuffer = new();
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
    private double? _lastMissTowerXHalf;
    private readonly List<double> _blacklistedStaticXHalf = [];

    private double? _lastBirdXHalf;
    private double _lastCarriedAttachDxHalf;
    private double _lastCarriedAttachDyHalf;

    private Mat? _latestCarriedPatch;
    private Mat? _latestCarriedMask;
    private double _latestCarriedTopToFaceHalf;
    private double _latestCarriedSharpness;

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
            UpdateBackgroundModel(grayHalf, frame.SystemTimestamp);
        }

        using var upperGray = new Mat(grayHalf, UpperBandHalf);
        using var upperSharp = ComputeClippedGradientEnergy(upperGray);

        var birdHalf = DetectBirdHalf(bgrHalf, upperGray, upperSharp);
        var birdTag = birdHalf is not null ? "ok" : "miss";
        JengaPiece? carriedHalf = null;
        var carriedTag = cameraMoving ? "skip" : birdHalf is null ? "no-bird" : "miss";
        var fgSharpness = 0.0;
        if (birdHalf is { } bird && !cameraMoving)
            carriedHalf = DetectCarriedHalf(upperGray, upperSharp, bird, out fgSharpness, out carriedTag);

        var towerSource = cameraMoving ? "skip" : "missing";
        var towerHalf = cameraMoving ? null : DetectTowerHalf(grayHalf, out towerSource);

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

        var rawTopToFace = _latestCarriedTopToFaceHalf > 0
            ? _latestCarriedTopToFaceHalf
            : Math.Clamp((carried.ReceivingFaceTop - carried.Top) * 0.5, 0, carried.Height * 0.22);
        if (_latestCarriedPatch is not null && _latestCarriedMask is not null)
        {
            // Trim the top 14% where the bird's white belly can overlap so post-Success matching locks onto the totem body.
            var cropTop = Math.Clamp((int)Math.Round(_latestCarriedPatch.Rows * 0.14), 0, _latestCarriedPatch.Rows / 4);
            var remainH = _latestCarriedPatch.Rows - cropTop;
            if (remainH >= 20)
            {
                var cropRect = new Rect(0, cropTop, _latestCarriedPatch.Cols, remainH);
                using var tplCrop = new Mat(_latestCarriedPatch, cropRect);
                using var maskCrop = new Mat(_latestCarriedMask, cropRect);
                _pendingLandedTemplate = tplCrop.Clone();
                _pendingLandedMask = maskCrop.Clone();
                _pendingLandedTopCropHalf = cropTop;
                _pendingLandedTopToFaceHalf = Math.Max(0.0, rawTopToFace - cropTop);
            }
            else
            {
                _pendingLandedTemplate = _latestCarriedPatch.Clone();
                _pendingLandedMask = _latestCarriedMask.Clone();
                _pendingLandedTopToFaceHalf = rawTopToFace;
            }
        }
        else
        {
            _pendingLandedTopToFaceHalf = rawTopToFace;
        }
        _pendingLandedSharpness = _latestCarriedSharpness;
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
            _lastMissTowerXHalf = null;
            _blacklistedStaticXHalf.Clear();
            if (_lastTowerHalf is { } lt)
            {
                var minCenter = HalfWidth * 0.5 - 40.0;
                var maxCenter = HalfWidth * 0.5 + 40.0;
                if (_successfulDrops <= 3 || _confirmedTowerCenterXHalf is not { } prev)
                {
                    _confirmedTowerCenterXHalf = _confirmedTowerCenterXHalf is { } p
                        ? 0.6 * p + 0.4 * lt.X
                        : lt.X;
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
                    if (_lastMissTowerXHalf is { } prevMissX && Math.Abs(missTower.X - prevMissX) <= 15.0)
                    {
                        if (_blacklistedStaticXHalf.All(bx => Math.Abs(bx - missTower.X) > 20.0))
                        {
                            if (_blacklistedStaticXHalf.Count >= 4) _blacklistedStaticXHalf.RemoveAt(0);
                            _blacklistedStaticXHalf.Add(missTower.X);
                        }
                    }
                    _lastMissTowerXHalf = missTower.X;
                }
            }

            var maxConfirmedOffset = Math.Min(120.0, GetTowerSearchHalfRadius(includeMissExpansion: false));
            var farFromConfirmed = _confirmedTowerCenterXHalf is { } cx
                && Math.Abs((_lastTowerHalf?.X ?? cx) - cx) > maxConfirmedOffset;
            if (outcome == JengaPlacementOutcome.Unknown || _successfulDrops == 0 || _consecutiveMisses >= 2 || farFromConfirmed)
            {
                _lastTowerHalf = null;
                _activeTowerTemplate?.Dispose();
                _activeTowerTemplate = null;
                _activeTowerMask?.Dispose();
                _activeTowerMask = null;
                _activeTowerTopToFaceHalf = 0;
                _activeTowerTopCropHalf = 0;
                _activeTowerSharpness = 0;
                _previousTowerTopHalf = null;
                _needTowerReacquire = true;
                _lkPoints = [];
            }
        }

        _latestCarriedPatch?.Dispose();
        _latestCarriedPatch = null;
        _latestCarriedMask?.Dispose();
        _latestCarriedMask = null;
        _latestCarriedTopToFaceHalf = 0;
        _latestCarriedSharpness = 0;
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
            _lastTowerHalf = null;
            _needTowerReacquire = false;
            _previousTowerTopHalf = null;
            _successfulDrops = 0;
            _consecutiveMisses = 0;
            _confirmedTowerCenterXHalf = null;
            _lastMissTowerXHalf = null;
            _blacklistedStaticXHalf.Clear();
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
            <= 4 => 75,
            <= 7 => 115,
            <= 10 => 155,
            _ => 210
        };
        return includeMissExpansion && _consecutiveMisses >= 2 ? Math.Max(baseRadius, 210) : baseRadius;
    }

    private void UpdateBackgroundModel(Mat grayHalf, TimeSpan timestamp)
    {
        if (_bgRingBuffer.Count == 0 || timestamp - _lastBgSampleAt >= TimeSpan.FromSeconds(BgSampleIntervalSeconds))
        {
            using var upper = new Mat(grayHalf, UpperBandHalf);
            if (_bgRingBuffer.Count == MaxBgFrames)
                _bgRingBuffer.Dequeue().Dispose();
            _bgRingBuffer.Enqueue(upper.Clone());
            _lastBgSampleAt = timestamp;
            _bgRebuildCounter++;

            if (_bgRingBuffer.Count >= MinBgSamplesForSubtraction
                && (_bgMedian is null || _bgRingBuffer.Count < MaxBgFrames || (_bgRebuildCounter % 4) == 0))
            {
                _bgMedian?.Dispose();
                _bgMedian = BuildMedianMat(_bgRingBuffer, UpperBandHalf.Height, UpperBandHalf.Width, MaxBgFrames);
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

        var total = rows * cols;
        var median = new Mat(rows, cols, MatType.CV_8UC1);
        var ptrs = new byte*[count];
        for (var i = 0; i < count; i++)
            ptrs[i] = (byte*)frames[i].Data;

        var dst = (byte*)median.Data;
        var mid = count / 2;
        Span<byte> buf = stackalloc byte[maxStack];
        for (var idx = 0; idx < total; idx++)
        {
            for (var k = 0; k < count; k++)
                buf[k] = ptrs[k][idx];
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
            dst[idx] = buf[mid];
        }
        return median;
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

    private JengaPiece? DetectCarriedHalf(Mat upperGray, Mat upperSharp, JengaPiece birdHalf, out double sharpness, out string carriedTag)
    {
        sharpness = 0;
        carriedTag = "roi-small";
        var roiX = Math.Clamp((int)Math.Round(birdHalf.X) - UpperBandHalf.X - 65, 0, UpperBandHalf.Width - 130);
        var roiY = Math.Clamp((int)Math.Round(birdHalf.Bottom) - UpperBandHalf.Y - 6, 0, UpperBandHalf.Height - 40);
        var roiW = Math.Min(130, UpperBandHalf.Width - roiX);
        var roiH = Math.Min(150, UpperBandHalf.Height - roiY);
        if (roiW < 36 || roiH < 45) return null;

        var roiRect = new Rect(roiX, roiY, roiW, roiH);
        using var grayRoi = new Mat(upperGray, roiRect);
        using var sharpRoi = new Mat(upperSharp, roiRect);
        using var mask = new Mat();

        string methodTag;
        if (_bgRingBuffer.Count >= MinBgSamplesForSubtraction && _bgMedian is not null)
        {
            methodTag = "bg-sub";
            using var bgRoi = new Mat(_bgMedian, roiRect);
            using var absDiff = new Mat();
            Cv2.Absdiff(grayRoi, bgRoi, absDiff);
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

        RemoveFullWidthHorizontalBands(mask, maxOccupancyRatio: 0.78);

        Cv2.FindContours(mask, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        var birdLocalX = birdHalf.X - (UpperBandHalf.X + roiX);
        Point[]? bestContour = null;
        Rect bestBox = default;
        var bestScore = double.NegativeInfinity;

        foreach (var contour in contours)
        {
            var box = Cv2.BoundingRect(contour);
            if (box.Width is < 20 or > 80 || box.Height is < 35 or > 135) continue;
            var area = Cv2.ContourArea(contour);
            if (area < 350) continue;
            var cx = box.X + box.Width * 0.5;
            var alignDist = Math.Abs(cx - birdLocalX);
            if (alignDist > 18.0) continue;

            using var boxSharp = new Mat(sharpRoi, box);
            var meanSharp = Cv2.Mean(boxSharp).Val0;
            var score = area + meanSharp * 35.0 - alignDist * 40.0;
            if (score > bestScore)
            {
                bestScore = score;
                bestContour = contour;
                bestBox = box;
            }
        }

        if (bestContour is null)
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
        carriedTag = methodTag;

        using var contourMask = new Mat(roiH, roiW, MatType.CV_8UC1, Scalar.All(0));
        Cv2.DrawContours(contourMask, [bestContour], 0, Scalar.All(255), -1);
        using var pieceMask = new Mat(contourMask, bestBox);
        var topToFace = EstimateReceivingFaceOffset(pieceMask);

        using var pieceSharp = new Mat(sharpRoi, bestBox);
        sharpness = Cv2.Mean(pieceSharp, pieceMask).Val0;

        using var highPassFull = ComputeHighPass(grayRoi);
        var (refinedX, refinedY) = RefineCarriedWithContinuityTemplate(highPassFull, bestBox);

        // Update online carried high-pass template for next-frame continuity & post-release tower re-acquisition.
        using var piecePatch = new Mat(highPassFull, bestBox);
        _latestCarriedPatch?.Dispose();
        _latestCarriedMask?.Dispose();
        _latestCarriedPatch = piecePatch.Clone();
        _latestCarriedMask = pieceMask.Clone();
        _latestCarriedTopToFaceHalf = topToFace;
        _latestCarriedSharpness = sharpness;

        var absLeft = UpperBandHalf.X + roiX + refinedX;
        var absTop = UpperBandHalf.Y + roiY + refinedY;
        var absCenterX = absLeft + bestBox.Width * 0.5;
        _lastCarriedAttachDxHalf = absCenterX - birdHalf.X;
        _lastCarriedAttachDyHalf = absTop - birdHalf.Bottom;
        return new JengaPiece(
            X: absCenterX,
            Top: absTop,
            Bottom: absTop + bestBox.Height,
            Width: bestBox.Width,
            ReceivingFaceTop: absTop + topToFace,
            AngleDeg: 0.0,
            Confidence: Math.Clamp(sharpness / 16.0, 0.35, 1.0));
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

    private JengaPiece? DetectTowerHalf(Mat grayHalf, out string source)
    {
        using var towerGray = new Mat(grayHalf, TowerRegionHalf);

        // Path 1: Continuous LK optical flow + constrained rigid affine sway tracking.
        if (_lastTowerHalf is { } locked && !_needTowerReacquire && _prevGrayHalf is not null && _lkPoints.Length >= 6)
        {
            if (TryTrackTowerOpticalFlow(grayHalf, towerGray, locked, out var tracked))
            {
                _lastTowerHalf = tracked;
                source = "lk-flow";
                return tracked;
            }
            _lkPoints = [];
        }

        // Path 2: Post-Success re-acquisition using just-placed masked high-pass totem template.
        if (_needTowerReacquire && _activeTowerTemplate is not null && _activeTowerMask is not null)
        {
            var reacquired = TryReacquireTowerWithTemplate(towerGray);
            if (reacquired is { } found)
            {
                _lastTowerHalf = found;
                _needTowerReacquire = false;
                _lkFramesSinceReanchor = 0;
                SeedTowerOpticalFlowPoints(grayHalf, found);
                source = "template-reacquire";
                return found;
            }
        }

        // Path 3: Shape-agnostic cold-start / fallback clipped-gradient DoF integral-image search.
        var coldStart = DetectTowerBySharpnessIntegral(towerGray, out var bestEnergy, out var bestDiff);
        var diffSuffix = bestDiff > 0.05 ? $",d={bestDiff:F1}" : string.Empty;
        if (coldStart is { } cold)
        {
            _lastTowerHalf = cold;
            _needTowerReacquire = false;
            _lkFramesSinceReanchor = 0;
            SeedTowerOpticalFlowPoints(grayHalf, cold);
            source = $"dof-integral({bestEnergy:F1}{diffSuffix})";
            return cold;
        }

        source = $"dof-low({bestEnergy:F1}{diffSuffix})";
        return null;
    }

    private bool TryTrackTowerOpticalFlow(Mat currGrayHalf, Mat currTowerGray, JengaPiece locked, out JengaPiece updated)
    {
        updated = default;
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
            SeedTowerOpticalFlowPoints(currGrayHalf, candidate);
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

    private JengaPiece? TryReacquireTowerWithTemplate(Mat towerGray)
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
            searchMaxY = Math.Clamp((int)Math.Round(prevTop - TowerRegionHalf.Y + 30 + th + _activeTowerTopCropHalf), th + 4, towerGray.Rows);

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

        if (bestScore < 0.40 || bestIntLoc.X < 0) return null;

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
        return new JengaPiece(
            X: absLeft + tw * 0.5,
            Top: absTop,
            Bottom: croppedTop + th,
            Width: tw,
            ReceivingFaceTop: croppedTop + _activeTowerTopToFaceHalf,
            AngleDeg: bestAngle,
            Confidence: Math.Clamp(bestScore, 0.35, 1.0));
    }

    private unsafe JengaPiece? DetectTowerBySharpnessIntegral(Mat towerGray, out double bestMeanEnergy, out double bestMeanDiff)
    {
        bestMeanEnergy = 0.0;
        bestMeanDiff = 0.0;
        const int winW = 56;
        const int winH = 44;
        var towerCols = towerGray.Cols;
        var towerRows = towerGray.Rows;
        if (towerCols <= winW || towerRows <= winH) return null;

        using var energy = ComputeClippedGradientEnergy(towerGray);
        // Suppress bottom-left (score/star) and bottom-right HUD cards before computing the integral energy map.
        if (towerRows > 175 && towerCols >= 110)
        {
            Cv2.Rectangle(energy, new Rect(0, 175, 110, towerRows - 175), Scalar.All(0), -1);
            Cv2.Rectangle(energy, new Rect(towerCols - 110, 175, 110, towerRows - 175), Scalar.All(0), -1);
        }

        using var energy32 = new Mat();
        energy.ConvertTo(energy32, MatType.CV_32FC1);
        using var integral = new Mat();
        Cv2.Integral(energy32, integral, MatType.CV_64FC1);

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

        var bestScore = double.NegativeInfinity;
        int bestX = 0, bestY = 0;
        var areaInv = 1.0 / (winW * winH);
        var halfCenter = HalfWidth * 0.5;
        var priorCenterX = _confirmedTowerCenterXHalf ?? halfCenter;
        var minY = Math.Min(50, towerRows - winH);
        var maxY = Math.Max(minY, Math.Min(towerRows - winH, 155));

        int minX;
        int maxX;
        if (_confirmedTowerCenterXHalf is { } confX)
        {
            var halfRadius = GetTowerSearchHalfRadius(includeMissExpansion: true);
            var centerLocal = confX - TowerRegionHalf.X;
            minX = Math.Clamp((int)Math.Round(centerLocal - halfRadius), 100, towerCols - winW);
            maxX = Math.Clamp((int)Math.Round(centerLocal + halfRadius - winW), minX, Math.Min(towerCols - winW, 700 - winW));
        }
        else if (_successfulDrops == 0 && _consecutiveMisses < 2)
        {
            minX = Math.Min(310, towerCols - winW);
            maxX = Math.Max(minX, Math.Min(towerCols - winW, 490 - winW));
        }
        else
        {
            minX = Math.Min(100, towerCols - winW);
            maxX = Math.Max(minX, Math.Min(towerCols - winW, 700 - winW));
        }

        var intData = (double*)integral.Data;
        var intStride = (int)(integral.Step() / sizeof(double));
        var diffData = useMotionBonus ? (double*)diffIntegral.Data : null;
        var diffStride = useMotionBonus ? (int)(diffIntegral.Step() / sizeof(double)) : 0;

        for (var y = minY; y <= maxY; y += 2)
        {
            var topRow = intData + y * intStride;
            var botRow = intData + (y + winH) * intStride;
            var dTopRow = diffData is not null ? diffData + y * diffStride : null;
            var dBotRow = diffData is not null ? diffData + (y + winH) * diffStride : null;

            for (var x = minX; x <= maxX; x += 2)
            {
                var cx = TowerRegionHalf.X + x + winW * 0.5;
                var blacklisted = false;
                for (var b = 0; b < _blacklistedStaticXHalf.Count; b++)
                {
                    if (Math.Abs(cx - _blacklistedStaticXHalf[b]) <= 35.0)
                    {
                        blacklisted = true;
                        break;
                    }
                }
                if (blacklisted) continue;

                var sum = botRow[x + winW] - topRow[x + winW] - botRow[x] + topRow[x];
                var meanEnergy = sum * areaInv;
                var meanDiff = 0.0;
                var motionMult = 1.0;
                if (dTopRow is not null && dBotRow is not null)
                {
                    var dSum = dBotRow[x + winW] - dTopRow[x + winW] - dBotRow[x] + dTopRow[x];
                    meanDiff = dSum * areaInv;
                    motionMult = 1.0 + 1.5 * Math.Clamp((meanDiff - 2.0) / 10.0, 0.0, 1.0);
                }

                var topBias = _successfulDrops >= 5
                    ? 1.0 - 0.32 * ((double)(y - minY) / Math.Max(1, maxY - minY))
                    : 1.0;
                var weighted = meanEnergy * motionMult * topBias * Math.Max(0.70, 1.0 - 0.25 * Math.Abs(cx - priorCenterX) / 250.0);
                if (weighted > bestScore)
                {
                    bestScore = weighted;
                    bestMeanEnergy = meanEnergy;
                    bestMeanDiff = meanDiff;
                    bestX = x;
                    bestY = y;
                }
            }
        }

        var motionConfirmed = useMotionBonus && bestMeanDiff >= TowerMotionConfirmMinDiff && bestScore >= 6.5;
        var minRequiredEnergy = motionConfirmed ? TowerMotionConfirmedMinEnergy : TowerColdStartMinEnergy;
        if (bestScore == double.NegativeInfinity || bestMeanEnergy < minRequiredEnergy) return null;

        // Upward column scan from window peak toward the topmost in-focus edge of the top block.
        var scanX0 = Math.Max(0, bestX + 8);
        var scanX1 = Math.Min(energy.Cols, bestX + winW - 8);
        var scanBotLimit = Math.Min(energy.Rows, bestY + winH);
        var peakRowMean = 0.0;
        var peakRowIdx = bestY;
        var rowMeans = new double[scanBotLimit];
        for (var r = 0; r < scanBotLimit; r++)
        {
            using var rowBand = new Mat(energy, new Rect(scanX0, r, scanX1 - scanX0, 1));
            var rm = Cv2.Mean(rowBand).Val0;
            rowMeans[r] = rm;
            if (r >= bestY && rm > peakRowMean)
            {
                peakRowMean = rm;
                peakRowIdx = r;
            }
        }

        var snappedTopLocal = peakRowIdx;
        var threshRow = Math.Max(4.2, peakRowMean * 0.38);
        var gap = 0;
        for (var r = peakRowIdx; r >= 0; r--)
        {
            if (rowMeans[r] >= threshRow)
            {
                snappedTopLocal = r;
                gap = 0;
            }
            else if (++gap >= 6)
            {
                break;
            }
        }

        var bodyTop = Math.Clamp(snappedTopLocal + 6, 0, energy.Rows - 20);
        var bodyBot = Math.Min(energy.Rows, snappedTopLocal + 46);
        var estWidth = EstimateTowerWidthHalf(energy, bestX + winW * 0.5, bodyTop, bodyBot);

        var tplW = (int)Math.Clamp(Math.Round(estWidth), 42, 76);
        var tplH = Math.Min(48, towerGray.Rows - snappedTopLocal);
        var tplLeft = Math.Clamp((int)Math.Round(bestX + (winW - tplW) * 0.5), 0, towerGray.Cols - tplW);
        if (tplW >= 24 && tplH >= 24)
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

        var absLeft = TowerRegionHalf.X + tplLeft;
        var absTop = TowerRegionHalf.Y + snappedTopLocal;
        var absBottom = Math.Min(HalfHeight - 1, absTop + 52);
        return new JengaPiece(
            X: absLeft + tplW * 0.5,
            Top: absTop,
            Bottom: absBottom,
            Width: estWidth,
            ReceivingFaceTop: absTop,
            AngleDeg: 0.0,
            Confidence: Math.Clamp(bestMeanEnergy / 18.0, 0.35, 1.0));
    }

    private static unsafe double EstimateTowerWidthHalf(Mat energy, double centerXLocal, int rowTop, int rowBot)
    {
        var energyCols = energy.Cols;
        var bandX0 = Math.Clamp((int)Math.Round(centerXLocal) - 48, 0, Math.Max(0, energyCols - 96));
        var bandX1 = Math.Min(energyCols, bandX0 + 96);
        var bandWidth = bandX1 - bandX0;
        var bandHeight = rowBot - rowTop;
        if (bandWidth < 44 || bandHeight < 8) return 56.0;

        var colSums = new int[bandWidth];
        var src = (byte*)energy.Data;
        var step = (int)energy.Step();
        for (var r = rowTop; r < rowBot; r++)
        {
            var row = src + r * step + bandX0;
            for (var c = 0; c < bandWidth; c++)
                colSums[c] += row[c];
        }

        var colMeans = new double[bandWidth];
        double peak = 0;
        var invH = 1.0 / bandHeight;
        for (var c = 0; c < bandWidth; c++)
        {
            var m = colSums[c] * invH;
            colMeans[c] = m;
            if (m > peak) peak = m;
        }

        var threshold = Math.Max(5.5, peak * 0.36);
        var centerIdx = (int)Math.Round(centerXLocal - bandX0);
        centerIdx = Math.Clamp(centerIdx, 0, colMeans.Length - 1);

        var left = centerIdx;
        var silent = 0;
        for (var c = centerIdx; c >= 0; c--)
        {
            if (colMeans[c] >= threshold) { left = c; silent = 0; }
            else if (++silent >= 4) break;
        }

        var right = centerIdx;
        silent = 0;
        for (var c = centerIdx; c < colMeans.Length; c++)
        {
            if (colMeans[c] >= threshold) { right = c; silent = 0; }
            else if (++silent >= 4) break;
        }

        return Math.Clamp(right - left + 1, 42.0, 76.0);
    }

    private void SeedTowerOpticalFlowPoints(Mat grayHalf, JengaPiece towerHalf)
    {
        var x = Math.Clamp((int)Math.Round(towerHalf.X - towerHalf.Width * 0.55), 0, HalfWidth - 20);
        var y = Math.Clamp((int)Math.Round(towerHalf.Top), 0, HalfHeight - 20);
        var w = Math.Min((int)Math.Round(towerHalf.Width * 1.1), HalfWidth - x);
        var h = Math.Min((int)Math.Round(Math.Max(48.0, towerHalf.Height)), HalfHeight - y);
        if (w < 16 || h < 16)
        {
            _lkPoints = [];
            return;
        }

        using var patch = new Mat(grayHalf, new Rect(x, y, w, h));
        using var noMask = new Mat();
        var pts = Cv2.GoodFeaturesToTrack(patch, maxCorners: 32, qualityLevel: 0.04, minDistance: 4.0, mask: noMask, blockSize: 3, useHarrisDetector: false, k: 0.04);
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
        Cv2.GaussianBlur(grayF, blurred, new Size(0, 0), 3.0);
        var high = new Mat();
        Cv2.Subtract(grayF, blurred, high);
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
