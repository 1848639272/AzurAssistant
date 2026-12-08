using AzurAssistant.Features.KiboFarm;

namespace AzurAssistant.UI;

/// <summary>星临图志速刷的界面入口：起止面与栏位、每只轮次，以及启动与停止。</summary>
public sealed partial class MainViewModel
{
    public int KiboStartPage
    {
        get => Settings.KiboStartPage;
        set => SaveSettings(Settings with { KiboStartPage = value });
    }

    public int KiboStartSlot
    {
        get => Settings.KiboStartSlot;
        set => SaveSettings(Settings with { KiboStartSlot = value });
    }

    public int KiboEndPage
    {
        get => Settings.KiboEndPage;
        set => SaveSettings(Settings with { KiboEndPage = value });
    }

    public int KiboEndSlot
    {
        get => Settings.KiboEndSlot;
        set => SaveSettings(Settings with { KiboEndSlot = value });
    }

    public int KiboRounds
    {
        get => Settings.KiboRounds;
        set => SaveSettings(Settings with { KiboRounds = value });
    }

    public string KiboMessage { get; private set; } = "从大世界开始：会自动走到塑流圆影 I 并逐组替换上阵。";

    public bool CanRunKiboFarm => automation is not null && !automation.IsBusy;

    private void SetKiboMessage(string message)
    {
        KiboMessage = message;
        Notify(nameof(KiboMessage));
        Notify(nameof(CanRunKiboFarm));
    }

    /// <summary>启动速刷；参数非法时把原因写回界面。</summary>
    public void RunKiboFarm()
    {
        if (KiboFarmPlan.Validate(KiboStartPage, KiboStartSlot, KiboEndPage, KiboEndSlot, KiboRounds) is { } error)
        {
            SetKiboMessage(error);
            return;
        }
        SetKiboMessage(automation?.StartKiboFarm() == true ? "正在运行星临图志速刷。" : "无法启动速刷，请先停止其它任务。");
    }

    public void StopKiboFarm()
    {
        if (automation?.StopAsync() is { } stop)
        {
            _ = stop;
            SetKiboMessage("已请求停止。");
        }
    }
}
