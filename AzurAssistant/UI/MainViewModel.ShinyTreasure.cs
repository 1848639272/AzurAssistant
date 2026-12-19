using System.Globalization;
using AzurAssistant.Features.HomeCenter;

namespace AzurAssistant.UI;

/// <summary>家园中枢「闪亮奇珍」商店自动购买配置：一级开关，下挂折扣单选、刷新周期多选、家园币余额阈值。</summary>
public sealed partial class MainViewModel
{
    public bool HomeShinyTreasure
    {
        get => Settings.HomeShinyTreasure;
        set => SaveSettings(Settings with { HomeShinyTreasure = value });
    }

    private void SetHomeShinyDiscount(int discount)
    {
        if (Settings.HomeShinyDiscount == discount) return;
        SaveSettings(Settings with { HomeShinyDiscount = discount });
    }

    public bool HomeShinyDiscountAny
    {
        get => Settings.HomeShinyDiscount == ShinyTreasurePreferences.AnyDiscount;
        set { if (value) SetHomeShinyDiscount(ShinyTreasurePreferences.AnyDiscount); }
    }

    public bool HomeShinyDiscount90
    {
        get => Settings.HomeShinyDiscount == 90;
        set { if (value) SetHomeShinyDiscount(90); }
    }

    public bool HomeShinyDiscount85
    {
        get => Settings.HomeShinyDiscount == 85;
        set { if (value) SetHomeShinyDiscount(85); }
    }

    public bool HomeShinyDiscount70
    {
        get => Settings.HomeShinyDiscount == 70;
        set { if (value) SetHomeShinyDiscount(70); }
    }

    public bool HomeShinyDiscount60
    {
        get => Settings.HomeShinyDiscount == 60;
        set { if (value) SetHomeShinyDiscount(60); }
    }

    public bool HomeShinyDiscount50
    {
        get => Settings.HomeShinyDiscount == 50;
        set { if (value) SetHomeShinyDiscount(50); }
    }

    public bool HomeShinyDiscount40
    {
        get => Settings.HomeShinyDiscount == 40;
        set { if (value) SetHomeShinyDiscount(40); }
    }

    public bool HomeShinyCycleDaily
    {
        get => ShinyTreasurePreferences.Cycles(Settings.HomeShinyCycles).Contains(ShinyTreasurePreferences.CycleDaily);
        set => SetHomeShinyCycle(ShinyTreasurePreferences.CycleDaily, value);
    }

    public bool HomeShinyCycleWeekly
    {
        get => ShinyTreasurePreferences.Cycles(Settings.HomeShinyCycles).Contains(ShinyTreasurePreferences.CycleWeekly);
        set => SetHomeShinyCycle(ShinyTreasurePreferences.CycleWeekly, value);
    }

    public bool HomeShinyCyclePermanent
    {
        get => ShinyTreasurePreferences.Cycles(Settings.HomeShinyCycles).Contains(ShinyTreasurePreferences.CyclePermanent);
        set => SetHomeShinyCycle(ShinyTreasurePreferences.CyclePermanent, value);
    }

    public bool HomeShinyCyclePeriod
    {
        get => ShinyTreasurePreferences.Cycles(Settings.HomeShinyCycles).Contains(ShinyTreasurePreferences.CyclePeriod);
        set => SetHomeShinyCycle(ShinyTreasurePreferences.CyclePeriod, value);
    }

    private void SetHomeShinyCycle(string cycle, bool selected)
    {
        var current = ShinyTreasurePreferences.Cycles(Settings.HomeShinyCycles).ToHashSet(StringComparer.Ordinal);
        if (selected) current.Add(cycle); else current.Remove(cycle);
        var next = ShinyTreasurePreferences.Cycles(current);
        if (ShinyTreasurePreferences.Cycles(Settings.HomeShinyCycles).SequenceEqual(next)) return;
        SaveSettings(Settings with { HomeShinyCycles = next });
    }

    public string HomeShinyBalanceText
    {
        get => Settings.HomeShinyBalanceThreshold.ToString(CultureInfo.InvariantCulture);
        set
        {
            var text = (value ?? "").Trim();
            if (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var threshold)
                && threshold is >= 0 and <= ShinyTreasurePreferences.MaxBalanceThreshold
                && threshold != Settings.HomeShinyBalanceThreshold)
                SaveSettings(Settings with { HomeShinyBalanceThreshold = threshold });
            // 空值、小数、越界或其他非法输入不保存；通知刷新后回退为上次已保存的阈值。
            Notify(nameof(HomeShinyBalanceText));
        }
    }
}
