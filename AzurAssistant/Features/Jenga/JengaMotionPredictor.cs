using AzurAssistant.Contracts;

namespace AzurAssistant.Features.Jenga;

/// <summary>
/// Motion predictor and worst-case error scheduler for 祖赞卡之梯.
/// Fits the bird-carried figure-eight Lissajous trajectory (with adaptive frequency and 2nd-order Fourier fallback),
/// fits independent sinusoidal tower sway, solves discrete capped-gravity fall dynamics (30 Hz FixedUpdate, g=49.05, vmax=10),
/// and schedules release only when a 27-point perturbation envelope fits within shape-agnostic Perfect -> Good overlap margins.
/// </summary>
public sealed class JengaMotionPredictor(JengaTiming? timing = null) : IJengaMotionPredictor
{
    internal const double FixedDt = 1.0 / 30.0;
    internal const double Gravity = 49.05;
    internal const double TerminalVelocity = 10.0;
    internal const double NativeBirdOmega = 1.6;
    internal const double NativeBirdRx = 1.25;
    internal const double NativeTowerOmega = Math.PI / 2.0;

    private const double HistoryWindowSeconds = 6.0;
    private const double MinScalePxPerUnit = 140.0;
    private const double MaxScalePxPerUnit = 320.0;
    private const double TowerStationaryThresholdPx = 4.0;
    private const double TightMarginFactor = 0.34;
    private const double GoodMarginFactor = 0.42;
    private const double FallbackMarginFactor = 0.56;
    private const double GoodRelaxRampSeconds = 1.5;
    private const double FallbackRelaxStartSeconds = 6.0;
    private const double FallbackRelaxRampSeconds = 4.0;

    private readonly JengaTiming _timing = timing ?? JengaTiming.Default;
    private readonly List<Sample> _history = [];
    private readonly List<double> _recentAttachDx = [];
    private readonly List<double> _recentAttachDyBottom = [];

    private TimeSpan? _originTimestamp;
    private CalibratedOrbit? _calibratedOrbit;
    private TimeSpan? _layerWaitStartedAt;
    private JengaDropPlan? _lastReadyPlan;
    private TimeSpan? _lastPlannedPressAt;
    private JengaPiece? _lastValidCarried;
    private double _lastValidCarriedT = double.NegativeInfinity;
    private int _consecutiveBirdJumps;
    private int _consecutiveCarriedJumps;
    private int _consecutiveTowerJumps;
    private double _inputLeadSeconds = (timing ?? JengaTiming.Default).InitialInputLeadMilliseconds / 1000.0;
    private int _lastSampleCount;
    private double _lastSpanSeconds;
    private double _lastCarriedRms;
    private double _lastTowerRms;
    private double _lastTowerAmp;
    private double _lastScale;
    private double _lastKnownTowerSwayAmp;

    private readonly record struct Sample(double T, JengaObservation Obs);

    private sealed record CalibratedOrbit(double Cx, double Amplitude, double Omega, double ScalePxPerUnit);

    private sealed class HorizontalTrajectoryModel
    {
        public double Cx { get; init; }
        public double Amplitude { get; init; }
        public double Omega { get; init; }
        public double Phase0 { get; init; }
        public double RmsResidual { get; init; }
        public double[]? Fourier2Beta { get; init; }

        public double EvalX(double t)
        {
            if (Fourier2Beta is { } b)
            {
                var wt = Omega * t;
                return b[0] + b[1] * Math.Sin(wt) + b[2] * Math.Cos(wt) + b[3] * Math.Sin(2.0 * wt) + b[4] * Math.Cos(2.0 * wt);
            }
            return Cx + Amplitude * Math.Sin(Omega * t + Phase0);
        }

        public double EvalVx(double t)
        {
            if (Fourier2Beta is { } b)
            {
                var wt = Omega * t;
                return Omega * (b[1] * Math.Cos(wt) - b[2] * Math.Sin(wt))
                    + 2.0 * Omega * (b[3] * Math.Cos(2.0 * wt) - b[4] * Math.Sin(2.0 * wt));
            }
            return Amplitude * Omega * Math.Cos(Omega * t + Phase0);
        }

        public double EvalPhase(double t) => Omega * t + Phase0;
    }

    private sealed class TowerSwayModel
    {
        public double CenterX { get; init; }
        public double Amplitude { get; init; }
        public double Omega { get; init; }
        public double Phase0 { get; init; }
        public double ReceivingFaceY { get; init; }
        public double Width { get; init; }
        public double RmsResidual { get; init; }
        public bool NeedsMoreSwaySpan { get; init; }
        public bool IsStationary => Amplitude <= 0.0;

        public double EvalX(double t) => IsStationary ? CenterX : CenterX + Amplitude * Math.Sin(Omega * t + Phase0);
        public double EvalVx(double t) => IsStationary ? 0.0 : Amplitude * Omega * Math.Cos(Omega * t + Phase0);
    }

    public double CurrentInputLeadSeconds => _inputLeadSeconds;
    public bool HasCalibratedOrbit => _calibratedOrbit is not null;
    public string DiagnosticSummary =>
        $"n={_lastSampleCount} span={_lastSpanSeconds:F2}s cal={HasCalibratedOrbit} lead={_inputLeadSeconds * 1000:F0}ms "
        + $"cRms={_lastCarriedRms:F1} tRms={_lastTowerRms:F1} tAmp={_lastTowerAmp:F1} scale={_lastScale:F0}";

    /// <summary>
    /// Solves the discrete 30 Hz capped-gravity fall duration from rest (<c>vy0 = 0</c>) for a given vertical gap.
    /// Matches semi-implicit Euler stepping (<c>vy = min(10, vy + 49.05 * dt); y += vy * dt</c>) with linear landing interpolation.
    /// </summary>
    internal static double ComputeFallDuration(double dropHeightPx, double scalePxPerUnit)
    {
        if (dropHeightPx <= 0 || scalePxPerUnit <= 0 || !double.IsFinite(dropHeightPx) || !double.IsFinite(scalePxPerUnit))
            return 0.0;

        var targetUnits = dropHeightPx / scalePxPerUnit;
        double y = 0.0, v = 0.0, t = 0.0;

        for (var step = 0; step < 500; step++)
        {
            var vNext = Math.Min(TerminalVelocity, v + Gravity * FixedDt);
            var dy = vNext * FixedDt;
            if (y + dy >= targetUnits)
            {
                var frac = Math.Clamp((targetUnits - y) / Math.Max(1e-12, dy), 0.0, 1.0);
                return t + frac * FixedDt;
            }
            y += dy;
            v = vNext;
            t += FixedDt;
        }

        return t;
    }

