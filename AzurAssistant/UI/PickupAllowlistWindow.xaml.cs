using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AzurAssistant.Game.Interaction;
using AzurAssistant.Runtime;

namespace AzurAssistant.UI;

public partial class PickupAllowlistWindow : Window
{
    private const string CustomCategory = "自定义";
    private readonly MainViewModel _model;
    private readonly PickupAllowlistCatalog _catalog = PickupAllowlistCatalog.Default;
    private sealed record Entry(string Name, bool Enabled, bool IsCustom);

    public PickupAllowlistWindow(MainViewModel model, string? category = null)
    {
        _model = model;
        InitializeComponent();
        CategorySelector.ItemsSource = _catalog.Categories.Keys.Append(CustomCategory).ToArray();
        CategorySelector.SelectedItem = category is not null && _catalog.Categories.ContainsKey(category)
            ? category : _catalog.Categories.Keys.First();
    }

    private PickupPreferences Preferences => _catalog.Normalize(_model.PickupAllowlist);

    private void OnCategoryChanged(object sender, SelectionChangedEventArgs e)
    {
        ValidationMessage.Text = "";
        RefreshEntries();
        EntryScroll.ScrollToTop();
    }

    private void RefreshEntries()
    {
        if (CategorySelector.SelectedItem is not string category) return;
        var custom = category == CustomCategory;
        var preferences = Preferences;
        var names = custom ? preferences.CustomNames : _catalog.Categories[category];
        CustomEditor.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
        Entries.ItemsSource = names.OrderBy(name => name, StringComparer.Create(System.Globalization.CultureInfo.GetCultureInfo("zh-CN"), true)).Select(name => new Entry(name, preferences.IsEnabled(name), custom)).ToArray();
        EmptyMessage.Visibility = custom && names.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private bool Save(PickupPreferences preferences)
    {
        var saved = _model.SavePickupAllowlist(preferences);
        ValidationMessage.Text = saved ? "" : (_model.SettingsError ?? "白名单保存失败。");
        return saved;
    }

    private void OnToggle(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { DataContext: Entry entry, IsChecked: bool enabled } box) return;
        var preferences = Preferences;
        if (preferences.IsEnabled(entry.Name) == enabled) return;
        if (!Save(preferences.SetEnabled(entry.Name, enabled)))
            box.SetCurrentValue(CheckBox.IsCheckedProperty, preferences.IsEnabled(entry.Name));
    }

    private void OnAddCustom(object sender, RoutedEventArgs e) => AddCustom();

    private void OnCustomNameKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        AddCustom();
    }

    private void AddCustom()
    {
        var name = PickupPreferences.CleanName(CustomNameBox.Text);
        var preferences = Preferences;
        if (name.Length == 0)
            ValidationMessage.Text = "请输入有效的采集物名称。";
        else if (_catalog.IsOfficial(name))
            ValidationMessage.Text = "此物品已收录，可在对应游戏分类中设置。";
        else if (preferences.IsCustom(name))
            ValidationMessage.Text = "自定义白名单中已有此名称。";
        else if (Save(preferences.AddCustom(name)))
        {
            CustomNameBox.Clear();
            RefreshEntries();
            Entries.UpdateLayout();
            var added = Entries.Items.Cast<Entry>().First(entry => entry.Name == name);
            if (Entries.ItemContainerGenerator.ContainerFromItem(added) is FrameworkElement row) row.BringIntoView();
            CustomNameBox.Focus();
        }
    }

    private void OnRemoveCustom(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: Entry { IsCustom: true } entry }
            && Save(Preferences.RemoveCustom(entry.Name))) RefreshEntries();
    }
}
