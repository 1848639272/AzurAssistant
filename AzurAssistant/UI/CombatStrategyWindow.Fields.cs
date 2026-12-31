using System.Windows;
using System.Windows.Controls;
using AzurAssistant.Runtime;

namespace AzurAssistant.UI;

internal sealed partial class CombatStrategyWindow
{
    private static readonly string[] Conditions = ["总是", "全部满足", "任一满足", "取反", "当前出战位", "技能就绪", "技能冷却",
        "目标有效", "锁定目标", "显示破韧", "本场经过", "本次上场时长", "距离上次尝试", "距离上次成功", "距离上次技能成功",
        "已完成次数", "上个动作成功", "上组成功"];
    private static readonly string[] Instructions = ["切换角色", "返回原位", "普攻", "重击", "E", "Q", "R", "等待", "等待条件", "重复", "结束本组"];
    private static readonly string[] Slots = ["1 号位", "2 号位", "3 号位"];
    private static string Summary(CombatRule rule)
    {
        string condition = Conditions[(int)rule.When.Kind];
        if (rule.When.Skill != null) condition += " " + rule.When.Skill;
        if (rule.When.Slot != null) condition += " " + rule.When.Slot + " 号";
        if (rule.When.Children is { } children) condition += $"（{children.Length} 项）";
        var prefix = rule.Target != CombatTarget.Current ? (int)rule.Target + " 号 · " : "";
        return prefix + condition + " → " + string.Join("、", rule.Actions.Take(4).Select(a => Instructions[(int)a.Kind])) +
            (rule.Actions.Length > 4 ? "…" : "");
    }

    private static ComboBox Choice(Panel panel, string label, string[] options, int value, Action<int> update)
    {
        var box = new ComboBox { ItemsSource = options, SelectedIndex = value, MinWidth = 94, MaxWidth = 310 };
        box.SelectionChanged += (_, _) => { if (box.SelectedIndex >= 0) update(box.SelectedIndex); };
        AddField(panel, label, box);
        return box;
    }

    private static TextBox Number(Panel panel, string label, int? value, Action<int?> update, bool optional = false)
    {
        var box = new TextBox { Text = value?.ToString() ?? "", Width = 105, ToolTip = optional ? "留空使用默认值" : "请输入非负整数" };
        box.TextChanged += (_, _) =>
        {
            if (optional && string.IsNullOrWhiteSpace(box.Text)) update(null);
            else update(int.TryParse(box.Text, out var n) && n >= 0 ? n : -1);
        };
        AddField(panel, label, box);
        return box;
    }

    private static WrapPanel Row(Panel parent)
    {
        var line = new WrapPanel();
        parent.Children.Add(line);
        return line;
    }

    private void DrawForm(bool keepPosition = false)
    {
        double offset = keepPosition ? _scroll.VerticalOffset : 0;
        _form.Children.Clear();
        _form.Children.Add(Heading($"规则 {_selected + 1}　·　执行设置"));
        var title = new TextBox { Text = Current.Name, ToolTip = "稳定编号 " + Current.Id };
        title.TextChanged += (_, _) => Current = Current with { Name = title.Text };
        AddField(_form, "规则名称", title);
        var row = Row(_form);
        Choice(row, "目标", ["当前位", ..Slots], (int)Current.Target, i => Current = Current with { Target = (CombatTarget)i });
        Choice(row, "打断方式", ["动作间重判", "仅紧急打断", "保护至组尾"], (int)Current.Interruption,
            i => Current = Current with { Interruption = (CombatInterruption)i });
        Choice(row, "失败处理", ["结束本组", "跳过该步", "安全重试一次"], (int)Current.Failure,
            i => Current = Current with { Failure = (CombatFailure)i });
        row = Row(_form);
        Number(row, "首次延迟", Current.FirstDelayMs, n => Current = Current with { FirstDelayMs = n!.Value });
        Number(row, "最短间隔", Current.MinIntervalMs, n => Current = Current with { MinIntervalMs = n!.Value });
        Number(row, "次数上限（可空）", Current.MaxCompletions, n => Current = Current with { MaxCompletions = n }, true);
        _form.Children.Add(Heading("触发条件"));
        Condition(_form, () => Current.When, c => Current = Current with { When = c }, 1);
        _form.Children.Add(Heading("动作顺序"));
        Actions(_form, () => Current.Actions, a => Current = Current with { Actions = a }, 1);
        _form.Children.Add(Note("切人失败会结束本组。只有确认仍在原位的切人或条件等待允许重试。单组最长 45 秒。"));
        _scroll.ScrollToVerticalOffset(offset);
    }

