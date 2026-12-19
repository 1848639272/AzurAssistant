using AzurAssistant.Contracts;

namespace AzurAssistant.Features.Commissions;

/// <summary>Find a visible list entry on a fresh frame. The caller confirms selection after the click.</summary>
internal static class CommissionListSearch
{
    internal static string NameKey(string name) => "name:" + CommissionRecognizer.Normalize(name);

    internal static async Task<CommissionFrame?> FindNameAsync(CommissionSession s, CommissionPage page, string name, CancellationToken token)
    {
        var chapters = page == CommissionPage.AncestralStage;
        var read = chapters ? CommissionRead.Navigation : CommissionRead.Choices;
        bool Found(CommissionObservation u) => chapters ? u.Name == name || u.Has(name) : u.Has(NameKey(name));
        bool Visible(CommissionObservation u) => u.Page == page && (!chapters || CanReadChapters(u, name));

        var current = await s.WaitAsync("读取可见列表", Visible, token, read);
        if (Found(current.Ui)) return current;
        var visible = VisibleNames(current.Ui);
        s.Log($"查找「{name}」：可见名称 [{string.Join("、", visible.Keys)}]");
        if (visible.Count == 0) throw new CommissionStepException("列表名称未识别，无法确认滚动覆盖，停止查找「" + name + "」");
        var directions = page switch
        {
            CommissionPage.Daily => new[] { "list-left", "list-right" },
            CommissionPage.Story => new[] { "story-left", "story-right" },
            CommissionPage.Crisis => new[] { "crisis-up", "crisis-down" },
            CommissionPage.Teams => new[] { "team-up", "team-down" },
            CommissionPage.AncestralStage => new[] { ChapterDirection(current.Ui, name) },
            _ => Array.Empty<string>()
        };
        foreach (var direction in directions)
        for (var scroll = 0; scroll < 8; scroll++)
        {
            var before = visible;
            var drag = await s.DragAsync(current, direction, "滚动查找「" + name + "」", token,
                chapters ? name : null);
            if (!drag.Dragged) return drag.Source;
            // The strip may have coasted since the search pass. Measure from the actual gesture frame.
            if (chapters) before = VisibleNames(drag.Source.Ui);
            current = await s.WaitAsync("重新识别滚动后的列表", u => Visible(u)
                && (!chapters || Found(u) || Advanced(before, u, direction)), token, read);
            visible = VisibleNames(current.Ui);
            var common = before.Keys.Intersect(visible.Keys, StringComparer.Ordinal).ToArray();
            s.Log($"查找「{name}」{direction} 第 {scroll + 1} 段：滚动前 [{string.Join("、", before.Keys)}]；"
                + $"滚动后 [{string.Join("、", visible.Keys)}]；共同名称 [{string.Join("、", common)}]");
            if (chapters && Found(current.Ui)) return current;
            if (visible.Count == 0) throw new CommissionStepException("列表名称未识别，无法确认滚动覆盖，停止查找「" + name + "」");
            if (common.Length == 0) throw new CommissionStepException("列表未确认重叠，可能跳过中间项，停止查找「" + name + "」");
            if (Found(current.Ui)) return current;
            if (!chapters && ListKey(visible) == ListKey(before)) break;
        }
        return null;
    }

    internal static bool CanReadChapters(CommissionObservation u, string name) =>
        u.Name.Length > 0 && (u.Name == name || u.Targets.Count >= 2);

    internal static string ChapterDirection(CommissionObservation u, string name)
    {
        var order = CommissionOptions.AncestralChapters;
        var earlier = order.TakeWhile(n => n != name).Count(u.Has);
        if (earlier == u.Targets.Count) return "ancestral-left";
        if (earlier == 0) return "ancestral-right";
        throw new CommissionStepException($"未能辨认列表中间的「{name}」，停止选章");
    }

    private static bool Advanced(IReadOnlyDictionary<string, ClientPoint> before, CommissionObservation after, string path)
    {
        var shared = before.Keys.Where(after.Has).ToArray();
        return shared.Length > 0 && shared.All(key => path == "ancestral-left"
            ? after.Targets[key].X < before[key].X - 6
            : after.Targets[key].X > before[key].X + 6);
    }

    private static IReadOnlyDictionary<string, ClientPoint> VisibleNames(CommissionObservation ui) =>
        ui.Page == CommissionPage.AncestralStage ? ui.Targets :
        ui.Targets
        .Where(t => t.Key.StartsWith("name:", StringComparison.Ordinal)
            && (ui.Page != CommissionPage.Daily || CommissionOptions.DailyChoices.Any(d => NameKey(d.Name) == t.Key))
            && (ui.Page != CommissionPage.Story || ui.Chapter is { } chapter
                && CommissionOptions.GetStoryChoices(chapter).Any(name => NameKey(name) == t.Key)))
        .ToDictionary(t => t.Key[5..], t => t.Value, StringComparer.Ordinal);
    private static string ListKey(IReadOnlyDictionary<string, ClientPoint> names) => string.Join("|", names
        .OrderBy(t => t.Key).Select(t => $"{t.Key}:{t.Value.X / 10}:{t.Value.Y / 10}"));
}