    public JengaDropPlan Update(JengaObservation observation, TimeSpan observedAt, TimeSpan now)
    {
        if (observation.CameraMoving)
        {
            _history.Clear();
            _consecutiveBirdJumps = 0;
            _consecutiveCarriedJumps = 0;
            _consecutiveTowerJumps = 0;
            return JengaDropPlan.NotReady("camera-moving");
        }

        _originTimestamp ??= observedAt;
        var tObs = (observedAt - _originTimestamp.Value).TotalSeconds;
        var tNow = (now - _originTimestamp.Value).TotalSeconds;
        if (!double.IsFinite(tObs) || !double.IsFinite(tNow))
            return JengaDropPlan.NotReady("invalid-timestamp");

        _layerWaitStartedAt ??= now;

        AppendSampleFiltered(tObs, observation);
        PruneHistory(tObs);
        _lastSampleCount = _history.Count;
        _lastSpanSeconds = _history.Count >= 2 ? _history[^1].T - _history[0].T : 0.0;

        if (observation.Carried is { } observedCarried)
        {
            _lastValidCarried = observedCarried;
            _lastValidCarriedT = tObs;
            if (observation.Bird is { } b)
            {
                _recentAttachDx.Add(observedCarried.X - b.X);
                _recentAttachDyBottom.Add(observedCarried.Bottom - b.Bottom);
                if (_recentAttachDx.Count > 12) _recentAttachDx.RemoveAt(0);
                if (_recentAttachDyBottom.Count > 12) _recentAttachDyBottom.RemoveAt(0);
            }
        }

        JengaPiece liveCarried;
        if (observation.Carried is { } directCarried)
        {
            liveCarried = directCarried;
        }
        else if (observation.Bird is { } liveBird && _lastValidCarried is { } prevC && tObs - _lastValidCarriedT <= 0.80)
        {
            var dxAttach = _recentAttachDx.Count > 0 ? Median(_recentAttachDx) : 0.0;
            var dyBottom = _recentAttachDyBottom.Count > 0 ? Median(_recentAttachDyBottom) : prevC.Bottom - liveBird.Bottom;
            var synBottom = liveBird.Bottom + Math.Max(40.0, dyBottom);
            var synTop = synBottom - prevC.Height;
            var synFace = synTop + (prevC.ReceivingFaceTop - prevC.Top);
            liveCarried = new JengaPiece(
                liveBird.X + dxAttach,
                synTop,
                synBottom,
                prevC.Width,
                synFace,
                prevC.AngleDeg,
                0.75);
        }
        else
        {
            return JengaDropPlan.NotReady("carried-missing");
        }

        if (_history.Count < _timing.ShortObservationMinSamples)
            return JengaDropPlan.NotReady("collecting-samples");

        var carriedFit = FitCarriedHorizontalTrajectory();
        if (carriedFit is null)
            return JengaDropPlan.NotReady("insufficient-carried-arc");
        _lastCarriedRms = carriedFit.RmsResidual;
        var totalSpan = _history.Count >= 2 ? _history[^1].T - _history[0].T : 0.0;
        if (!HasCalibratedOrbit && totalSpan < 1.85 && carriedFit.RmsResidual > 4.0)
            return JengaDropPlan.NotReady("verifying-orbit-shape");

        var scalePxPerUnit = carriedFit.Amplitude / NativeBirdRx;
        if (_calibratedOrbit is { } calibrated)
        {
            if (scalePxPerUnit is < MinScalePxPerUnit or > MaxScalePxPerUnit
                || Math.Abs(scalePxPerUnit - calibrated.ScalePxPerUnit) > calibrated.ScalePxPerUnit * 0.05)
                scalePxPerUnit = calibrated.ScalePxPerUnit;
        }
        else if (scalePxPerUnit is < MinScalePxPerUnit or > MaxScalePxPerUnit)
        {
            _lastScale = scalePxPerUnit;
            return JengaDropPlan.NotReady("orbit-scale-out-of-range");
        }
        _lastScale = scalePxPerUnit;

        var towerModel = FitTowerSwayModel(tObs);
        if (towerModel is null)
            return JengaDropPlan.NotReady("tower-missing");
        _lastTowerRms = towerModel.RmsResidual;
        _lastTowerAmp = towerModel.Amplitude;
        if (towerModel.NeedsMoreSwaySpan)
        {
            var tSpan = _history.LastOrDefault(s => s.Obs.Tower is not null).T - _history.FirstOrDefault(s => s.Obs.Tower is not null).T;
            return JengaDropPlan.NotReady($"collecting-tower-sway ({tSpan:F2}s)");
        }

        var carriedWidth = EstimateCarriedWidth(liveCarried.Width);
        var (bottomConst, bottomS2, bottomC2, bottomRms, hasBottomHarmonic) = FitCarriedVerticalBottom(carriedFit);

        var extrapolationPenaltyFactor = totalSpan >= _timing.FullObservationSpanSeconds
            ? 0.0
            : Math.Clamp(1.0 - totalSpan / _timing.FullObservationSpanSeconds, 0.0, 1.0);

        var elapsedWait = Math.Max(0.0, (now - _layerWaitStartedAt.Value).TotalSeconds);
        var pairWidth = 0.5 * (carriedWidth + towerModel.Width);
        var wEff = Math.Min(pairWidth * 0.78, 0.36 * scalePxPerUnit);
        var tightMargin = TightMarginFactor * wEff;
        var goodMargin = GoodMarginFactor * wEff;

        bool isPerfectBudget;
        double allowedMargin;
        double nominalLimit;
        if (elapsedWait < _timing.PerfectWaitTimeoutSeconds)
        {
            isPerfectBudget = true;
            allowedMargin = tightMargin;
            nominalLimit = 0.14 * wEff;
        }
        else if (elapsedWait <= FallbackRelaxStartSeconds)
        {
            isPerfectBudget = false;
            var alpha = Math.Clamp((elapsedWait - _timing.PerfectWaitTimeoutSeconds) / GoodRelaxRampSeconds, 0.0, 1.0);
            allowedMargin = tightMargin + alpha * (goodMargin - tightMargin);
            nominalLimit = 0.24 * wEff;
        }
        else
        {
            isPerfectBudget = false;
            var beta = Math.Clamp((elapsedWait - FallbackRelaxStartSeconds) / FallbackRelaxRampSeconds, 0.0, 1.0);
            var extra = Math.Clamp((elapsedWait - (FallbackRelaxStartSeconds + FallbackRelaxRampSeconds)) / 6.0, 0.0, 1.0);
            var factor = GoodMarginFactor + beta * (FallbackMarginFactor - GoodMarginFactor) + extra * 0.12;
            allowedMargin = factor * wEff;
            nominalLimit = (0.24 + beta * 0.06 + extra * 0.04) * wEff;
        }

        JengaDropPlan? bestOverall = null;
        JengaDropPlan? bestCentered = null;
        JengaDropPlan? bestEarlyFeasible = null;

        var stepCoarse = 0.005;
        for (var delay = 0.0; delay <= _timing.SearchHorizonSeconds + 1e-6; delay += stepCoarse)
        {
            var eval = EvaluateCandidate(delay, tNow, scalePxPerUnit, carriedFit, towerModel,
                bottomConst, bottomS2, bottomC2, bottomRms, hasBottomHarmonic,
                extrapolationPenaltyFactor, allowedMargin, nominalLimit, isPerfectBudget);
            if (eval is null) continue;

            if (bestOverall is null || eval.Value.WorstCaseErrorPx < bestOverall.Value.WorstCaseErrorPx)
                bestOverall = eval;

            var centered = Math.Abs(eval.Value.NominalOffsetPx) <= nominalLimit;
            if (centered && (bestCentered is null || eval.Value.WorstCaseErrorPx < bestCentered.Value.WorstCaseErrorPx))
                bestCentered = eval;

            if (centered
                && delay <= _timing.CommitHorizonSeconds
                && eval.Value.WorstCaseErrorPx <= allowedMargin * 0.80
                && (bestEarlyFeasible is null || eval.Value.WorstCaseErrorPx < bestEarlyFeasible.Value.WorstCaseErrorPx))
                bestEarlyFeasible = eval;
        }

        var centerCandidate = bestEarlyFeasible ?? bestCentered ?? bestOverall;
        if (centerCandidate is null)
            return JengaDropPlan.NotReady("no-valid-drop-height");

        var bestRefined = centerCandidate.Value;
        var fineStart = Math.Max(0.0, bestRefined.DelaySeconds - 0.008);
        var fineEnd = Math.Min(_timing.SearchHorizonSeconds, bestRefined.DelaySeconds + 0.008);
        for (var delay = fineStart; delay <= fineEnd + 1e-6; delay += 0.001)
        {
            var eval = EvaluateCandidate(delay, tNow, scalePxPerUnit, carriedFit, towerModel,
                bottomConst, bottomS2, bottomC2, bottomRms, hasBottomHarmonic,
                extrapolationPenaltyFactor, allowedMargin, nominalLimit, isPerfectBudget);
            if (eval is not { } candidate) continue;
            var candidateCentered = Math.Abs(candidate.NominalOffsetPx) <= nominalLimit;
            var bestIsCentered = Math.Abs(bestRefined.NominalOffsetPx) <= nominalLimit;
            if ((candidateCentered && !bestIsCentered)
                || (candidateCentered == bestIsCentered && candidate.WorstCaseErrorPx < bestRefined.WorstCaseErrorPx))
                bestRefined = candidate;
        }

        if (Math.Abs(bestRefined.NominalOffsetPx) > nominalLimit)
        {
            return bestRefined with
            {
                Ready = false,
                Reason = $"nominal-offcenter ({bestRefined.NominalOffsetPx:F1} vs ±{nominalLimit:F1})"
            };
        }

        if (bestRefined.WorstCaseErrorPx > allowedMargin)
        {
            return bestRefined with
            {
                Ready = false,
                Reason = $"error-exceeds-margin ({bestRefined.WorstCaseErrorPx:F1} > {allowedMargin:F1})"
            };
        }

        if (bestRefined.DelaySeconds > _timing.CommitHorizonSeconds)
        {
            return bestRefined with
            {
                Ready = false,
                Reason = $"approaching-window ({bestRefined.DelaySeconds * 1000:F0}ms)"
            };
        }

        var readyPlan = bestRefined with { Ready = true, Reason = isPerfectBudget ? "perfect-window" : "good-window" };
        _lastReadyPlan = readyPlan;
        _lastPlannedPressAt = now + TimeSpan.FromSeconds(readyPlan.DelaySeconds);
        return readyPlan;
    }

