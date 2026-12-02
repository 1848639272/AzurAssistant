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
    private sealed record Entry(string Name, bool Enabled, bool IsCustom, bool IsMatch);
    private sealed record Suggestion(string Category, string Name);
    private string? _selectedMatch;
    private string _query = "";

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
        Entries.ItemsSource = names.OrderBy(name => name, StringComparer.Create(System.Globalization.CultureInfo.GetCultureInfo("zh-CN"), true)).Select(name => new Entry(name, preferences.IsEnabled(name), custom, name == _selectedMatch)).ToArray();
        EmptyMessage.Visibility = custom && names.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnSearch(object sender, RoutedEventArgs e) => Search(SearchBox.Text.Trim(), navigate: true);

    private void OnSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Down && SearchPopup.IsOpen)
        {
            SearchResults.SelectedIndex = 0;
            ((ListBoxItem?)SearchResults.ItemContainerGenerator.ContainerFromIndex(0))?.Focus();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape) SearchPopup.IsOpen = false;
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        Search(SearchBox.Text.Trim(), navigate: true);
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_query.Length > 0) Search("", navigate: false);
    }

    private void Search(string query, bool navigate)
    {
        _query = query;
        _selectedMatch = null;
        SearchPopup.IsOpen = false;
        var preferences = Preferences;
        var matches = (from category in CategorySelector.Items.Cast<string>()
                       from name in category == CustomCategory ? preferences.CustomNames : _catalog.Categories[category]
                       where query.Length > 0 && name.Contains(query, StringComparison.OrdinalIgnoreCase)
                       select new Suggestion(category, name)).ToArray();
        SearchResults.ItemsSource = matches;
        SearchMessage.Text = query.Length == 0 ? "" : matches.Length == 0 ? "未找到匹配的物品" : $"匹配到 {matches.Length} 项";
        if (navigate && matches.Length == 1) SelectSuggestion(matches[0]);
        else
        {
            RefreshEntries();
            SearchPopup.IsOpen = navigate && matches.Length > 1;
        }
    }

    private void ChooseSuggestion(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(SearchResults, source)
            is ListBoxItem { Content: Suggestion item }) SelectSuggestion(item);
    }

    private void OnSuggestionKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && SearchResults.SelectedItem is Suggestion item) SelectSuggestion(item);
        else if (e.Key == Key.Escape) SearchPopup.IsOpen = false;
        else return;
        e.Handled = true;
        SearchBox.Focus();
    }

    private void SelectSuggestion(Suggestion match)
    {
        SearchPopup.IsOpen = false;
        _selectedMatch = match.Name;
        CategorySelector.SelectedItem = match.Category;
        CategorySelector.ScrollIntoView(match.Category);
        RefreshEntries();
        Entries.UpdateLayout();
        var entry = Entries.Items.Cast<Entry>().First(item => item.Name == match.Name);
        if (Entries.ItemContainerGenerator.ContainerFromItem(entry) is FrameworkElement row) row.BringIntoView();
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
            Search(_query, navigate: false);
            Entries.UpdateLayout();
            var added = Entries.Items.Cast<Entry>().First(entry => entry.Name == name);
            if (Entries.ItemContainerGenerator.ContainerFromItem(added) is FrameworkElement row) row.BringIntoView();
            CustomNameBox.Focus();
        }
    }

    private void OnRemoveCustom(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: Entry { IsCustom: true } entry }
            && Save(Preferences.RemoveCustom(entry.Name))) Search(_query, navigate: false);
    }
}
