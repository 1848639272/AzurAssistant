using System.Windows;
using System.Windows.Controls;
using AzurAssistant.Game.Combat;
using AzurAssistant.Runtime;

namespace AzurAssistant.UI;

internal sealed partial class CombatStrategyWindow
{
    private void Simulate()
    {
        if (!CheckDraft()) return;
        var window = CreateSimulation(Draft());
        window.Owner = this;
        ThemePalette.Apply(window, _dark);
        window.SetResourceReference(ForegroundProperty, "Ink");
        window.ShowDialog();
    }

    internal static Window CreateSimulation(CombatStrategy strategy)
    {
        var dialog = new Window { Title = "策略模拟 · " + strategy.Name, Width = Math.Min(760, SystemParameters.WorkArea.Width * .92),
            Height = Math.Min(730, SystemParameters.WorkArea.Height * .92), WindowStartupLocation = WindowStartupLocation.CenterOwner };
        dialog.SetResourceReference(BackgroundProperty, "CardBackground");
        var stack = new StackPanel { Margin = new(18) };
        dialog.Content = new ScrollViewer { Content = stack, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        stack.Children.Add(Heading("模拟当前画面"));
        stack.Children.Add(Note("不会连接游戏或发送按键。请填写当前时刻的状态，时间单位为毫秒。留空表示没有对应记录。"));
        var form = Row(stack);
        var slot = Choice(form, "出战位", ["未知", ..Slots], 1, _ => { });
        ComboBox State(string title, int initial, params string[] labels) => Choice(form, title, ["未知", ..labels], initial, _ => { });
        var e = State("E", 1, "就绪", "冷却");
        var q = State("Q", 2, "就绪", "冷却");
        var r = State("R", 2, "就绪", "冷却");
        var locked = State("锁定", 0, "已锁定", "未锁定");
        var target = State("目标", 1, "有效", "无目标");
        var shield = Choice(form, "破韧提示", ["无", "有"], 0, _ => { });
        var lastAction = State("上个动作", 0, "成功", "失败");
        var lastRule = State("上个动作组", 0, "成功", "失败");
        var time = Number(form, "本场经过", 5000, _ => { });
        var onField = Number(form, "上场时长", 2000, _ => { });
        var skillSlot = Choice(form, "技能所属位置", Slots, 0, _ => { });
        var skill = Choice(form, "历史技能", ["E", "Q", "R"], 0, _ => { });
        var skillTime = Number(form, "距技能成功", null, _ => { }, true);
        var history = new StackPanel();
        var rows = new List<(string Id, TextBox Count, TextBox Attempt, TextBox Success)>();
        foreach (var rule in strategy.Rules)
        {
            var row = Row(history);
            row.Children.Add(Note(rule.Name));
            rows.Add((rule.Id, Number(row, "完成次数", 0, _ => { }), Number(row, "距上次尝试", null, _ => { }, true),
                Number(row, "距上次成功", null, _ => { }, true)));
        }
        stack.Children.Add(new Expander { Header = "逐条设置规则历史", Content = history, Margin = new(6, 12, 0, 12) });
        var output = Note("");
        stack.Children.Add(Btn("模拟一次", Run));
        stack.Children.Add(output);
        Run();
        return dialog;

        static bool? StateOf(ComboBox box) => box.SelectedIndex switch { 1 => true, 2 => false, _ => null };
        static int Read(TextBox box) => int.TryParse(box.Text, out int n) && n >= 0 ? n : throw new ArgumentException("请输入非负整数。");
        void Run()
        {
            try
            {
                var elapsed = TimeSpan.FromMilliseconds(Read(time));
                TimeSpan? Past(TextBox field) => string.IsNullOrWhiteSpace(field.Text) ? null : elapsed - TimeSpan.FromMilliseconds(Read(field));
                var entries = rows.ToDictionary(row => row.Id, row => new CombatRuleHistory(Past(row.Attempt), Past(row.Success), Read(row.Count)));
                var skills = new Dictionary<(int, CombatSkill), TimeSpan>();
                if (Past(skillTime) is { } t) skills[(skillSlot.SelectedIndex + 1, (CombatSkill)skill.SelectedIndex)] = t;
                var decision = CombatSimulation.Preview(strategy, new(slot.SelectedIndex, StateOf(e), StateOf(q), StateOf(r),
                    StateOf(locked), StateOf(target), shield.SelectedIndex == 1, elapsed, TimeSpan.FromMilliseconds(Read(onField)),
                    entries, skills, StateOf(lastAction), StateOf(lastRule)));
                string first = decision.NextAction is { } a
                    ? $"选中「{decision.Rule!.Name}」　下一步 {Instructions[(int)a.Kind]}" + (a.Slot != null ? $" {a.Slot} 号位" : "")
                    : decision.Reason;
                output.Text = first + Environment.NewLine + string.Join(Environment.NewLine, decision.Checks!.Select((check, i) =>
                    $"{i + 1}. {strategy.Rules[i].Name}　{check.Reason}" + (check.NextCheckAt is { } at && at > elapsed
                        ? $" （{(at - elapsed).TotalMilliseconds:0} 毫秒后再检查）" : "")));
            }
            catch (ArgumentException ex) { output.Text = ex.Message; }
        }
    }
}