    // 所有修改都沿当前路径复制数组。复制规则时未编辑的节点可安全共享。
    private static T[] Replace<T>(T[] source, int i, T value)
    {
        var items = (T[])source.Clone();
        items[i] = value;
        return items;
    }

    private CombatCondition NewCondition(ConditionKind kind) => kind switch
    {
        ConditionKind.All or ConditionKind.Any or ConditionKind.Not => new(kind, Children: [new(ConditionKind.HasTarget)]),
        ConditionKind.SkillReady or ConditionKind.SkillCooling => new(kind, Skill: CombatSkill.E),
        ConditionKind.ActiveSlot => new(kind, Slot: 1),
        ConditionKind.SinceSkillSuccess => new(kind, 1, CombatSkill.E, 3000),
        ConditionKind.SinceAttempt or ConditionKind.SinceSuccess or ConditionKind.CompletionCount =>
            new(kind, Value: kind == ConditionKind.CompletionCount ? 1 : 1000,
                RuleId: _rows.FirstOrDefault(r => r.Id != Current.Id)?.Id ?? ""),
        ConditionKind.BattleElapsed or ConditionKind.OnFieldElapsed => new(kind, Value: 1000),
        _ => new(kind)
    };

    private void Condition(Panel parent, Func<CombatCondition> get, Action<CombatCondition> set, int depth)
    {
        var item = get();
        var line = Row(parent);
        Choice(line, "判断", Conditions, (int)item.Kind, i =>
        {
            if (depth >= 6 && i is 1 or 2 or 3) _status.Text = "组合条件最多 6 层。";
            else set(NewCondition((ConditionKind)i));
            DrawForm(true);
        });
        if (item.Slot != null)
            Choice(line, "位置", Slots, item.Slot.Value - 1, i => set(get() with { Slot = i + 1 }));
        if (item.Skill != null)
            Choice(line, "技能", ["E", "Q", "R"], (int)item.Skill, i => set(get() with { Skill = (CombatSkill)i }));
        if (item.RuleId != null)
        {
            var others = _rows.Where(r => r.Id != Current.Id).ToList();
            var index = others.FindIndex(r => string.Equals(r.Id, item.RuleId, StringComparison.OrdinalIgnoreCase));
            Choice(line, "引用规则", others.Select(r => r.Name).ToArray(), index, i => set(get() with { RuleId = others[i].Id }));
            if (index < 0) parent.Children.Add(Note("请先添加并选择另一条规则。"));
        }
        if (item.Value != null)
            Number(line, item.Kind == ConditionKind.CompletionCount ? "至少（次）" : "至少（毫秒）", item.Value,
                n => set(get() with { Value = n }));
        if (item.Children == null) return;
        var stack = new StackPanel { Margin = new(14, 0, 0, 0) };
        parent.Children.Add(stack);
        for (int j = 0; j < item.Children.Length; j++)
        {
            int i = j;
            Condition(stack, () => get().Children![i], child => set(get() with { Children = Replace(get().Children!, i, child) }), depth + 1);
            if (item.Children.Length > 1)
                stack.Children.Add(Btn("移除此条件", () =>
                {
                    set(get() with { Children = get().Children!.Where((_, j) => j != i).ToArray() });
                    DrawForm(true);
                }));
        }
        if (item.Kind != ConditionKind.Not && item.Children.Length < 32)
            stack.Children.Add(Btn("＋ 添加子条件", () =>
            {
                set(get() with { Children = [..get().Children!, new(ConditionKind.HasTarget)] });
                DrawForm(true);
            }));
    }