    public void MarkReleased(TimeSpan releasedAt, JengaPiece releasedPiece)
    {
        if (_lastPlannedPressAt is { } plannedAt && _lastReadyPlan is { Ready: true })
        {
            var dispatchLagSeconds = (releasedAt - plannedAt).TotalSeconds;
            if (dispatchLagSeconds is >= -0.025 and <= 0.035)
            {
                // Keep calibrated lead gently responsive without overfitting a single OS scheduling tick.
                var targetLead = Math.Clamp(
                    _inputLeadSeconds + dispatchLagSeconds * 0.25,
                    _timing.MinInputLeadMilliseconds / 1000.0,
                    _timing.MaxInputLeadMilliseconds / 1000.0);
                _inputLeadSeconds = 0.8 * _inputLeadSeconds + 0.2 * targetLead;
            }
        }

        _layerWaitStartedAt = null;
        _lastReadyPlan = null;
        _lastPlannedPressAt = null;
    }

    public void NotifyPlacementOutcome(JengaPlacementOutcome outcome)
    {
        _history.Clear();
        _recentAttachDx.Clear();
        _recentAttachDyBottom.Clear();
        _layerWaitStartedAt = null;
        _lastReadyPlan = null;
        _lastPlannedPressAt = null;
        _lastValidCarried = null;
        _lastValidCarriedT = double.NegativeInfinity;
        _consecutiveBirdJumps = 0;
        _consecutiveCarriedJumps = 0;
        _consecutiveTowerJumps = 0;
        _lastSampleCount = 0;
        _lastSpanSeconds = 0;
        _lastCarriedRms = 0;
        _lastTowerRms = 0;
        _lastTowerAmp = 0;

        if (outcome == JengaPlacementOutcome.Unknown)
            _calibratedOrbit = null;
    }

    public void Reset(bool clearOrbit = false)
    {
        _history.Clear();
        _recentAttachDx.Clear();
        _recentAttachDyBottom.Clear();
        _originTimestamp = null;
        _layerWaitStartedAt = null;
        _lastReadyPlan = null;
        _lastPlannedPressAt = null;
        _lastValidCarried = null;
        _lastValidCarriedT = double.NegativeInfinity;
        _consecutiveBirdJumps = 0;
        _consecutiveCarriedJumps = 0;
        _consecutiveTowerJumps = 0;
        _lastSampleCount = 0;
        _lastSpanSeconds = 0;
        _lastCarriedRms = 0;
        _lastTowerRms = 0;
        _lastTowerAmp = 0;
        if (clearOrbit)
        {
            _calibratedOrbit = null;
            _lastScale = 0;
            _lastKnownTowerSwayAmp = 0;
            _inputLeadSeconds = _timing.InitialInputLeadMilliseconds / 1000.0;
        }
    }

