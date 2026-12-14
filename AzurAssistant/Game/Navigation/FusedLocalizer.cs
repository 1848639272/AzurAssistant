using System;
using AzurAssistant.Vision;
using OpenCvSharp;

namespace AzurAssistant.Game.Navigation;

/// <summary>融合定位结果：天际线给 yaw，特征边精化 pitch/height。</summary>
/// <param name="Yaw">方位（度，0=北顺时针）。</param>
/// <param name="Pitch">下俯角（度）。</param>
/// <param name="Height">相机世界高度（米）。</param>
/// <param name="SkyErr">天际线拟合残差（像素）。</param>
/// <param name="FeatErr">特征边 chamfer 残差（像素）；未跑到为 NaN。</param>
/// <param name="FeatureRefined">pitch/height 是否由特征边精化成功。</param>
public sealed record FusedPose(double Yaw, double Pitch, double Height,
    double SkyErr, double FeatErr, int FeatUsed, bool FeatureRefined);

/// <summary>
/// 融合定位器：天际线（yaw 强）+ 大模型特征边（pitch/height 强）+ 键鼠积分。
///
/// 数据流（对应 Python <c>fused_pose.py</c>）：
///   1. 平面位置 (x,z) 由小地图配准给出 → <see cref="MoveTo"/>；
///   2. 降频校准：天际线解 (yaw, pitch, height) —— yaw 准，pitch/height 有退化；
///   3. 同一帧提 Canny 边缘 → 特征边在 yaw 锚定下搜 (pitch, height) → 精化；
///   4. 帧级：键鼠积分维持连续位姿。
///
/// 天际线提取失败（纯天空/高空）时退化为「只用当前 heading + 特征边」，
/// 特征边也失败则返回 null，保持积分位姿。
/// </summary>
public sealed class FusedLocalizer
{
    private readonly SkylineLocalizer _sky;
    private readonly FeatureEdgeSolver _feat;
    private readonly HeightField _hf;
    private long _lastCalibMs = long.MinValue;

    /// <summary>最近一次成功校准的 pitch（度）；未校准为 null。</summary>
    public double? Pitch { get; private set; }

    /// <summary>最近一次特征边求解结果；没跑到为 null。</summary>
    public FeatSolveResult? LastFeature { get; private set; }

    /// <summary>最近一次天际线求解结果；没跑到为 null。</summary>
    public SkySolveResult? LastSkyline { get; private set; }

    /// <summary>特征边搜索的高度范围（相对地面，米）。</summary>
    public double FeatureHeightRange { get; set; } = 150.0;

    /// <summary>特征边残差小于该值才采纳（像素）。</summary>
    public double FeatureAcceptPx { get; set; } = 8.0;

    /// <summary>特征边搜索的 pitch 范围（度，下俯正）。</summary>
    public double FeaturePitchMax { get; set; } = 30.0;

    /// <summary>粗搜网格：pitch 档数。</summary>
    public int FeaturePitchSteps { get; set; } = 9;

    /// <summary>粗搜网格：高度档数。</summary>
    public int FeatureHeightSteps { get; set; } = 9;

    /// <summary>
    /// 天际线成功时的 pitch 搜索半宽（度）。天际线的 pitch/height 有退化，
    /// 但作初值仍可用；把搜索窗收窄到初值附近能显著降低落进错误盆地的概率
    /// （特征边 chamfer 在密集场景下地形很平）。
    /// </summary>
    public double FeaturePitchHalfSpan { get; set; } = 8.0;

    /// <summary>天际线成功时的 height 搜索半宽（米）。</summary>
    public double FeatureHeightHalfSpan { get; set; } = 40.0;

    /// <summary>校准间隔（毫秒）。特征边搜索约 0.5s，建议 ≥ 1000。</summary>
    public double CalibIntervalMs
    {
        get => _sky.CalibIntervalMs;
        set => _sky.CalibIntervalMs = value;
    }

    public double X => _sky.X;
    public double Z => _sky.Z;
    public double Height => _sky.Height;
    public double Heading => _sky.Heading;
    public bool HasFix => _sky.HasFix;
    public InputOdometry Odometry => _sky.Odometry;
    public FeatureEdgeSolver FeatureSolver => _feat;
    public SkylineLocalizer Skyline => _sky;

    /// <summary>最近一次天际线拒绝出解的原因；成功时为 null。</summary>
    public string? LastSkyReject => _sky.LastReject;

    /// <summary>
    /// 构造融合定位器。
    /// </summary>
    /// <param name="heightfieldPath">AZHF 高度场（assets/navigation/city-heightfield.bin）。</param>
    /// <param name="featureEdgePath">AZFE 特征边（assets/navigation/city-feat-edges.bin）。</param>
    /// <param name="x">初始平面位置（东，世界米）。</param>
    /// <param name="z">初始平面位置（北，世界米）。</param>
    public FusedLocalizer(string heightfieldPath, string featureEdgePath, double x, double z, string? meshPath = null)
    {
        _sky = new SkylineLocalizer(heightfieldPath, x, z, meshPath);
        _hf = _sky.Field;
        _feat = new FeatureEdgeSolver(FeatureEdgeField.LoadAzFe(featureEdgePath))
        {
            VFovDeg = _sky.FovV,
            MinLenPx = 20.0,
            Radius = 200.0,
        };
    }

