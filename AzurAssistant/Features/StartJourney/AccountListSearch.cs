using AzurAssistant.Contracts;

namespace AzurAssistant.Features.StartJourney;

/// <summary>国服登录面板的滚动条和完整可见行。列表信息只在本次切号时保存在内存中。</summary>
internal readonly record struct AccountScroll(int Top, int Height)
{
    private const int TrackStart = 605, TrackLength = 207, ViewHeight = 288;
    public bool AtTop => Top <= TrackStart + 2;
    public bool AtBottom => Top + Height >= TrackStart + TrackLength - 2;
    public int Offset => (int)Math.Round((Top - TrackStart) * (double)ViewHeight / Height);

    public static AccountScroll? Read(FrameSnapshot frame)
    {
        // 悬停时，4 像素宽的滑块出现在浅灰轨道上。只读中间两列，排除抗锯齿边缘。
        var pixels = frame.Pixels.Span;
        int first = -1, last = -1;
        for (int y = TrackStart; y < TrackStart + TrackLength; y++)
        {
            var i = frame.Stride * y + 1319 * 4;
            var shade = pixels[i];
            if (shade is < 155 or > 198 || Math.Abs(pixels[i+1] - shade) > 5 ||
                Math.Abs(pixels[i+2] - shade) > 5 || Math.Abs(pixels[i+4] - shade) > 8) continue;
            if (first < 0) first = y;
            else if (last != y - 1) return null;
            last = y;
        }
        var length = last - first + 1;
        return first >= 0 && length is >= 36 and <= 193 ? new AccountScroll(first, length) : null;
    }
}

internal sealed class AccountListPage(AccountScroll? scroll, int first, string[] masks, string selected)
{
    public AccountScroll? Scroll { get; } = scroll;
    public int First { get; } = first;
    public string[] Masks { get; } = masks;
    public string Selected { get; } = selected;
    public bool SameAs(AccountListPage? other) => other is not null && Scroll == other.Scroll &&
        First == other.First && Selected == other.Selected && Masks.SequenceEqual(other.Masks);
}

internal enum AccountListMove { Hover, Up, Down, Choose, Stop }

/// <summary>优先选择当前完整可见的匹配行。没有匹配时才滚动，按实际行号核对相邻画面。</summary>
internal sealed class AccountListSearch
{
    internal static readonly ClientPoint HoverPoint = new(1060, 714);
    private readonly List<string> accounts = [];
    private AccountListPage? unscrolled;
    private AccountScroll? previous;
    private AccountListMove lastMove;
    private int moves;
    private string? selected;
    public bool Active => moves != 0;
    public string Error { get; private set; } = "无法确认账号列表的滚动位置，请手动核对。";

    public AccountListMove Advance(AccountListPage page, string target)
    {
        if (++moves > 36) return AccountListMove.Stop;
        var matches = page.Masks.Count(mask => mask == target);
        if (matches > 1)
        {
            Error = "当前画面有多个相同掩码的账号，请手动选择。";
            return AccountListMove.Stop;
        }
        if (page.Masks.Length > 0)
        {
            selected ??= page.Selected;
            if (page.Selected != selected) return AccountListMove.Stop;
        }
        // 首屏已通过行尾、号码与新帧校验时，无需为显示滚动条移动指针。
        if (moves == 1) return matches == 1 ? AccountListMove.Choose : AccountListMove.Hover;
        if (page.Scroll is not { } bar)
        {
            if (previous is not null || page.Masks.Length != 3) return AccountListMove.Stop;
            // 未命中且满三行时滚动条可能隐藏，试滚一次确认是否还有下一屏。
            if (unscrolled is null)
            {
                if (matches == 1) return AccountListMove.Choose;
                unscrolled = page;
                return AccountListMove.Down;
            }
            if (!page.SameAs(unscrolled)) return AccountListMove.Stop;
        }
        else
        {
            if (previous is { } old && (old.Height != bar.Height ||
                (lastMove == AccountListMove.Down ? bar.Top <= old.Top : bar.Top >= old.Top)))
                return AccountListMove.Stop;
            previous = bar;
            if (accounts.Count == 0 && !bar.AtTop)
            {
                if (matches == 1) return AccountListMove.Choose;
                return lastMove = AccountListMove.Up;
            }
        }

        if (page.First > accounts.Count) return AccountListMove.Stop;
        for (var i = 0; i < page.Masks.Length; i++)
        {
            var index = page.First + i;
            if (index == accounts.Count) accounts.Add(page.Masks[i]);
            else if (accounts[index] != page.Masks[i]) return AccountListMove.Stop;
        }
        if (matches == 1) return AccountListMove.Choose;
        if (page.Scroll is { AtBottom: false }) return lastMove = AccountListMove.Down;
        Error = "未找到绑定账号，请检查该账号是否已在游戏中记住。";
        return AccountListMove.Stop;
    }
}
