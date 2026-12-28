using System.Globalization;

namespace AzurAssistant.UI;

/// <summary>自动奇波对决在「实用工具」页的 ViewModel 入口与参数校验。</summary>
public sealed partial class MainViewModel
{
    public sealed record KiboDuelGoalChoice(string Id, string Label);

    private string _kiboDuelInputError = "";
    private string? _kiboDuelMaxAttemptsText;
    private Task<Contracts.TaskResult>? _kiboDuelCompletion;

    public IReadOnlyList<KiboDuelGoalChoice> KiboDuelGoalChoices { get; } =
    [
        new("until-victory", "直到胜利（含重试上限）"),
        new("single", "仅打当前一场"),
        new("repeat", "连续挑战指定场次")
    ];

    public string KiboDuelGoalMode
    {
        get => KiboDuelGoalChoices.Any(c => c.Id == Settings.KiboDuelGoalMode) ? Settings.KiboDuelGoalMode : "until-victory";
        set
        {
            if (Settings.KiboDuelGoalMode == value) return;
            _kiboDuelCompletion = null;
            if (value == "single" && HasKiboDuelInputError)
            {
                _kiboDuelMaxAttemptsText = null;
                KiboDuelInputError = "";
                Notify(nameof(KiboDuelMaxAttemptsText));
            }
            SaveSettings(Settings with { KiboDuelGoalMode = value });
            Notify(nameof(KiboDuelGoalMode));
            Notify(nameof(KiboDuelMaxAttemptsLabel));
            Notify(nameof(IsKiboDuelAttemptsEnabled));
            Notify(nameof(KiboDuelMessage));
        }
    }

    public bool IsKiboDuelAttemptsEnabled => KiboDuelGoalMode != "single";
    public string KiboDuelMaxAttemptsLabel => KiboDuelGoalMode == "repeat" ? "挑战场次" : "最多挑战次数";

    public string KiboDuelMaxAttemptsText
    {
        get => _kiboDuelMaxAttemptsText ??= Settings.KiboDuelMaxAttempts.ToString(CultureInfo.InvariantCulture);
        set
        {
            var text = (value ?? "").Trim();
            if (_kiboDuelMaxAttemptsText == text) return;
            _kiboDuelMaxAttemptsText = text;
            Notify(nameof(KiboDuelMaxAttemptsText));
            if (text.Length == 0)
            {
                KiboDuelInputError = "次数不能为空。";
                return;
            }
            if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var count) || count is < 1 or > 99)
            {
                KiboDuelInputError = "次数应为 1–99 的整数。";
                return;
            }
            KiboDuelInputError = "";
            _kiboDuelCompletion = null;
            SaveSettings(Settings with { KiboDuelMaxAttempts = count });
            Notify(nameof(KiboDuelMessage));
        }
    }

    public bool KiboDuelExitToWorld
    {
        get => Settings.KiboDuelExitToWorld;
        set
        {
            if (Settings.KiboDuelExitToWorld == value) return;
            SaveSettings(Settings with { KiboDuelExitToWorld = value });
            Notify(nameof(KiboDuelExitToWorld));
        }
    }

    public bool KiboDuelAllowLineupEdits
    {
        get => Settings.KiboDuelAllowLineupEdits;
        set
        {
            if (Settings.KiboDuelAllowLineupEdits == value) return;
            SaveSettings(Settings with { KiboDuelAllowLineupEdits = value });
            Notify(nameof(KiboDuelAllowLineupEdits));
        }
    }

    public bool KiboDuelSaveDiagnostics
    {
        get => Settings.KiboDuelSaveDiagnostics;
        set
        {
            if (Settings.KiboDuelSaveDiagnostics == value) return;
            SaveSettings(Settings with { KiboDuelSaveDiagnostics = value });
            Notify(nameof(KiboDuelSaveDiagnostics));
        }
    }

    public bool KiboDuelObserveOnly
    {
        get => Settings.KiboDuelObserveOnly;
        set
        {
            if (Settings.KiboDuelObserveOnly == value) return;
            SaveSettings(Settings with { KiboDuelObserveOnly = value });
            Notify(nameof(KiboDuelObserveOnly));
            Notify(nameof(KiboDuelMessage));
        }
    }

    public string KiboDuelInputError
    {
        get => _kiboDuelInputError;
        private set
        {
            if (_kiboDuelInputError == value) return;
            _kiboDuelInputError = value;
            Notify(nameof(KiboDuelInputError));
            Notify(nameof(HasKiboDuelInputError));
            Notify(nameof(CanRunKiboDuel));
        }
    }

    public bool HasKiboDuelInputError => _kiboDuelInputError.Length > 0;
    public bool IsKiboDuelRunning => automation?.IsKiboDuelRunning == true;
    public bool CanRunKiboDuel => automation is not null && CanConfigure && !HasSettingsError && !HasKiboDuelInputError;

    public string KiboDuelMessage
    {
        get
        {
            if (IsKiboDuelRunning) return TaskStatus;
            if (_kiboDuelCompletion is { IsCompletedSuccessfully: true }) return _kiboDuelCompletion.Result.Message;
            var mode = KiboDuelGoalMode switch
            {
                "single" => "单场对决",
                "repeat" => $"连续挑战 {Settings.KiboDuelMaxAttempts} 场",
                _ => $"直到胜利（最多 {Settings.KiboDuelMaxAttempts} 场）"
            };
            var dry = Settings.KiboDuelObserveOnly ? " · 仅观察不操作" : "";
            return $"请先手动进入单人对决大厅或对局 · {mode}{dry}";
        }
    }

    private void RefreshKiboDuel()
    {
        Notify(nameof(KiboDuelMessage));
        Notify(nameof(CanRunKiboDuel));
        Notify(nameof(IsKiboDuelRunning));
    }

    public void RunKiboDuel()
    {
        if (!CanRunKiboDuel || automation is null) return;
        if (automation.StartKiboDuel()) _kiboDuelCompletion = automation.Runner.Completion;
        else Report(automation.LastStartError ?? "自动奇波对决未启动。");
        Refresh();
    }

    public async Task StopKiboDuelAsync()
    {
        if (automation is not null) await automation.StopKiboDuelAsync();
        Refresh();
    }
}