    private static CombatInstruction NewAction(InstructionKind kind) => kind switch
    {
        InstructionKind.Switch => new(kind, Slot: 1),
        InstructionKind.Attack => new(kind, DurationMs: 450),
        InstructionKind.HeavyAttack => new(kind, DurationMs: 1000),
        InstructionKind.Wait => new(kind, DurationMs: 300),
        InstructionKind.WaitUntil => new(kind, TimeoutMs: 3000, Until: new(ConditionKind.HasTarget)),
        InstructionKind.Repeat => new(kind, Count: 2, Actions: [new(InstructionKind.Attack, Count: 1)]),
        InstructionKind.E or InstructionKind.Q or InstructionKind.R => new(kind, OnlyIfReady: true),
        _ => new(kind)
    };

    private void Actions(Panel parent, Func<CombatInstruction[]> get, Action<CombatInstruction[]> set, int depth)
    {
        var array = get();
        for (int j = 0; j < array.Length; j++)
        {
            int i = j;
            CombatInstruction Read() => get()[i];
            void Put(CombatInstruction value) => set(Replace(get(), i, value));
            void MoveAction(int offset)
            {
                int to = i + offset;
                if (to < 0 || to >= get().Length) return;
                var updated = get().ToArray();
                (updated[i], updated[to]) = (updated[to], updated[i]);
                set(updated);
                DrawForm(true);
            }
            var a = Read();
            var line = Row(parent);
            Choice(line, $"第 {i + 1} 步", Instructions, (int)a.Kind, k =>
            {
                if (depth >= 4 && (InstructionKind)k == InstructionKind.Repeat) _status.Text = "动作最多嵌套 4 层。";
                else Put(NewAction((InstructionKind)k));
                DrawForm(true);
            });
            if (a.Slot != null) Choice(line, "切换到", Slots, a.Slot.Value - 1, n => Put(Read() with { Slot = n + 1 }));
            if (a.Kind == InstructionKind.Attack)
                Choice(line, "普攻方式", ["连续窗口", "指定次数"], a.Count != null ? 1 : 0, n =>
                {
                    Put(Read() with { Count = n == 1 ? 1 : null, DurationMs = n == 0 ? 450 : null });
                    DrawForm(true);
                });
            if (a.DurationMs != null)
                Number(line, a.Kind == InstructionKind.HeavyAttack ? "按住（≤ 1000）" : "持续时间", a.DurationMs, n => Put(Read() with { DurationMs = n }));
            if (a.Count != null) Number(line, "次数", a.Count, n => Put(Read() with { Count = n }));
            if (a.Kind is InstructionKind.E or InstructionKind.Q or InstructionKind.R)
                Choice(line, "冷却时", ["跳过技能", "等待就绪"], a.OnlyIfReady == false ? 1 : 0, n => Put(Read() with { OnlyIfReady = n == 0 }));
            if (a.Kind is InstructionKind.E or InstructionKind.Q or InstructionKind.R or InstructionKind.Switch or InstructionKind.Return or InstructionKind.WaitUntil)
                Number(line, "确认超时", a.TimeoutMs, n => Put(Read() with { TimeoutMs = n }), a.Kind != InstructionKind.WaitUntil);
            if (a.Kind != InstructionKind.EndGroup)
                Number(line, "动作后等待", a.AfterMs, n => Put(Read() with { AfterMs = n!.Value }));
            var tools = Bar(("↑", () => MoveAction(-1)), ("↓", () => MoveAction(1)));
            if (array.Length > 1) tools.Children.Add(Btn("删除", () =>
            {
                set(get().Where((_, j) => j != i).ToArray());
                DrawForm(true);
            }));
            tools.VerticalAlignment = VerticalAlignment.Bottom;
            line.Children.Add(tools);
            if (a.Until != null) Condition(parent, () => Read().Until!, c => Put(Read() with { Until = c }), 1);
            if (a.Actions != null)
            {
                var inner = new StackPanel { Margin = new(16, 0, 0, 4) };
                parent.Children.Add(inner);
                Actions(inner, () => Read().Actions!, items => Put(Read() with { Actions = items }), depth + 1);
            }
        }
        if (array.Length < 128) parent.Children.Add(Btn(depth == 1 ? "＋ 添加动作" : "＋ 添加重复动作", () =>
        {
            set([..get(), NewAction(InstructionKind.Attack)]);
            DrawForm(true);
        }));
    }
}
