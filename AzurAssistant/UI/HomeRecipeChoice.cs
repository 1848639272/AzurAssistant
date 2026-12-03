using System.ComponentModel;
using System.Globalization;
using AzurAssistant.Runtime;

namespace AzurAssistant.UI;

public sealed class HomeBuildingChoice(MainViewModel owner, string building, IReadOnlyList<HomeRecipeChoice> recipes)
    : INotifyPropertyChanged
{
    public string Name => building;
    public bool Enabled
    {
        get => !owner.SettingsDisabledBuildings.Contains(building);
        set => owner.SetHomeBuildingEnabled(building, value);
    }
    public IReadOnlyList<HomeRecipeChoice> Recipes => recipes;

    public event PropertyChangedEventHandler? PropertyChanged;
    internal void Refresh()
    {
        PropertyChanged?.Invoke(this, new(nameof(Enabled)));
        foreach (var recipe in recipes) recipe.Refresh();
    }
}

public sealed class HomeRecipeChoice(MainViewModel owner, string building, string name) : INotifyPropertyChanged
{
    public string Name => name;
    public string LimitAutomationName => building + "「" + name + "」数量上限";
    public bool Enabled
    {
        get => !owner.SettingsDisabledRecipes.Contains(building + "/" + name);
        set => owner.SetHomeRecipeEnabled(building, name, value);
    }
    public string LimitText
    {
        get => owner.GetHomeRecipeLimit(building, name).ToString(CultureInfo.InvariantCulture);
        set
        {
            if (int.TryParse((value ?? "").Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var limit)
                && limit is >= AssistantSettings.MinHomeRecipeLimit and <= AssistantSettings.MaxHomeRecipeLimit)
                owner.SetHomeRecipeLimit(building, name, limit);
            // Invalid, empty, or out-of-range input is not saved; re-read the last stored value (not a hard-coded 1000).
            PropertyChanged?.Invoke(this, new(nameof(LimitText)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    internal void Refresh()
    {
        PropertyChanged?.Invoke(this, new(nameof(Enabled)));
        // Do not notify LimitText here. MainWindow polls ViewModel.Refresh every 100ms;
        // raising LimitText would push the last saved value back into the TextBox before LostFocus
        // can commit, so any in-progress number snapped back to the default 1000.
    }
}
