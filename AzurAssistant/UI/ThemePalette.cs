using System.Windows;
using System.Windows.Media;

namespace AzurAssistant.UI;

/// <summary>Window-scoped semantic colors shared by the production UI and independent WPF hosts.</summary>
public sealed class ThemePalette : ResourceDictionary
{
    public ThemePalette() : this(false) { }

    private ThemePalette(bool dark)
    {
        AddBrush("WindowBackground", dark ? "#101315" : "#F6F8FA");
        AddBrush("SidebarBackground", dark ? "#161B1E" : "#EFF3F5");
        AddBrush("CardBackground", dark ? "#1B2226" : "#FFFFFF");
        AddBrush("TileBackground", dark ? "#222C31" : "#F7FAFA");
        AddBrush("InputBackground", dark ? "#141C20" : "#FFFFFF");
        AddBrush("BorderBrush", dark ? "#35434A" : "#E1E7EB");
        AddBrush("InputBorderBrush", dark ? "#60757F" : "#B5C7CA");
        AddBrush("DividerBrush", dark ? "#35434A" : "#E2ECEB");
        AddBrush("Ink", dark ? "#E8EEF1" : "#243544");
        AddBrush("Muted", dark ? "#ADBDC5" : "#768591");
        AddBrush("Subtle", dark ? "#98AAB4" : "#86959E");
        AddBrush("Accent", dark ? "#62D2C2" : "#178C84");
        AddBrush("AccentForeground", dark ? "#102824" : "#FFFFFF");
        AddBrush("NavigationInk", dark ? "#BDCCD2" : "#667B86");
        AddBrush("NavigationSelectedInk", dark ? "#8BE4D7" : "#16776F");
        AddBrush("HoverBackground", dark ? "#2C3D43" : "#E4EEEF");
        AddBrush("SelectedBackground", dark ? "#234740" : "#DCEDEB");
        AddBrush("HandleInk", dark ? "#A1B5BF" : "#82959D");
        AddBrush("WarningInk", dark ? "#F3B679" : "#B06F40");
        AddBrush("SuccessInk", dark ? "#68D6AE" : "#1C9C84");
        AddBrush("InactiveInk", dark ? "#91A0A8" : "#A6B1B9");
        AddBrush("DropIndicatorBrush", dark ? "#77D0BD" : "#5D9B90");
        AddBrush("MascotBackground", dark ? "#254238" : "#E0F0E9");
        AddBrush("MascotHoverBackground", dark ? "#305544" : "#D3EADD");
        AddBrush("MascotPressedBackground", dark ? "#3B6751" : "#C4DFD0");
        AddBrush("MascotBorderBrush", dark ? "#4C715D" : "#C7DFD3");
        AddBrush("PreviewBackground", dark ? "#0C1216" : "#172733");
        AddBrush("PreviewInk", dark ? "#C3D3DC" : "#A6B8C1");
        AddBrush("PreviewMuted", dark ? "#93ABB8" : "#718995");
        // 抽卡分析页（移植自 AP-Url）：金色强调与出金条配色随深浅主题切换。
        AddBrush("GachaAccent", dark ? "#F2C46D" : "#A9761B");
        AddBrush("GachaAccentForeground", dark ? "#2A1F06" : "#FFFFFF");
        AddBrush("GachaHeroStart", dark ? "#2A3C42" : "#E7F1EF");
        AddBrush("GachaHeroEnd", dark ? "#1B2226" : "#FFFFFF");
        AddBrush("GachaHeroBorder", dark ? "#7A6742" : "#D8C79C");
        AddBrush("GachaGood", dark ? "#44BF83" : "#1F9D67");
        AddBrush("GachaEven", dark ? "#EDBD46" : "#C08A1E");
        AddBrush("GachaBad", dark ? "#EF6268" : "#D14B52");
        AddBrush("GachaExpected", dark ? "#B5A0EE" : "#7C63C9");
        AddBrush("GachaAvatar", dark ? "#3B4A4F" : "#EFE3D9");
        AddBrush("GachaAvatarBorder", dark ? "#7E8F95" : "#C9AE94");
        AddBrush("GachaBadge", dark ? "#10181A" : "#FFFFFF");
        AddBrush("GachaBadgeInk", dark ? "#E8EEF1" : "#243544");
        // 顶部评级卡渐变使用 Color 资源（GradientStop.Color 需要 Color 而不是 Brush）。
        AddColor("GachaHeroStartColor", dark ? "#2A3C42" : "#E7F1EF");
        AddColor("GachaHeroEndColor", dark ? "#1B2226" : "#FFFFFF");
    }

    public static ResourceDictionary Create(bool dark) => new ThemePalette(dark);

    public static void Apply(FrameworkElement scope, bool dark)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var palette = Create(dark);
        foreach (var key in palette.Keys)
            scope.Resources[key] = palette[key];
    }

    private void AddColor(string key, string color) => Add(key, (Color)ColorConverter.ConvertFromString(color));

    private void AddBrush(string key, string color)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        brush.Freeze();
        Add(key, brush);
    }
}
