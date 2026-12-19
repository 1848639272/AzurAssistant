using System.Text.RegularExpressions;
using AzurAssistant.Features.Commissions;
using AzurAssistant.Features.Routes;

namespace AzurAssistant.CloudGame;

/// <summary>
/// What a guarded run has done so far, parsed from log lines upstream's tasks already write.
/// These patterns must stay in sync with the author's log format; OfflineReplay network-resume runs the real
/// <c>TaskSequence</c> against this parser.
/// <list type="bullet">
/// <item><c>TaskSequence</c>: "[项目] 开始执行", "[项目] 完成：…", "[项目] 未完成：…";</item>
/// <item><c>RouteTask</c>: "[运行路线 · X] 路线 X：i/n，点名";</item>
/// <item><c>CommissionTask</c>: "本次已领取 N 份" (solo kinds) and "惊喜副本本次消耗 … 已领取 N 份" (crisis raids).</item>
/// </list>
/// </summary>
internal sealed class CloudRunProgress
{
    private static readonly Regex Prefixed = new(@"^\[(?<task>[^\]]+)\] (?<text>.*)$", RegexOptions.Singleline | RegexOptions.CultureInvariant);
    private static readonly Regex RoutePoint = new(@"^路线 (?<route>.+?)：(?<i>\d+)/(?<n>\d+)，", RegexOptions.CultureInvariant);
    private static readonly Regex SoloClaims = new(@"本次已领取 (?<n>\d+) 份", RegexOptions.CultureInvariant);
    private static readonly Regex CrisisClaims = new(@"^(?<type>惊喜副本|普通副本)本次消耗 \d+ 个.*?已领取 (?<n>\d+) 份", RegexOptions.CultureInvariant);
    internal const string RoutePrefix = "运行路线 · ";
    internal const string JourneyName = "进入游戏";
    internal const string ExitName = "关闭游戏";

    private readonly object _gate = new();
    private readonly List<string> _started = [];
    private readonly Dictionary<string, bool> _finished = new();
    private readonly Dictionary<string, (int Point, int Total)> _routes = new();
    private readonly Dictionary<(CommissionKind, string?), int> _claims = new();
    private readonly List<string> _incomplete = [];

    public AncestralWarSongProgress Ancestral { get; } = new();

    public void Observe(string message)
    {
        var m = Prefixed.Match(message);
        if (!m.Success) return;
        var task = m.Groups["task"].Value;
        var text = m.Groups["text"].Value;
        try { ObserveLocked(task, text); }
        finally
        {
            // Raised after the line was recorded and outside the lock (the handler may read the progress).
            if (text.StartsWith("未完成：", StringComparison.Ordinal)) ItemIncomplete?.Invoke(task, text);
        }
    }

    public event Action<string, string>? ItemIncomplete;

    /// <summary>An item upstream judged incomplete runs again after all, so it becomes the current item again.</summary>
    public void Reopen(string task)
    {
        lock (_gate)
        {
            _finished.Remove(task);
            _incomplete.Remove(task);
            if (!_started.Contains(task)) _started.Add(task);
        }
    }

    private void ObserveLocked(string task, string text)
    {
        lock (_gate)
        {
            // Upstream's 关闭游戏 logs 「开始：关闭游戏」, not 「开始执行」.
            if (text == "开始执行" || task == ExitName && text.StartsWith("开始", StringComparison.Ordinal))
            {
                if (!_started.Contains(task)) _started.Add(task);
                _finished.Remove(task);
                return;
            }
            if (text.StartsWith("完成：", StringComparison.Ordinal)) { _finished[task] = true; return; }
            if (text.StartsWith("未完成：", StringComparison.Ordinal))
            {
                _finished[task] = false;
                if (!_incomplete.Contains(task)) _incomplete.Add(task);
                return;
            }
            if (RoutePoint.Match(text) is { Success: true } r)
            {
                // A standalone route logs under its own task name; inside 一条龙 under the item name. Both are 运行路线 · X.
                _routes[RoutePrefix + r.Groups["route"].Value] = (int.Parse(r.Groups["i"].Value), int.Parse(r.Groups["n"].Value));
                return;
            }
            if (CommissionKindOf(task) is { } kind)
            {
                if (kind == CommissionKind.Crisis && CrisisClaims.Match(text) is { Success: true } c)
                    _claims[(kind, c.Groups["type"].Value)] = int.Parse(c.Groups["n"].Value);
                else if (kind != CommissionKind.Crisis && SoloClaims.Match(text) is { Success: true } s)
                    _claims[(kind, kind == CommissionKind.Daily && task != "日常委托" ? task : null)] = int.Parse(s.Groups["n"].Value);
            }
        }
    }

