using System.ComponentModel;
using System.Globalization;
using AzurAssistant.Features.BackgroundMill;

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
            SaveSettings(Settings with { BackgroundMillPollSeconds = seconds });
            RefreshBackgroundMillError();
        }
    }

    public string BackgroundMillInputError
    {
        get => _backgroundMillInputError;
        private set
        {
            if (_backgroundMillInputError == value) return;
            _backgroundMillInputError = value;
            Notify(nameof(BackgroundMillInputError));
            Notify(nameof(HasBackgroundMillInputError));
            Notify(nameof(CanRunBackgroundMill));
        }
    }

    public bool HasBackgroundMillInputError => _backgroundMillInputError.Length > 0;

    public string BackgroundMillMessage { get; private set; } =
        "绑架你的电脑，将所有星级所有作物磨成粉";

    public bool CanRunBackgroundMill =>
        automation is not null && !HasBackgroundMillInputError && Settings.BackgroundMillRecipes.Count > 0;

    internal bool IsBackgroundMillRecipeEnabled(string recipe) =>
        Settings.BackgroundMillRecipes.Contains(recipe, StringComparer.Ordinal);

    internal void SetBackgroundMillRecipeEnabled(string recipe, bool enabled)
    {
        var selected = Settings.BackgroundMillRecipes.ToHashSet(StringComparer.Ordinal);
        if (enabled) selected.Add(recipe);
        else selected.Remove(recipe);
        var ordered = MillLayout.SupportedRecipes.Where(selected.Contains).ToArray();
        SaveSettings(Settings with { BackgroundMillRecipes = ordered });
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

    private void SetBackgroundMillMessage(string message)
    {
        BackgroundMillMessage = message;
        Notify(nameof(BackgroundMillMessage));
        Notify(nameof(CanRunBackgroundMill));
    }

    public void RunBackgroundMill()
    {
        if (MillLayout.Validate(Settings.BackgroundMillRecipes, Settings.BackgroundMillPollSeconds) is { } error)
        {
            BackgroundMillInputError = error;
            SetBackgroundMillMessage("配置无效，请先修正。" + error);
            return;
        }
        SetBackgroundMillMessage(automation?.StartBackgroundMill() == true
            ? "正在运行自动磨坊。"
            : "无法启动自动磨坊，请先停止其它任务。");
    }

    public void StopBackgroundMill()
    {
        if (automation?.StopAsync() is { } stop)
        {
            _ = stop;
            SetBackgroundMillMessage("已请求停止。");
        }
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
