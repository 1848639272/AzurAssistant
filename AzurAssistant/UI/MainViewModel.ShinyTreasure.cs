using System.Globalization;
using AzurAssistant.Features.HomeCenter;
using AzurAssistant.Runtime;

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

    public bool HomeShinyCycleMonthly
    {
        get => ShinyTreasurePreferences.Cycles(Settings.HomeShinyCycles).Contains(ShinyTreasurePreferences.CycleMonthly);
        set => SetHomeShinyCycle(ShinyTreasurePreferences.CycleMonthly, value);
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

    private string? _homeShinyBalanceText;
    private string? _homeShinyBalanceError;

    /// <summary>
    /// 输入框显示的是草稿：合法（0–100000000 的整数）才写入设置；非法时保持上一次已保存值，
    /// 草稿留在框里并在下方红字提示（与「关闭前等待时间」同款口径，不静默截断、不悄悄回填）。
    /// </summary>
    public string HomeShinyBalanceText
    {
        get => _homeShinyBalanceText ?? Settings.HomeShinyBalanceThreshold.ToString(CultureInfo.InvariantCulture);
        set
        {
            var draft = value ?? "";
            _homeShinyBalanceText = draft;
            if (ShinyTreasurePreferences.TryParseBalanceThreshold(draft, out var threshold))
            {
                HomeShinyBalanceError = null;
                SaveSettings(Settings with { HomeShinyBalanceThreshold = threshold });
            }
            else
            {
                HomeShinyBalanceError = $"家园币余额阈值只接受 {ShinyTreasurePreferences.MinBalanceThreshold}–"
                    + $"{ShinyTreasurePreferences.MaxBalanceThreshold} 的整数；当前输入「{draft}」未保存，仍用上次值 "
                    + $"{Settings.HomeShinyBalanceThreshold}。" + HomeShinyBalanceInput.Hint;
                log?.Write($"闪亮奇珍余额阈值输入被拦截：原值「{draft}」，采用值={Settings.HomeShinyBalanceThreshold}（保持上次已保存值）",
                    LogLevel.Warning);
            }
            Notify(nameof(HomeShinyBalanceText));
            Notify(nameof(HomeShinyBalanceError));
            Notify(nameof(HasHomeShinyBalanceError));
        }
    }

    /// <summary>当前实际生效（已保存）的阈值：测试与日志用，输入框显示的是草稿。</summary>
    public int HomeShinyBalanceThreshold => Settings.HomeShinyBalanceThreshold;

    public string? HomeShinyBalanceError
    {
        get => _homeShinyBalanceError;
        private set
        {
            if (_homeShinyBalanceError == value) return;
            _homeShinyBalanceError = value;
            Notify(nameof(HomeShinyBalanceError));
            Notify(nameof(HasHomeShinyBalanceError));
        }
    }

    public bool HasHomeShinyBalanceError => _homeShinyBalanceError is not null;

    /// <summary>
    /// 键入/粘贴里出现非数字（含「万」、小数点、负号、空格等）时的即时提示。
    /// 键入不再吞字（吞掉「万」会把「100万」静默变成 100 存进去），
    /// 粘贴仍整段拒绝；两条路径共用 <see cref="HomeShinyBalanceInput.Hint"/> 一句话。
    /// </summary>
    public void ReportHomeShinyBalanceNonDigitInput()
    {
        HomeShinyBalanceError = HomeShinyBalanceInput.Hint
            + $"（未保存，仍用上次值 {Settings.HomeShinyBalanceThreshold}）";
        log?.Write("闪亮奇珍余额阈值输入含非数字：已给出提示且不写入；"
            + $"采用值={Settings.HomeShinyBalanceThreshold}（保持上次已保存值）", LogLevel.Warning);
    }
}
