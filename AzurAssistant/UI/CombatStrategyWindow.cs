using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using AzurAssistant.Runtime;
using AzurAssistant.Game.Combat;

namespace AzurAssistant.UI;

internal sealed partial class CombatStrategyWindow : Window
{
    private readonly Grid _layout = new();
    private readonly WrapPanel _navigation = new();
    private readonly RouteDragList _rules = new() { CanReorder = true, HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly StackPanel _form = new();
    private readonly ScrollViewer _scroll = new();
    private readonly TextBlock _status = Note("");
    private readonly ComboBox _library = new();
    private readonly TextBox _name = new(), _author = new(), _description = new();
    private readonly List<CombatRule> _rows = [];
    private string? _original;
    private int _selected, _section = 1;
    private bool _drawing, _dirty;
    private bool _dark;
    internal void ApplyTheme(bool dark)
    {
        _dark = dark;
        ThemePalette.Apply(this, dark);
    }
    internal string? SavedName { get; private set; }

    internal CombatStrategyWindow(CombatStrategy? strategy = null, bool copy = false)
    {
        Title = "高级战斗策略";
        SetResourceReference(BackgroundProperty, "CardBackground");
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Width = Math.Min(1220, SystemParameters.WorkArea.Width * .95);
        Height = Math.Min(820, SystemParameters.WorkArea.Height * .93);
        MinWidth = 520; MinHeight = 420;
        var root = new DockPanel { Margin = new(16) };
        var footer = new DockPanel { Margin = new(0, 10, 0, 0) };
        var buttons = Bar(("检查", ValidateDraft), ("模拟", Simulate), ("保存并选用", Save));
        DockPanel.SetDock(buttons, Dock.Right);
        footer.Children.Add(buttons);
        footer.Children.Add(new ScrollViewer { Content = _status, MaxHeight = 88, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        foreach (var (label, index) in new[] { ("策略库", 0), ("优先级", 1), ("编辑规则", 2) })
            _navigation.Children.Add(Btn(label, () => ShowSection(index)));
        DockPanel.SetDock(_navigation, Dock.Top);
        root.Children.Add(_navigation);
        root.Children.Add(_layout);
        Content = root;

        var left = new StackPanel();
        left.Children.Add(Heading("策略库"));
        _library.ItemsSource = CombatStrategyFiles.Names().Order().ToArray();
        _library.MinWidth = 150;
        left.Children.Add(_library);
        left.Children.Add(Bar(("打开", Open), ("新建", () => { if (Discard()) LoadDraft(Starter(), false); }),
            ("副本", CopyDraft)));
        left.Children.Add(Heading("基本信息"));
        AddField(left, "策略名称", _name);
        AddField(left, "作者", _author);
        _description.TextWrapping = TextWrapping.Wrap;
        _description.AcceptsReturn = true;
        _description.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        _description.Height = 92;
        AddField(left, "说明", _description);
        foreach (var box in new[] { _name, _author, _description }) box.TextChanged += (_, _) => Changed();
        left.Children.Add(Note("改名后另存为新策略。拖动规则调整优先级，每次从上往下检查。所有时间均为毫秒。"));
        AddPane(new ScrollViewer { Content = left, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }, 222);

        var center = new DockPanel();
        var top = new StackPanel();
        top.Children.Add(Heading("规则优先级"));
        top.Children.Add(Bar(("新增", () => AddRule(false)), ("复制", () => AddRule(true)),
            ("↑", () => Move(_selected, _selected - 1)), ("↓", () => Move(_selected, _selected + 1)), ("删除", Remove)));
        DockPanel.SetDock(top, Dock.Top);
        center.Children.Add(top);
        _rules.SetResourceReference(BackgroundProperty, "WindowBackground");
        _rules.SetResourceReference(BorderBrushProperty, "BorderBrush");
        _rules.SetResourceReference(ForegroundProperty, "Ink");
        _rules.Padding = new(4);
        // 系统的列表选中底色不跟随应用主题。由整行内容显示焦点和选中状态。
        var rowStyle = new Style(typeof(ListBoxItem));
        rowStyle.Setters.Add(new Setter(TemplateProperty, new ControlTemplate(typeof(ListBoxItem))
        {
            VisualTree = new FrameworkElementFactory(typeof(ContentPresenter))
        }));
        _rules.ItemContainerStyle = rowStyle;
        ScrollViewer.SetHorizontalScrollBarVisibility(_rules, ScrollBarVisibility.Disabled);
        _rules.SelectionChanged += (_, _) =>
        {
            if (_drawing || _rules.SelectedIndex < 0) return;
            ((StackPanel)_rules.Items[_selected]).SetResourceReference(Panel.BackgroundProperty, "CardBackground");
            _selected = _rules.SelectedIndex;
            ((StackPanel)_rules.Items[_selected]).SetResourceReference(Panel.BackgroundProperty, "SelectedBackground");
            DrawForm();
            if (ActualWidth < 1020) ShowSection(2);
        };
        _rules.Reordered += Move;
        center.Children.Add(_rules);
        AddPane(center, 290);
        _scroll.Content = _form;
        _scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        AddPane(_scroll, 0);
        SizeChanged += (_, _) => ArrangePanes();
        Closing += (_, e) => { if (SavedName == null && !Discard()) e.Cancel = true; };
        LoadDraft(strategy ?? Starter(), strategy != null && !copy);
        if (copy) _dirty = true;
    }

    private void AddPane(FrameworkElement pane, int width)
    {
        Grid.SetColumn(pane, _layout.Children.Count);
        pane.Margin = new(5, 0, 8, 0);
        _layout.ColumnDefinitions.Add(new ColumnDefinition { Width = width == 0 ? new(1, GridUnitType.Star) : new(width) });
        _layout.Children.Add(pane);
    }

    private void ShowSection(int index) { _section = index; ArrangePanes(); }
    private void ArrangePanes()
    {
        bool narrow = ActualWidth < 1020;
        _navigation.Visibility = narrow ? Visibility.Visible : Visibility.Collapsed;
        for (int i = 0; i < 3; i++)
        {
            _layout.Children[i].Visibility = !narrow || _section == i ? Visibility.Visible : Visibility.Collapsed;
            _layout.ColumnDefinitions[i].Width = narrow
                ? i == _section ? new GridLength(1, GridUnitType.Star) : new GridLength(0)
                : i == 2 ? new GridLength(1, GridUnitType.Star) : new GridLength(i == 0 ? 222 : 290);
        }
    }

    private static TextBlock Note(string s) => new() { Text = s, TextWrapping = TextWrapping.Wrap, Margin = new(3, 5, 3, 5) };
    private static TextBlock Heading(string s) => new() { Text = s, FontWeight = FontWeights.SemiBold,
        FontSize = 16, Margin = new(3, 7, 3, 9) };
    private static Button Btn(string text, Action action)
    {
        var button = new Button { Content = text, Padding = new(7, 4, 7, 4), MinWidth = 28, Margin = new(2) };
        button.Click += (_, _) => action();
        return button;
    }
    private static WrapPanel Bar(params (string Text, Action Click)[] items)
    {
        var panel = new WrapPanel { Margin = new(0, 4, 0, 4) };
        foreach (var item in items) panel.Children.Add(Btn(item.Text, item.Click));
        return panel;
    }
    private static void AddField(Panel parent, string label, Control widget)
    {
        var column = new StackPanel { Margin = new(3, 2, 6, 4) };
        column.Children.Add(Note(label));
        AutomationProperties.SetName(widget, label);
        column.Children.Add(widget);
        parent.Children.Add(column);
    }
    private void Changed()
    {
        if (_drawing) return;
        _dirty = true;
        _status.Text = "尚未保存";
    }
    private bool Discard() => !_dirty || AssistantDialog.Show(this, "放弃当前未保存的修改？", Title,
        MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No, affirmative: "放弃修改", danger: true) == MessageBoxResult.Yes;

    internal static CombatStrategy Starter() => new("新战斗策略", [
        new("opener", "开场技能", new(ConditionKind.SkillReady, Skill: CombatSkill.E),
            [new(InstructionKind.E, OnlyIfReady: true)], MaxCompletions: 1),
        new("basic", "普攻衔接", new(ConditionKind.Always), [new(InstructionKind.Attack, DurationMs: 450)])]);

    private void LoadDraft(CombatStrategy strategy, bool existing)
    {
        _drawing = true;
        _original = existing ? strategy.Name : null;
        _library.SelectedItem = _original;
        _name.Text = strategy.Name;
        _author.Text = strategy.Author ?? "";
        _description.Text = strategy.Description ?? "";
        _rows.Clear();
        _rows.AddRange(strategy.Rules);
        _status.Text = "模拟仅检查条件，不连接游戏。";
        _dirty = _drawing = false;
        RefreshRules(0);
    }
    private void Open()
    {
        if (_library.SelectedItem is not string name || !Discard()) return;
        try { LoadDraft(CombatStrategyFiles.Load(name), true); }
        catch (Exception e) { _status.Text = e.Message; }
    }
    private void CopyDraft()
    {
        _original = null;
        _name.Text = _name.Text.Trim() + " 副本";
        _name.SelectAll();
        _name.Focus();
        Changed();
    }

    private void AddRule(bool copy)
    {
        if (_rows.Count == 64) { _status.Text = "最多 64 条规则。"; return; }
        var id = "r_" + Guid.NewGuid().ToString("N")[..12];
        var rule = copy ? _rows[_selected] with { Id = id, Name = _rows[_selected].Name + " 副本" }
            : new CombatRule(id, "新规则", new(ConditionKind.HasTarget), [new(InstructionKind.Attack, Count: 1)]);
        _rows.Insert(_selected + 1, rule);
        Changed();
        RefreshRules(_selected + 1);
        ShowSection(2);
    }
    private void Remove()
    {
        if (_rows.Count == 1) { _status.Text = "请至少保留一条规则。"; return; }
        _rows.RemoveAt(_selected);
        Changed();
        RefreshRules(Math.Min(_selected, _rows.Count - 1));
    }
    private void Move(int from, int to)
    {
        if (from < 0 || from >= _rows.Count || to < 0 || to >= _rows.Count || from == to) return;
        var rule = _rows[from];
        _rows.RemoveAt(from);
        _rows.Insert(to, rule);
        Changed();
        RefreshRules(to);
    }
    private void RefreshRules(int index)
    {
        _drawing = true;
        _selected = index;
        _rules.Items.Clear();
        for (int j = 0; j < _rows.Count; j++)
        {
            int i = j;
            var panel = new StackPanel { Margin = new(0, 0, 0, 3) };
            var toggle = new CheckBox { IsChecked = _rows[i].Enabled, Content = Caption(i) };
            toggle.SetResourceReference(StyleProperty, "FeatureOption");
            toggle.Margin = new(8, 9, 5, 0);
            toggle.Click += (_, _) => { _rows[i] = _rows[i] with { Enabled = toggle.IsChecked == true }; Changed(); };
            panel.Children.Add(toggle);
            var summary = Note(Summary(_rows[i]));
            summary.SetResourceReference(ForegroundProperty, "Muted");
            summary.Margin = new(28, 3, 5, 9);
            panel.Children.Add(summary);
            panel.SetResourceReference(Panel.BackgroundProperty, i == index ? "SelectedBackground" : "CardBackground");
            _rules.Items.Add(panel);
        }
        _rules.SelectedIndex = index;
        _drawing = false;
        DrawForm();
    }

    private string Caption(int i) => $"{i + 1:00}   {_rows[i].Name}";
    private CombatRule Current
    {
        get => _rows[_selected];
        set
        {
            _rows[_selected] = value;
            Changed();
            var row = (StackPanel)_rules.Items[_selected];
            ((CheckBox)row.Children[0]).Content = Caption(_selected);
            ((TextBlock)row.Children[1]).Text = Summary(value);
        }
    }

    internal CombatStrategy Draft() => new(_name.Text.Trim(), _rows.ToArray(),
        string.IsNullOrWhiteSpace(_author.Text) ? null : _author.Text.Trim(),
        string.IsNullOrWhiteSpace(_description.Text) ? null : _description.Text);

    private bool CheckDraft()
    {
        var issues = CombatStrategyValidator.Inspect(Draft()).OrderBy(i => i.Warning).ToList();
        _status.Text = issues.Count == 0 ? "检查通过" : string.Join(Environment.NewLine,
            issues.Select(x => $"{(x.Warning ? "提示" : "错误")}  {x.Path}　{x.Message}"));
        var error = issues.FirstOrDefault(i => !i.Warning);
        if (error == null) return true;
        if (error.Path.StartsWith("Rules[") && int.TryParse(error.Path.Split('[', ']')[1], out int i) && i < _rows.Count)
        {
            _rules.SelectedIndex = i;
            _rules.ScrollIntoView(_rules.Items[i]);
            _status.Text = $"第 {i + 1} 条规则 · {_rows[i].Name}\n" + _status.Text;
            ShowSection(2);
        }
        else ShowSection(error.Path == "Rules" ? 1 : 0);
        return false;
    }
    private void ValidateDraft() => CheckDraft();
    private void Save()
    {
        if (!CheckDraft()) return;
        try
        {
            var value = Draft();
            CombatStrategyFiles.Save(value, _original != null && string.Equals(value.Name, _original, StringComparison.OrdinalIgnoreCase));
            SavedName = value.Name;
            DialogResult = true;
        }
        catch (Exception ex) { _status.Text = ex.Message; }
    }
}
