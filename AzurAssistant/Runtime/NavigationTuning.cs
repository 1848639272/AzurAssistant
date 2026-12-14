using System;
using System.IO;
using System.Text.Json;

namespace AzurAssistant.Runtime;

/// <summary>
/// 定位调参（页面上可改、落盘、运行时生效）。
/// <para>
/// 设计取舍：这些参数**不进 <c>AssistantSettings</c>**，避免动到已有配置的 schema 和校验；
/// 单独放在 <c>%LOCALAPPDATA%\AzurAssistant\nav-tuning.json</c>，加载时先读环境变量做默认值，
/// 文件里存在的字段再覆盖——即优先级 <c>文件 &gt; 环境变量 &gt; 内置默认</c>。
/// </para>
/// </summary>
public sealed class NavigationTuning
{
    /// <summary>进程内唯一实例；UI 改它就等于改运行时行为（读取方都从这里取）。</summary>
    public static NavigationTuning Current { get; } = new();

    /// <summary>全景来源：light / heavy / auto。</summary>
    public string PanoramaMode { get; set; } = Env("AZUR_PANORAMA", "light");

    /// <summary>轻型（高度场）重建间隔，毫秒。</summary>
    public long LightRefreshMs { get; set; } = EnvLong("AZUR_PANO_REFRESH_MS", 2000);

    /// <summary>重型（三角网）重建间隔，毫秒。</summary>
    public long HeavyRefreshMs { get; set; } = EnvLong("AZUR_PANO_HEAVY_MS", 6000);

    /// <summary>低频自检间隔，毫秒；≤0 关闭。</summary>
    public long SelfCheckMs { get; set; } = EnvLong("AZUR_PANO_SELFCHECK_MS", 30000);

    /// <summary>异常后是否临时升级重型。</summary>
    public bool EscalateEnabled { get; set; } = EnvFlag("AZUR_PANO_ESCALATE", true);

    /// <summary>升级后的重型窗口，毫秒。</summary>
    public long EscalateWindowMs { get; set; } = EnvLong("AZUR_PANO_ESCALATE_MS", 20000);

    /// <summary>两次升级之间的冷却，毫秒。</summary>
    public long EscalateCooldownMs { get; set; } = EnvLong("AZUR_PANO_COOLDOWN_MS", 15000);

    /// <summary>换载具（T）后暂停积分的时长，毫秒。</summary>
    public long MountPauseMs { get; set; } = EnvLong("AZUR_MOUNT_PAUSE_MS", 2200);

    /// <summary>定位配准方式：terrain = 地形相关 + 天际线精修（默认）；minimap = 只信小地图，跳过天际线（省 CPU）。</summary>
    public string LocateMatcher { get; set; } = Env("AZUR_LOCATE_MATCHER", "ai");

    /// <summary>高度识别精度：fast=内置 2 m 高度场；high=优先用模型包里的 1 m 高度场（没装则回落 fast）。</summary>
    public string DepthModel { get; set; } = Env("AZUR_DEPTH_MODEL", "vits");

    /// <summary>帧间特征模型：orb（内置）/ xfeat / superpoint / loftr / dinov2；ONNX 缺失时回落 orb。</summary>
    public string FeatureModel { get; set; } = Env("AZUR_FEATURE_MODEL", "xfeat");

    public string HeightQuality { get; set; } = Env("AZUR_HEIGHT_QUALITY", "high");

    /// <summary>3D 地图：auto = 跟随当前识别到的地图；否则是具体地图 id（200000 / 100000 / 101000 / 701001）。</summary>
    public string Map3DLoad { get; set; } = Env("AZUR_MAP3D_LOAD", "auto");

    /// <summary>3D 地图视角跟随：0 = 固定正北朝上，1 = 完全跟随摄像头朝向。</summary>
    public double ViewYawFollow { get; set; } = EnvDouble("AZUR_MAP3D_YAW_FOLLOW", 0.7);

    /// <summary>3D 地图俯仰倾角：0 = 纯俯视，1 = 贴身斜视。</summary>
    public double ViewPitchTilt { get; set; } = EnvDouble("AZUR_MAP3D_PITCH_TILT", 0.55);

    /// <summary>3D 视图固定缩放（1 = 默认 180 m 视距），滚轮调完会写回配置。</summary>
    public double Map3DZoom { get; set; } = EnvDouble("AZUR_MAP3D_ZOOM", 1.0);

    /// <summary>3D 浮窗是否打开（默认关闭；界面切换后落盘）。</summary>
    public bool Overlay3DOpen { get; set; } = EnvFlag("AZUR_MAP3D_OPEN", false);

    /// <summary>3D 浮窗位置/大小（0 = 用默认位置）。</summary>
    public double Overlay3DLeft { get; set; }
    public double Overlay3DTop { get; set; }
    public double Overlay3DWidth { get; set; }
    public double Overlay3DHeight { get; set; }

    /// <summary>调参文件路径；<c>AZUR_NAV_TUNING</c> 可覆盖（自检/便携部署用）。</summary>
    public static string ConfigPath =>
        Environment.GetEnvironmentVariable("AZUR_NAV_TUNING") is { Length: > 0 } p
            ? Path.GetFullPath(p)
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AzurAssistant", "nav-tuning.json");

    private static string FilePath => ConfigPath;

