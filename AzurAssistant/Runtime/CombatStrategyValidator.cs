using System.IO;

namespace AzurAssistant.Runtime;

internal static class CombatStrategyValidator
{
    private const int MaxRules = 64, MaxActions = 128, MaxConditions = 512;
    private const int MaxTime = 3_600_000;

    internal static void Validate(CombatStrategy strategy)
    {
        var error = Inspect(strategy).FirstOrDefault(x => !x.Warning);
        if (error != null) throw new InvalidDataException($"[{error.Code}] {error.Path} {error.Message}");
    }

    internal static IReadOnlyList<StrategyIssue> Inspect(CombatStrategy? strategy)
    {
        var issues = new List<StrategyIssue>();
        void Error(string code, string path, string message) => issues.Add(new(code, path, message));
        if (strategy is not { Version: 3 })
        {
            Error("version", "Version", "战斗策略文件格式不受支持，请检查文件或重新导出。");
            return issues;
        }
        if (!CombatTemplates.ValidName(strategy.Name) ||
            string.Equals(strategy.Name, CombatTemplates.BuiltInName, StringComparison.OrdinalIgnoreCase))
            Error("name", "Name", "请使用有效且不占用内置名称的策略名。");
        if (strategy.Author?.Length > 64 || strategy.Description?.Length > 1024)
            Error("metadata", "Author/Description", "作者最多 64 字，说明最多 1024 字。");
        if (strategy.Rules is not { Length: > 0 and <= MaxRules } rules)
        {
            Error("rule_count", "Rules", $"规则数量须在 1 到 {MaxRules} 之间。");
            return issues;
        }
        var links = new Dictionary<string, List<(string Id, string Path)>>(StringComparer.OrdinalIgnoreCase);
        int conditions = 0;
        bool enabled = false, fallback = false;
        for (int i = 0; i < rules.Length; i++)
        {
            var rule = rules[i];
            string path = $"Rules[{i}]";
            if (rule is null) { Error("rule", path, "规则为空。"); continue; }
            if (string.IsNullOrEmpty(rule.Id) || rule.Id.Length > 48 ||
                !rule.Id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
            { Error("id", path + ".Id", "使用 1 到 48 位英文、数字、短横或下划线。"); continue; }
            var references = new List<(string, string)>();
            if (!links.TryAdd(rule.Id, references)) Error("duplicate", path + ".Id", "规则编号重复。");
            if (string.IsNullOrWhiteSpace(rule.Name) || rule.Name.Length > 64)
                Error("rule_name", path + ".Name", "规则名须为 1 到 64 字。");
            if (!Enum.IsDefined(rule.Target) || !Enum.IsDefined(rule.Failure) || !Enum.IsDefined(rule.Interruption))
                Error("policy", path, "目标或执行方式无效。");
            if (rule.FirstDelayMs is < 0 or > MaxTime || rule.MinIntervalMs is < 0 or > MaxTime ||
                rule.MaxCompletions is < 1 or > 10000) Error("limits", path, "延时、间隔或次数超出范围。");

            CheckCondition(rule.When, path + ".When", 1);
            int actions = 0;
            CheckActions(rule.Actions, path + ".Actions", 1, 1);
            if (!rule.Enabled) continue;
            enabled = true;
            if (rule.When?.Kind == ConditionKind.Always && rule.MaxCompletions is null)
            {
                fallback = true;
                if (rule.MinIntervalMs == 0 && rules.Skip(i + 1).Any(r => r?.Enabled == true))
                    issues.Add(new("starvation", path, "常驻规则可能阻塞后续规则，请设置间隔或调低优先级。", true));
            }

            void CheckCondition(CombatCondition? c, string location, int depth)
            {
                if (++conditions > MaxConditions || depth > 6)
                { Error("condition_depth", location, "条件超过 6 层或总数超过 512。"); return; }
                if (c == null) { Error("condition", location, "缺少条件。"); return; }
                var k = c.Kind;
                bool group = k is ConditionKind.All or ConditionKind.Any or ConditionKind.Not;
                bool skill = k is ConditionKind.SkillReady or ConditionKind.SkillCooling or ConditionKind.SinceSkillSuccess;
                bool reference = k is ConditionKind.SinceAttempt or ConditionKind.SinceSuccess or ConditionKind.CompletionCount;
                bool number = reference || k is ConditionKind.BattleElapsed or ConditionKind.OnFieldElapsed or ConditionKind.SinceSkillSuccess;
                bool slot = k is ConditionKind.ActiveSlot or ConditionKind.SinceSkillSuccess;
                if (!Enum.IsDefined(k) || (c.Slot != null) != slot || c.Slot is < 1 or > 3 ||
                    (c.Skill != null) != skill || (c.Skill is { } s && !Enum.IsDefined(s)) ||
                    (c.RuleId != null) != reference || (c.Value != null) != number ||
                    c.Value is < 0 or > MaxTime || k == ConditionKind.CompletionCount && c.Value is < 1 or > 10000 ||
                    (c.Children != null) != group)
                { Error("condition_args", location, "请核对条件种类、槽位、技能、引用和下限。"); return; }
                if (reference) references.Add((c.RuleId!, location + ".RuleId"));
                if (!group) return;
                if (c.Children is not { Length: > 0 and <= 32 } children || k == ConditionKind.Not && children.Length != 1)
                { Error("children", location, "组合条件须含 1 到 32 项，取反只能含一项。"); return; }
                for (int j = 0; j < children.Length && conditions <= MaxConditions; j++)
                    CheckCondition(children[j], $"{location}.Children[{j}]", depth + 1);
            }

            void CheckActions(CombatInstruction[]? items, string location, int depth, int multiplier)
            {
                if (items is not { Length: > 0 and <= MaxActions } || depth > 4)
                { Error("actions", location, "动作组须有 1 到 128 项，最多 4 层。"); return; }
                for (int j = 0; j < items.Length; j++)
                {
                    string at = $"{location}[{j}]";
                    var a = items[j];
                    if (a == null) { Error("action", at, "动作为空。"); continue; }
                    if ((actions += multiplier) > MaxActions)
                    { Error("expansion", at, "单组展开后含重复节点不得超过 128 项。"); return; }
                    var k = a.Kind;
                    bool cast = k is InstructionKind.E or InstructionKind.Q or InstructionKind.R;
                    bool duration = k is InstructionKind.Wait or InstructionKind.HeavyAttack or InstructionKind.Attack;
                    bool repeat = k == InstructionKind.Repeat;
                    if (!Enum.IsDefined(k) || (a.Slot != null) != (k == InstructionKind.Switch) || a.Slot is < 1 or > 3 ||
                        (a.Actions != null) != repeat || (a.Until != null) != (k == InstructionKind.WaitUntil) ||
                        !cast && a.OnlyIfReady != null || (!duration && a.DurationMs != null) ||
                        !repeat && k != InstructionKind.Attack && a.Count != null || a.AfterMs is < 0 or > 10000 ||
                        (a.TimeoutMs != null && !cast && k is not (InstructionKind.Switch or InstructionKind.Return or InstructionKind.WaitUntil)) ||
                        a.TimeoutMs is < 80 or > 30000)
                    { Error("action_args", at, "动作类型、槽位、参数或超时不匹配。"); continue; }
                    switch (k)
                    {
                        case InstructionKind.Attack:
                            if ((a.Count != null) == (a.DurationMs != null) || a.Count is < 1 or > 64 ||
                                a.DurationMs is < 80 or > 10000) Error("attack", at, "普攻需指定 1–64 次或持续 80–10000 毫秒，不能同时指定。");
                            break;
                        case InstructionKind.HeavyAttack:
                            if (a.DurationMs is not (>= 10 and <= 1000))
                                Error("hold", at, "当前本地和云端仅允许连续按住 10–1000 毫秒。");
                            break;
                        case InstructionKind.Wait:
                            if (a.DurationMs is not (>= 1 and <= 30000)) Error("wait", at, "等待须为 1–30000 毫秒。");
                            break;
                        case InstructionKind.WaitUntil:
                            if (a.TimeoutMs == null) Error("timeout", at, "条件等待必须设置超时。");
                            CheckCondition(a.Until, at + ".Until", 1);
                            break;
                        case InstructionKind.Repeat:
                            if (a.Count is not (>= 1 and <= 16)) Error("repeat", at, "重复次数须为 1–16。");
                            else CheckActions(a.Actions, at + ".Actions", depth + 1, multiplier * a.Count.Value);
                            break;
                        case InstructionKind.EndGroup:
                            if (j != items.Length - 1 || j == 0 || a.AfterMs != 0)
                                Error("end_group", at, "结束指令须紧跟有效动作且位于组尾。");
                            break;
                    }
                }
            }
        }

        var visiting = new HashSet<string>(links.Comparer);
        var done = new HashSet<string>(links.Comparer);
        void Visit(string id)
        {
            if (!done.Add(id)) return;
            visiting.Add(id);
            foreach (var (destination, path) in links[id])
            {
                if (!links.ContainsKey(destination)) Error("missing", path, "引用的规则不存在。");
                else if (visiting.Contains(destination)) Error("cycle", path, "规则引用形成循环。");
                else Visit(destination);
            }
            visiting.Remove(id);
        }
        foreach (var id in links.Keys) Visit(id);
        if (!enabled) Error("disabled", "Rules", "请启用至少一条规则。");
        else if (!fallback) issues.Add(new("fallback", "Rules", "没有常驻兜底规则，所有条件不满足时将等待。", true));
        return issues;
    }
}