    private void AppendSampleFiltered(double tObs, JengaObservation obs)
    {
        if (_history.Count > 0 && tObs <= _history[^1].T)
            return;

        if (_history.Count > 0)
        {
            // Detect stale old-bird/old-carried discontinuity across wider frame gaps and prune prior outlier history.
            if (obs.Bird is { } currB)
            {
                var birdMatched = false;
                for (var i = _history.Count - 1; i >= 0; i--)
                {
                    if (_history[i].Obs.Bird is not { } prevB) continue;
                    birdMatched = true;
                    var dtB = tObs - _history[i].T;
                    var maxBirdStep = Math.Max(160.0, 580.0 * Math.Sin(Math.Min(1.5, 0.8 * dtB)) * 1.25 + 60.0);
                    if (dtB is > 0 and < 0.70 && Math.Abs(currB.X - prevB.X) > maxBirdStep)
                    {
                        if (++_consecutiveBirdJumps < 2)
                        {
                            obs = obs with { Bird = null };
                        }
                        else
                        {
                            _consecutiveBirdJumps = 0;
                            for (var k = 0; k < _history.Count; k++)
                            {
                                if (_history[k].Obs.Bird is not null)
                                    _history[k] = _history[k] with { Obs = _history[k].Obs with { Bird = null } };
                            }
                        }
                    }
                    else
                    {
                        _consecutiveBirdJumps = 0;
                    }
                    break;
                }
                if (!birdMatched)
                    _consecutiveBirdJumps = 0;
            }
            else
            {
                _consecutiveBirdJumps = 0;
            }

            if (obs.Carried is { } currC)
            {
                var carriedMatched = false;
                for (var i = _history.Count - 1; i >= 0; i--)
                {
                    if (_history[i].Obs.Carried is not { } prevC) continue;
                    carriedMatched = true;
                    var dtC = tObs - _history[i].T;
                    var maxCarriedStep = Math.Max(160.0, 580.0 * Math.Sin(Math.Min(1.5, 0.8 * dtC)) * 1.25 + 60.0);
                    if (dtC is > 0 and < 0.70 && Math.Abs(currC.X - prevC.X) > maxCarriedStep)
                    {
                        if (++_consecutiveCarriedJumps < 2)
                        {
                            obs = obs with { Carried = null };
                        }
                        else
                        {
                            _consecutiveCarriedJumps = 0;
                            for (var k = 0; k < _history.Count; k++)
                            {
                                if (_history[k].Obs.Carried is not null)
                                    _history[k] = _history[k] with { Obs = _history[k].Obs with { Carried = null } };
                            }
                        }
                    }
                    else
                    {
                        _consecutiveCarriedJumps = 0;
                    }
                    break;
                }
                if (!carriedMatched)
                    _consecutiveCarriedJumps = 0;
            }
            else
            {
                _consecutiveCarriedJumps = 0;
            }

            // Detect tower re-acquisition discontinuity even across wider frame gaps and prune stale tower history.
            for (var i = _history.Count - 1; i >= 0; i--)
            {
                if (_history[i].Obs.Tower is not { } prevT) continue;
                var dtTower = tObs - _history[i].T;
                var maxTowerStep = Math.Max(60.0, _lastKnownTowerSwayAmp * NativeTowerOmega * Math.Max(dtTower, 0.08) * 1.6 + 35.0);
                if (dtTower is > 0 and < 0.35 && obs.Tower is { } currT
                    && (Math.Abs(currT.X - prevT.X) > maxTowerStep
                        || Math.Abs(currT.ReceivingFaceTop - prevT.ReceivingFaceTop) > 40.0))
                {
                    if (++_consecutiveTowerJumps < 2)
                    {
                        obs = obs with { Tower = null };
                    }
                    else
                    {
                        _consecutiveTowerJumps = 0;
                        for (var k = 0; k < _history.Count; k++)
                        {
                            if (_history[k].Obs.Tower is not null)
                                _history[k] = _history[k] with { Obs = _history[k].Obs with { Tower = null } };
                        }
                    }
                }
                else
                {
                    _consecutiveTowerJumps = 0;
                }
                break;
            }
        }

        _history.Add(new Sample(tObs, obs));
    }

    private void PruneHistory(double latestT)
    {
        var cutoff = latestT - HistoryWindowSeconds;
        var removeCount = 0;
        while (removeCount < _history.Count && _history[removeCount].T < cutoff)
            removeCount++;
        if (removeCount > 0)
            _history.RemoveRange(0, removeCount);
    }

    private JengaDropPlan? EvaluateCandidate(
        double delaySeconds,
        double tNow,
        double scalePxPerUnit,
        HorizontalTrajectoryModel carriedFit,
        TowerSwayModel towerModel,
        double bottomConst,
        double bottomS2,
        double bottomC2,
        double bottomRms,
        bool hasBottomHarmonic,
        double extrapolationPenaltyFactor,
        double allowedMargin,
        double nominalLimit,
        bool isPerfectBudget)
    {
        var tRel = tNow + _inputLeadSeconds + delaySeconds;

        double EvalCarriedBottom(double t)
        {
            if (!hasBottomHarmonic) return bottomConst;
            var phi2 = 2.0 * carriedFit.EvalPhase(t);
            return bottomConst + bottomS2 * Math.Sin(phi2) + bottomC2 * Math.Cos(phi2);
        }

        var dropHeight = towerModel.ReceivingFaceY - EvalCarriedBottom(tRel);
        if (dropHeight <= 30.0) return null;

        var tFall = ComputeFallDuration(dropHeight, scalePxPerUnit);
        var tLand = tRel + tFall;

        var xCarriedRel = carriedFit.EvalX(tRel);
        var vxCarriedRel = carriedFit.EvalVx(tRel);
        var xLand = xCarriedRel + vxCarriedRel * tFall;
        var xTower = towerModel.EvalX(tLand);
        var vxTower = towerModel.EvalVx(tLand);

        var maxCenterSteer = Math.Min(5.0, nominalLimit * 0.35);
        var desiredOffset = towerModel.Amplitude >= 8.0
            ? Math.Clamp((carriedFit.Cx - xTower) * 0.08, -maxCenterSteer, maxCenterSteer)
            : 0.0;
        var nominalOffset = xLand - (xTower + desiredOffset);

        double[] relJitters = [-0.015, 0.0, 0.015];
        double[] fallJitters = [-0.012, 0.0, 0.012];
        double[] towerJitters = [-0.012, 0.0, 0.012];

        var maxPerturbedErr = 0.0;
        foreach (var dRel in relJitters)
        {
            var tr = tRel + dRel;
            var xc = carriedFit.EvalX(tr);
            var vxc = carriedFit.EvalVx(tr);
            foreach (var dFall in fallJitters)
            {
                var tf = Math.Max(0.0, tFall + dFall);
                var xl = xc + vxc * tf;
                foreach (var dTower in towerJitters)
                {
                    var xt = towerModel.EvalX(tr + tf + dTower) + desiredOffset;
                    var err = Math.Abs(xl - xt);
                    if (err > maxPerturbedErr) maxPerturbedErr = err;
                }
            }
        }

        var relVx = vxCarriedRel - vxTower;
        var dtVertical = Math.Min(0.025, bottomRms / Math.Max(1.0, scalePxPerUnit * 9.5));
        var verticalErr = Math.Abs(relVx) * dtVertical;
        var noiseErr = Math.Sqrt(
            carriedFit.RmsResidual * carriedFit.RmsResidual
            + towerModel.RmsResidual * towerModel.RmsResidual
            + verticalErr * verticalErr);
        var extrapWeight = HasCalibratedOrbit ? 6.0 : 12.0;
        var extrapErr = extrapWeight * extrapolationPenaltyFactor * (1.0 + delaySeconds + tFall);
        var worstCase = maxPerturbedErr + noiseErr + extrapErr;

        return new JengaDropPlan(
            Ready: false,
            DelaySeconds: delaySeconds,
            NominalOffsetPx: nominalOffset,
            WorstCaseErrorPx: worstCase,
            AllowedMarginPx: allowedMargin,
            FlightSeconds: tFall,
            RelativeVelocityPxPerSec: relVx,
            ScalePxPerUnit: scalePxPerUnit,
            IsPerfectBudget: isPerfectBudget,
            Reason: "candidate");
    }

