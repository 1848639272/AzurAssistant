using System;

namespace AzurAssistant.Game.Navigation;

/// <summary>
/// 键鼠积分里程计：把注入的转向/前进/升降输入积分成连续位姿估计。
///
/// 用途：视觉定位（小地图配准、天际线求解）按可调频率降频运行时，用它维持
/// 帧级连续位置；视觉定位成功时 <see cref="Reset"/> 校准，清除积分漂移。
///
/// 坐标约定（与 visual-locator / heightfield / SkylineSolver 一致）：
///   x 东、z 北、y 上；方位 heading 度，0 = 北(+z)、90 = 东(+x)，顺时针为正。
///   位移反推：Δx = d·sin(heading)，Δz = d·cos(heading)。
///   （整合到 AzurAssistant 的地图像素坐标 + Bearing 约定时，在接线层换算。）
///
/// 纯数学、零依赖，可独立单测。
/// </summary>
public sealed class InputOdometry
{
    /// <summary>平面位置 x（东，世界米）。</summary>
    public double X { get; private set; }
    /// <summary>平面位置 z（北，世界米）。</summary>
    public double Z { get; private set; }
    /// <summary>方位（度，0=北，顺时针正）。</summary>
    public double Heading { get; private set; }
    /// <summary>高度（米，开环积分）。</summary>
    public double Height { get; private set; }
    /// <summary>俯仰（度，正=抬头）。飞行/滑翔时前进方向跟着它走，走路时只用于记录。</summary>
    public double Pitch { get; private set; }
    /// <summary>
    /// 是否在空中（飞行/滑翔）。**近似**：
    /// - 地面（走路/跑步/骑马）：前进走水平面，只吃 yaw，镜头抬头不影响位移；
    /// - 空中（飞行/滑翔）：前进沿**视线方向**，含俯仰分量（抬头往前飞就爬升）。
    /// 已知不足：真实游戏里飞行还受惯性/滑翔角/上升键叠加影响，这里只做一阶近似，
    /// 长时间飞行会有累积误差，需要靠天际线 h 与视觉锚点回拉。
    /// </summary>
    public bool Airborne { get; set; }
    /// <summary>
    /// 暂停积分：换载具、加载等窗口里游戏会吞掉输入（按了 W 但角色不动），
    /// 若照常积分就会凭空多走一段。暂停期间 <see cref="Turn"/>/<see cref="Advance"/>
    /// 等全部 no-op，增量由调用方直接丢弃，恢复后靠视觉锚点归位。
    /// 注：窗口长度是**经验的**（默认 2.2s），不同机器/网络会变，见 AZUR_MOUNT_PAUSE_MS。
    /// </summary>
    public bool Paused { get; set; }

    /// <summary>前进速度（米/秒），可按坐骑/步行标定。</summary>
    public double ForwardSpeedMps { get; set; } = 8.0;
    /// <summary>上升速度（米/秒）。</summary>
    public double ClimbSpeedMps { get; set; } = 3.0;
    /// <summary>下降速度（米/秒）。</summary>
    public double DescendSpeedMps { get; set; } = 4.0;

    /// <summary>是否已有基准（Reset 后为 true）。</summary>
    public bool HasFix { get; private set; }

    /// <summary>用视觉定位结果重置基准，清除积分漂移。</summary>
    public void Reset(double x, double z, double heading, double? height = null)
    {
        X = x; Z = z; Heading = Normalize(heading);
        if (height is { } h) Height = h;
        HasFix = true;
    }

    /// <summary>俯仰增量（度）。正 = 抬头；夹在 ±89°。</summary>
    public void TurnPitch(double degrees)
    {
        if (!HasFix || Paused) return;
        Pitch = Math.Clamp(Pitch + degrees, -89.0, 89.0);
    }

    /// <summary>转向：heading 增量（度）。正 = 顺时针。</summary>
    public void Turn(double degrees)
    {
        if (!HasFix || Paused) return;
        Heading = Normalize(Heading + degrees);
    }

    /// <summary>前进 dt 秒（沿当前方位位移）。</summary>
    public void Advance(double dtSeconds) => Advance(dtSeconds, 1);

    /// <summary>前进（<paramref name="sign"/> = +1）或后退（−1）dt 秒。</summary>
    public void Advance(double dtSeconds, int sign)
    {
        if (!HasFix || Paused || dtSeconds <= 0 || sign == 0) return;
        var d = ForwardSpeedMps * dtSeconds * Math.Sign(sign);
        var rad = Heading * (Math.PI / 180.0);
        if (Airborne)
        {
            // 飞行/滑翔：位移沿视线方向（含俯仰），镜头朝上按前进就是往斜上方飞
            var p = Pitch * (Math.PI / 180.0);
            X += d * Math.Sin(rad) * Math.Cos(p);
            Z += d * Math.Cos(rad) * Math.Cos(p);
            Height += d * Math.Sin(p);
            return;
        }
        X += d * Math.Sin(rad);
        Z += d * Math.Cos(rad);
    }

    /// <summary>
    /// 侧移 dt 秒（<paramref name="sign"/> = +1 向右、−1 向左）——游戏里 A/D 是横移而不是转向。
    /// </summary>
    public void Strafe(double dtSeconds, int sign)
    {
        if (!HasFix || Paused || dtSeconds <= 0 || sign == 0) return;
        var d = ForwardSpeedMps * dtSeconds * Math.Sign(sign);
        var rad = (Heading + 90.0) * (Math.PI / 180.0);
        X += d * Math.Sin(rad);
        Z += d * Math.Cos(rad);
    }

    /// <summary>上升 dt 秒。</summary>
    public void Climb(double dtSeconds)
    {
        if (!HasFix || Paused || dtSeconds <= 0) return;
        Height += ClimbSpeedMps * dtSeconds;
    }

    /// <summary>下降 dt 秒。</summary>
    public void Descend(double dtSeconds)
    {
        if (!HasFix || Paused || dtSeconds <= 0) return;
        Height -= DescendSpeedMps * dtSeconds;
    }

    public (double X, double Z, double Heading, double Height) Pose => (X, Z, Heading, Height);

    private static double Normalize(double deg)
    {
        deg %= 360.0;
        if (deg < 0) deg += 360.0;
        return deg;
    }
}
