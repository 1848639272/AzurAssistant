using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using AzurAssistant.Features.Routes;

namespace AzurAssistant.UI;

public partial class RouteSaveWindow : Window
{
    private readonly ILookup<string, string> _usedNames;
    private readonly HashSet<string> _builtInNames;
    private readonly bool _saveCopyOnly;

    public RouteSaveWindow(string name, string? description, IEnumerable<string> usedNames,
        IEnumerable<string>? builtInNames = null, bool saveCopyOnly = false)
    {
        _usedNames = usedNames.ToLookup(n => n.Trim(), StringComparer.OrdinalIgnoreCase);
        _builtInNames = new(builtInNames ?? [], StringComparer.OrdinalIgnoreCase);
        _saveCopyOnly = saveCopyOnly;
        InitializeComponent();
        if (_saveCopyOnly) OverwriteButton.Visibility = Visibility.Collapsed;
        NameBox.Text = name;
        DescriptionBox.Text = description ?? "";
        UpdateFields();
        Loaded += (_, _) => { NameBox.Focus(); NameBox.SelectAll(); };
    }

    public string RouteName => NameBox.Text.Trim();
    public bool Overwrite { get; private set; }
    public string? Description => string.IsNullOrWhiteSpace(DescriptionBox.Text) ? null : DescriptionBox.Text.Trim();

    private void OnTextChanged(object sender, TextChangedEventArgs e)
    {
        if (SaveButton is not null) UpdateFields();
    }

    private void UpdateFields()
    {
        var starts = StringInfo.ParseCombiningCharacters(DescriptionBox.Text);
        if (starts.Length > RouteDefinition.MaxDescriptionLength)
        {
            var caret = DescriptionBox.CaretIndex;
            DescriptionBox.Text = DescriptionBox.Text[..starts[RouteDefinition.MaxDescriptionLength]];
            DescriptionBox.CaretIndex = Math.Min(caret, DescriptionBox.Text.Length);
            return;
        }
        Counter.Text = $"{starts.Length} / {RouteDefinition.MaxDescriptionLength}";
        var matches = _usedNames[RouteName].Count();
        var protectedName = _builtInNames.Contains(RouteName);
        NameHint.Text = _saveCopyOnly || protectedName ? (matches > 0 ? "请使用新名称另存，内置路线会保留。" : "将保存为一条独立路线。") : matches switch
        {
            0 => "",
            1 => $"“保存并覆盖”将替换路线“{RouteName}”。",
            _ => "有多条同名路线，请使用新名称。"
        };
        NameHint.Visibility = NameHint.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        var valid = RouteName.Length is > 0 and <= 80;
        SaveButton.IsEnabled = valid && matches == 0;
        OverwriteButton.IsEnabled = valid && matches == 1 && !_saveCopyOnly && !protectedName;
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { IsEnabled: true }) return;
        Overwrite = sender == OverwriteButton;
        DialogResult = true;
    }
}
