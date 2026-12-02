using AzurAssistant.Runtime;

namespace AzurAssistant.CloudGame;

/// <summary>
/// The cloud-only shortcuts: collapse the sidebar, full screen, and 「记录当前点」 while recording a route.
/// They use the same rules as the upstream task shortcuts (<see cref="HotkeyBinding"/>) and must not repeat each other or
/// the pause / stop shortcuts.
/// </summary>
internal sealed record CloudHotkeySet(HotkeyBinding Collapse, HotkeyBinding Fullscreen, HotkeyBinding RecordPoint)
{
    public const string DefaultCollapse = "F8";
    public const string DefaultFullscreen = "F11";
    public const string DefaultRecordPoint = "F7";

    public static CloudHotkeySet Default
    {
        get
        {
            HotkeyBinding.TryParse(DefaultCollapse, out var collapse, out _);
            HotkeyBinding.TryParse(DefaultFullscreen, out var fullscreen, out _);
            HotkeyBinding.TryParse(DefaultRecordPoint, out var record, out _);
            return new(collapse, fullscreen, record);
        }
    }

    /// <summary>Parses and checks the three against each other and against pause / stop. Error text is for the user.</summary>
    public static bool TryParse(string? collapse, string? fullscreen, string? recordPoint, string? pause, string? stop, out CloudHotkeySet set, out string? error)
    {
        set = Default;
        if (!HotkeyBinding.TryParse(collapse, out var c, out error)) { error = $"收起侧栏：{error}"; return false; }
        if (!HotkeyBinding.TryParse(fullscreen, out var f, out error)) { error = $"全屏：{error}"; return false; }
        if (!HotkeyBinding.TryParse(string.IsNullOrWhiteSpace(recordPoint) ? DefaultRecordPoint : recordPoint, out var r, out error))
        { error = $"记录当前点：{error}"; return false; }
        var own = new[] { (Key: c, Name: "收起侧栏"), (Key: f, Name: "全屏"), (Key: r, Name: "记录当前点") };
        for (var i = 0; i < own.Length; i++)
            for (var j = i + 1; j < own.Length; j++)
                if (Same(own[i].Key, own[j].Key)) { error = $"{own[i].Name}与{own[j].Name}不能使用相同的快捷键；修改未保存。"; return false; }
        foreach (var (text, name) in new[] { (pause, "暂停 / 继续"), (stop, "停止所有任务") })
        {
            if (!HotkeyBinding.TryParse(text, out var other, out _)) continue;
            foreach (var mine in own)
                if (Same(mine.Key, other)) { error = $"{mine.Name}与「{name}」都是 {other.Text}，请换一个；修改未保存。"; return false; }
        }
        set = new(c, f, r);
        error = null;
        return true;
    }

    public static bool Same(HotkeyBinding a, HotkeyBinding b) => a.Modifiers == b.Modifiers && a.VirtualKey == b.VirtualKey;

    /// <summary>Matches a key press given as virtual key and <see cref="HotkeyBinding"/> modifier flags.</summary>
    public static bool Matches(HotkeyBinding binding, uint modifiers, uint virtualKey) => binding.Modifiers == modifiers && binding.VirtualKey == virtualKey;
}