    /// <summary>A route run outside 一条龙: its own start counts as the item start.</summary>
    public void BeginStandalone(string taskName) { lock (_gate) if (!_started.Contains(taskName)) _started.Add(taskName); }

    /// <summary>A resumed route part ended (it runs outside upstream's sequence, which would have logged 完成 / 未完成).</summary>
    public void FinishItem(string taskName, bool success)
    {
        lock (_gate)
        {
            _finished[taskName] = success;
            if (!success && !_incomplete.Contains(taskName)) _incomplete.Add(taskName);
        }
    }

    /// <summary>The item that started and has not finished (the one a disconnect interrupted), or null.</summary>
    public string? Current { get { lock (_gate) return _started.LastOrDefault(t => !_finished.ContainsKey(t)); } }

    /// <summary>Items that finished (completed, or judged incomplete by upstream and skipped): never done again.</summary>
    public IReadOnlyList<string> Finished { get { lock (_gate) return [.. _started.Where(_finished.ContainsKey)]; } }

    public IReadOnlyList<string> Incomplete { get { lock (_gate) return [.. _incomplete]; } }

    public bool ExitStarted { get { lock (_gate) return _started.Contains(ExitName); } }

    /// <summary>The 1-based point a route was working on, or null when it never reached a point.</summary>
    public int? RoutePointOf(string routeTaskName) { lock (_gate) return _routes.TryGetValue(routeTaskName, out var r) ? r.Point : null; }

    /// <summary>Claims confirmed before the interruption (cumulative, as the commission logged them); 0 when none.</summary>
    public int ClaimsFor(CommissionKind kind, string? type) { lock (_gate) return _claims.TryGetValue((kind, type), out var n) ? n : 0; }

    public void ResetRoute(string routeTaskName) { lock (_gate) _routes.Remove(routeTaskName); }

    public void Forget(string task) { lock (_gate) { _started.Remove(task); _finished.Remove(task); } }

    public static CommissionKind? CommissionKindOf(string taskName) => taskName switch
    {
        "日常委托" => CommissionKind.Daily, "往厄残影" => CommissionKind.Weekly, "主线委托" => CommissionKind.Story, "危机讨伐" => CommissionKind.Crisis,
        _ when taskName.StartsWith("日常委托 ", StringComparison.Ordinal) => CommissionKind.Daily,
        _ => null
    };

    /// <summary>
    /// The rest of <paramref name="route"/> from the 1-based <paramref name="point"/> on, as a route of its own; with
    /// <paramref name="fromTeleport"/> from the last teleport step at or before it instead. Null when there is no such start.
    /// </summary>
    public static RouteDefinition? RemainingRoute(RouteDefinition route, int point, bool fromTeleport) => RemainingRoute(route, point, fromTeleport, out _);

    /// <param name="start">The 1-based point of <paramref name="route"/> the result starts with.</param>
    public static RouteDefinition? RemainingRoute(RouteDefinition route, int point, bool fromTeleport, out int start)
    {
        var index = Math.Clamp(point, 1, route.Points.Count) - 1;
        start = index + 1;
        if (fromTeleport)
        {
            var teleport = -1;
            for (var i = index; i >= 0; i--) if (route.Points[i].TeleportId is not null) { teleport = i; break; }
            if (teleport < 0) return null;
            index = teleport;
            start = index + 1;
        }
        if (index == 0) return route;
        var points = route.Points.Skip(index).ToArray();
        return route with { Map = points[0].Map ?? route.Map, Points = points };
    }
}
