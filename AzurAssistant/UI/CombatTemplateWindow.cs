using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using AzurAssistant.Runtime;

namespace AzurAssistant.UI;

internal sealed class CombatTemplateWindow : Window
{
    private static readonly CombatAction[] Actions =
    [
        CombatAction.Slot1, CombatAction.Slot2, CombatAction.Slot3,
        CombatAction.E, CombatAction.R, CombatAction.Q, CombatAction.Attack, CombatAction.HeavyAttack
    ];
    private static readonly string[] ActionNames = Actions.Select(Label).ToArray();
    private readonly TextBox _name = new();
    private readonly RouteDragList _steps = new() { CanReorder = true, SelectionMode = SelectionMode.Extended };
    private readonly List<CombatMove> _moves;
    private CombatMove[] _copied = [];
    internal bool ConvertToStrategy { get; private set; }
    public CombatTemplate? Result { get; private set; }

    public CombatTemplateWindow(CombatTemplate? template)
    {
        Title = "编辑战斗模板";
        Width = 600; Height = 540; MinWidth = 530; MinHeight = 410;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        _moves = template?.Steps.ToList() ?? [];
        if (template?.Version == 2)
        {
            Title = "编辑战斗模板";
            var info = new StackPanel { Margin = new Thickness(20) };
            info.Children.Add(new TextBlock { Text = template.Name, FontSize = 18 });
            info.Children.Add(new TextBlock { Margin = new Thickness(0,12,0,16), TextWrapping = TextWrapping.Wrap,
                Text = "从当前出战角色开打，优先使用已就绪的 R、E、Q。技能衔接后再判断是否换人，空档普攻。切人未确认时继续用当前角色。看到破韧盾牌和 F 时优先交互。固定动作与间隔可在自定义模板中编排。" });
            info.Children.Add(Button("关闭", Close));
            Content = info;
            SizeToContent = SizeToContent.Height;
            MinHeight = 0;
            return;
        }
        var panel = new DockPanel();
        var header = new StackPanel();
        header.Children.Add(AssistantDialog.Heading(Title));
        header.Children.Add(new TextBlock { Text = template is null ? "模板名称" : "模板名称（改名后另存为新模板）" });
        AutomationProperties.SetName(_name, "模板名称");
        _name.Text = template?.Name ?? "";
        _name.Margin = new Thickness(0, 5, 0, 12);
        header.Children.Add(_name);
        var actions = new WrapPanel();
        foreach (var action in Actions)
        {
            var label = Label(action);
            var caption = action switch
            {
                CombatAction.Slot1 => "1 号位",
                CombatAction.Slot2 => "2 号位",
                CombatAction.Slot3 => "3 号位",
                _ => label
            };
            var button = Button(caption, () => Add(action));
            button.Padding = new Thickness(6, 4, 6, 4);
            button.Margin = new Thickness(1, 2, 1, 2);
            AutomationProperties.SetName(button, "插入" + label);
            actions.Children.Add(button);
        }
        header.Children.Add(actions);
        header.Children.Add(new TextBlock
        {
            Text = "Shift 连选，Ctrl 点选。拖动左侧把手排序。每步间隔以毫秒计。",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 6)
        });
        header.Children.Add(CreateClipboardBar());
        DockPanel.SetDock(header, Dock.Top);
        panel.Children.Add(header);
        var footer = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 8, 0, 0)
        };
        footer.Children.Add(new Button { Content = "取消", IsCancel = true, Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(2) });
        footer.Children.Add(Button("另存为高级策略", () => { ConvertToStrategy = true; Save(); }));
        footer.Children.Add(AssistantDialog.Primary(Button("保存模板", () => { ConvertToStrategy = false; Save(); })));
        DockPanel.SetDock(footer, Dock.Bottom);
        panel.Children.Add(footer);
        panel.Children.Add(_steps);
        _steps.SetResourceReference(StyleProperty, typeof(ListBox));
        _steps.SetResourceReference(ItemsControl.ItemContainerStyleProperty, "DialogListItem");
        _steps.SetResourceReference(BackgroundProperty, "CardBackground");
        _steps.SetResourceReference(BorderBrushProperty, "BorderBrush");
        _steps.Padding = new Thickness(4);
        _steps.SelectionDropped += MoveSelection;
        _steps.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        ScrollViewer.SetHorizontalScrollBarVisibility(_steps, ScrollBarVisibility.Disabled);
        Content = new Border { Padding = new Thickness(20), Child = panel };
        Draw(-1);
    }

    private static Button Button(string text, Action click)
    {
        var button = new Button { Content = text, Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(2) };
        button.Click += (_, _) => click();
        return button;
    }

    private static string Label(CombatAction action) => action switch
    {
        CombatAction.Slot1 => "切换角色 1", CombatAction.Slot2 => "切换角色 2", CombatAction.Slot3 => "切换角色 3",
        CombatAction.E => "E 星鸣技", CombatAction.R => "R 星决技", CombatAction.Q => "Q 奇波技",
        CombatAction.Attack => "普攻", CombatAction.HeavyAttack => "重击", _ => throw new ArgumentOutOfRangeException(nameof(action))
    };

    private WrapPanel CreateClipboardBar()
    {
        var bar = new WrapPanel { Margin = new Thickness(0, 0, 0, 4) };
        var copy = Button("复制所选", () => _copied = SelectedIndices().Select(index => _moves[index]).ToArray());
        var before = Button("粘贴到上方", () => Insert(InsertionIndex(after: false), _copied));
        var after = Button("粘贴到下方", () => Insert(InsertionIndex(after: true), _copied));
        before.ToolTip = "粘贴到选中行前，无选中行时粘贴到开头";
        after.ToolTip = "粘贴到选中行后，无选中行时粘贴到末尾";
        var status = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) };
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        bar.Children.Add(copy);
        bar.Children.Add(before);
        bar.Children.Add(after);
        bar.Children.Add(status);

        void RefreshButtons()
        {
            copy.IsEnabled = _steps.SelectedItems.Count > 0;
            before.IsEnabled = after.IsEnabled = _copied.Length > 0;
            status.Text = _copied.Length == 0 ? "" : $"已复制 {_copied.Length} 步";
        }

        copy.Click += (_, _) => RefreshButtons();
        _steps.SelectionChanged += (_, _) => RefreshButtons();
        RefreshButtons();
        return bar;
    }

    private int[] SelectedIndices() => _steps.SelectedItems.Cast<object>().Select(_steps.Items.IndexOf).Order().ToArray();

    private int InsertionIndex(bool after)
    {
        var selected = SelectedIndices();
        if (selected.Length == 0) return after ? _moves.Count : 0;
        return after ? selected[^1] + 1 : selected[0];
    }

    private void Add(CombatAction action) => Insert(InsertionIndex(after: true), [new(action, 2000)]);

    private void Insert(int index, IReadOnlyList<CombatMove> moves)
    {
        if (_moves.Count + moves.Count > CombatTemplates.MaxSteps)
        {
            AssistantDialog.Show(this, $"每个模板最多 {CombatTemplates.MaxSteps} 步。", Title);
            return;
        }
        _moves.InsertRange(index, moves);
        Draw(index, moves.Count);
    }

    private void MoveSelection(int destination)
    {
        var indices = SelectedIndices();
        if (indices.Length == 0) return;
        var index = destination - indices.Count(item => item < destination);
        if (indices.SequenceEqual(Enumerable.Range(index, indices.Length))) return;
        var moves = indices.Select(item => _moves[item]).ToArray();
        for (int i = indices.Length - 1; i >= 0; i--) _moves.RemoveAt(indices[i]);
        _moves.InsertRange(index, moves);
        Draw(index, moves.Length);
    }

    private void SelectForEdit(int index)
    {
        if (!_steps.SelectedItems.Contains(_steps.Items[index])) _steps.SelectedIndex = index;
    }

    private void Draw(int selected, int selectionCount = 1)
    {
        _steps.Items.Clear();
        for (var i = 0; i < _moves.Count; i++)
        {
            var index = i;
            var row = new DockPanel { Margin = new Thickness(2, 3, 2, 3) };
            var controls = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var delay = new TextBox
            {
                Width = 88,
                VerticalAlignment = VerticalAlignment.Center,
                TextAlignment = TextAlignment.Right,
                Text = _moves[i].DelayMs.ToString()
            };
            delay.SetResourceReference(StyleProperty, "CompactTextBox");
            AutomationProperties.SetName(delay, $"第 {i + 1} 步间隔（毫秒）");
            delay.GotKeyboardFocus += (_, _) => SelectForEdit(index);
            delay.TextChanged += (_, _) => _moves[index] = _moves[index] with { DelayMs = int.TryParse(delay.Text, out var ms) ? ms : -1 };
            controls.Children.Add(delay);
            var up = Button("↑", () => Swap(index, index - 1)); up.IsEnabled = i > 0;
            var down = Button("↓", () => Swap(index, index + 1)); down.IsEnabled = i + 1 < _moves.Count;
            controls.Children.Add(up); controls.Children.Add(down);
            controls.Children.Add(Button("复制", () => Insert(index + 1, [_moves[index]])));
            controls.Children.Add(Button("删除", () => { _moves.RemoveAt(index); Draw(Math.Min(index, _moves.Count - 1)); }));
            DockPanel.SetDock(controls, Dock.Right); row.Children.Add(controls);
            var grip = new TextBlock { Text = "⠿", FontSize = 16, HorizontalAlignment = HorizontalAlignment.Center };
            grip.SetResourceReference(TextBlock.ForegroundProperty, "HandleInk");
            var handle = new Border
            {
                Tag = RouteDragList.SelectionDragHandle,
                Width = 24,
                Margin = new Thickness(0, 0, 4, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Background = Brushes.Transparent,
                Cursor = Cursors.SizeAll,
                ToolTip = "拖动排序，已选中的步骤会一起移动",
                Child = grip
            };
            AutomationProperties.SetName(handle, $"第 {i + 1} 步拖动把手");
            row.Children.Add(handle);
            row.Children.Add(new TextBlock { Text = $"{i + 1}.", Width = 30, VerticalAlignment = VerticalAlignment.Center });
            var action = new ComboBox
            {
                ItemsSource = ActionNames,
                SelectedIndex = Array.IndexOf(Actions, _moves[i].Action),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0)
            };
            AutomationProperties.SetName(action, $"第 {i + 1} 步动作");
            action.GotKeyboardFocus += (_, _) => SelectForEdit(index);
            action.SelectionChanged += (_, _) =>
            {
                if (action.SelectedIndex >= 0)
                    _moves[index] = _moves[index] with { Action = Actions[action.SelectedIndex] };
            };
            row.Children.Add(action);
            _steps.Items.Add(row);
        }
        if (selected < 0 || selected >= _steps.Items.Count) return;
        _steps.SelectedIndex = selected;
        for (int i = selected + 1; i < selected + selectionCount; i++) _steps.SelectedItems.Add(_steps.Items[i]);
        _steps.ScrollIntoView(_steps.SelectedItem);
    }

    private void Swap(int a, int b)
    {
        (_moves[a], _moves[b]) = (_moves[b], _moves[a]);
        Draw(b);
    }

    private void Save()
    {
        try
        {
            var result = new CombatTemplate(_name.Text.Trim(), _moves.ToArray());
            CombatTemplates.Validate(result);
            Result = result;
            DialogResult = true;
        }
        catch (System.IO.InvalidDataException ex) { AssistantDialog.Show(this, ex.Message, Title); }
    }
}

