using AzurAssistant.Contracts;

namespace AzurAssistant.Features.BossFarm;

/// <summary>
/// 界面坐标换算：Boss 面板/SKIP/世界地图按钮这些坐标都是按 1920×1080 客户区量的，
/// 云端串流或其他分辨率下必须按实际画面尺寸等比缩放，否则会点偏。
/// </summary>
public static class BossUiScale
{
    public const int ReferenceWidth = 1920;
    public const int ReferenceHeight = 1080;

    public static ClientPoint Of(BossFarmPoint2 point, FrameSnapshot frame) => Of(new ClientPoint((int)point.X, (int)point.Y), frame);
    public static ClientPoint Of(ClientPoint point, FrameSnapshot frame)
    {
        if (frame.Width <= 0 || frame.Height <= 0) return point;
        if (frame.Width == ReferenceWidth && frame.Height == ReferenceHeight) return point;
        return new ClientPoint(
            (int)Math.Round(point.X * frame.Width / (double)ReferenceWidth),
            (int)Math.Round(point.Y * frame.Height / (double)ReferenceHeight));
    }
}
