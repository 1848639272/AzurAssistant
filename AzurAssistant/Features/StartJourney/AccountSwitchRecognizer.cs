using AzurAssistant.Contracts;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.StartJourney;

internal enum AccountStep { Locate, Menu, ReturnPrompt, Title, LogoutPrompt, Picker, List, Verify, Submitted }
internal enum AccountAction { Wait, Escape, Return, ConfirmReturn, Logout, ConfirmLogout, Expand, Choose, Login,
    Complete, Ambiguous, WrongSelection, Verification, AcceptTerms, ConfirmTerms }
internal readonly record struct AccountObservation(AccountAction Action, ClientPoint Point = default)
{
    internal AccountListPage? Page { get; init; }
}

internal sealed class AccountSwitchRecognizer(TemplateCatalog templates, IJourneyRecognizer journey, PpOcrReader ocr)
{
    // 仅识别账号列和「进入游戏」。箭头、删除位和页脚位于识别框之外。
    internal static readonly PixelRegion AccountPanel = new(636, 461, 429, 316);
    internal static readonly PixelRegion WidePanel = new(581, 449, 533, 332);
    private const int FirstRowY = 622;
    private const int RowPitch = 96;
    private const int MaxVisibleRows = 3;

    public async Task<AccountObservation> ObserveAsync(FrameSnapshot frame, AccountStep step, string account, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (step is AccountStep.Locate or AccountStep.Title or AccountStep.Picker or AccountStep.Submitted &&
            templates.Match(frame, "account-terms-title") is not null)
            return ReadTerms(frame);
        if (step is AccountStep.Picker or AccountStep.List or AccountStep.Verify)
            return await ObservePanelAsync(frame, step, account, token);
        if (step == AccountStep.Locate && templates.Match(frame, "account-collapse") is not null)
            return await ObservePanelAsync(frame, AccountStep.Picker, account, token);

        // 两次弹窗使用相同的确认按钮，只有对应步骤和完整正文同时匹配才可以确认。
        if (step is AccountStep.ReturnPrompt or AccountStep.LogoutPrompt)
        {
            var returning = step == AccountStep.ReturnPrompt;
            if (templates.Match(frame, returning ? "account-return-prompt" : "account-logout-prompt") is not null &&
                templates.Match(frame, "account-confirm") is { } confirm)
                return new(returning ? AccountAction.ConfirmReturn : AccountAction.ConfirmLogout, confirm.Center);
            return default;
        }

        var page = (await journey.ObserveAsync(frame, token)).Page;
        if (step == AccountStep.Submitted)
            return page == JourneyPage.InGame || page == JourneyPage.Start && OnTitle(frame) is not null
                ? new(AccountAction.Complete) : default;
        if (step == AccountStep.Locate && page == JourneyPage.InGame) return new(AccountAction.Escape);
        if (step is AccountStep.Locate or AccountStep.Menu && page == JourneyPage.Menu &&
            templates.Match(frame, "account-menu-exit") is { } exit)
            return new(AccountAction.Return, exit.Center);
        if (step is AccountStep.Locate or AccountStep.Title && page == JourneyPage.Start && OnTitle(frame) is { } logout)
            return new(AccountAction.Logout, logout);
        if (step == AccountStep.Locate && page == JourneyPage.Unknown)
            return await ObservePanelAsync(frame, AccountStep.Picker, account, token);
        return default;
    }

    private ClientPoint? OnTitle(FrameSnapshot frame)
    {
        // 右侧最下方的 MJ 为账号入口，上一行箭头为退出游戏。校验图标和工具栏行距，拒绝旧版退出图标。
        if (templates.Match(frame, "account-settings") is not { } tools) return null;
        var icon = templates.Match(frame, "account-logout") ?? templates.Match(frame, "account-logout-light");
        if (icon is not { } accountButton) return null;
        var point = accountButton.Center;
        return Math.Abs(point.X - tools.Center.X) <= 8 && point.Y - tools.Center.Y is >= 228 and <= 248
            ? point : null;
    }

    private AccountObservation ReadTerms(FrameSnapshot frame)
    {
        // 二次提示会保留变暗的底层按钮。先核对上层正文，只允许当前层的亮黄色按钮。
        var second = templates.Match(frame, "account-terms-confirm") is not null;
        var button = templates.Match(frame, second ? "account-terms-accept-again" : "account-terms-accept");
        if (button is null) return default;
        var point = button.Center;
        var pixels = frame.Pixels.Span;
        var offset = point.Y * frame.Stride + (point.X - 82) * 4;
        if (pixels[offset + 2] < 220 || pixels[offset + 1] < 160 || pixels[offset] > 170) return default;
        return new(second ? AccountAction.ConfirmTerms : AccountAction.AcceptTerms, point);
    }

