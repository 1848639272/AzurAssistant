using System;
using System.IO;
using System.Collections.Generic;
using AzurAssistant.Vision;
using OpenCvSharp;

namespace AzurAssistant.Game.Navigation;

/// <summary>
/// 3D 定位服务：把天际线求解（高度/俯仰/方位精化）与键鼠积分（帧级连续追踪）
/// 整合成一个完整的定位器，天际线按可调频率降频运行，其余时间用键鼠积分维持。
///
/// 数据流：
///   1. 构造时给定高度场与初始平面位置 (x,z)，预计算该处的 360° 全景剖面。
///   2. 帧级：调用方把注入的转向/前进/升降喂给 <see cref="Turn"/>/<see cref="Advance"/> 等，
///      内部用 <see cref="InputOdometry"/> 积分出连续位姿。
///   3. 降频：每隔 <see cref="CalibIntervalMs"/>，调用 <see cref="Calibrate"/> 用截图跑
///      一次天际线求解，解出 (yaw, pitch, height) 后 <see cref="InputOdometry.Reset"/> 校准漂移。
///   4. 平面位置变化超过 <see cref="PanoramaRefreshM"/> 时重建全景剖面。
///
/// 坐标约定：x 东、z 北、y 上；方位 0=北、90=东、顺时针；pitch 下俯正。
/// </summary>
public sealed class SkylineLocalizer
{
    private readonly string? _meshPath;
    private HeightField _hf;
    private Panorama _pano;
    private SkylineSolver _solver;
    private readonly InputOdometry _odom = new();
    private double _panoX, _panoZ;
    private long _lastCalibMs = long.MinValue;

    /// <summary>垂直 FOV（度，Unity Camera.fieldOfView 真值 = 30）。</summary>
    public double FovV { get; set; } = 30.0;

    /// <summary>天际线校准间隔（毫秒）。降频主开关：越大约省，越大漂移越多。</summary>
    public double CalibIntervalMs { get; set; } = 500.0;

    /// <summary>平面位置变化超过此值（米）重建全景剖面。</summary>
    public double PanoramaRefreshM { get; set; } = 5.0;

    /// <summary>天际线提取列数（越大越精细、越慢）。</summary>
    public int HorizonColumns { get; set; } = 120;

    /// <summary>高度搜索范围（米），相对地面高度。</summary>
    public double HeightMax { get; set; } = 300.0;

    /// <summary>遮挡掩码（HUD 硬跳过 + 中心软框）；null = 不启用。</summary>
    public IOcclusionMask? Mask { get; set; }

    /// <summary>只给 HUD 矩形时的便捷入口（内部包成 <see cref="RectMask"/>）。</summary>
    public IReadOnlyList<Rect>? IgnoreRects
    {
        get => (Mask as RectMask)?.Rects;
        set => Mask = value is null ? null : new RectMask(value);
    }

    /// <summary>屏幕中央列（角色/坐骑常驻）的权重，0 = 完全忽略，1 = 与两侧同权。</summary>
    public double CenterColumnWeight { get; set; } = 0.25;

    /// <summary>有效权重下限：低于此值认为这一帧没有可信地平线，直接拒绝出解。</summary>
    public double MinValidWeight { get; set; } = 40.0;

    /// <summary>最近一次提取到的天际线观测（供运动掩码等外部判据复用）。</summary>
    public HorizonObservation? LastObservation { get; private set; }

    /// <summary>最近一次拒绝出解的原因（便于日志定位）。</summary>
    public string? LastReject { get; private set; }

    /// <summary>最近一次天际线校准解出的俯仰（度，下俯正）；未校准为 null。</summary>
    public double? Pitch { get; private set; }

    /// <summary>最近一次校准结果；未校准为 null。</summary>
    public SkySolveResult? LastSolve { get; private set; }

