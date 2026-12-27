using System.Globalization;
using AzurAssistant.Contracts;
using AzurAssistant.Features.KiboFarm;
using AzurAssistant.Runtime;

namespace AzurAssistant.UI;

/// <summary>
/// 星临图志速刷的界面入口：起止奇波小屋与栏位、每组轮次，以及启动与停止。
/// 输入框用字符串承载，只有整串都是数字且落在合法区间时才写回设置，
/// 否则只提示不保存，并禁止启动。
/// </summary>
public sealed partial class MainViewModel
{
    private string _kiboInputError = "";
    private string? _kiboStartPageText;
    private string? _kiboStartSlotText;
    private string? _kiboEndPageText;
    private string? _kiboEndSlotText;
    private string? _kiboRoundsText;

    public string KiboStartPageText
    {
        get => _kiboStartPageText ??= Settings.KiboStartPage.ToString(CultureInfo.InvariantCulture);
        set => SetKiboNumber(ref _kiboStartPageText, nameof(KiboStartPageText), value, "起始奇波小屋号",
            1, KiboFarmPlan.MaxPage, current => Settings with { KiboStartPage = current });
    }

    public string KiboStartSlotText
    {
        get => _kiboStartSlotText ??= Settings.KiboStartSlot.ToString(CultureInfo.InvariantCulture);
        set => SetKiboNumber(ref _kiboStartSlotText, nameof(KiboStartSlotText), value, "起始栏位",
            1, KiboFarmPlan.SlotsPerPage, current => Settings with { KiboStartSlot = current });
    }

    public string KiboEndPageText
    {
        get => _kiboEndPageText ??= Settings.KiboEndPage.ToString(CultureInfo.InvariantCulture);
        set => SetKiboNumber(ref _kiboEndPageText, nameof(KiboEndPageText), value, "结束奇波小屋号",
            1, KiboFarmPlan.MaxPage, current => Settings with { KiboEndPage = current });
    }

    public string KiboEndSlotText
    {
        get => _kiboEndSlotText ??= Settings.KiboEndSlot.ToString(CultureInfo.InvariantCulture);
        set => SetKiboNumber(ref _kiboEndSlotText, nameof(KiboEndSlotText), value, "结束栏位",
            1, KiboFarmPlan.SlotsPerPage, current => Settings with { KiboEndSlot = current });
    }

    public string KiboRoundsText
    {
        get => _kiboRoundsText ??= Settings.KiboRounds.ToString(CultureInfo.InvariantCulture);
        set => SetKiboNumber(ref _kiboRoundsText, nameof(KiboRoundsText), value, "每组轮次",
            KiboFarmPlan.MinRounds, KiboFarmPlan.MaxRounds, current => Settings with { KiboRounds = current });
    }

    public bool KiboAtlasFilterEnabled
    {
        get => Settings.KiboAtlasFilterEnabled;
        set
        {
            if (Settings.KiboAtlasFilterEnabled == value) return;
            SaveSettings(Settings with { KiboAtlasFilterEnabled = value });
            Notify();
        }
    }

    /// <summary>输入框的即时校验结果；空字符串表示当前输入都合法。</summary>
    public string KiboInputError
    {
        get => _kiboInputError;
        private set
        {
            if (_kiboInputError == value) return;
            _kiboInputError = value;
            Notify(nameof(KiboInputError));
            Notify(nameof(HasKiboInputError));
            Notify(nameof(CanRunKiboFarm));
        }
    }

    public bool HasKiboInputError => _kiboInputError.Length > 0;

    public string KiboMessage { get; private set; } = "从大世界开始：会自动走到塑流圆影 I 并逐组替换上阵。";

    private Task<TaskResult>? _kiboCompletion;
    private bool _kiboCompletionHandled;

    /// <summary>最近一次速刷结束的判定结果（正常完成 / 找不到可刷奇波 / 手动停止 / 意外中断）。</summary>
    public KiboFarmEndNotice? LastKiboFarmNotice { get; private set; }