    private HorizontalTrajectoryModel? FitCarriedHorizontalTrajectory()
    {
        // Estimate bird -> carried attachment X offset across co-observed frames.
        var attachSamples = new List<(double T, double Offset)>();
        foreach (var s in _history)
        {
            if (s.Obs.Bird is { } b && s.Obs.Carried is { } c)
                attachSamples.Add((s.T, c.X - b.X));
        }

        double[]? attachBeta = null;
        var medianAttach = attachSamples.Count > 0 ? Median(attachSamples.Select(a => a.Offset)) : 0.0;
        if (attachSamples.Count >= 8 && attachSamples[^1].T - attachSamples[0].T >= _timing.FullObservationSpanSeconds)
        {
            var ts = attachSamples.Select(a => a.T).ToArray();
            var ys = attachSamples.Select(a => a.Offset).ToArray();
            var ws = Enumerable.Repeat(1.0, ts.Length).ToArray();
            var beta = FitHarmonicIrls(ts, ys, ws, NativeBirdOmega, out var rms);
            if (beta is not null && rms < 6.0 && double.Hypot(beta[1], beta[2]) < 35.0)
                attachBeta = beta;
        }

        double PredictAttach(double t)
        {
            if (attachBeta is null) return medianAttach;
            return attachBeta[0] + attachBeta[1] * Math.Sin(NativeBirdOmega * t) + attachBeta[2] * Math.Cos(NativeBirdOmega * t);
        }

        var tList = new List<double>(_history.Count);
        var xList = new List<double>(_history.Count);
        var wList = new List<double>(_history.Count);
        var carriedT = new List<double>(_history.Count);
        var carriedX = new List<double>(_history.Count);
        var carriedW = new List<double>(_history.Count);
        foreach (var s in _history)
        {
            if (s.Obs.Carried is { } c)
            {
                var conf = Math.Clamp(c.Confidence, 0.35, 1.0);
                tList.Add(s.T);
                xList.Add(c.X);
                wList.Add(conf);
                carriedT.Add(s.T);
                carriedX.Add(c.X);
                carriedW.Add(conf);
            }
            else if (s.Obs.Bird is { } b && attachSamples.Count > 0)
            {
                var proxyX = b.X + PredictAttach(s.T);
                if (_calibratedOrbit is { } calOrbit && Math.Abs(proxyX - calOrbit.Cx) > calOrbit.Amplitude * 1.25)
                    continue;
                tList.Add(s.T);
                xList.Add(proxyX);
                wList.Add(0.55 * Math.Clamp(b.Confidence, 0.35, 1.0));
            }
        }

        if (tList.Count < _timing.ShortObservationMinSamples) return null;
        var span = tList[^1] - tList[0];
        if (span < _timing.ShortObservationSpanSeconds) return null;

        var useCleanCarried = carriedT.Count >= _timing.FullObservationMinSamples
            && carriedT[^1] - carriedT[0] >= _timing.FullObservationSpanSeconds;
        var tsArr = (useCleanCarried ? carriedT : tList).ToArray();
        var xsArr = (useCleanCarried ? carriedX : xList).ToArray();
        var wsArr = (useCleanCarried ? carriedW : wList).ToArray();
        span = tsArr[^1] - tsArr[0];

        // Short-arc mode with cross-layer calibrated orbit memory.
        if (span < _timing.FullObservationSpanSeconds || tList.Count < _timing.FullObservationMinSamples)
        {
            if (_calibratedOrbit is not { } cal) return null;
            if (!TryFitShortArcPhase(tsArr, xsArr, wsArr, cal, out var phase0, out var shortRms))
                return null;

            return new HorizontalTrajectoryModel
            {
                Cx = cal.Cx,
                Amplitude = cal.Amplitude,
                Omega = cal.Omega,
                Phase0 = phase0,
                RmsResidual = shortRms
            };
        }

        // Full-span mode: IRLS fit at native omega_b = 1.6, plus adaptive frequency sweep.
        var nativeBeta = FitHarmonicIrls(tsArr, xsArr, wsArr, NativeBirdOmega, out var nativeRms);
        if (nativeBeta is null) return null;

        var bestOmega = NativeBirdOmega;
        var bestBeta = nativeBeta;
        var bestRms = nativeRms;

        var coarseBestOmega = NativeBirdOmega;
        var coarseBestRms = nativeRms;
        for (var w = 1.10; w <= 2.201; w += 0.05)
        {
            var beta = FitHarmonicIrls(tsArr, xsArr, wsArr, w, out var rms);
            if (beta is not null && rms < coarseBestRms)
            {
                coarseBestRms = rms;
                coarseBestOmega = w;
            }
        }

        // Golden-section refinement around coarseBestOmega.
        var lo = Math.Max(1.05, coarseBestOmega - 0.06);
        var hi = Math.Min(2.25, coarseBestOmega + 0.06);
        const double invPhi = 0.6180339887498949;
        var w1 = hi - invPhi * (hi - lo);
        var w2 = lo + invPhi * (hi - lo);
        FitHarmonicIrls(tsArr, xsArr, wsArr, w1, out var f1);
        FitHarmonicIrls(tsArr, xsArr, wsArr, w2, out var f2);
        for (var iter = 0; iter < 12; iter++)
        {
            if (f1 < f2)
            {
                hi = w2; w2 = w1; f2 = f1;
                w1 = hi - invPhi * (hi - lo);
                FitHarmonicIrls(tsArr, xsArr, wsArr, w1, out f1);
            }
            else
            {
                lo = w1; w1 = w2; f1 = f2;
                w2 = lo + invPhi * (hi - lo);
                FitHarmonicIrls(tsArr, xsArr, wsArr, w2, out f2);
            }
        }
        var fineOmega = 0.5 * (lo + hi);
        var fineBeta = FitHarmonicIrls(tsArr, xsArr, wsArr, fineOmega, out var fineRms);
        if (fineBeta is not null && (fineRms < nativeRms * 0.75 || nativeRms - fineRms > 1.5))
        {
            bestOmega = fineOmega;
            bestBeta = fineBeta;
            bestRms = fineRms;
        }

        var amp = double.Hypot(bestBeta[1], bestBeta[2]);
        var phase0Full = Math.Atan2(bestBeta[2], bestBeta[1]);

        var existingCal = _calibratedOrbit;
        var calPhase0 = 0.0;
        var calRms = double.PositiveInfinity;
        var hasCalFit = existingCal is not null
            && TryFitShortArcPhase(tsArr, xsArr, wsArr, existingCal, out calPhase0, out calRms);

        // Fallback to 2nd-order Fourier model if trajectory is significantly non-sinusoidal (elliptical / deformed loop).
        double[]? fourier2 = null;
        if (bestRms > 4.5 && span >= 1.80 && !(hasCalFit && calRms <= 8.0))
        {
            var f2BestOmega = bestOmega;
            var f2Beta = FitFourier2Irls(tsArr, xsArr, wsArr, bestOmega, out var f2Rms);
            for (var w = 1.20; w <= 2.101; w += 0.05)
            {
                var cand = FitFourier2Irls(tsArr, xsArr, wsArr, w, out var candRms);
                if (cand is not null && candRms < f2Rms)
                {
                    f2Rms = candRms;
                    f2Beta = cand;
                    f2BestOmega = w;
                }
            }
            if (f2Beta is not null && f2Rms < bestRms * 0.70)
            {
                fourier2 = f2Beta;
                bestOmega = f2BestOmega;
                bestRms = f2Rms;
                bestBeta[0] = f2Beta[0];
                double minX = double.PositiveInfinity, maxX = double.NegativeInfinity;
                var period = 2.0 * Math.PI / bestOmega;
                for (var u = 0; u < 64; u++)
                {
                    var sampleT = tsArr[0] + period * u / 64.0;
                    var wt = bestOmega * sampleT;
                    var xv = f2Beta[0] + f2Beta[1] * Math.Sin(wt) + f2Beta[2] * Math.Cos(wt)
                        + f2Beta[3] * Math.Sin(2.0 * wt) + f2Beta[4] * Math.Cos(2.0 * wt);
                    if (xv < minX) minX = xv;
                    if (xv > maxX) maxX = xv;
                }
                amp = 0.5 * (maxX - minX);
            }
        }

        var candidateScale = amp / NativeBirdRx;
        if (existingCal is not null
            && hasCalFit
            && calRms <= 8.5
            && (Math.Abs(candidateScale - existingCal.ScalePxPerUnit) > existingCal.ScalePxPerUnit * 0.045
                || bestRms > calRms * 1.08
                || (span < 2.10 && bestRms > calRms * 0.72)))
        {
            return new HorizontalTrajectoryModel
            {
                Cx = existingCal.Cx,
                Amplitude = existingCal.Amplitude,
                Omega = existingCal.Omega,
                Phase0 = calPhase0,
                RmsResidual = calRms
            };
        }

        if (fourier2 is null
            && candidateScale is >= MinScalePxPerUnit and <= MaxScalePxPerUnit)
        {
            if (existingCal is null && span >= 1.85 && bestRms <= 6.5)
            {
                _calibratedOrbit = new CalibratedOrbit(bestBeta[0], amp, bestOmega, candidateScale);
            }
            else if (existingCal is not null
                && span >= 2.60
                && bestRms <= 4.5
                && Math.Abs(candidateScale - existingCal.ScalePxPerUnit) <= existingCal.ScalePxPerUnit * 0.04)
            {
                var smoothedCx = 0.85 * existingCal.Cx + 0.15 * bestBeta[0];
                var smoothedAmp = 0.85 * existingCal.Amplitude + 0.15 * amp;
                var smoothedOmega = 0.85 * existingCal.Omega + 0.15 * bestOmega;
                _calibratedOrbit = new CalibratedOrbit(smoothedCx, smoothedAmp, smoothedOmega, smoothedAmp / NativeBirdRx);
            }
        }

        return new HorizontalTrajectoryModel
        {
            Cx = bestBeta[0],
            Amplitude = amp,
            Omega = bestOmega,
            Phase0 = phase0Full,
            RmsResidual = bestRms,
            Fourier2Beta = fourier2
        };
    }