    /// <summary>
    /// 全景来源开关（环境变量 <c>AZUR_PANORAMA</c>）：
    /// <list type="bullet">
    /// <item><c>light</c>（默认）：高度场采样，快，~ms 级重建；</item>
    /// <item><c>heavy</c>：直接对 AZMS 三角网采样（不栅格化），慢一两个数量级，
    /// 但保留精确几何，可当标准答案；</item>
    /// <item><c>auto</c>：能加载 AZMS 就用 heavy，否则回退 light。</item>
    /// </list>
    /// 采样频率由 <c>AZUR_PANO_REFRESH_MS</c>（light，默认 2000ms）与
    /// <c>AZUR_PANO_HEAVY_MS</c>（heavy，默认 6000ms）分别控制。
    /// </summary>
    /// <summary>全景来源（读 <see cref="Runtime.NavigationTuning.Current"/>，页面可改）。</summary>
    public static string PanoramaMode => Runtime.NavigationTuning.Current.PanoramaMode;

    /// <summary>轻型（高度场）与重型（三角网）各自的刷新间隔（毫秒）。</summary>
    private static long LightRefreshMs => Runtime.NavigationTuning.Current.LightRefreshMs;

    private static long HeavyRefreshMs => Runtime.NavigationTuning.Current.HeavyRefreshMs;

    private static long ParseLong(string name, long fallback) =>
        long.TryParse(Environment.GetEnvironmentVariable(name), out var v) && v > 0 ? v : fallback;

    /// <summary>调参页改了参数后调用：让下一次校准立刻按新参数重建全景。</summary>
    public void RequestRefresh() => _lastPanoMs = 0;

    /// <summary>低频自检间隔（毫秒，环境变量 <c>AZUR_PANO_SELFCHECK_MS</c>，默认 30s；≤0 关闭）。</summary>
    private static long SelfCheckMs => Runtime.NavigationTuning.Current.SelfCheckMs;

    private long _lastSelfCheckMs;
    private bool _selfCheckStopped;

    // ── 异常升级（临时切重型）──────────────────────────────────────────
    /// <summary>异常后是否允许临时升级到三角网（<c>AZUR_PANO_ESCALATE</c>，默认开）。</summary>
    private static bool EscalateEnabled => Runtime.NavigationTuning.Current.EscalateEnabled;

    /// <summary>升级后的重型窗口长度（<c>AZUR_PANO_ESCALATE_MS</c>，默认 20s）。</summary>
    private static long EscalateWindowMs => Runtime.NavigationTuning.Current.EscalateWindowMs;

    /// <summary>两次升级之间的冷却（<c>AZUR_PANO_COOLDOWN_MS</c>，默认 15s），防止反复升级。</summary>
    private static long EscalateCooldownMs => Runtime.NavigationTuning.Current.EscalateCooldownMs;

    private bool _escalatePending;
    private long _heavyUntilMs;
    private long _heavyCooldownUntilMs;
    private int _escalations;

