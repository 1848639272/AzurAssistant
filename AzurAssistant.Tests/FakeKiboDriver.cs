using AzurAssistant.Features.KiboFarm;

namespace AzurAssistant.Tests;

/// <summary>用调用记录模拟奇波上阵画面，供速刷状态机做离线校验。</summary>
internal sealed class FakeKiboDriver : IKiboFarmDriver
{
    public List<string> Calls { get; } = [];
    public HashSet<int> EmptyCells { get; } = [];
    public Dictionary<int, string> Icons { get; } = new() { [1] = "none", [2] = "none", [3] = "none" };
    public int CurrentPage { get; set; } = 1;
    /// <summary>小屋总页数，翻到最后一页后会回到第 1 页。</summary>
    public int PageCount { get; set; } = 20;
    public bool PageNumberReadable { get; set; } = true;
    private int _selected;

    public int Count(string call) => Calls.Count(call.Equals);
    public int CountPrefix(string prefix) => Calls.Count(c => c.StartsWith(prefix, StringComparison.Ordinal));

    public Task EnsurePageAsync(KiboFarmPage page, CancellationToken token) { Calls.Add("ensure:" + page); return Task.CompletedTask; }

    public Task WaitForPageAsync(KiboFarmPage page, CancellationToken token) { Calls.Add("wait:" + page); return Task.CompletedTask; }

    public Task<int?> ReadKiboPageNumberAsync(CancellationToken token)
    {
        Calls.Add("page");
        return Task.FromResult(PageNumberReadable ? CurrentPage : (int?)null);
    }

    public Task TurnKiboPageAsync(bool next, CancellationToken token)
    {
        Calls.Add("turn:" + (next ? "+" : "-"));
        // 最后一页再往右会回到第 1 页，测试里按环绕处理。
        var delta = next ? 1 : -1;
        CurrentPage = ((CurrentPage - 1 + delta) % PageCount + PageCount) % PageCount + 1;
        return Task.CompletedTask;
    }

    public Task TapReplaceSlotAsync(int slot, CancellationToken token)
    {
        Calls.Add("select:" + slot);
        _selected = slot;
        return Task.CompletedTask;
    }

    public Task<bool> TapCellAsync(int cell, CancellationToken token)
    {
        Calls.Add("cell:" + cell);
        if (EmptyCells.Contains(cell)) return Task.FromResult(false);
        // 点到的正是该号位已有的同一只时，游戏会把它下阵（图标变空）。
        var icon = "icon-" + cell;
        Icons[_selected] = Icons[_selected] == icon ? "none" : icon;
        return Task.FromResult(true);
    }

    public Task<bool> IsSlotEmptyAsync(int slot, CancellationToken token)
    {
        Calls.Add("empty:" + slot);
        return Task.FromResult(Icons[slot] is "none" or "");
    }

    public Task<string> SampleSlotIconAsync(int slot, CancellationToken token)
    {
        Calls.Add("sample:" + slot);
        return Task.FromResult(Icons[slot]);
    }

    public Task TapStartChallengeAsync(CancellationToken token) { Calls.Add("start"); return Task.CompletedTask; }

    public Task DismissLevelIntroAsync(CancellationToken token) { Calls.Add("intro"); return Task.CompletedTask; }

    public Task TapRestartAsync(CancellationToken token) { Calls.Add("restart"); return Task.CompletedTask; }

    public Task ReturnFromLevelAsync(CancellationToken token) { Calls.Add("return"); return Task.CompletedTask; }

    public Task HoldForwardAsync(int milliseconds, CancellationToken token) { Calls.Add("forward:" + milliseconds); return Task.CompletedTask; }

    public Task PressSkillAsync(CancellationToken token) { Calls.Add("skill"); return Task.CompletedTask; }

    public Task PressTeamSlotAsync(int slot, CancellationToken token) { Calls.Add("team:" + slot); return Task.CompletedTask; }

    /// <summary>接下来几次退出轮次要报告为异常。</summary>
    public Queue<KiboRoundExit> PendingExits { get; } = new();

    public Task<KiboRoundExit> ExitRoundAsync(CancellationToken token)
    {
        Calls.Add("esc");
        return Task.FromResult(PendingExits.Count > 0 ? PendingExits.Dequeue() : KiboRoundExit.Normal);
    }
}