    private TowerSwayModel? FitTowerSwayModel(double latestT)
    {
        var tList = new List<double>(_history.Count);
        var xList = new List<double>(_history.Count);
        var wList = new List<double>(_history.Count);
        var yFaceList = new List<double>(_history.Count);
        var widthList = new List<double>(_history.Count);

        foreach (var s in _history)
        {
            if (s.Obs.Tower is not { } tw) continue;
            tList.Add(s.T);
            xList.Add(tw.X);
            wList.Add(Math.Clamp(tw.Confidence, 0.35, 1.0));
            yFaceList.Add(tw.ReceivingFaceTop);
            widthList.Add(tw.Width);
        }

        if (tList.Count == 0 || latestT - tList[^1] > 0.5)
            return null;

        var faceY = Median(yFaceList.TakeLast(Math.Min(12, yFaceList.Count)));
        var width = Median(widthList);
        var medX = Median(xList);

        var span = tList[^1] - tList[0];
        var minX = double.PositiveInfinity;
        var maxX = double.NegativeInfinity;
        for (var i = 0; i < xList.Count; i++)
        {
            if (xList[i] < minX) minX = xList[i];
            if (xList[i] > maxX) maxX = xList[i];
        }
        var towerRange = maxX - minX;

        if (span < 1.35 && (towerRange >= 8.0 || _lastKnownTowerSwayAmp >= 8.0))
        {
            return new TowerSwayModel
            {
                CenterX = medX,
                Amplitude = 0.0,
                Omega = NativeTowerOmega,
                Phase0 = 0.0,
                ReceivingFaceY = faceY,
                Width = width,
                RmsResidual = ComputeRms(xList, medX),
                NeedsMoreSwaySpan = true
            };
        }

        if (tList.Count < 6 || span < 0.45)
        {
            return new TowerSwayModel
            {
                CenterX = medX,
                Amplitude = 0.0,
                Omega = NativeTowerOmega,
                Phase0 = 0.0,
                ReceivingFaceY = faceY,
                Width = width,
                RmsResidual = ComputeRms(xList, medX)
            };
        }

        var tsArr = tList.ToArray();
        var xsArr = xList.ToArray();
        var wsArr = wList.ToArray();

        var bestOmega = NativeTowerOmega;
        var bestBeta = FitHarmonicIrls(tsArr, xsArr, wsArr, NativeTowerOmega, out var bestRms);
        if (bestBeta is null)
        {
            return new TowerSwayModel
            {
                CenterX = medX,
                Amplitude = 0.0,
                Omega = NativeTowerOmega,
                Phase0 = 0.0,
                ReceivingFaceY = faceY,
                Width = width,
                RmsResidual = ComputeRms(xList, medX)
            };
        }

        var amp = double.Hypot(bestBeta[1], bestBeta[2]);
        if (_lastKnownTowerSwayAmp >= 16.0 && amp < Math.Min(8.0, _lastKnownTowerSwayAmp * 0.30))
        {
            return new TowerSwayModel
            {
                CenterX = medX,
                Amplitude = 0.0,
                Omega = NativeTowerOmega,
                Phase0 = 0.0,
                ReceivingFaceY = faceY,
                Width = width,
                RmsResidual = ComputeRms(xList, medX),
                NeedsMoreSwaySpan = true
            };
        }
        if (amp < TowerStationaryThresholdPx)
        {
            if (span >= 2.0) _lastKnownTowerSwayAmp = 0.0;
            return new TowerSwayModel
            {
                CenterX = medX,
                Amplitude = 0.0,
                Omega = NativeTowerOmega,
                Phase0 = 0.0,
                ReceivingFaceY = faceY,
                Width = width,
                RmsResidual = ComputeRms(xList, medX)
            };
        }

        if (amp >= 15.0 && span >= 2.2)
        {
            var nativeRms = bestRms;
            for (var w = 1.20; w <= 2.001; w += 0.05)
            {
                var beta = FitHarmonicIrls(tsArr, xsArr, wsArr, w, out var rms);
                if (beta is not null && rms < bestRms && rms < nativeRms * 0.75)
                {
                    bestRms = rms;
                    bestOmega = w;
                    bestBeta = beta;
                }
            }
            amp = double.Hypot(bestBeta[1], bestBeta[2]);
        }

        if (span >= 1.35 && bestRms < 6.0)
            _lastKnownTowerSwayAmp = Math.Max(_lastKnownTowerSwayAmp * 0.7, amp);

        return new TowerSwayModel
        {
            CenterX = bestBeta[0],
            Amplitude = amp,
            Omega = bestOmega,
            Phase0 = Math.Atan2(bestBeta[2], bestBeta[1]),
            ReceivingFaceY = faceY,
            Width = width,
            RmsResidual = bestRms
        };
    }

