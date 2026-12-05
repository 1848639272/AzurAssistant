using System.Windows;
using System.Windows.Controls;
using AzurAssistant.Runtime;

namespace AzurAssistant.UI;

internal sealed class CombatTemplateWindow : Window
{
    private readonly TextBox _name = new();
    private readonly ListBox _steps = new();
    private readonly List<CombatMove> _moves;
    private readonly ComboBox _slot = new() { Width = 58, ItemsSource = new[] { 1, 2, 3 }, SelectedIndex = 0 };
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
                Text = "从 1 号位开始，每个槽位站场约 10 秒，按 1 → 2 → 3 循环。优先尝试就绪的 R、E、Q，技能间留出衔接时间，空档普攻。看到破韧盾牌和 F 时优先交互。要自行编排动作，请新建自定义模板。" });
            info.Children.Add(Button("关闭", Close));
            Content = info;
            SizeToContent = SizeToContent.Height;
            MinHeight = 0;
            return;
        }
        var panel = new DockPanel { Margin = new Thickness(20) };
        var header = new StackPanel();
        header.Children.Add(new TextBlock { Text = "模板名称" });
        _name.Text = template?.Name ?? "";
        _name.Margin = new Thickness(0, 5, 0, 12);
        header.Children.Add(_name);
        var actions = new WrapPanel();
        actions.Children.Add(_slot);
        actions.Children.Add(Button("切换角色", () => Add((CombatAction)_slot.SelectedIndex)));
        foreach (var action in new[] { CombatAction.E, CombatAction.R, CombatAction.Q, CombatAction.Attack, CombatAction.HeavyAttack })
            actions.Children.Add(Button(Label(action), () => Add(action)));
        header.Children.Add(actions);
        header.Children.Add(new TextBlock { Text = "执行顺序　／　到下一步的间隔（毫秒）", Margin = new Thickness(0, 8, 0, 6) });
        DockPanel.SetDock(header, Dock.Top);
        panel.Children.Add(header);
        var save = Button("保存模板", Save);
        save.HorizontalAlignment = HorizontalAlignment.Right;
        DockPanel.SetDock(save, Dock.Bottom);
        panel.Children.Add(save);
        panel.Children.Add(_steps);
        _steps.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        Content = panel;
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

    private void Add(CombatAction action)
    {
        _moves.Add(new(action, 2000));
        Draw(_moves.Count - 1);
    }

    private void Draw(int selected)
    {
        _steps.Items.Clear();
        for (var i = 0; i < _moves.Count; i++)
        {
            var index = i;
            var row = new DockPanel { Margin = new Thickness(2, 3, 2, 3) };
            var controls = new StackPanel { Orientation = Orientation.Horizontal };
            var delay = new TextBox { Width = 64, VerticalContentAlignment = VerticalAlignment.Center, Text = _moves[i].DelayMs.ToString() };
            delay.TextChanged += (_, _) => _moves[index] = _moves[index] with { DelayMs = int.TryParse(delay.Text, out var ms) ? ms : -1 };
            controls.Children.Add(delay);
            var up = Button("↑", () => Swap(index, index - 1)); up.IsEnabled = i > 0;
            var down = Button("↓", () => Swap(index, index + 1)); down.IsEnabled = i + 1 < _moves.Count;
            controls.Children.Add(up); controls.Children.Add(down);
            controls.Children.Add(Button("删除", () => { _moves.RemoveAt(index); Draw(index - 1); }));
            DockPanel.SetDock(controls, Dock.Right); row.Children.Add(controls);
            row.Children.Add(new TextBlock { Text = $"{i + 1}.  {Label(_moves[i].Action)}", VerticalAlignment = VerticalAlignment.Center });
            _steps.Items.Add(row);
        }
        if (selected >= 0 && selected < _steps.Items.Count)
        { _steps.SelectedIndex = selected; _steps.ScrollIntoView(_steps.SelectedItem); }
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
        catch (System.IO.InvalidDataException ex) { MessageBox.Show(this, ex.Message, Title); }
    }
}

