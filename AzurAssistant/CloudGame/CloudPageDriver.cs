using System.Text.Json;
using System.Text.RegularExpressions;

namespace AzurAssistant.CloudGame;

internal sealed record CloudPageButton(string Text, string Tag, string Class, double X, double Y, double W, double H,
    bool Top, bool Disabled, bool Busy, string? Dialog);

internal sealed record CloudPageImage(string Alt, string Class, double X, double Y, double W, double H, bool Top);

internal sealed record CloudPageFrame(string Src, double W, double H);

/// <summary>What the read-only page scan (assets/cloud/pagescan.js) saw.</summary>
internal sealed record CloudPageScan(string Href, string Path, CloudPageButton[] Buttons, CloudPageImage[] Images,
    string[] Dialogs, CloudPageFrame[] Iframes, string[] InputHints)
{
    public static CloudPageScan Parse(JsonElement e)
    {
        static string S(JsonElement o, string n) => o.ValueKind == JsonValueKind.Object && o.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        static double D(JsonElement o, string n) => o.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;
        static bool B(JsonElement o, string n) => o.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.True;
        static IEnumerable<JsonElement> A(JsonElement o, string n) =>
            o.ValueKind == JsonValueKind.Object && o.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray() : [];
        return new CloudPageScan(S(e, "href"), S(e, "path"),
            A(e, "buttons").Select(b => new CloudPageButton(S(b, "text"), S(b, "tag"), S(b, "cls"), D(b, "x"), D(b, "y"), D(b, "w"), D(b, "h"),
                B(b, "top"), B(b, "disabled"), B(b, "busy"), b.TryGetProperty("dialog", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null)).ToArray(),
            A(e, "images").Select(i => new CloudPageImage(S(i, "alt"), S(i, "cls"), D(i, "x"), D(i, "y"), D(i, "w"), D(i, "h"), B(i, "top"))).ToArray(),
            A(e, "dialogs").Select(d => S(d, "text")).Where(t => t.Length > 0).ToArray(),
            A(e, "iframes").Select(f => new CloudPageFrame(S(f, "src"), D(f, "w"), D(f, "h"))).ToArray(),
            A(e, "inputs").Select(i => S(i, "placeholder")).ToArray());
    }

    public string Describe()
    {
        var buttons = string.Join("、", Buttons.Where(b => b.Text.Length > 0).Take(12).Select(b => $"「{b.Text}」{(b.Dialog is null ? "" : "(弹窗)")}"));
        var dialogs = Dialogs.Length == 0 ? "无" : string.Join(" | ", Dialogs.Select(d => d.Length > 60 ? d[..60] + "…" : d));
        return $"地址 {Path}；按钮 {(buttons.Length == 0 ? "无" : buttons)}；弹窗 {dialogs}；嵌入网页 {Iframes.Length} 个";
    }
}

/// <summary>Something the driver may click, produced only by the finders below (the allow list).</summary>
internal sealed record CloudPageTarget(string Label, string Purpose, double X, double Y, double W, double H, bool Top, string? Dialog)
{
    public (double X, double Y) Centre => (X + W / 2, Y + H / 2);
}

internal enum CloudStartPage
{
    Unknown, Loading, Ready, NodeSelect, DailyReward, Notice, Queuing, PaidQueuing,
    LoginRequired, Verification, TimeExhausted, QueueFailed, Shop, UnknownDialog
}

/// <summary>
/// Reads the cloud web page and clicks the few free buttons the assistant is allowed to use. Every click needs a target
/// from an allow-list finder, no paid word in its label or dialog, and a probe right before the click confirming that
/// the label is really on top there.
/// </summary>
internal sealed class CloudPageDriver(CloudGameHost host, Action<string> log)
{
    private readonly Action<string> _log = CloudLog.WithPrefix(log);
    private CloudPageTexts T => host.PageTexts;

    public async Task<CloudPageScan> ScanAsync() => CloudPageScan.Parse(await host.ScanPageAsync());

    private static bool Has(string? text, IEnumerable<string> words) => text is not null && words.Any(w => w.Length > 0 && text.Contains(w, StringComparison.Ordinal));
    private static bool Is(string text, IEnumerable<string> labels) => labels.Any(l => string.Equals(text, l, StringComparison.Ordinal));

    /// <summary>The paid word found in the label or its dialog, or null.</summary>
    public string? PaidWord(string label, string? dialog) =>
        T.DenyWords.FirstOrDefault(w => w.Length > 0 && (label.Contains(w, StringComparison.Ordinal) || dialog?.Contains(w, StringComparison.Ordinal) == true));

    public bool IsShop(CloudPageScan scan) => T.ShopPaths.Any(p => scan.Path.Contains(p, StringComparison.OrdinalIgnoreCase));

    internal bool HasLoginForm(CloudPageScan scan) =>
        Has(string.Join("\n", scan.Dialogs), T.LoginFormTexts) ||
        scan.InputHints.Any(h => Has(h, T.LoginFormTexts) || h.Contains("手机", StringComparison.Ordinal));

    public CloudStartPage Classify(CloudPageScan scan)
    {
        if (IsShop(scan)) return CloudStartPage.Shop;
        var dialogs = string.Join("\n", scan.Dialogs);
        var page = scan.Buttons.Where(b => b.Dialog is null).ToArray();
        if (HasLoginForm(scan))
            return CloudStartPage.LoginRequired;
        // A large embedded page (captcha, login widget) counts only when it covers the start button.
        var startOnTop = FindStart(scan)?.Top == true;
        if (Has(dialogs, T.VerificationTexts) || !startOnTop && scan.Iframes.Any(f => f.W * f.H >= 60000)) return CloudStartPage.Verification;
        if (page.Any(b => Is(b.Text, T.LoginTexts))) return CloudStartPage.LoginRequired;
        if (page.Any(b => Is(b.Text, T.TimeExhaustedTexts))) return CloudStartPage.TimeExhausted;
        if (Has(dialogs, T.QueueFailedTexts) || page.Any(b => Has(b.Text, T.QueueFailedTexts))) return CloudStartPage.QueueFailed;
        if (dialogs.Contains(T.NodeDialogTitle, StringComparison.Ordinal)) return CloudStartPage.NodeSelect;
        if (FindDailyRewardHint(scan) is not null) return CloudStartPage.DailyReward;
        var queue = page.FirstOrDefault(b => Is(b.Text, T.QueueTexts)) ?? scan.Buttons.FirstOrDefault(b => Has(b.Text, T.QueueTexts));
        if (queue is not null || Has(dialogs, T.QueueTexts))
            return Has(queue?.Text ?? dialogs, T.PaidQueueTexts) ? CloudStartPage.PaidQueuing : CloudStartPage.Queuing;
        if (scan.Dialogs.Length > 0) return FindDismiss(scan) is not null ? CloudStartPage.Notice : CloudStartPage.UnknownDialog;
        if (FindStart(scan) is { } start) return start.Label.Length > 0 && page.Any(b => b.Busy && Is(b.Text, T.StartTexts)) ? CloudStartPage.Loading : CloudStartPage.Ready;
        return CloudStartPage.Unknown;
    }

    public CloudPageTarget? FindStart(CloudPageScan scan) => scan.Buttons
        .Where(b => b.Dialog is null && !b.Disabled && Is(b.Text, T.StartTexts))
        .Select(b => Target(b, "开始游戏")).FirstOrDefault();

    public CloudPageTarget? FindNodeStart(CloudPageScan scan)
    {
        var pattern = new Regex(T.NodeStartPattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        return scan.Buttons.Where(b => b.Dialog?.Contains(T.NodeDialogTitle, StringComparison.Ordinal) == true && !b.Disabled
                && (pattern.IsMatch(b.Text) || Is(b.Text, T.StartTexts)))
            .Select(b => Target(b, "节点选择·开始游戏")).FirstOrDefault();
    }

    public CloudPageTarget? FindDailyRewardHint(CloudPageScan scan) => scan.Buttons
        .Where(b => b.Text.Contains(T.DailyRewardHint, StringComparison.Ordinal) && b.Text.Length <= 16)
        .Select(b => Target(b, "关闭免费时长领取提示")).FirstOrDefault();

    public CloudPageTarget? FindDismiss(CloudPageScan scan) => scan.Buttons
        .Where(b => b.Dialog is not null && Is(b.Text, T.DismissTexts))
        .Select(b => Target(b, "关闭通知")).FirstOrDefault();

    public CloudPageTarget? FindFloatingBall(CloudPageScan scan) => scan.Images
        .Where(i => string.Equals(i.Alt, T.FloatingBallAlt, StringComparison.Ordinal))
        .Select(i => new CloudPageTarget(i.Alt, "打开悬浮球面板", i.X, i.Y, i.W, i.H, i.Top, null)).FirstOrDefault();

    public CloudPageTarget? FindExitEntry(CloudPageScan scan) => scan.Buttons
        .Where(b => b.Dialog is null && b.Text == T.ExitEntryText)
        .Select(b => Target(b, "退出游戏")).FirstOrDefault();

    public bool HasExitDialog(CloudPageScan scan) => scan.Dialogs.Any(d => d.Contains(T.ExitDialogText, StringComparison.Ordinal));

    public CloudPageTarget? FindExitConfirm(CloudPageScan scan) => scan.Buttons
        .Where(b => b.Dialog?.Contains(T.ExitDialogText, StringComparison.Ordinal) == true && Is(b.Text, T.ExitConfirmTexts))
        .Select(b => Target(b, "确认退出（结束串流）")).FirstOrDefault();

    private static CloudPageTarget Target(CloudPageButton b, string purpose) => new(b.Text, purpose, b.X, b.Y, b.W, b.H, b.Top, b.Dialog);

    /// <summary>Clicks if every check passes, else logs why and returns false; throws on the shop so a run never continues there.</summary>
    public async Task<bool> ClickAsync(CloudPageTarget target, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (PaidWord(target.Label, target.Dialog) is { } word)
        {
            _log($"网页点击已拒绝：「{target.Label}」（{target.Purpose}）或它所在的弹窗含有付费相关文字「{word}」");
            return false;
        }
        if (!target.Top)
        {
            _log($"网页点击已推迟：「{target.Label}」（{target.Purpose}）被其他内容盖住");
            return false;
        }
        for (var i = 0; i < 20 && host.IsScaleSettling; i++) await Task.Delay(100, token);
        var (x, y) = target.Centre;
        var probe = await host.ScanPageAsync("probe", x, y);
        var path = probe.TryGetProperty("path", out var p) ? p.GetString() ?? "" : "";
        if (T.ShopPaths.Any(s => path.Contains(s, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("云游戏网页跳到了商城页面，助手已停止（助手不会购买任何东西）。");
        var label = probe.TryGetProperty("label", out var l) ? l.GetString() ?? "" : "";
        var dialog = probe.TryGetProperty("dialog", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
        if (!string.Equals(label, target.Label, StringComparison.Ordinal))
        {
            _log($"网页点击已推迟：「{target.Label}」位置上现在是「{label}」（{target.Purpose}）");
            return false;
        }
        if (PaidWord(label, dialog) is { } late)
        {
            _log($"网页点击已拒绝：点击位置的弹窗含有付费相关文字「{late}」（{target.Purpose}）");
            return false;
        }
        _log($"网页点击：「{target.Label}」（{target.Purpose}），网页坐标 ({x:0},{y:0})，地址 {path}");
        await host.PageClickAsync(x, y, token);
        return true;
    }
}