    private (double ConstY, double S2, double C2, double Rms, bool HasHarmonic) FitCarriedVerticalBottom(
        HorizontalTrajectoryModel horizontal)
    {
        var tList = new List<double>(_history.Count);
        var yList = new List<double>(_history.Count);
        var wList = new List<double>(_history.Count);
        foreach (var s in _history)
        {
            if (s.Obs.Carried is not { } c) continue;
            tList.Add(s.T);
            yList.Add(c.Bottom);
            wList.Add(Math.Clamp(c.Confidence, 0.35, 1.0));
        }

        if (yList.Count == 0)
            return (360.0, 0, 0, 12.0, false);

        var medianY = Median(yList);
        if (yList.Count < 10 || tList[^1] - tList[0] < _timing.FullObservationSpanSeconds)
            return (medianY, 0, 0, Math.Max(4.0, ComputeRms(yList, medianY)), false);

        // Model y(t) = y0 + s2 * sin(2 * phi(t)) + c2 * cos(2 * phi(t)).
        var phiShift = 2.0 * horizontal.Phase0;
        var ts = tList.ToArray();
        var ys = yList.ToArray();
        var ws = wList.ToArray();
        var beta = FitHarmonicIrlsWithPhase(ts, ys, ws, 2.0 * horizontal.Omega, phiShift, out var rms);
        if (beta is null || double.Hypot(beta[1], beta[2]) > 120.0)
            return (medianY, 0, 0, Math.Max(4.0, ComputeRms(yList, medianY)), false);

        return (beta[0], beta[1], beta[2], rms, true);
    }

    private double EstimateCarriedWidth(double liveWidth)
    {
        var widths = new List<double>(_history.Count);
        foreach (var s in _history)
        {
            if (s.Obs.Carried is { } c && c.Width is >= 35.0 and <= 170.0)
                widths.Add(c.Width);
        }
        return widths.Count >= 3 ? Median(widths) : liveWidth;
    }

    private static bool TryFitShortArcPhase(double[] ts, double[] xs, double[] ws, CalibratedOrbit cal,
        out double phase0, out double rms)
    {
        phase0 = 0;
        rms = double.PositiveInfinity;
        var n = ts.Length;
        if (n < 4 || cal.Amplitude <= 10.0) return false;

        var irlsWeights = new double[n];
        Array.Copy(ws, irlsWeights, n);
        Span<double> absRes = n <= 512 ? stackalloc double[n] : new double[n];

        for (var iter = 0; iter < 3; iter++)
        {
            // Solve sum w * [(x - cx)/A - (u*sin(wt) + v*cos(wt))]^2 for (u=cos(phi0), v=sin(phi0)).
            double a00 = 1e-6, a01 = 0, a11 = 1e-6, b0 = 0, b1 = 0;
            for (var i = 0; i < n; i++)
            {
                var wt = cal.Omega * ts[i];
                var s = Math.Sin(wt);
                var c = Math.Cos(wt);
                var y = (xs[i] - cal.Cx) / cal.Amplitude;
                var w = irlsWeights[i];
                a00 += w * s * s;
                a01 += w * s * c;
                a11 += w * c * c;
                b0 += w * s * y;
                b1 += w * c * y;
            }

            var det = a00 * a11 - a01 * a01;
            if (Math.Abs(det) < 1e-9) return false;
            var u = (a11 * b0 - a01 * b1) / det;
            var v = (-a01 * b0 + a00 * b1) / det;
            if (double.Hypot(u, v) < 0.15) return false;

            phase0 = Math.Atan2(v, u);
            for (var i = 0; i < n; i++)
            {
                var pred = cal.Cx + cal.Amplitude * Math.Sin(cal.Omega * ts[i] + phase0);
                absRes[i] = Math.Abs(xs[i] - pred);
            }

            if (iter < 2)
            {
                var madScale = Math.Max(2.0, 1.4826 * Median(absRes));
                var huberK = 1.5 * madScale;
                for (var i = 0; i < n; i++)
                {
                    var huber = absRes[i] <= huberK ? 1.0 : huberK / absRes[i];
                    irlsWeights[i] = ws[i] * huber;
                }
            }
        }

        double sqErr = 0, sumW = 0;
        for (var i = 0; i < n; i++)
        {
            sqErr += irlsWeights[i] * absRes[i] * absRes[i];
            sumW += irlsWeights[i];
        }
        rms = Math.Sqrt(sqErr / Math.Max(1e-9, sumW));
        return double.IsFinite(rms);
    }

    private static double[]? FitHarmonicIrls(double[] ts, double[] ys, double[] baseWeights, double omega, out double weightedRms)
        => FitHarmonicIrlsWithPhase(ts, ys, baseWeights, omega, 0.0, out weightedRms);