    private int VisibleRows(FrameSnapshot frame)
    {
        // 右侧行尾标记只用于核对行数和完整性，点击坐标只能来自号码文字。
        var count = 0;
        for (var i = 0; i < MaxVisibleRows; ++i)
        {
            var box = new PixelRegion(1238, FirstRowY + RowPitch * i - 32, 64, 64);
            if (templates.Match(frame, "account-list-row-end", box) is null) continue;
            if (count != i) return 0;
            ++count;
        }
        return count;
    }

    private async Task<AccountObservation> ObservePanelAsync(FrameSnapshot frame, AccountStep step, string account,
        CancellationToken token)
    {
        var expanded = templates.Match(frame, "account-collapse");
        var folded = templates.Match(frame, "account-expand");
        var enter = templates.Match(frame, "account-enter");
        var footer = templates.Match(frame, "account-list-footer");
        if (expanded is null && folded is null && step == AccountStep.Picker) return default;
        var isFolded = folded is not null && expanded is null && enter is not null && footer is not null;
        var rowCount = expanded is not null && folded is null && enter is null ? VisibleRows(frame) : 0;
        if (expanded is not null && folded is null && enter is null && step != AccountStep.Verify)
        {
            if (AccountScroll.Read(frame) is { } scroll)
                return await ReadScrollPageAsync(frame, scroll, account, token);
            // 指针离开列表时滑块隐藏。若列表原先停在两行之间，先悬停，不能直接按固定行点击。
            if (rowCount == 0 && templates.Match(frame, "account-list-row-end") is not null)
                return new(AccountAction.Wait) { Page = new(null, 0, [], "") };
        }
        // 三行时第三个账号占用原来的「登录其他账号」位置。
        var isExpanded = rowCount > 0 && (rowCount == MaxVisibleRows || footer is not null);
        var region = isFolded || isExpanded ? NumberRegion(AccountPanel, rowCount) : new PixelRegion(540, 305, 830, 600);
        var lines = await ocr.ReadAsync(frame, token, region, scale: 2);
        AccountObservation Read(IReadOnlyList<TextRegion> text) =>
            isExpanded && rowCount == MaxVisibleRows && step != AccountStep.Verify
                ? ReadList(text, account, null, 0, [622, 718, 814]) : ReadPanel(text, step, account, rowCount);
        var result = Read(lines);
        // 数字紧邻图标时，扩展留白重新分行。所有条件都在同一组结果内核对，禁止拼接号码。
        if (result.Action == AccountAction.Wait && result.Page is null && (isFolded || isExpanded))
        {
            var wide = await ocr.ReadAsync(frame, token, NumberRegion(WidePanel, rowCount), scale: 2);
            result = Read(wide);
        }
        if (result.Action == AccountAction.Verification) return result;
        if (isExpanded)
        {
            // 展开时只点号码文字，避开右侧删除控件和底部的其他账号入口。
            return result.Action is AccountAction.Choose or AccountAction.Ambiguous || result.Page is not null ? result : default;
        }
        if (!isFolded || folded is null || enter is null) return default;
        return result.Action switch
        {
            AccountAction.Expand => new(AccountAction.Expand, folded.Center),
            AccountAction.Login => new(AccountAction.Login, enter.Center),
            AccountAction.WrongSelection => result,
            _ => default
        };
    }

    private async Task<AccountObservation> ReadScrollPageAsync(FrameSnapshot frame, AccountScroll scroll,
        string account, CancellationToken token)
    {
        // 每次滚动后都读取完整可见行，目标在中途出现时即可选择。
        int first = Math.Max(0, (int)Math.Ceiling((scroll.Offset + 600 - FirstRowY) / (double)RowPitch));
        var centers = new List<int>();
        for (int y = FirstRowY + first * RowPitch - scroll.Offset; y <= 835; y += RowPitch)
        {
            // 滑块仅预测查找区域，必须逐行看到行尾标记，再与同帧号码对齐。
            var region = new PixelRegion(1238, y - 33, 64, 66);
            if (templates.Match(frame, "account-list-row-end", region) is not { } marker) return default;
            centers.Add(marker.Center.Y);
        }
        if (centers.Count < 2) return default;
        foreach (var region in new[] { AccountPanel, WidePanel })
        {
            var lines = await ocr.ReadAsync(frame, token, NumberRegion(region, MaxVisibleRows), scale: 2);
            var result = ReadList(lines, account, scroll, first, centers);
            if (result.Page is not null || result.Action != AccountAction.Wait) return result;
        }
        return default;
    }

