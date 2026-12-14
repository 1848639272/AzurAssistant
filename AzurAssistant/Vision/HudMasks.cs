using System.Collections.Generic;
using OpenCvSharp;

namespace AzurAssistant.Vision;

/// <summary>
/// 固定 HUD 掩码：按画面尺寸等比给出的界面区域，天际线提取时整列停用。
/// <para>坐标是相对画面的比例，随分辨率等比缩放；版式来源是实机截图归纳（左上小地图、
/// 右上功能图标、右侧队伍/技能面板、左侧任务列、底部状态栏）。</para>
/// </summary>
public static class HudMasks
{
    /// <summary>(x 比例, y 比例, 宽比例, 高比例)。</summary>
    public static readonly (double X, double Y, double W, double H)[] Fractions =
    {
        (0.00, 0.00, 0.15, 0.20),   // 左上：小地图
        (0.62, 0.00, 0.38, 0.13),   // 右上：功能图标行
        (0.85, 0.13, 0.15, 0.65),   // 右侧：队伍/技能面板
        (0.00, 0.18, 0.18, 0.45),   // 左侧：任务追踪列
        (0.00, 0.82, 1.00, 0.18),   // 底部：状态栏
    };

    /// <summary>按画面尺寸生成掩码矩形。</summary>
    public static List<Rect> ForFrame(int width, int height)
    {
        var list = new List<Rect>(Fractions.Length);
        foreach (var (x, y, w, h) in Fractions)
        {
            list.Add(new Rect((int)(x * width), (int)(y * height),
                (int)(w * width), (int)(h * height)));
        }
        return list;
    }
}
