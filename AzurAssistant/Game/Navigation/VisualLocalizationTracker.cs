using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AzurAssistant.Contracts;
using AzurAssistant.Vision;
using OpenCvSharp;

namespace AzurAssistant.Game.Navigation;

/// <summary>
/// 把融合定位（天际线 yaw + 特征边 pitch/height）挂到导航观测循环上。
///
/// 数据流：
/// <list type="number">
/// <item><see cref="OnObservation"/> 收到识别出的地图坐标（底图像素）→ 换算成世界 (x, z) 作为平面锚点；</item>
/// <item>按 <see cref="IntervalMs"/> 降频，把当时的画面复制一份丢到后台线程；</item>
/// <item>后台线程调用 <see cref="FusedLocalizer.Calibrate"/>（约 0.5–1s），结果写入 <see cref="LastPose"/>。</item>
/// </list>
///
/// <para>线程约定：<see cref="FusedLocalizer"/> 只在后台线程里被调用（构造除外），
/// 观测线程只写 <c>_pending</c>，所以不需要锁 FusedLocalizer，也不会阻塞识别循环。</para>
/// </summary>
public sealed class VisualLocalizationTracker : IDisposable
{
    private FusedLocalizer _fused;
    private MotionOcclusionMask? _motion;
    private int _maskDumpSeq;
    private readonly string? _maskDumpDir = Environment.GetEnvironmentVariable("AZUR_MASK_DIR");
    private MapWorldFrame _frame;
    private readonly object _pendingGate = new();
    private readonly object _poseGate = new();
    private (double X, double Z, long FrameId)? _pending;
    private int _busy;
    private long _lastStartMs = long.MinValue;
    private double _yawOffset;
    private volatile bool _disposed;

    // ---- 键鼠积分（视觉锚点之间维持位姿）----
    private readonly Action<string>? _log;
    private long _lastInputMs;
    private double _mouseGain;          // 度 / 鼠标计数
    private int _mouseSign = 1;         // 鼠标右移 = 顺时针（+1）还是逆时针（−1）
    private double _mouseDegSinceFix;
    private double _holdW, _holdS, _holdA, _holdD, _holdSpace, _holdCtrl, _holdShift;
    private double _walkSpeed = 5.5;      // 米/秒，跑（默认移动）
    private double _sprintSpeed = 8.5;    // 米/秒，冲刺（Shift）
    private double? _lastFixX;
    private double? _lastFixZ;
    private bool _previousT;
    private int _mountState;              // 0=未知 1=地面载具 2=飞行载具
    private long _mountClassifyStartMs;
    private double? _lastFixHeight;
    private int _rejectStreak;
    private long _obsCount, _obsWithPos, _obsNoPos;
    private string? _lastNoPos;
    private double? _acceptedYaw;
    private long _transitionUntilMs;
    // 换载具暂停时长来自调参页（Runtime/NavigationTuning），随手可改，不在构造时固化
    private static double MountPauseMs => Runtime.NavigationTuning.Current.MountPauseMs;
    private double? _lastFixYaw;
    private int _signMissStreak;
    private long _lastOdomLogMs;
    private long _lastNoteMs;
    private long _obsOtherMap;
    private long _calibStartedMs;
    // AI 深度解出的离地高度/俯仰：33 Hz 积分循环和每次小地图发布都会读它，保持到下一次 AI 解出（12 s 内有效）
    private double _aiHeightValue;
    private double _aiPitchValue;
    private long _aiPoseMs;
    private const long AiPoseValidMs = 12000;

    private VisualLocalizationTracker(FusedLocalizer fused, MapWorldFrame frame, Action<string>? log)
    {
        _fused = fused;
        _frame = frame;
        _log = log;
        _mouseGain = double.TryParse(Environment.GetEnvironmentVariable("AZUR_MOUSE_GAIN"), out var gain) && gain > 0
            ? gain
            : 0.022;
        if (Environment.GetEnvironmentVariable("AZUR_MOUSE_SIGN") is { Length: > 0 } sign && sign.Trim() == "-1") _mouseSign = -1;
        InputCapture.Start();
        _odomCts = new CancellationTokenSource();
        _ = Task.Run(() => OdomLoopAsync(_odomCts.Token));
    }

    private readonly CancellationTokenSource? _odomCts;

    /// <summary>
    /// 33 Hz 连续输出：锚点之间用键鼠积分把位姿补连续，3D 地图和实时定位才不会一秒跳一下。
    /// 只在拿到过至少一个小地图锚点后才发布，避免刚启动时用积分乱指。
    /// </summary>
    private bool AiPoseFresh => Interlocked.Read(ref _aiPoseMs) is var t && t != 0
        && Environment.TickCount64 - t < AiPoseValidMs;

    private double EffectiveHeight(double fallback)
        => AiPoseFresh && double.IsFinite(_aiHeightValue) ? _aiHeightValue : fallback;

    private double EffectivePitch(double? fallback)
        => AiPoseFresh && double.IsFinite(_aiPitchValue) ? _aiPitchValue : fallback ?? 0.0;

