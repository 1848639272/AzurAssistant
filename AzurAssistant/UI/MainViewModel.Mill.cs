using System.ComponentModel;
using System.Globalization;
using AzurAssistant.Features.HomeCenter;

namespace AzurAssistant.UI;

public sealed partial class MainViewModel
{
    private string _backgroundMillInputError = "";
    private string? _backgroundMillPollSecondsText;
    private IReadOnlyList<BackgroundMillRecipeChoice>? _backgroundMillRecipes;

    public IReadOnlyList<BackgroundMillRecipeChoice> BackgroundMillRecipes =>
        _backgroundMillRecipes ??= MillLayout.SupportedRecipes
            .Select(name => new BackgroundMillRecipeChoice(this, name))
            .ToArray();

    public string BackgroundMillPollSecondsText
    {
        get => _backgroundMillPollSecondsText ??= Settings.BackgroundMillPollSeconds.ToString(CultureInfo.InvariantCulture);
        set
        {
            var text = (value ?? "").Trim();
            if (_backgroundMillPollSecondsText == text) return;
            _backgroundMillPollSecondsText = text;
            Notify(nameof(BackgroundMillPollSecondsText));
            if (text.Length == 0)
            {
                BackgroundMillInputError = "检查间隔不能为空。";
                return;
            }
            if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
            {
                BackgroundMillInputError = $"检查间隔只能填数字（{MillLayout.MinPollIntervalSeconds}–{MillLayout.MaxPollIntervalSeconds}）。";
                return;
            }
            if (seconds is < MillLayout.MinPollIntervalSeconds or > MillLayout.MaxPollIntervalSeconds)
            {
                BackgroundMillInputError = $"检查间隔应在 {MillLayout.MinPollIntervalSeconds}–{MillLayout.MaxPollIntervalSeconds} 秒之间。";
                return;
            }
            if (!SaveSettings(Settings with { BackgroundMillPollSeconds = seconds }))
            {
                BackgroundMillInputError = "检查间隔未能保存。";
                return;
            }
            _millCompletion = null;
            RefreshBackgroundMillError();
        }
    }

    public string BackgroundMillInputError
    {
        get => _backgroundMillInputError.Length > 0 || ValidSavedInterval ? _backgroundMillInputError
            : $"检查间隔应在 {MillLayout.MinPollIntervalSeconds}–{MillLayout.MaxPollIntervalSeconds} 秒之间。";
        private set
        {
            if (_backgroundMillInputError == value) return;
            _backgroundMillInputError = value;
            Notify(nameof(BackgroundMillInputError));
            Notify(nameof(HasBackgroundMillInputError));
            Notify(nameof(CanRunBackgroundMill));
        }
    }

    private bool ValidSavedInterval => Settings.BackgroundMillPollSeconds is
        >= MillLayout.MinPollIntervalSeconds and <= MillLayout.MaxPollIntervalSeconds;
    public bool HasBackgroundMillInputError => BackgroundMillInputError.Length > 0;

    private Task<Contracts.TaskResult>? _millCompletion;
    public bool IsBackgroundMillRunning => automation?.IsBackgroundMillRunning == true;
    public string BackgroundMillMessage
    {
        get
        {
            if (IsBackgroundMillRunning) return TaskStatus;
            if (_millCompletion is { IsCompletedSuccessfully: true }) return _millCompletion.Result.Message;
            var selected = BackgroundMillRecipes.Count(x => x.Enabled);
            var mode = IsCloudRunning ? "云游戏后台" : "本地前台";
            return $"{mode} · 已选 {selected} 种配方 · 每 {Settings.BackgroundMillPollSeconds} 秒检查，按 1 至 5 星补料";
        }
    }

    public bool CanRunBackgroundMill => automation is not null && CanConfigure && !HasSettingsError
        && !HasBackgroundMillInputError && BackgroundMillRecipes.Any(x => x.Enabled);

    internal bool IsBackgroundMillRecipeEnabled(string recipe) =>
        Settings.BackgroundMillRecipes.Contains(recipe, StringComparer.Ordinal);

    internal void SetBackgroundMillRecipeEnabled(string recipe, bool enabled)
    {
        var selected = Settings.BackgroundMillRecipes.ToHashSet(StringComparer.Ordinal);
        if (enabled) selected.Add(recipe);
        else selected.Remove(recipe);
        var ordered = MillLayout.SupportedRecipes.Where(selected.Contains).ToArray();
        _millCompletion = null;
        if (!SaveSettings(Settings with { BackgroundMillRecipes = ordered }))
        {
            BackgroundMillInputError = "配方未能保存。";
            return;
        }
        RefreshBackgroundMillError();
        Notify(nameof(CanRunBackgroundMill));
    }

    private void RefreshBackgroundMillError()
    {
        if (int.TryParse(_backgroundMillPollSecondsText ?? Settings.BackgroundMillPollSeconds.ToString(CultureInfo.InvariantCulture),
                NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            && seconds is >= MillLayout.MinPollIntervalSeconds and <= MillLayout.MaxPollIntervalSeconds)
        {
            BackgroundMillInputError = Settings.BackgroundMillRecipes.Count == 0 ? "请至少勾选一种磨坊配方。" : "";
        }
    }

    private void RefreshBackgroundMill()
    {
        Notify(nameof(BackgroundMillInputError));
        Notify(nameof(HasBackgroundMillInputError));
        Notify(nameof(BackgroundMillMessage));
        Notify(nameof(CanRunBackgroundMill));
        Notify(nameof(IsBackgroundMillRunning));
    }

    public void RunBackgroundMill()
    {
        if (!CanRunBackgroundMill || automation is null) return;
        if (automation.StartBackgroundMill()) _millCompletion = automation.Runner.Completion;
        else Report(automation.LastStartError ?? "自动磨坊未启动。");
        Refresh();
    }

    public async Task StopBackgroundMillAsync()
    {
        if (automation is not null) await automation.StopBackgroundMillAsync();
        Refresh();
    }

    public sealed class BackgroundMillRecipeChoice(MainViewModel owner, string name) : INotifyPropertyChanged
    {
        public string Name => name;
        public bool Enabled
        {
            get => owner.IsBackgroundMillRecipeEnabled(name);
            set
            {
                if (Enabled == value) return;
                owner.SetBackgroundMillRecipeEnabled(name, value);
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Enabled)));
            }
        }
        public event PropertyChangedEventHandler? PropertyChanged;
    }
}