    /// <summary>从磁盘覆盖（缺文件/坏文件都静默用默认值，不影响启动）。</summary>
    public void Load()
    {
        try
        {
            var path = FilePath;
            if (!File.Exists(path)) return;
            var dto = JsonSerializer.Deserialize<Dto>(File.ReadAllText(path));
            if (dto is null) return;
            if (!string.IsNullOrWhiteSpace(dto.PanoramaMode)) PanoramaMode = dto.PanoramaMode!.Trim().ToLowerInvariant();
            if (dto.LightRefreshMs > 0) LightRefreshMs = dto.LightRefreshMs;
            if (dto.HeavyRefreshMs > 0) HeavyRefreshMs = dto.HeavyRefreshMs;
            if (dto.SelfCheckMs is { } sc) SelfCheckMs = sc;
            if (dto.EscalateEnabled is { } esc) EscalateEnabled = esc;
            if (dto.EscalateWindowMs > 0) EscalateWindowMs = dto.EscalateWindowMs;
            if (dto.EscalateCooldownMs > 0) EscalateCooldownMs = dto.EscalateCooldownMs;
            if (dto.MountPauseMs >= 0 && dto.MountPauseMs is not null) MountPauseMs = dto.MountPauseMs!.Value;
            if (!string.IsNullOrWhiteSpace(dto.LocateMatcher)) LocateMatcher = dto.LocateMatcher!.Trim().ToLowerInvariant();
            if (!string.IsNullOrWhiteSpace(dto.FeatureModel)) FeatureModel = dto.FeatureModel!.Trim().ToLowerInvariant();
            if (!string.IsNullOrWhiteSpace(dto.HeightQuality)) HeightQuality = dto.HeightQuality!.Trim().ToLowerInvariant() == "fast" ? "fast" : "high";
            if (!string.IsNullOrWhiteSpace(dto.Map3DLoad)) Map3DLoad = dto.Map3DLoad!.Trim().ToLowerInvariant();
            if (dto.ViewYawFollow is { } yf) ViewYawFollow = Clamp01(yf);
            if (dto.ViewPitchTilt is { } pt) ViewPitchTilt = Clamp01(pt);
            if (dto.Map3DZoom is { } mz && double.IsFinite(mz)) Map3DZoom = Math.Clamp(mz, 0.4, 3.0);
            if (dto.Overlay3DOpen is { } op) Overlay3DOpen = op;
            if (dto.Overlay3DWidth > 0) Overlay3DWidth = dto.Overlay3DWidth;
            if (dto.Overlay3DHeight > 0) Overlay3DHeight = dto.Overlay3DHeight;
            Overlay3DLeft = dto.Overlay3DLeft;
            Overlay3DTop = dto.Overlay3DTop;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // 调参文件坏了不该影响主流程：保持内置/环境变量默认
        }
    }

    /// <summary>写盘；失败返回错误信息（由调用方展示，不吞异常）。</summary>
    public string? Save()
    {
        try
        {
            var path = FilePath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var json = JsonSerializer.Serialize(new Dto
            {
                PanoramaMode = PanoramaMode,
                LightRefreshMs = LightRefreshMs,
                HeavyRefreshMs = HeavyRefreshMs,
                SelfCheckMs = SelfCheckMs,
                EscalateEnabled = EscalateEnabled,
                EscalateWindowMs = EscalateWindowMs,
                EscalateCooldownMs = EscalateCooldownMs,
                MountPauseMs = MountPauseMs,
                LocateMatcher = LocateMatcher,
                DepthModel = DepthModel,
                FeatureModel = FeatureModel,
                HeightQuality = HeightQuality,
                Map3DLoad = Map3DLoad,
                ViewYawFollow = ViewYawFollow,
                ViewPitchTilt = ViewPitchTilt,
                Map3DZoom = Map3DZoom,
                Overlay3DOpen = Overlay3DOpen,
                Overlay3DLeft = Overlay3DLeft,
                Overlay3DTop = Overlay3DTop,
                Overlay3DWidth = Overlay3DWidth,
                Overlay3DHeight = Overlay3DHeight,
            }, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(path, json);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"调参保存失败：{ex.Message}";
        }
    }

    private static string Env(string name, string fallback) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v.Trim().ToLowerInvariant() : fallback;

    private static long EnvLong(string name, long fallback) =>
        long.TryParse(Environment.GetEnvironmentVariable(name), out var v) && v > 0 ? v : fallback;

    private static double EnvDouble(string name, double fallback) =>
        double.TryParse(Environment.GetEnvironmentVariable(name), out var v) ? Clamp01(v) : fallback;

    /// <summary>把滑块值夹到 0..1，避免坏配置把视角翻过去。</summary>
    public static double Clamp01(double v) => double.IsNaN(v) ? 0.0 : Math.Clamp(v, 0.0, 1.0);

    private static bool EnvFlag(string name, bool fallback) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } v
            ? v.Trim().ToLowerInvariant() is "1" or "true" or "on" or "yes"
            : fallback;

    /// <summary>落盘用的扁平 DTO（字段可空表示“文件里没写”，区分 0 和缺省）。</summary>
    private sealed class Dto
    {
        public string? PanoramaMode { get; set; }
        public long LightRefreshMs { get; set; }
        public long HeavyRefreshMs { get; set; }
        public long? SelfCheckMs { get; set; }
        public bool? EscalateEnabled { get; set; }
        public long EscalateWindowMs { get; set; }
        public long EscalateCooldownMs { get; set; }
        public long? MountPauseMs { get; set; }
        public string? LocateMatcher { get; set; }

        public string? DepthModel { get; set; }
        public string? FeatureModel { get; set; }

        public string? HeightQuality { get; set; }
        public string? Map3DLoad { get; set; }
        public double? ViewYawFollow { get; set; }
        public double? ViewPitchTilt { get; set; }
        public double? Map3DZoom { get; set; }
        public bool? Overlay3DOpen { get; set; }
        public double Overlay3DLeft { get; set; }
        public double Overlay3DTop { get; set; }
        public double Overlay3DWidth { get; set; }
        public double Overlay3DHeight { get; set; }
    }
}