    internal static AccountObservation ReadList(IReadOnlyList<TextRegion> lines, string account,
        AccountScroll? scroll, int first, IReadOnlyList<int> centers)
    {
        if (RequiresVerification(lines)) return new(AccountAction.Verification);
        var field = lines.Where(InField).Where(l => JourneyPhone.FromScreen(l.Text) != null).ToArray();
        if (field.Length != 1 || field[0].Confidence < .90) return default;
        var masks = new string[centers.Count];
        var point = default(ClientPoint);
        for (int i = 0; i < centers.Count; i++)
        {
            var row = lines.Where(l => InList(l) && Math.Abs(CenterY(l) - centers[i]) <= 16 &&
                l.Text.Count(char.IsAsciiDigit) >= 3).ToArray();
            if (row.Length != 1 || row[0].Confidence < .90 ||
                JourneyPhone.FromScreen(row[0].Text) is not { } mask) return default;
            masks[i] = mask;
            if (mask == account)
                point = new((int)Math.Round(row[0].X + row[0].Width / 2), (int)Math.Round(CenterY(row[0])));
        }
        if (masks.Count(m => m == account) > 1) return new(AccountAction.Ambiguous);
        return new(masks.Contains(account) ? AccountAction.Choose : AccountAction.Wait, point)
            { Page = new(scroll, first, masks, JourneyPhone.FromScreen(field[0].Text)!) };
    }

    private static bool RequiresVerification(IReadOnlyList<TextRegion> text) => text.Any(t =>
    {
        var label = string.Concat(t.Text.Where(c => !char.IsWhiteSpace(c)));
        return label.Contains("验证码") || label.Contains("安全验证") || label.Contains("输入密码");
    });

    internal static bool SameList(FrameSnapshot before, FrameSnapshot after)
    {
        if (!before.SameViewport(after) || after.IsJapaneseClient || AccountScroll.Read(before) != AccountScroll.Read(after))
            return false;
        // 比较选中栏、折叠箭头、各行号码和行尾，不对动画背景做整屏比较。
        for (int y = 483; y < 852; y++)
        {
            if (y is > 550 and < 590) continue;
            var i = y * before.Stride + 611 * 4;
            if (!before.Pixels.Span.Slice(i, 686 * 4).SequenceEqual(after.Pixels.Span.Slice(i, 686 * 4)))
                return false;
        }
        return true;
    }

    private static PixelRegion NumberRegion(PixelRegion region, int rows) => rows == MaxVisibleRows
        ? region with { Height = region.Height + RowPitch + 1 } : region;

    internal static double CenterY(TextRegion line) => line.Y + line.Height / 2;
    internal static bool NumberColumn(TextRegion line) => line.X >= 580 && line.X + line.Width <= 1130;
    internal static bool InList(TextRegion line) => NumberColumn(line) && CenterY(line) is >= 580 and <= 856;
    internal static bool InField(TextRegion line) => NumberColumn(line) && CenterY(line) is >= 466 and <= 564;

    internal static AccountObservation ReadPanel(IReadOnlyList<TextRegion> text, AccountStep step, string account, int visibleRows = 0)
    {
        static ClientPoint Center(TextRegion line) => new((int)Math.Round(line.X + line.Width / 2), (int)Math.Round(CenterY(line)));
        static string Label(TextRegion line) => string.Concat(line.Text.Where(c => !char.IsWhiteSpace(c)));
        if (RequiresVerification(text))
            return new(AccountAction.Verification);
        var numbers = text.Where(NumberColumn).Select(t => (Line: t, Mask: JourneyPhone.FromScreen(t.Text)))
            .Where(p => p.Mask is not null).ToArray();
        var rows = numbers.Where(p => InList(p.Line)).ToArray();
        var matches = rows.Where(p => p.Mask == account).ToArray();
        if (matches.Length > 1) return new(AccountAction.Ambiguous);
        var selected = numbers.Where(p => InField(p.Line)).ToArray();
        if (selected.Length != 1 || selected[0].Line.Confidence < .90) return default;
        if (rows.Length != 0 || step == AccountStep.List)
        {
            if (step is not (AccountStep.List or AccountStep.Picker) || matches.Length != 1) return default;
            if (visibleRows > 0)
            {
                if (rows.Length != visibleRows) return default;
                for (var i = 0; i < visibleRows; ++i)
                    if (rows.Count(p => Math.Abs(CenterY(p.Line) - (FirstRowY + RowPitch * i)) <= 25) != 1)
                        return default;
            }
            if (text.Any(t => InList(t) && t.Text.Count(char.IsAsciiDigit) >= 3 &&
                (JourneyPhone.FromScreen(t.Text) is null || t.Confidence < .90))) return default;
            return new(AccountAction.Choose, Center(matches[0].Line));
        }
        var login = text.Where(t => t.Confidence >= .90 && CenterY(t) is >= 609 and <= 667 &&
            Center(t).X is >= 885 and <= 1015 && Label(t) == "进入游戏").ToArray();
        if (login.Length != 1) return default;
        if (step == AccountStep.Picker) return new(AccountAction.Expand);
        if (step != AccountStep.Verify) return default;
        return selected[0].Mask == account ? new(AccountAction.Login, Center(login[0])) : new(AccountAction.WrongSelection);
    }
}