    private async Task OdomLoopAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(33));
        try
        {
            while (!_disposed && await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                if (LastPose is null) continue;
                try
                {
                    PumpInput();
                    var frame = _frame;
                    var pose = _fused.Pose;
                    var ground = _fused.GroundHeight(pose.X, pose.Z);
                    var h = EffectiveHeight(pose.Height);
                    var p = EffectivePitch(pose.Pitch);
                    Runtime.LocalizationReadout.PublishMap(frame.MapId);
                    Runtime.LocalizationReadout.PublishPose(pose.X, ground + (h > 0.5 ? h : 1.4), pose.Z,
                        pose.Heading, p, h, "键鼠积分");
                }
                catch (Exception ex)
                {
                    _log?.Invoke("[odom] 连续输出失败：" + ex.Message);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _log?.Invoke("[odom] 连续输出线程退出：" + ex.Message);
        }
    }

    private bool _aiNoted;
    private readonly object _depthGate = new();
    private Vision.DepthEstimator? _depth;
    private int _depthBusy;
    private bool _aiFailed;
    private long _lastDepthStartMs;

    /// <summary>地图底图像素与世界米的换算表。</summary>
    public MapWorldFrame Frame => _frame;

    /// <summary>最近一次成功的融合位姿；还没跑成功为 null。</summary>
    public FusedPose? LastPose { get; private set; }

    /// <summary>最近一次成功的融合位姿对应的观测时间。</summary>
    public DateTimeOffset? PoseObservedAt { get; private set; }

    /// <summary>最近一次校准失败原因（成功则清空）。</summary>
    public string? LastError { get; private set; }

    /// <summary>校准间隔（毫秒）。特征边搜索约 0.5–1s，建议 ≥ 1000。</summary>
    public double IntervalMs { get; set; } = 1000;

    /// <summary>融合位姿更新（后台线程触发）。</summary>
    public event Action<FusedPose>? PoseUpdated;

    /// <summary>
    /// 创建跟踪器。高度场/特征边缺失只记日志并返回 null，不影响导航本身。
    /// </summary>
    /// <param name="context">任务上下文（用于日志）。</param>
    /// <param name="mapId">要跟踪的地图 id（默认村庄 200000）。</param>
    public static VisualLocalizationTracker? TryCreate(TaskContext context, string mapId = "200000")
    {
        if (!TryBuildLayers(mapId, context.Log, out var frame, out var fused)) return null;
        return new VisualLocalizationTracker(fused, frame, context.Log);
    }

    /// <summary>按 mapId 建地图换算 + 融合层（高度场/特征边缺失返回 false 并记日志）。</summary>
    private static bool TryBuildLayers(string mapId, Action<string>? log, out MapWorldFrame frame, out FusedLocalizer fused)
    {
        fused = null!;
        var directory = NavigationLayout.DirectoryPath;
        frame = MapWorldFrame.Load(mapId, directory)!;
        if (frame is null)
        {
            log?.Invoke($"融合定位未启用：world-frames.json 缺少地图 {mapId} 的像素↔世界换算。");
            return false;
        }

        Runtime.NavigationTuning.Current.Load();
        var heightQuality = Runtime.NavigationTuning.Current.HeightQuality;
        // 烘焙数据随安装包内置：高精度优先用 HeightfieldHigh（1 m），没有就回落到常规高度场。
        var useHigh = !string.Equals(heightQuality, "fast", StringComparison.OrdinalIgnoreCase);
        var heightfieldName = useHigh ? frame.HeightfieldHighFile ?? frame.HeightfieldFile : frame.HeightfieldFile;
        var heightfield = heightfieldName is { } hn ? Path.Combine(directory, hn) : null;
        var featureEdges = frame.FeatureEdgesFile is { } featureEdgesName ? Path.Combine(directory, featureEdgesName) : null;
        if (heightfield is null || featureEdges is null || !File.Exists(heightfield) || !File.Exists(featureEdges))
        {
            log?.Invoke($"融合定位未启用：地图 {mapId} 缺少高度场或特征边"
                        + $"（Heightfield={frame.HeightfieldFile ?? "null"} / FeatureEdges={frame.FeatureEdgesFile ?? "null"}）。");
            return false;
        }

        try
        {
            var mesh = frame.MeshFile is { } meshName ? Path.Combine(directory, meshName) : null;
            fused = new FusedLocalizer(heightfield, featureEdges, 0, 0, File.Exists(mesh) ? mesh : null);
            fused.CalibIntervalMs = 1000;
            fused.Skyline.Log = log;
            return true;
        }
        catch (Exception ex)
        {
            log?.Invoke($"融合定位初始化失败（{mapId}）：{ex.Message}");
            return false;
        }
    }

    private long _lastSwitchMs = long.MinValue;

    /// <summary>
    /// 后台线程：识别到正在走的是别的地图时切换换算表 + 融合层。
    /// 旧地图的位姿会通过 PublishNote 保留在界面上，直到新地图出第一个解。
    /// </summary>
    public void SwitchMap(string mapId)
    {
        if (_disposed || string.Equals(mapId, _frame.MapId, StringComparison.Ordinal)) return;
        if (!TryBuildLayers(mapId, _log, out var frame, out var fused))
        {
            Runtime.LocalizationReadout.PublishNote($"识别到地图 {mapId}，但本地缺该图的高度场/特征边，无法切换。");
            return;
        }
        _frame = frame;
        _fused = fused;
        _obsOtherMap = 0;
        _yawOffset = 0;
        _lastFixX = null; _lastFixZ = null;
        Runtime.LocalizationReadout.PublishMap(frame.MapId);
        Runtime.LocalizationReadout.PublishNote($"已切到地图 {frame.MapId}，等待小地图坐标…");
        _log?.Invoke($"融合图层已切换：{mapId}");
    }

    /// <summary>
    /// 喂一次导航观测。立即返回；真正耗时的校准在后台。
    /// </summary>
    public void OnObservation(NavigationObservation observation)
    {
        if (_disposed) return;
        PumpInput();
        _obsCount++;
        if (observation.Position is not { } position)
        {
            // 没有小地图 (x,z) 就没法定"在哪儿"，天际线/特征边一次都不会跑。
            // 把原因记下来，Describe() 会带上——否则界面上只有一句"融合定位未定"，看不出卡在哪。
            _obsNoPos++;
            _lastNoPos = observation.Diagnostic;
            var diag = observation.Diagnostic is { Length: > 0 } d && d != (LastError ?? "")
                ? $"｜{observation.DisplayedMapId}｜{(d.Length > 100 ? d[..100] + "…" : d)}"
                : $"｜显示地图={observation.DisplayedMapId ?? "?"}";
            Runtime.LocalizationReadout.PublishNote($"等小地图坐标（观测 {_obsCount} 次，带坐标 {_obsWithPos} 次）{diag}");
            return;
        }
        _obsWithPos++;
        if (!string.Equals(position.MapId, _frame.MapId, StringComparison.Ordinal))
        {
            _obsOtherMap++;
            if (Environment.TickCount64 - Interlocked.Read(ref _lastNoteMs) >= 1000)
            {
                Interlocked.Exchange(ref _lastNoteMs, Environment.TickCount64);
                Runtime.LocalizationReadout.PublishNote(
                    $"地图不一致：识别到 {position.MapId}，融合图层是 {_frame.MapId}（正在切换…）");
            }
            if (Environment.TickCount64 - Interlocked.Read(ref _lastSwitchMs) >= 5000)
            {
                Interlocked.Exchange(ref _lastSwitchMs, Environment.TickCount64);
                var target = position.MapId;
                _ = System.Threading.Tasks.Task.Run(() => SwitchMap(target));
            }
            return;
        }

        var (x, z) = _frame.ToWorld(position.X, position.Y);
        lock (_pendingGate) _pending = (x, z, observation.Frame.Id);

        // 小地图坐标一到就先发布「小地图」位姿：实时定位面板和 3D 地图不必等后台融合
        // （融合每秒才跑一次，树林里天际线还可能一直失败）。融合成功时再用「天际线」覆盖。
        // 这里只读高度场（加载后不变）和上一拍位姿，不动 FusedLocalizer 的状态，线程安全。
        double? facingNow = observation.FacingDegrees is { } ff && double.IsFinite(ff) ? ff : null;
        FusedPose? publishedPose = null;
        lock (_poseGate) publishedPose = LastPose;
        var yawNow = facingNow ?? publishedPose?.Yaw ?? _yawOffset;
        var heightNow = publishedPose is { } ppNow ? EffectiveHeight(ppNow.Height) : 0.0;
        var pitchNow = publishedPose is { } ppPitch ? EffectivePitch(ppPitch.Pitch) : 0.0;
        var groundNow = _fused.GroundHeight(x, z);
        var matcher = Runtime.NavigationTuning.Current.LocateMatcher;
        if (string.Equals(matcher, "ai", StringComparison.OrdinalIgnoreCase))
        {
            var variant = Runtime.NavigationTuning.Current.DepthModel;
            if (!Vision.DepthEstimator.IsAvailable(variant))
            {
                variant = "vits";
            }
            if (!Vision.DepthEstimator.IsAvailable(variant))
            {
                if (!_aiNoted)
                {
                    _aiNoted = true;
                    _log("AI 视觉模型未安装（assets/ai-model 下没有 depth_anything_v2_vits.onnx），本次按「混用」执行。");
                }
                matcher = "hybrid";
            }
            else if (!_aiFailed)
            {
                // AI 模式：小地图定平面位置，深度模型解高度/俯仰；解不出来时本会话回落到混用。
                // 先把这个小地图锚点写进积分器并立即发布一次：否则 33 Hz 积分循环还在用旧的
                // _fused.X/Z（通常是 (0,0) 附近），3D 地图会在「AI 位姿」和「积分位姿」之间反复横跳。
                _fused.Odometry.Reset(x, z, yawNow, heightNow);
                lock (_poseGate)
                {
                    LastPose = new FusedPose(yawNow, pitchNow, heightNow, double.NaN, double.NaN, 0, false);
                    PoseObservedAt = DateTimeOffset.Now;
                }
                Runtime.LocalizationReadout.PublishMap(_frame.MapId);
                Runtime.LocalizationReadout.PublishPose(x, groundNow + (heightNow > 0.5 ? heightNow : 1.4), z, yawNow, pitchNow,
                    heightNow, facingNow.HasValue ? "小地图" : "小地图（朝向用积分）");
                Runtime.LocalizationReadout.PublishNote("AI 深度模型求解中…");
                ScheduleDepthSolve(x, z, yawNow, groundNow, observation.Frame);
                return;
            }
        }
        // 天际线比对已弃用（2026-12-13）：非 AI 模式只用小地图锚点发布平面 + 积分高度，
        // 不再跑天际线/特征边（树林里它基本解不出，纯浪费 CPU）。
        matcher = "minimap";
        Runtime.LocalizationReadout.PublishMap(_frame.MapId);
        Runtime.LocalizationReadout.PublishPose(x, groundNow + (heightNow > 0.5 ? heightNow : 1.4), z, yawNow, pitchNow, heightNow,
            facingNow.HasValue ? "小地图" : "小地图（朝向用积分）");

        if (string.Equals(matcher, "minimap", StringComparison.OrdinalIgnoreCase))
        {
            if (Environment.TickCount64 - Interlocked.Read(ref _lastNoteMs) >= 30000)
            {
                Interlocked.Exchange(ref _lastNoteMs, Environment.TickCount64);
                Runtime.LocalizationReadout.PublishNote("仅小地图定位（天际线已弃用；要高精高度请用 AI 深度）");
            }
            return;
        }

        var now = Environment.TickCount64;
        if (Volatile.Read(ref _busy) != 0)
        {
            var started = Interlocked.Read(ref _calibStartedMs);
            if (started != 0 && now - started > 15000 &&
                now - Interlocked.Read(ref _lastNoteMs) >= 2000)
            {
                Interlocked.Exchange(ref _lastNoteMs, now);
                var why = $"融合校准卡住 {((now - started) / 1000.0):F0}s（观测 {_obsCount}，带坐标 {_obsWithPos}）";
                Runtime.LocalizationReadout.PublishNote(why);
                AzurAssistant.Vision.Map3DDiag.Write(why);
            }
            return;
        }
        if (now - Interlocked.Read(ref _lastStartMs) < IntervalMs) return;
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return;
        Interlocked.Exchange(ref _lastStartMs, now);

        var source = observation.Frame;
        byte[] pixels;
        try { pixels = source.Pixels.ToArray(); }
        catch (Exception ex) { Volatile.Write(ref _busy, 0); LastError = ex.Message; return; }

        _ = Task.Run(() => Calibrate(pixels, source.Width, source.Height, observation.FacingDegrees, observation.Frame.CapturedAt));
    }

    /// <summary>
    /// AI 模式后台任务：Depth Anything V2 出相对深度 → ZAxisSolver 渲染比对解高度/俯仰 → 发布位姿。
    /// 节流 3s，失败只写说明，不影响小地图位姿。
    /// </summary>
    private void ScheduleDepthSolve(double x, double z, double yaw, double ground, FrameSnapshot frame)
    {
        var now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastDepthStartMs) < 3000) return;
        if (Interlocked.CompareExchange(ref _depthBusy, 1, 0) != 0) return;
        Interlocked.Exchange(ref _lastDepthStartMs, now);
        byte[] pixels;
        int w = frame.Width, h = frame.Height;
        try { pixels = frame.Pixels.ToArray(); }
        catch { Volatile.Write(ref _depthBusy, 0); return; }

        _ = Task.Run(() =>
        {
            try
            {
                Vision.DepthEstimator? estimator;
                var variant = Runtime.NavigationTuning.Current.DepthModel;
                if (!Vision.DepthEstimator.IsAvailable(variant)) variant = "vits";
                lock (_depthGate) estimator = _depth ??= Vision.DepthEstimator.TryCreate(variant);
                if (estimator is null)
                {
                    Runtime.LocalizationReadout.PublishNote("AI 深度模型加载失败（assets/ai-model）");
                    return;
                }
                var dep = estimator.Estimate(pixels, w, h, 160, 90);
                // 整图比对（夹逼搜索）：yaw/pitch/离地高度上搜最匹配的深度图
                var match = new Vision.DepthMatcher(60, (double)w / Math.Max(1, h)).Solve(
                    (sx, sz) => _fused.GroundHeight(sx, sz), dep, 160, 90, x, z, yaw, ground);
                double poseYaw, posePitch, poseY;
                string src;
                if (match is { } m)
                {
                    poseYaw = m.Yaw; posePitch = m.Pitch; poseY = ground + m.HeightAboveGround; src = "AI 深度整图";
                    _log($"[ai] 整图比对 yaw={m.Yaw:F1}° pitch={m.Pitch:F1}° h={m.HeightAboveGround:F1}m err={m.Err:F3} ratio={m.ValidRatio:F2}");
                    _ = Task.Run(() => RenderCheck(x, z, poseYaw, posePitch, m.HeightAboveGround, pixels, w, h));
                }
                else
                {
                    var res = ZAxisSolver.Solve(dep, 160, 90, (sx, sz) => _fused.GroundHeight(sx, sz),
                        x, z, yaw, ground);
                    if (res is not { } r)
                    {
                        _aiFailed = true;
                        Runtime.LocalizationReadout.PublishNote("AI 深度求解失败（高度场或画面不适配），已回落「混用」");
                        return;
                    }
                    poseYaw = yaw; posePitch = r.Pitch; poseY = r.Y; src = "AI 深度剖面";
                    _log($"[ai] 剖面求解 y={r.Y:F1} pitch={r.Pitch:F0}° err={r.Error:F3} valid={r.Valid}");
                }
                var pose = new FusedPose(poseYaw, posePitch, poseY, double.NaN, double.NaN, 0, false);
                var hAbove = Math.Max(0, poseY - ground);
                _aiHeightValue = hAbove;
                _aiPitchValue = posePitch;
                Interlocked.Exchange(ref _aiPoseMs, Environment.TickCount64);
                lock (_poseGate)
                {
                    LastPose = pose;
                    PoseObservedAt = DateTimeOffset.Now;
                }
                LastError = null;
                Runtime.LocalizationReadout.PublishMap(_frame.MapId);
                Runtime.LocalizationReadout.PublishPose(x, poseY, z, poseYaw, posePitch,
                    hAbove, src);
            }
            catch (Exception ex)
            {
                Runtime.LocalizationReadout.PublishNote("AI 深度异常：" + ex.Message);
            }
            finally
            {
                Volatile.Write(ref _depthBusy, 0);
            }
        });
    }


    // ------------------------------------------------------------------
    // 渲染对比高度复核（第二来源）
    // ------------------------------------------------------------------

    private static readonly object _patchGate = new();
    private static string? _patchMapId;
    private static Vision.RenderCompare.Patch? _patch;
    private static double _patchCx, _patchCz;
    private static string _lastRenderNote = "";
    private long _lastRenderMs;

    /// <summary>
    /// 用「当前画面 Canny 轮廓边」对比「GLB 轮廓投影」，在 2–30 m 高度范围扫掠取最匹配高度，
    /// 与 AI 深度结果互校。只写说明（暂不覆盖深度高度），节流 8 s。
    /// </summary>
    private void RenderCheck(double x, double z, double yaw, double pitch, double depthH,
        byte[] pixels, int w, int h)
    {
        var now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastRenderMs) < 8000) return;
        Interlocked.Exchange(ref _lastRenderMs, now);
        try
        {
            var frame = _frame;
            var glbPath = frame.GlbFile;
            if (string.IsNullOrEmpty(glbPath) || !File.Exists(glbPath))
            {
                return;
            }
            var refPoints = FrameEdgePoints(pixels, w, h);
            if (refPoints is null || refPoints.Value.X.Length < 300) return;

            Vision.RenderCompare.Patch? patch;
            lock (_patchGate)
            {
                if (!string.Equals(_patchMapId, frame.MapId, StringComparison.Ordinal)
                    || _patch is null
                    || Math.Abs(_patchCx - x) > 160 || Math.Abs(_patchCz - z) > 160)
                {
                    var scene = Vision.GlbMeshScene.TryLoad(glbPath);
                    if (scene is null) return;
                    _patch = scene.BuildRenderPatch(x, z, 260);
                    _patchMapId = frame.MapId;
                    _patchCx = x; _patchCz = z;
                }
                patch = _patch;
            }
            if (patch is null) return;

            var ground = _fused.GroundHeight(x, z);
            var depthY = ground + depthH;
            const int W = 320, H = 180;
            var bestH = double.NaN; var bestScore = double.PositiveInfinity;
            var bestPitch = pitch;
            for (var hh = 2.0; hh <= 30.01; hh += 2.0)
            {
                foreach (var extra in new[] { -6.0, 0.0, 6.0 })
                {
                    var pp = pitch + extra;
                    var cand = Vision.RenderCompare.Project(patch,
                        new Vision.RenderCompare.Pose(x, ground + hh, z, yaw, pp), W, H, maxDepth: 300);
                    if (cand.Count == 0) continue;
                    var score = Vision.RenderCompare.Chamfer(refPoints.Value.X, refPoints.Value.Y, cand, maxPts: 1200);
                    if (score < bestScore) { bestScore = score; bestH = hh; bestPitch = pp; }
                }
            }
            if (double.IsNaN(bestH)) return;

            var renderH = bestH;
            var delta = renderH - depthH;
            var note = $"渲染复核 h={ground + renderH:F1}（深度 {depthY:F1}，Δ{delta:+0.0;-0.0;0.0}）pitch≈{bestPitch:F0}° score={bestScore:F2}";
            if (note != _lastRenderNote)
            {
                _lastRenderNote = note;
                _log("[render] " + note);
                Runtime.LocalizationReadout.PublishNote(note);
            }
        }
        catch (Exception ex)
        {
            _log("[render] 复核异常：" + ex.Message);
        }
    }

    /// <summary>当前画面的 Canny 轮廓点（320×180），顶部小地图 6% / 底部 12% UI 遮掉。</summary>
    private static (float[] X, float[] Y)? FrameEdgePoints(byte[] bgra, int w, int h)
    {
        try
        {
            using var src = Mat.FromPixelData(h, w, MatType.CV_8UC4, bgra, w * 4);
            using var small = src.Resize(new Size(320, 180));
            using var gray = small.CvtColor(ColorConversionCodes.BGRA2GRAY);
            using var edges = gray.Canny(50, 150);
            var mask = new Mat(edges.Size(), MatType.CV_8UC1, Scalar.All(255));
            mask.RowRange(0, 11).SetTo(Scalar.All(0));
            mask.RowRange(158, 180).SetTo(Scalar.All(0));
            using var masked = edges.BitwiseAnd(mask).ToMat();
            var xs = new List<float>();
            var ys = new List<float>();
            for (var yy = 0; yy < 180; yy++)
            {
                for (var xx = 0; xx < 320; xx++)
                {
                    if (masked.At<byte>(yy, xx) > 0) { xs.Add(xx); ys.Add(yy); }
                }
            }
            return (xs.ToArray(), ys.ToArray());
        }
        catch
        {
            return null;
        }
    }



    /// <summary>
    /// 把这一拍（上一拍到这一拍的时间）里的键鼠输入积分进位姿。
    /// 视觉锚点之间位姿就靠它维持连续；鼠标灵敏度会按视觉结果自适应标定。
    /// </summary>
    private void PumpInput()
    {
        if (!InputCapture.Enabled) return;
        var now = Environment.TickCount64;
        var last = Interlocked.Exchange(ref _lastInputMs, now);
        if (last == 0) return;
        var dt = (now - last) / 1000.0;
        if (dt <= 0.004) return;
        dt = Math.Min(dt, 0.5);   // 卡顿/断点续跑时别一次积几秒

        // ── 换载具（T）：近似实现，后续再解决 ──────────────────────────────
        // 已知的游戏行为：T 同时负责「上坐骑」和「下坐骑」，而且召出来的是
        // 地面坐骑还是飞行坐骑并不确定；二段跳之后再按 Space 也会切飞行乘骑，
        // 切换过程会有 1~2 秒的位移失灵。
        // 现在的对策只是两条粗糙规则：
        //   1) T 按下沿 → 暂停积分 _mountPauseMs（默认 2.2s），把失灵窗口吞掉；
        //   2) 之后用视觉解出的 h 变化反推载体类型（见 ClassifyMount）。
        // 为什么先不深挖：这类切换在正常游玩里出现频率很低，而可靠的做法（读内存/
        // 读界面图标/状态机 OCR）成本高；先用近似撑住，等真机日志里出现明显的
        // 载体误判再回来改。TODO(载具)：接入 UI 图标或内存状态替代猜测。
        var tDown = InputCapture.IsDown(InputCapture.VkT);
        if (tDown && !_previousT)
        {
            // 只记录、不暂停：2.2 s 的冻结在实际里几乎不划算，位姿交给视觉锚点纠正
            _fused.Odometry.Airborne = false;
            Volatile.Write(ref _mountState, 0);
            Interlocked.Exchange(ref _mountClassifyStartMs, now);
            _log?.Invoke("[odom] 检测到 T（换载具），忽略暂停，继续积分");
        }
        _previousT = tDown;
        _fused.Odometry.Paused = false;

        var sprinting = InputCapture.IsDown(InputCapture.VkShift);
        _fused.Odometry.ForwardSpeedMps = sprinting ? _sprintSpeed : _walkSpeed;
        if (sprinting) _holdShift += dt;

        var dx = InputCapture.ConsumeMouseDx();
        if (dx != 0)
        {
            var deg = dx * _mouseGain * _mouseSign;
            _fused.Turn(deg);
            _mouseDegSinceFix += deg;
        }
        var dy = InputCapture.ConsumeMouseDy();
        if (dy != 0)
        {
            // 鼠标下移 = 视线下压（角度取负）；增益与水平共用
            _fused.TurnPitch(-dy * _mouseGain);
        }
        // 空中判定：滑翔/飞行时按着 Space（后续可按实际键位改成骑马/飞行状态）
        _fused.Odometry.Airborne = InputCapture.IsDown(InputCapture.VkSpace);
        if (InputCapture.IsDown(InputCapture.VkW)) { _fused.Advance(dt, 1); _holdW += dt; }
        if (InputCapture.IsDown(InputCapture.VkS)) { _fused.Advance(dt, -1); _holdS += dt; }
        if (InputCapture.IsDown(InputCapture.VkD)) { _fused.Strafe(dt, 1); _holdD += dt; }
        if (InputCapture.IsDown(InputCapture.VkA)) { _fused.Strafe(dt, -1); _holdA += dt; }
        if (InputCapture.IsDown(InputCapture.VkSpace)) { _fused.Climb(dt); _holdSpace += dt; }
        if (InputCapture.IsDown(InputCapture.VkControl)) { _fused.Descend(dt); _holdCtrl += dt; }

        if (now - Interlocked.Read(ref _lastOdomLogMs) >= 2000)
        {
            Interlocked.Exchange(ref _lastOdomLogMs, now);
            var (x, z, height, heading, _) = _fused.Pose;
            _log?.Invoke($"[odom] x={x:F1} z={z:F1} yaw={heading:F1} h={height:F1} | " +
                         $"鼠标 raw={InputCapture.RawEvents} hook={InputCapture.HookEvents} " +
                         $"Δ={_mouseDegSinceFix:+0.0;-0.0}° 增益={_mouseGain:F4}°/计数 | " +
                         $"按住 W={_holdW:F2}s A={_holdA:F2}s D={_holdD:F2}s");
        }
    }

    /// <summary>
    /// T 之后分不清是地面坐骑还是飞行坐骑——不猜，用视觉解出的高度变化来判：
    /// 按 Space 时 h 上升 / 按 Ctrl 时 h 下降 → 飞行；只有水平移动 → 地面。
    /// <para>
    /// 近似实现，已知不足：
    /// (a) 二段跳会让 h 短暂上跳，可能误判成飞行——目前靠「必须持续按住 Space/Ctrl」
    ///     且阈值 0.5m 压低误判率，没有彻底解决；
    /// (b) 6 秒兜底判「地面」：若玩家召唤后原地停留超过 6 秒再起飞，会先判错一次；
    /// (c) 依赖天际线 h 的精度（±2m 量级），小幅度爬升/下降可能识别不到。
    /// TODO(载具)：改为「连续两次锚点同向变化」或接入界面状态，别靠单次差分。
    /// </para>
    /// </summary>
    private void ClassifyMount(double height)
    {
        var previous = _lastFixHeight;
        _lastFixHeight = height;
        if (Volatile.Read(ref _mountState) != 0 || previous is not { } before) return;

        var dh = height - before;
        var elapsed = Environment.TickCount64 - Interlocked.Read(ref _mountClassifyStartMs);
        var rising = InputCapture.IsDown(InputCapture.VkSpace) && dh > 0.5;
        var falling = InputCapture.IsDown(InputCapture.VkControl) && dh < -0.5;
        if (rising || falling)
        {
            Volatile.Write(ref _mountState, 2);
            _fused.Odometry.Airborne = true;
            _log?.Invoke($"[odom] 载体判定：飞行（h {(dh >= 0 ? "+" : "")}{dh:F1}m，{(rising ? "Space" : "Ctrl")} 按住）");
        }
        else if (elapsed > 6000)
        {
            Volatile.Write(ref _mountState, 1);
            _fused.Odometry.Airborne = false;
            _log?.Invoke($"[odom] 载体判定：地面（{(elapsed / 1000.0):F1}s 内只有水平位移）h={height:F1}m");
        }
    }

    /// <summary>
    /// 标定日志：把两次视觉锚点之间的**视觉增量**和这段时间按住的键时长放在一行，
    /// 用来反推「走一步多少米/秒」「A/D 到底是横移还是转向」，而不是靠猜。
    /// </summary>
    private void LogCalibration(double yaw)
    {
        var (x, z, _, _, _) = _fused.Pose;
        if (_lastFixYaw is { } previousYaw && _lastFixX is { } lx && _lastFixZ is { } lz)
        {
            var dx = x - lx;
            var dz = z - lz;
            var distance = Math.Sqrt(dx * dx + dz * dz);
            var dyaw = NormalizeDelta(yaw - previousYaw);
            var seconds = _holdW + _holdS + _holdA + _holdD;
            var speed = "";
            if (seconds > 0.5 && distance > 0.3)
            {
                var measured = Math.Clamp(distance / seconds, 0.5, 30.0);
                speed = $" 位移 {distance:F2}m / 按键 {seconds:F2}s = {measured:F2}m/s";
                if (_holdShift > seconds * 0.5)
                    _sprintSpeed += 0.4 * (measured - _sprintSpeed);
                else
                    _walkSpeed += 0.4 * (measured - _walkSpeed);
                speed += $"（标定 跑={_walkSpeed:F2} 冲刺={_sprintSpeed:F2} m/s）";
            }
            _log?.Invoke($"[calib] 视觉增量 dx={dx:+0.00;-0.00} dz={dz:+0.00;-0.00} dyaw={dyaw:+0.0;-0.0}° | " +
                         $"按住 W={_holdW:F2}s S={_holdS:F2}s A={_holdA:F2}s D={_holdD:F2}s " +
                         $"Shift={_holdShift:F2}s Space={_holdSpace:F2}s Ctrl={_holdCtrl:F2}s{speed}");
        }
        _lastFixX = x;
        _lastFixZ = z;
        _holdW = _holdS = _holdA = _holdD = _holdSpace = _holdCtrl = _holdShift = 0;
    }

    /// <summary>用视觉锚点反标定鼠标灵敏度（只在这次锚点间转了足够角度时才更新）。</summary>
    private void AdaptMouseGain(double visionYaw)
    {
        var integrated = _mouseDegSinceFix;
        _mouseDegSinceFix = 0;
        var previous = _lastFixYaw;
        _lastFixYaw = visionYaw;
        if (previous is not { } prev || Math.Abs(integrated) < 3.0) return;

        var vision = NormalizeDelta(visionYaw - prev);
        var ratio = vision / integrated;
        if (ratio < -0.15)
        {
            if (++_signMissStreak < 3) return;
            _mouseSign = -_mouseSign;
            _signMissStreak = 0;
            _log?.Invoke($"[odom] 鼠标转向与视觉相反，符号翻转为 {( _mouseSign > 0 ? "+" : "−")}1");
            return;
        }
        _signMissStreak = 0;
        var magnitude = Math.Clamp(Math.Abs(ratio), 0.5, 2.0);
        var before = _mouseGain;
        _mouseGain = Math.Max(0.0005, _mouseGain * (1.0 + 0.3 * (magnitude - 1.0)));
        _log?.Invoke($"[odom] 标定鼠标灵敏度 {before:F4} → {_mouseGain:F4} 度/计数" +
                     $"（视觉 {vision:+0.0;-0.0}° / 积分 {integrated:+0.0;-0.0}°）");
    }

    private static double NormalizeDelta(double deg)
    {
        deg %= 360.0;
        if (deg > 180) deg -= 360;
        if (deg < -180) deg += 360;
        return deg;
    }

    private void Calibrate(byte[] bgra, int width, int height, double? facingDegrees, DateTimeOffset observedAt)    {
        try
        {
            (double X, double Z, long FrameId)? move;
            lock (_pendingGate) { move = _pending; _pending = null; }
            if (move is { } target) _fused.MoveTo(target.X, target.Z);

            using var rgba = Mat.FromPixelData(height, width, MatType.CV_8UC4, bgra);
            using var bgr = new Mat();
            Cv2.CvtColor(rgba, bgr, ColorConversionCodes.BGRA2BGR);

            // 遮挡掩码 = HUD 硬跳过 + 运动累计（贴着相机的物体）+ 中央软框兜底
            _motion ??= new MotionOcclusionMask(width, height);
            FeedMotionMask(bgr, width, _motion);
            _fused.Skyline.Mask = BuildOcclusionMask(width, height, _motion);
            if (!string.IsNullOrWhiteSpace(_maskDumpDir) && _maskDumpSeq % 10 == 0) DumpMaskOverlay(bgr, _fused.Skyline.Mask, _maskDumpDir!);
            _maskDumpSeq++;
            _fused.Skyline.CenterColumnWeight = 1.0;   // 中央已在软框里降权，不再叠加列系数
            // 异常后临时升级重型：先处理到期回落，再处理待升级请求
            var nowMs = observedAt.ToUnixTimeMilliseconds();
            _fused.Skyline.MaybeRevert(nowMs);
            _fused.Skyline.MaybeEscalate(nowMs);

            var pose = _fused.Calibrate(bgr);
            if (pose is null)
            {
                // 把「比对图找高」卡在哪一步写进 note：权重不足/求解失败/一致性不过
                var obs = _fused.Skyline.LastObservation;
                var obsInfo = obs is null ? "无地平线观测" : $"权重 {obs.TotalWeight:F0}";
                LastError = _fused.LastSkyReject is { Length: > 0 } reject
                    ? $"天际线比对未过：{reject}（{obsInfo}）"
                    : $"天际线未解出（{obsInfo}）";
            }
            if (pose is null)
            {
                // 连续两次拒解 → 认为当前高度场在这个位置不可信，升级重型试一次
                if (++_rejectStreak >= 2)
                {
                    _rejectStreak = 0;
                    _fused.Skyline.NoteAnomaly($"连续 {2} 次拒解：{_fused.LastSkyReject}");
                }
                LastError = _fused.LastSkyReject is { Length: > 0 } reject
                    ? $"天际线拒绝：{reject}"
                    : "天际线与特征边均未解出";

                // 树林/峡谷里地平线被挡，天际线长期解不出来；但小地图坐标其实已经识别到了
                // （上一行 MoveTo 已把平面锚点写进积分器）。这时退化成「小地图定位」：
                // 平面位置用小地图、朝向用小地图箭头、高度和俯仰用键鼠积分维持。
                // 不退化的话，实时定位永远停在「等天际线出解」，3D 地图也拿不到位姿。
                // 注意：facingDegrees 在部分小地图状态下拿不到（箭头被雾/标记挡住），
                // 这时用键鼠积分的朝向顶上——没有箭头也比完全没有位姿强。
                {
                    var (_, _, odomHeight, odomHeading, odomPitch) = _fused.Pose;
                    var arrowYaw = facingDegrees is { } f && double.IsFinite(f) ? f : odomHeading;
                    var oldPose = _fused.Pose;
                    var pitch = EffectivePitch(oldPose.Pitch);
                    var useH = EffectiveHeight(oldPose.Height);
                    _fused.Odometry.Reset(_fused.X, _fused.Z, arrowYaw, useH);
                    var fallback = new FusedPose(arrowYaw, pitch, useH, double.NaN, double.NaN, 0, false);
                    lock (_poseGate)
                    {
                        LastPose = fallback;
                        PoseObservedAt = observedAt;
                        LastError = null;
                    }
                    Runtime.LocalizationReadout.PublishMap(_frame.MapId);
                    Runtime.LocalizationReadout.PublishPose(
                        _fused.X, _fused.GroundHeight(_fused.X, _fused.Z) + (useH > 0.5 ? useH : 1.4), _fused.Z,
                        arrowYaw, pitch, useH, "小地图");
                    PoseUpdated?.Invoke(fallback);
                    if (Environment.TickCount64 - Interlocked.Read(ref _lastNoteMs) >= 3000)
                    {
                        Interlocked.Exchange(ref _lastNoteMs, Environment.TickCount64);
                        Runtime.LocalizationReadout.PublishNote("小地图定位（天际线未解出，高度/俯仰用积分）");
                    }
                }
                return;
            }

            _rejectStreak = 0;
            // 视觉 yaw 相对上次锚点跳变过大 → 记异常（可能被建筑/遮挡带偏）
            if (_acceptedYaw is { } previous)
            {
                var jump = Math.Abs((pose.Yaw - previous + 540.0) % 360.0 - 180.0);
                if (jump > 12.0) _fused.Skyline.NoteAnomaly($"yaw 跳变 {jump:F1}°（{previous:F0}→{pose.Yaw:F0}）");
            }
            _acceptedYaw = pose.Yaw;

            lock (_poseGate)
            {
                LastPose = pose;
                PoseObservedAt = observedAt;
                LastError = null;
            }
            Runtime.LocalizationReadout.PublishMap(_frame.MapId);
            Runtime.LocalizationReadout.PublishPose(
                _fused.X,
                _fused.GroundHeight(_fused.X, _fused.Z) + pose.Height,
                _fused.Z,
                pose.Yaw,
                pose.Pitch,
                pose.Height,
                pose.FeatureRefined ? "天际线+特征边" : "天际线");
            PoseUpdated?.Invoke(pose);
            ClassifyMount(pose.Height);
            LogCalibration(pose.Yaw);
            _fused.Skyline.MaybeSelfCheck(observedAt.ToUnixTimeMilliseconds(), pose.Height);
            AdaptMouseGain(pose.Yaw);
            if (facingDegrees is { } facing && double.IsFinite(facing))
            {
                var offset = (facing - pose.Yaw + 720) % 360;
                Volatile.Write(ref _yawOffset, offset);
            }
        }
        catch (Exception ex)
        {
            Runtime.LocalizationReadout.PublishNote($"解算出错：{ex.Message}");
            LastError = ex.Message;
        }
        finally
        {
            // 有坐标但没解出来时，把真实原因写进 note（界面/3D 地图会显示），否则界面上永远停在
            // 那条过时的「等小地图坐标」上，看不出是拒解还是没收敛。
            if (LastPose is null && Environment.TickCount64 - Interlocked.Read(ref _lastNoteMs) >= 1000)
            {
                Interlocked.Exchange(ref _lastNoteMs, Environment.TickCount64);
                var why = LastError is { Length: > 0 } error ? error : "已有坐标，等天际线出解";
                Runtime.LocalizationReadout.PublishNote($"融合定位未定：{why}");
            }
            Interlocked.Exchange(ref _calibStartedMs, 0);
            AzurAssistant.Vision.Map3DDiag.Write($"calib end pose={(LastPose is null ? "null" : "ok")} err={LastError ?? "-"}");
            Volatile.Write(ref _busy, 0);
        }
    }

    /// <summary>
    /// 最近一次「小地图箭头朝向 − 融合 yaw」的差（度，0–360）。
    /// 正常应接近 0；若稳定在某个常数，说明底图旋转（world-frames.json 的 RotationDeg）需要修正。
    /// </summary>
    public double? YawOffsetDegrees => LastPose is null ? null : Volatile.Read(ref _yawOffset);

    /// <summary>
    /// 把当前帧压成 64×36 灰度喂给运动掩码；地平线以上（天空）不参与累计。
    /// <para>必须在天际线求解**之前**调用：用上一帧的观测行做天空排除，避免把"转向时也不动的天空"误判成遮挡物。</para>
    /// </summary>
    private void FeedMotionMask(Mat bgr, int width, MotionOcclusionMask motion)
    {
        using var small = new Mat();
        Cv2.Resize(bgr, small, new Size(MotionOcclusionMask.GridCols, MotionOcclusionMask.GridRows), 0, 0, InterpolationFlags.Area);
        using var gray = new Mat();
        Cv2.CvtColor(small, gray, ColorConversionCodes.BGR2GRAY);
        var data = new float[MotionOcclusionMask.GridCols * MotionOcclusionMask.GridRows];
        for (var r = 0; r < MotionOcclusionMask.GridRows; r++)
        {
            for (var c = 0; c < MotionOcclusionMask.GridCols; c++)
                data[r * MotionOcclusionMask.GridCols + c] = gray.At<byte>(r, c);
        }

        float[]? horizon = null;
        if (_fused.Skyline.LastObservation is { } obs && obs.Row.Length > 0)
        {
            horizon = new float[MotionOcclusionMask.GridCols];
            for (var c = 0; c < MotionOcclusionMask.GridCols; c++)
            {
                var src = Math.Min(obs.Row.Length - 1, (int)((c + 0.5) / MotionOcclusionMask.GridCols * obs.Row.Length));
                horizon[c] = Math.Clamp(obs.Row[src] / 90f * MotionOcclusionMask.GridRows, 0f, MotionOcclusionMask.GridRows);   // 观测行按 hScreen=90 归一
            }
        }
        motion.Update(data, _fused.Skyline.Heading, horizon);
    }

    /// <summary>
    /// 把当前遮挡掩码画到帧上存盘（仅当环境变量 <c>AZUR_MASK_DIR</c> 指向目录时，每 10 次校准写一张）。
    /// 颜色：红 = 硬跳过，黄 = 软权重 &lt; 0.5，蓝 = 0.5–0.9，无覆盖 = 全信。
    /// </summary>
    private void DumpMaskOverlay(Mat bgr, IOcclusionMask mask, string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            using var overlay = bgr.Clone();
            for (var y = 0; y < overlay.Rows; y += 4)
            {
                for (var x = 0; x < overlay.Cols; x += 4)
                {
                    Vec3b color;
                    if (mask.IsBlocked(x, y)) color = new Vec3b(0, 0, 255);
                    else
                    {
                        var wgt = mask.WeightAt(x, y);
                        if (wgt < 0.5f) color = new Vec3b(0, 220, 255);
                        else if (wgt < 0.9f) color = new Vec3b(255, 128, 0);
                        else continue;
                    }
                    for (var dy = 0; dy < 2; dy++)
                        for (var dx = 0; dx < 2; dx++)
                            if (y + dy < overlay.Rows && x + dx < overlay.Cols) overlay.Set(y + dy, x + dx, color);
                }
            }
            using var small = new Mat();
            Cv2.Resize(overlay, small, new Size(640, overlay.Rows * 640 / overlay.Cols), 0, 0, InterpolationFlags.Area);
            var path = Path.Combine(dir, $"mask_{_maskDumpSeq / 10:D4}.png");
            Cv2.ImWrite(path, small);
        }
        catch (Exception ex) { LastError = $"掩码转储失败：{ex.Message}"; }
    }

    /// <summary>
    /// 组装遮挡掩码：HUD 固定区域硬跳过；画面中央那块（角色/坐骑）用软框，核心 0.15、边缘过渡到 1。
    /// <para>软框不硬跳过，所以框内露出来的地平线仍然参与判定，只是权重低、无法主导投票。</para>
    /// </summary>
    public static IOcclusionMask BuildOcclusionMask(int width, int height, IOcclusionMask? motion = null)
    {
        var hud = new RectMask(HudMasks.ForFrame(width, height));
        var center = new Rect((int)(width * 0.30), (int)(height * 0.15),
            (int)(width * 0.40), (int)(height * 0.45));
        var soft = new SoftBoxMask(center, coreWeight: 0.15f, rampFraction: 0.10);
        return motion is null ? new CompositeMask(hud, soft) : new CompositeMask(hud, motion, soft);
    }

    /// <summary>人类可读的一行状态，便于写进导航日志。</summary>
    public string Describe()
    {
        if (LastPose is not { } pose)
        {
            var why = LastError is { Length: > 0 } error
                ? error
                : _obsWithPos == 0
                    ? $"等小地图坐标（观测 {_obsCount} 次，0 次带坐标）"
                    : "已有坐标，等天际线出解";
            if (_obsWithPos == 0 && _lastNoPos is { Length: > 0 } diag)
                why += $"；最近诊断：{(_lastNoPos.Length > 120 ? _lastNoPos[..120] + "…" : _lastNoPos)}";
            return $"融合定位未定：{why}";
        }
        return $"融合位姿 yaw={pose.Yaw:F1}° pitch={pose.Pitch:F1}° h={pose.Height:F1}m " +
               $"(天际线残差 {pose.SkyErr:F1}px，特征边残差 {(double.IsNaN(pose.FeatErr) ? "—" : $"{pose.FeatErr:F1}px")}" +
               $"{(pose.FeatureRefined ? "，已精化" : "，未精化")})";
    }

    public void Dispose()
    {
        _disposed = true;
        _odomCts?.Cancel();
        PoseUpdated = null;
    }
}