    /// <summary>判断现在是否该校准（降频调度）。</summary>
    public bool ShouldCalibrate(long nowMs) => nowMs - _lastCalibMs >= CalibIntervalMs;

    /// <summary>平面位置更新（小地图配准）；内部按阈值重建全景/特征边 Patch。</summary>
    /// <summary>该点地面高度（米）；用于把 height（相对地面）换算成世界 y。</summary>
    public double GroundHeight(double x, double z) => _hf.Height(x, z) ?? 0.0;

    public void MoveTo(double x, double z)
    {
        _sky.MoveTo(x, z);
        _feat.BuildPatch(x, z);
        _lastCalibMs = long.MinValue;   // 位置变了，下一次立即校准
    }

    /// <summary>
    /// 一次融合校准：天际线解 yaw → 特征边在同一 yaw 下精化 (pitch, height)。
    /// </summary>
    /// <returns>融合结果；天际线与特征边都失败时返回 null。</returns>
    public FusedPose? Calibrate(Mat frameBgr, double? yawHint = null, double? heightHint = null)
    {
        var w = frameBgr.Cols; var h = frameBgr.Rows;
        if (w <= 0 || h <= 0) return null;

        var sky = _sky.Calibrate(frameBgr, yawHint, heightHint);
        if (sky is not null) LastSkyline = sky;

        // 特征边：yaw 用天际线解；天际线失败（纯天空）时退化为当前积分朝向
        var yaw = sky?.Yaw ?? _sky.Heading;
        var edges = ScreenEdges.FromFrame(frameBgr, 2000);
        FeatSolveResult? feat = null;
        if (edges.Count >= 50)
        {
            var ground = _hf.Height(_sky.X, _sky.Z) ?? 120.0;
            double hLo, hHi, pLo, pHi;
            if (sky is not null)
            {
                // 有天际线初值：在初值附近窄窗精化
                hLo = Math.Max(ground, sky.Height - FeatureHeightHalfSpan);
                hHi = sky.Height + FeatureHeightHalfSpan;
                pLo = Math.Max(0.0, sky.Pitch - FeaturePitchHalfSpan);
                pHi = Math.Min(FeaturePitchMax, sky.Pitch + FeaturePitchHalfSpan);
            }
            else
            {
                // 无天际线：用地面以上全量程
                hLo = Math.Max(ground, Height - FeatureHeightRange * 0.5);
                hHi = hLo + FeatureHeightRange;
                pLo = 0.0; pHi = FeaturePitchMax;
            }
            if (hHi - hLo < 10.0 || pHi - pLo < 1.0) { hLo = ground; hHi = ground + FeatureHeightRange; pLo = 0.0; pHi = FeaturePitchMax; }
            var px = edges.X; var py = edges.Y; var pd = edges.Dir;
            feat = _feat.Solve(px, py, pd, _sky.X, _sky.Z, yaw, w, h,
                hLo, hHi, FeatureHeightSteps, pLo, pHi, FeaturePitchSteps);
            LastFeature = feat;
        }

        if (sky is null && feat is null) return null;
        if (sky is null && feat is not null && feat.Err > FeatureAcceptPx)
            return null;   // 只有特征边且不可信：不推翻当前位姿

        var useFeat = feat is not null && feat.Err <= FeatureAcceptPx && feat.Used > 100;
        var pitch = useFeat ? feat!.Pitch : (sky?.Pitch ?? Pitch ?? 0.0);
        var height = useFeat ? feat!.Height : (sky?.Height ?? Height);
        Pitch = pitch;

        // 用融合结果重置键鼠积分（清漂移）
        _sky.Odometry.Reset(_sky.X, _sky.Z, yaw, height);
        _lastCalibMs = Environment.TickCount64;

        return new FusedPose(yaw, pitch, height,
            sky?.Err ?? double.NaN, feat?.Err ?? double.NaN, feat?.Used ?? 0, useFeat);
    }

    // ---- 键鼠积分（帧级）----
    public void Turn(double degrees) => _sky.Turn(degrees);
    public void Advance(double dtSeconds) => _sky.Advance(dtSeconds, 1);
    public void Advance(double dtSeconds, int sign) => _sky.Advance(dtSeconds, sign);
    public void Strafe(double dtSeconds, int sign) => _sky.Strafe(dtSeconds, sign);
    public void TurnPitch(double degrees) => _sky.TurnPitch(degrees);

    public void Climb(double dtSeconds) => _sky.Climb(dtSeconds);
    public void Descend(double dtSeconds) => _sky.Descend(dtSeconds);

    public (double X, double Z, double Height, double Heading, double? Pitch) Pose =>
        (X, Z, Height, Heading, Pitch);
}