    private static bool ParseFlag(string name, bool fallback)
    {
        var v = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrEmpty(v)) return fallback;
        return v.Trim().ToLowerInvariant() is "1" or "true" or "on" or "yes";
    }

    /// <summary>日志出口（由 tracker 注入，格式与 <c>[odom]</c> 保持一致）。</summary>
    public Action<string>? Log { get; set; }

    /// <summary>当前实际使用的全景来源（light/heavy），供日志与自检打印。</summary>
    public string PanoramaSource { get; private set; } = "light";

    private MeshScene? _mesh;
    private long _lastPanoMs;

    public double X => _odom.X;
    public double Z => _odom.Z;
    public double Height => _odom.Height;
    public double Heading => _odom.Heading;
    public bool HasFix => _odom.HasFix;
    public InputOdometry Odometry => _odom;

    /// <summary>底层高度场（供融合定位器查询地面高度，避免重复加载）。</summary>
    public HeightField Field => _hf;

    /// <summary>
    /// 构造定位器并预计算 (x,z) 处的全景剖面。
    /// </summary>
    /// <param name="heightfieldPath">AZHF 高度场文件路径（assets/navigation/city-heightfield.bin）。</param>
    /// <param name="x">初始平面位置 x（东，世界米）。</param>
    /// <param name="z">初始平面位置 z（北，世界米）。</param>
    /// <param name="heightfieldPath">该地图的高度场（AZHF）。</param>
    /// <param name="x">初始世界 x（米）。</param>
    /// <param name="z">初始世界 z（米）。</param>
    /// <param name="meshPath">该地图的三角网（AZMS）；null = 用默认的村庄三角网。</param>
    public SkylineLocalizer(string heightfieldPath, double x, double z, string? meshPath = null)
    {
        _meshPath = meshPath;
        _hf = HeightField.LoadAzHf(heightfieldPath);
        _panoX = x; _panoZ = z;
        _pano = BuildPanorama(x, z);
        var ground = _hf.Height(x, z) ?? 120.0;
        _solver = new SkylineSolver(_pano, ground, ground + HeightMax);
        // 用高度场地面给里程计一个初始基准
        _odom.Reset(x, z, 0.0, ground);
    }

    /// <summary>手动更新平面位置（如小地图配准给出新 x,z）；超过阈值时重建全景。</summary>
    public void MoveTo(double x, double z)
    {
        _odom.Reset(x, z, _odom.Heading, _odom.Height);
        var interval = PanoramaSource == "heavy" ? HeavyRefreshMs : LightRefreshMs;
        var moved = Math.Sqrt((x - _panoX) * (x - _panoX) + (z - _panoZ) * (z - _panoZ));
        // 重型重建很贵，按时间降频；轻型既看位移也看时间
        if (moved >= PanoramaRefreshM || Environment.TickCount64 - _lastPanoMs >= interval)
        {
            _panoX = x; _panoZ = z;
            _pano = BuildPanorama(x, z);
            var ground = _hf.Height(x, z) ?? 120.0;
            _solver = new SkylineSolver(_pano, ground, ground + HeightMax);
        }
    }

    /// <summary>
    /// 按 <see cref="PanoramaMode"/> 重建全景：light 用高度场，heavy 用三角网。
    /// 三角网加载失败时自动回退 light，并把实际来源记在 <see cref="PanoramaSource"/>。
    /// </summary>
    private Panorama BuildPanorama(double x, double z)
    {
        _lastPanoMs = Environment.TickCount64;
        if (_mesh is null && PanoramaMode != "light")
        {
            // AZUR_MESH_AZT 指向开发期的扁平三角形汤（体积大，不随包发布）；
            // 正式发布用 assets/navigation 下的 AZMS。
            _mesh = MeshScene.TryLoad(MeshPath());
        }
        if (PanoramaMode == "heavy" || (PanoramaMode == "auto" && _mesh is not null))
        {
            if (_mesh is not null)
            {
                PanoramaSource = "heavy";
                // 重型只采样 360 方位 / 8m 步长（1440×4m 会慢到不可接受），
                // 若需要更高精度把这两个参数提到配置里再调。
                return MeshPanorama.Build(_mesh, x, z);
            }
            PanoramaSource = "light(回退)";
        }
        else
        {
            PanoramaSource = "light";
        }
        return HeightFieldPanorama.Build(_hf, x, z);
    }

    /// <summary>
    /// 报告一次异常，请求**下一次校准前**临时升级到三角网（重型）全景。
    /// 只打标记，真正的重建发生在 <see cref="MaybeEscalate"/>（避免在任意线程上做 0.4s 的重建）。
    /// </summary>
    public void NoteAnomaly(string reason)
    {
        if (!EscalateEnabled || _escalatePending) return;
        var now = Environment.TickCount64;
        if (now < _heavyCooldownUntilMs) return;
        _escalatePending = true;
        Log?.Invoke($"[pano] 异常（{reason}）→ 下次校准前升级重型");
    }

    /// <summary>
    /// 若已请求升级且冷却结束：用三角网（360 方位 / 8m，约 0.4s）重建全景并替换求解器，
    /// 开启 <see cref="EscalateWindowMs"/> 的重型窗口。失败（没网格）就放弃这次升级。
    /// </summary>
    public void MaybeEscalate(long nowMs)
    {
        if (!_escalatePending) return;
        _escalatePending = false;
        try
        {
            if (_mesh is null) _mesh = MeshScene.TryLoad(MeshPath());
            if (_mesh is null)
            {
                Log?.Invoke("[pano] 升级失败：没有可用的三角网数据");
                return;
            }
            var sw = System.Diagnostics.Stopwatch.StartNew();
            _pano = MeshPanorama.Build(_mesh, _panoX, _panoZ);
            var ground = _hf.Height(_panoX, _panoZ) ?? 120.0;
            _solver = new SkylineSolver(_pano, ground, ground + HeightMax);
            PanoramaSource = "heavy(升级)";
            _heavyUntilMs = nowMs + EscalateWindowMs;
            _heavyCooldownUntilMs = nowMs + EscalateCooldownMs;
            _escalations++;
            Log?.Invoke($"[pano] 已升级重型 {sw.ElapsedMilliseconds}ms（第 {_escalations} 次），" +
                        $"窗口 {EscalateWindowMs / 1000}s");
        }
        catch (Exception ex)
        {
            Log?.Invoke($"[pano] 升级异常，保留轻型: {ex.GetType().Name} {ex.Message}");
        }
    }

    /// <summary>重型窗口到期后回落到高度场，避免长期吃重型的成本。</summary>
    public void MaybeRevert(long nowMs)
    {
        if (PanoramaSource != "heavy(升级)" || nowMs <= _heavyUntilMs) return;
        _panoX = _odom.X; _panoZ = _odom.Z;
        _pano = HeightFieldPanorama.Build(_hf, _panoX, _panoZ);
        var ground = _hf.Height(_panoX, _panoZ) ?? 120.0;
        _solver = new SkylineSolver(_pano, ground, ground + HeightMax);
        PanoramaSource = "light";
        Log?.Invoke("[pano] 重型窗口结束，回落高度场");
    }

    /// <summary>
    /// 低频自检：把「三角网直采」当标准答案，量当前高度场天际线的偏差并记账。
    /// 只做观测，不改任何解算状态；网格数据缺失或出错时自动停止，不反复重试。
    /// 成本：粗采样（360 方位 / 8m）约 0.4s，默认 30s 一次，只在后台线程调用。
    /// </summary>
    public void MaybeSelfCheck(long nowMs, double cameraHeight)
    {
        if (SelfCheckMs <= 0 || _selfCheckStopped || nowMs - _lastSelfCheckMs < SelfCheckMs) return;
        _lastSelfCheckMs = nowMs;
        try
        {
            if (_mesh is null) _mesh = MeshScene.TryLoad(MeshPath());
            if (_mesh is null)
            {
                _selfCheckStopped = true;
                Log?.Invoke("[pano] 自检停用：没有可用的三角网数据（AZUR_MESH_AZT / AZMS）");
                return;
            }
            var heavy = MeshPanorama.Build(_mesh, _panoX, _panoZ);
            var light = _pano.HorizonElev(cameraHeight);
            var rough = heavy.HorizonElev(cameraHeight);
            var step = 360.0 / _pano.NAz;
            var ds = new List<double>();
            for (var i = 0; i < _pano.NAz; i++)
            {
                if (double.IsNaN(light[i])) continue;
                var f = i * step / (360.0 / heavy.NAz);
                var i0 = (int)Math.Floor(f) % heavy.NAz;
                var i1 = (i0 + 1) % heavy.NAz;
                var w = f - Math.Floor(f);
                if (double.IsNaN(rough[i0]) || double.IsNaN(rough[i1])) continue;
                ds.Add(Math.Abs(light[i] - (rough[i0] * (1 - w) + rough[i1] * w)));
            }
            if (ds.Count == 0) return;
            ds.Sort();
            var med = ds[ds.Count / 2];
            var max = ds[^1];
            Log?.Invoke($"[pano] 自检 @({_panoX:F0},{_panoZ:F0}) 网格vs高度场 中位 {med:F2}° 最大 {max:F2}° " +
                        $"| >2° {ds.Count(v => v > 2)}/{ds.Count} | 源 {PanoramaSource}");
        }
        catch (Exception ex)
        {
            _selfCheckStopped = true;
            Log?.Invoke($"[pano] 自检失败，已停用: {ex.GetType().Name} {ex.Message}");
        }
    }

    /// <summary>三角网数据的路径：优先开发期 <c>AZUR_MESH_AZT</c>，否则用该地图登记的 AZMS。</summary>
    private string MeshPath()
    {
        var azt = Environment.GetEnvironmentVariable("AZUR_MESH_AZT");
        if (!string.IsNullOrEmpty(azt)) return azt;
        return _meshPath ?? Path.Combine(AppContext.BaseDirectory, "assets", "navigation", "village-mesh.azm");
    }

    /// <summary>判断现在是否该做一次天际线校准（降频调度）。</summary>
    public bool ShouldCalibrate(long nowMs) => nowMs - _lastCalibMs >= CalibIntervalMs;

    /// <summary>
    /// 天际线校准：从 BGR 截图解 (yaw, pitch, height)，并用结果重置键鼠积分。
    /// </summary>
    /// <param name="frameBgr">BGR 截图。</param>
    /// <param name="yawHint">方位初值（度，0=北顺时针）；默认用当前积分朝向。</param>
    /// <param name="heightHint">高度初值（米）；默认用当前积分高度。</param>
    /// <returns>校准结果；天际线提取失败或求解失败返回 null。</returns>
    public SkySolveResult? Calibrate(Mat frameBgr, double? yawHint = null, double? heightHint = null)
    {
        var h = frameBgr.Rows; var w = frameBgr.Cols;
        var fovH = 2.0 * Math.Atan(Math.Tan(FovV / 2.0 * Math.PI / 180.0) * w / h) * 180.0 / Math.PI;

        var obs = SkylineSolver.ExtractHorizon(frameBgr, HorizonColumns,
            mask: Mask ?? new RectMask(HudMasks.ForFrame(w, h)), centerWeight: CenterColumnWeight);
        LastObservation = obs;
        var validWeight = obs.TotalWeight;
        if (validWeight < MinValidWeight)
        {
            // 地平线被 HUD/坐骑/遮挡吃掉太多：宁可不出解，也不给一个“看起来很像”的错位姿
            LastReject = $"有效权重 {validWeight:F0} < {MinValidWeight:F0}（HUD/遮挡过多）";
            return null;
        }

        // 天际线求解的屏幕尺寸是「缩到 n_col 列后的虚拟屏幕」，宽高比保持真实。
        // 对应 Python solve_pose.py：w=n_col，h_screen=n_col*h/w，fov_h 为真实水平 FOV。
        var hScreen = Math.Max(20, (int)(HorizonColumns * (double)h / w));
        var sol = _solver.Solve(obs, fovH, HorizonColumns, hScreen,
            yawHint ?? _odom.Heading, heightHint ?? _odom.Height, refine: true, minWeight: MinValidWeight);
        if (sol is null)
        {
            LastReject = $"求解失败（有效权重 {validWeight:F0}）";
            return null;
        }
        // 一致性判据：左右残差分裂 / 离群列过多 → 认定拟合到了遮挡物
        if (!_solver.CheckConsistency(obs, sol, fovH, HorizonColumns, hScreen, out var why))
        {
            LastReject = why;
            return null;
        }
        LastReject = null;

        // 校准键鼠积分基准
        _odom.Reset(_odom.X, _odom.Z, sol.Yaw, sol.Height);
        Pitch = sol.Pitch;
        LastSolve = sol;
        _lastCalibMs = Environment.TickCount64;
        return sol;
    }

    // ---- 键鼠积分（帧级）----
    public void Turn(double degrees) => _odom.Turn(degrees);
    public void Advance(double dtSeconds) => _odom.Advance(dtSeconds);
    public void Advance(double dtSeconds, int sign) => _odom.Advance(dtSeconds, sign);
    public void Strafe(double dtSeconds, int sign) => _odom.Strafe(dtSeconds, sign);
    public void TurnPitch(double degrees) => _odom.TurnPitch(degrees);
    public void Climb(double dtSeconds) => _odom.Climb(dtSeconds);
    public void Descend(double dtSeconds) => _odom.Descend(dtSeconds);

    public (double X, double Z, double Height, double Heading, double? Pitch) Pose =>
        (X, Z, Height, Heading, Pitch);
}
