using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace AzurAssistant.Features.BossFarm;

/// <summary>
/// 走位实测常量。这些数只能在你机器上量出来，猜不出来：
/// 鼠标灵敏度（度/像素）、它的正负号、飞行速度、画面箭头与真实运动方向的夹角。
/// 标定一次写进 <c>assets/boss/walk.json</c>（用户数据，升级不覆盖），之后走位就按这些数算，
/// 不再用任何启发式。
/// </summary>
public sealed record BossWalkProfile(
    int SchemaVersion,
    double MouseDegreesPerPixel,
    int MouseSign,
    double ArrowOffsetDegrees,
    double FlightSpeedPixelsPerSecond,
    bool MountWorks,
    bool TakeOffWorks,
    bool BoostWorks,
    string MeasuredAt)
{
    public const int CurrentSchema = 1;

    public static string DirectoryPath => Path.Combine(AppContext.BaseDirectory, "assets", "boss");
    public static string FilePath => Path.Combine(DirectoryPath, "walk.json");

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly JsonSerializerOptions WriteJson =
        new(Json) { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>标定里拿不到的项按保守默认值兜底，并标记为"未标定"。</summary>
    public static BossWalkProfile Default => new(CurrentSchema, .07, 1, 0, 0, false, false, false, "");

    public bool IsCalibrated => SchemaVersion == CurrentSchema && MouseDegreesPerPixel > .005 && MeasuredAt.Length > 0;

    public static BossWalkProfile Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return Default;
            var profile = JsonSerializer.Deserialize<BossWalkProfile>(File.ReadAllText(FilePath), Json);
            return profile is null || profile.SchemaVersion != CurrentSchema ? Default : profile;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return Default;
        }
    }

    public void Save()
    {
        Directory.CreateDirectory(DirectoryPath);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this, WriteJson));
    }

    /// <summary>开始减速的距离：按飞行速度换算，大约留 1.5 秒的余量（标定不到就给 70）。</summary>
    public double BrakeDistance => FlightSpeedPixelsPerSecond > 5
        ? Math.Clamp(FlightSpeedPixelsPerSecond * 1.5, 40, 200)
        : 70;

    /// <summary>到达半径：按飞行速度换算成一帧之内的位移量级，避免"穿过目标还不算到"。</summary>
    public double ArrivalRadius => FlightSpeedPixelsPerSecond > 5
        ? Math.Clamp(FlightSpeedPixelsPerSecond * .35, 8, 40)
        : 10;

    /// <summary>按下 W 之后真实运动方向 = 画面朝向箭头换算出的方向 + 这个偏移（标定得到）。</summary>
    public double ArrowToMotion(double arrowHeading) => arrowHeading + ArrowOffsetDegrees;

    /// <summary>把角度误差换算成鼠标增量。</summary>
    public int SteerDelta(double errorDegrees) =>
        Math.Clamp((int)Math.Round(errorDegrees / Math.Max(.005, MouseDegreesPerPixel) * .7 * Math.Sign(MouseSign)),
            -240, 240);
}