    // 是否已在运行交给 StartKiboFarm 自己拒绝并给出提示，避免按钮状态因缺少通知而卡在禁用。
    public bool CanRunKiboFarm => automation is not null && !HasKiboInputError;

    /// <summary>逐个输入框校验：非数字或越界都只更新提示，不写回设置。</summary>
    private void SetKiboNumber(ref string? field, string propertyName, string? value, string label,
        int minimum, int maximum, Func<int, AssistantSettings> apply)
    {
        var text = (value ?? "").Trim();
        if (field == text) return;
        field = text;
        Notify(propertyName);
        if (text.Length == 0)
        {
            KiboInputError = $"{label}不能为空。";
            return;
        }
        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
        {
            KiboInputError = $"{label}只能填数字（{minimum}–{maximum}）。";
            return;
        }
        if (number < minimum || number > maximum)
        {
            KiboInputError = $"{label}应在 {minimum}–{maximum} 之间。";
            return;
        }
        KiboInputError = "";
        SaveSettings(apply(number));
    }

    /// <summary>启动前的整体校验：不只是单格范围，还要区间与轮次整体成立。</summary>
    private bool ValidateKiboInput()
    {
        if (KiboFarmPlan.Validate(Settings.KiboStartPage, Settings.KiboStartSlot,
                Settings.KiboEndPage, Settings.KiboEndSlot, Settings.KiboRounds) is not { } error) return true;
        KiboInputError = error;
        return false;
    }

    private void SetKiboMessage(string message)
    {
        KiboMessage = message;
        Notify(nameof(KiboMessage));
        Notify(nameof(CanRunKiboFarm));
    }

    /// <summary>启动速刷；输入不合法时直接拦下并说明原因。</summary>
    public void RunKiboFarm()
    {
        if (!ValidateKiboInput())
        {
            SetKiboMessage("输入不合法，请先修正。" + KiboInputError);
            return;
        }
        var resume = automation?.PendingKiboFarmProgress();
        var started = automation?.StartKiboFarm(snapshot => ApplyKiboAtlasSnapshot(snapshot, "星临图志扫描完成。")) == true;
        if (started && automation is not null)
        {
            LastKiboFarmNotice = null;
            _kiboCompletion = automation.Runner.Completion;
            _kiboCompletionHandled = false;
        }
        string? resumeNote = resume is null
            ? null
            : (resume.GroupNames is { Count: > 0 }
                ? $"继续上次的 {string.Join("、", resume.GroupNames)}" +
                  (resume.CompletedRoundsInGroup > 0 ? $"（已打 {resume.CompletedRoundsInGroup} 轮）" : "")
                : (resume.CompletedRoundsInGroup > 0 ? $"继续上次进度（已打 {resume.CompletedRoundsInGroup} 轮）" : "继续上次进度"));
        SetKiboMessage(started
            ? (resumeNote is null ? "正在运行星临图志速刷。" : $"正在运行星临图志速刷（{resumeNote}）。")
            : automation?.LastStartError ?? "无法启动速刷，请先停止其它任务。");
    }

    /// <summary>刷新时检查速刷是否已结束：立即把结束结论写回界面。</summary>
    private void CheckKiboFarmCompletion()
    {
        if (_kiboCompletion is not { IsCompleted: true } completion || _kiboCompletionHandled) return;
        _kiboCompletionHandled = true;
        var result = completion.IsCompletedSuccessfully
            ? completion.Result
            : new TaskResult(false, $"功能停止：{completion.Exception?.GetBaseException().Message ?? "任务没有正常结束"}");
        var notice = KiboFarmEndNotice.FromResult(result, automation?.PendingKiboFarmProgress() is not null);
        LastKiboFarmNotice = notice;
        SetKiboMessage(notice.UiMessage);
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