    private static double[]? FitHarmonicIrlsWithPhase(double[] ts, double[] ys, double[] baseWeights, double omega,
        double phaseShift, out double weightedRms)
    {
        weightedRms = double.PositiveInfinity;
        var n = ts.Length;
        if (n < 3) return null;

        var irlsWeights = new double[n];
        Array.Copy(baseWeights, irlsWeights, n);

        double[]? beta = null;
        Span<double> absRes = n <= 512 ? stackalloc double[n] : new double[n];

        for (var iter = 0; iter < 4; iter++)
        {
            var ata = new double[9];
            var aty = new double[3];
            for (var i = 0; i < n; i++)
            {
                var ang = omega * ts[i] + phaseShift;
                var f1 = Math.Sin(ang);
                var f2 = Math.Cos(ang);
                var w = irlsWeights[i];
                var y = ys[i];

                ata[0] += w;
                ata[1] += w * f1;
                ata[2] += w * f2;
                ata[4] += w * f1 * f1;
                ata[5] += w * f1 * f2;
                ata[8] += w * f2 * f2;

                aty[0] += w * y;
                aty[1] += w * f1 * y;
                aty[2] += w * f2 * y;
            }
            ata[3] = ata[1];
            ata[6] = ata[2];
            ata[7] = ata[5];
            ata[0] += 1e-6; ata[4] += 1e-6; ata[8] += 1e-6;

            beta = SolveLinearSystem(ata, aty, 3);
            if (beta is null) return null;

            for (var i = 0; i < n; i++)
            {
                var ang = omega * ts[i] + phaseShift;
                var pred = beta[0] + beta[1] * Math.Sin(ang) + beta[2] * Math.Cos(ang);
                absRes[i] = Math.Abs(ys[i] - pred);
            }

            if (iter < 3)
            {
                var madScale = Math.Max(2.0, 1.4826 * Median(absRes));
                var huberK = 1.5 * madScale;
                for (var i = 0; i < n; i++)
                {
                    var huber = absRes[i] <= huberK ? 1.0 : huberK / absRes[i];
                    irlsWeights[i] = baseWeights[i] * huber;
                }
            }
        }

        double sq = 0, wSum = 0;
        for (var i = 0; i < n; i++)
        {
            sq += irlsWeights[i] * absRes[i] * absRes[i];
            wSum += irlsWeights[i];
        }
        weightedRms = Math.Sqrt(sq / Math.Max(1e-9, wSum));
        return beta;
    }

    private static double[]? FitFourier2Irls(double[] ts, double[] ys, double[] baseWeights, double omega, out double weightedRms)
    {
        weightedRms = double.PositiveInfinity;
        var n = ts.Length;
        if (n < 6) return null;

        var irlsWeights = new double[n];
        Array.Copy(baseWeights, irlsWeights, n);

        double[]? beta = null;
        Span<double> feat = stackalloc double[5];
        Span<double> absRes = n <= 512 ? stackalloc double[n] : new double[n];

        for (var iter = 0; iter < 4; iter++)
        {
            var ata = new double[25];
            var aty = new double[5];

            for (var i = 0; i < n; i++)
            {
                var wt = omega * ts[i];
                feat[0] = 1.0;
                feat[1] = Math.Sin(wt);
                feat[2] = Math.Cos(wt);
                feat[3] = Math.Sin(2.0 * wt);
                feat[4] = Math.Cos(2.0 * wt);
                var w = irlsWeights[i];
                var y = ys[i];

                for (var r = 0; r < 5; r++)
                {
                    aty[r] += w * feat[r] * y;
                    for (var c = r; c < 5; c++)
                        ata[r * 5 + c] += w * feat[r] * feat[c];
                }
            }

            for (var r = 0; r < 5; r++)
            {
                ata[r * 5 + r] += 1e-4;
                for (var c = 0; c < r; c++)
                    ata[r * 5 + c] = ata[c * 5 + r];
            }

            beta = SolveLinearSystem(ata, aty, 5);
            if (beta is null) return null;

            for (var i = 0; i < n; i++)
            {
                var wt = omega * ts[i];
                var pred = beta[0] + beta[1] * Math.Sin(wt) + beta[2] * Math.Cos(wt)
                    + beta[3] * Math.Sin(2.0 * wt) + beta[4] * Math.Cos(2.0 * wt);
                absRes[i] = Math.Abs(ys[i] - pred);
            }

            if (iter < 3)
            {
                var madScale = Math.Max(2.0, 1.4826 * Median(absRes));
                var huberK = 1.5 * madScale;
                for (var i = 0; i < n; i++)
                {
                    var huber = absRes[i] <= huberK ? 1.0 : huberK / absRes[i];
                    irlsWeights[i] = baseWeights[i] * huber;
                }
            }
        }

        double sq = 0, wSum = 0;
        for (var i = 0; i < n; i++)
        {
            sq += irlsWeights[i] * absRes[i] * absRes[i];
            wSum += irlsWeights[i];
        }
        weightedRms = Math.Sqrt(sq / Math.Max(1e-9, wSum));
        return beta;
    }

    private static double[]? SolveLinearSystem(double[] a, double[] b, int dim)
    {
        var m = new double[dim * (dim + 1)];
        var stride = dim + 1;
        for (var r = 0; r < dim; r++)
        {
            for (var c = 0; c < dim; c++)
                m[r * stride + c] = a[r * dim + c];
            m[r * stride + dim] = b[r];
        }

        for (var col = 0; col < dim; col++)
        {
            var pivotRow = col;
            var bestVal = Math.Abs(m[col * stride + col]);
            for (var r = col + 1; r < dim; r++)
            {
                var v = Math.Abs(m[r * stride + col]);
                if (v > bestVal)
                {
                    bestVal = v;
                    pivotRow = r;
                }
            }
            if (bestVal < 1e-12) return null;

            if (pivotRow != col)
            {
                for (var c = col; c < stride; c++)
                    (m[col * stride + c], m[pivotRow * stride + c]) = (m[pivotRow * stride + c], m[col * stride + c]);
            }

            var inv = 1.0 / m[col * stride + col];
            for (var c = col; c < stride; c++)
                m[col * stride + c] *= inv;

            for (var r = 0; r < dim; r++)
            {
                if (r == col) continue;
                var factor = m[r * stride + col];
                if (Math.Abs(factor) < 1e-15) continue;
                for (var c = col; c < stride; c++)
                    m[r * stride + c] -= factor * m[col * stride + c];
            }
        }

        var x = new double[dim];
        for (var r = 0; r < dim; r++)
            x[r] = m[r * stride + dim];
        return x;
    }

    private static double Median(IEnumerable<double> values)
    {
        var arr = values.ToArray();
        return Median(arr.AsSpan());
    }

    private static double Median(ReadOnlySpan<double> values)
    {
        if (values.Length == 0) return 0.0;
        var sorted = values.ToArray();
        Array.Sort(sorted);
        var mid = sorted.Length / 2;
        return (sorted.Length & 1) == 1 ? sorted[mid] : 0.5 * (sorted[mid - 1] + sorted[mid]);
    }

    private static double ComputeRms(List<double> values, double center)
    {
        if (values.Count == 0) return 0.0;
        double sum = 0;
        foreach (var v in values)
        {
            var d = v - center;
            sum += d * d;
        }
        return Math.Sqrt(sum / values.Count);
    }
}
