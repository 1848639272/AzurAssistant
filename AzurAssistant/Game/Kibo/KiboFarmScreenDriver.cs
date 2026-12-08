using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using AzurAssistant.Contracts;
using AzurAssistant.Features.KiboFarm;
using AzurAssistant.Vision;
using OpenCvSharp;

namespace AzurAssistant.Game.Kibo;

/// <summary>
/// <see cref="IKiboFarmDriver"/> 的实机实现：模板匹配认页面、文字识别读小屋页码、
/// 固定坐标点击与按键。所有等待都在 <see cref="TaskContext.Execution"/> 上跑，暂停与取消都能生效。
/// </summary>
public sealed class KiboFarmScreenDriver(
    TaskContext context,
    TemplateCatalog templates,
    KiboFarmLayout layout,
    PpOcrReader ocr) : IKiboFarmDriver
{
    /// <summary>单个页面等待上限。</summary>
    public static readonly TimeSpan PageTimeout = TimeSpan.FromSeconds(12);
    /// <summary>轮询间隔。</summary>
    public static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);
    /// <summary>点击之后的稳定等待：0.4 秒基础 + 0.5 秒冷却，等界面切换动画走完。</summary>
    public static readonly TimeSpan ActionSettle = TimeSpan.FromMilliseconds(900);
    /// <summary>重开与进出关卡的关卡重载更慢，单独给一个上限。</summary>
    public static readonly TimeSpan LoadTimeout = TimeSpan.FromSeconds(40);
    /// <summary>单个输入动作遇到「画面失效」时的重试次数。</summary>
    public const int InputAttempts = 4;
    /// <summary>退回大世界的等待上限。</summary>
    public static readonly TimeSpan WorldTimeout = TimeSpan.FromSeconds(30);
    /// <summary>退回大世界时最多按几次 ESC。</summary>
    public const int MaxEscapeAttempts = 12;

    private TimeSpan _after = Now;
    private long _lastId;

    private static TimeSpan Now => Stopwatch.GetElapsedTime(0);

    /// <summary>页面 → 素材键；顺序即识别优先级。</summary>
    private static readonly (KiboFarmPage Page, string Key)[] PageKeys =
    [
        (KiboFarmPage.LevelInside, "levelInside"),
        (KiboFarmPage.KiboReplace, "kiboReplace"),
        (KiboFarmPage.LevelDetail, "levelDetail"),
        (KiboFarmPage.PlasticShadow, "plasticShadow"),
        (KiboFarmPage.DuskShadowHome, "duskShadowHome"),
        (KiboFarmPage.DuskShadow, "duskShadow"),
        (KiboFarmPage.StarMeeting, "starMeeting"),
        (KiboFarmPage.Commission, "commission"),
        (KiboFarmPage.World, "world"),
    ];

    /// <summary>界面当前停在哪一页；都不匹配返回 null。</summary>
    internal KiboFarmPage? DetectPage(FrameSnapshot frame)
    {
        foreach (var (page, key) in PageKeys)
            if (templates.Match(frame, layout.TemplateId(key)) is not null) return page;
        return null;
    }

    /// <summary>开场横幅是否还在（局内刚进入时会有）。</summary>
    internal bool IsLevelIntroVisible(FrameSnapshot frame) =>
        templates.Match(frame, layout.TemplateId("levelIntro")) is not null;

    /// <summary>暂停页是否已打开。</summary>
    internal bool IsPaused(FrameSnapshot frame) =>
        templates.Match(frame, layout.TemplateId("pause")) is not null;

    /// <summary>把当前画面存成 PNG，用于回放定位问题；每轮最多存 <see cref="MaxDumps"/> 张。</summary>
    private string? _dumpDirectory;
    private int _dumped;
    public const int MaxDumps = 60;

    private async Task DumpAsync(string step, FrameSnapshot frame)
    {
        if (_dumped >= MaxDumps) return;
        try
        {
            _dumpDirectory ??= Path.Combine(AppContext.BaseDirectory, "logs",
                "kibo-" + DateTime.Now.ToString("MMdd-HHmmss", CultureInfo.InvariantCulture));
            Directory.CreateDirectory(_dumpDirectory);
            _dumped++;
            var name = $"{_dumped:00}-{Sanitize(step)}.png";
            using var mat = new Mat(frame.Height, frame.Width, MatType.CV_8UC4);
            Marshal.Copy(frame.Pixels.ToArray(), 0, mat.Data, frame.Width * frame.Height * 4);
            Cv2.ImWrite(Path.Combine(_dumpDirectory, name), mat);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or OpenCVException)
        {
            context.Log($"保存画面失败：{error.Message}");
        }
    }

    private static string Sanitize(string step)
    {
        var builder = new System.Text.StringBuilder(step.Length);
        foreach (var c in step)
            builder.Append(char.IsLetterOrDigit(c) ? c : '_');
        return builder.ToString();
    }

    /// <summary>取一帧比上次更新、且仍是当前观测的画面。</summary>
    private async Task<FrameSnapshot> FrameAsync(CancellationToken token)
    {
        while (true)
        {
            var frame = await context.Frames.ReadAfterAsync(_after, token);
            await context.Execution.WaitAsync(token);
            if (frame.SystemTimestamp <= _after || frame.Id <= _lastId)
            {
                await context.Execution.DelayAsync(PollInterval, token);
                continue;
            }
            if (!context.Execution.IsObservationCurrent(frame))
            {
                // 已经被更新的一帧取代，重新取一帧再判断。
                await context.Execution.DelayAsync(PollInterval, token);
                continue;
            }
            _after = frame.SystemTimestamp;
            _lastId = frame.Id;
            return frame;
        }
    }

    /// <summary>
    /// 在新鲜画面上执行一次输入。窗口位置变化、帧过期或暂停打断都会让输入层抛
    /// <see cref="ObservationInvalidatedException"/>，按标准做法重新观察后重试。
    /// </summary>
    private async Task ActAsync(string step, Func<FrameSnapshot, Task> action, CancellationToken token)
    {
        for (var attempt = 1; attempt <= InputAttempts; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var frame = await FrameAsync(token);
            try
            {
                context.Log(step);
                await action(frame);
                return;
            }
            catch (ObservationInvalidatedException) when (attempt < InputAttempts && !token.IsCancellationRequested)
            {
                context.Log($"{step}：画面已失效，重新观察后重试（{attempt}/{InputAttempts}）");
                await context.Execution.DelayAsync(PollInterval, token);
            }
        }
        throw new InputUnavailableException($"{step}：连续 {InputAttempts} 次未能在有效画面上完成。");
    }

    /// <summary>一直轮询到 <paramref name="predicate"/> 为真；超时抛异常。</summary>
    private async Task<FrameSnapshot> WaitUntilAsync(string step, Func<FrameSnapshot, bool> predicate,
        TimeSpan timeout, CancellationToken token)
    {
        using var deadline = context.Execution.CreateDeadline(token);
        deadline.CancelAfter(timeout);
        try
        {
            while (true)
            {
                var frame = await FrameAsync(deadline.Token);
                if (predicate(frame)) return frame;
                await context.Execution.DelayAsync(PollInterval, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new InputUnavailableException($"{step}：等待 {timeout.TotalSeconds:0} 秒仍未出现。");
        }
    }

    /// <summary>在给定坐标点一下。</summary>
    private async Task ClickAsync(ClientPoint point, CancellationToken token)
    {
        await ActAsync($"点击 ({point.X}, {point.Y})", async frame =>
        {
            await context.Input.ClickAsync(frame, point, token);
            await context.Execution.DelayAsync(ActionSettle, token);
        }, token);
    }

    private Task ClickAsync(KiboFarmPoint point, CancellationToken token) => ClickAsync(new ClientPoint(point.X, point.Y), token);

    private Task PressAsync(GameKey key, CancellationToken token) =>
        ActAsync($"按键 {key}", frame => context.Input.PressKeyAsync(frame, key, token), token);

    /// <summary>
    /// 不管当前停在哪一页，都先退回大世界：逐帧看有没有大世界，没有就按 ESC；
    /// 若 ESC 打开的是暂停页，就先「编队调整 → 确认」退出关卡再继续。
    /// </summary>
    public async Task ReturnToWorldAsync(CancellationToken token)
    {
        using var deadline = context.Execution.CreateDeadline(token);
        deadline.CancelAfter(WorldTimeout);
        var attempts = 0;
        try
        {
            while (true)
            {
                var frame = await FrameAsync(deadline.Token);
                var page = DetectPage(frame);
                if (page == KiboFarmPage.World)
                {
                    await DumpAsync("world", frame);
                    return;
                }
                if (IsPaused(frame))
                {
                    context.Log("当前停在暂停页，先退出关卡");
                    await DumpAsync("recover-paused", frame);
                    await ClickAsync(layout.ReturnFromLevel, deadline.Token);
                    await WaitUntilAsync("等待编队调整确认框",
                        current => templates.Match(current, layout.TemplateId("restartConfirm")) is not null,
                        PageTimeout, deadline.Token);
                    await ClickAsync(layout.ReturnConfirm, deadline.Token);
                    continue;
                }
                if (templates.Match(frame, layout.TemplateId("restartConfirm")) is not null)
                {
                    await ClickAsync(layout.ReturnConfirm, deadline.Token);
                    continue;
                }
                if (++attempts > MaxEscapeAttempts)
                    throw new InputUnavailableException($"按了 {MaxEscapeAttempts} 次 ESC 仍未回到大世界（当前：{page?.ToString() ?? "未识别"}）。");
                context.Log($"当前不是大世界（{page?.ToString() ?? "未识别"}），按 ESC 继续找");
                await PressAsync(GameKey.Escape, deadline.Token);
                await context.Execution.DelayAsync(ActionSettle, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new InputUnavailableException($"{WorldTimeout.TotalSeconds:0} 秒内没能回到大世界，请手动退回大世界后再试。");
        }
    }

    public async Task TapCommissionEntryAsync(CancellationToken token)
    {
        await ReturnToWorldAsync(token);
        await ClickAsync(layout.CommissionEntry, token);
        await WaitForPageAsync(KiboFarmPage.Commission, token);
    }

    public async Task WaitForPageAsync(KiboFarmPage page, CancellationToken token)
    {
        try
        {
            var frame = await WaitUntilAsync($"等待{page}", current => DetectPage(current) == page, PageTimeout, token);
            await DumpAsync(page.ToString(), frame);
        }
        catch (InputUnavailableException)
        {
            // 流程中间可能弹出没识别到的浮层：按一次 ESC 收掉它，再用剩余时间重试。
            var frame = await FrameAsync(token);
            await DumpAsync("timeout-" + page, frame);
            context.Log($"没等到{page}，按 ESC 收掉可能挡住的浮层后重试");
            await PressAsync(GameKey.Escape, token);
            await context.Execution.DelayAsync(ActionSettle, token);
            var retry = await WaitUntilAsync($"重新等待{page}", current => DetectPage(current) == page, PageTimeout, token);
            await DumpAsync(page + "-retry", retry);
        }
    }

    public async Task TapEntryAsync(KiboFarmPage page, CancellationToken token)
    {
        var key = page switch
        {
            KiboFarmPage.StarMeeting => "starMeeting",
            KiboFarmPage.DuskShadow => "duskShadow",
            KiboFarmPage.DuskShadowHome => "duskShadowHome",
            KiboFarmPage.PlasticShadow => "plasticShadow",
            KiboFarmPage.LevelDetail => "levelDetail",
            _ => throw new InvalidOperationException($"没有为 {page} 登记入口坐标。"),
        };
        await ClickAsync(layout.EntryPoint(key), token);
    }

    public async Task SwipeLevelListAsync(CancellationToken token)
    {
        // 「向左滑动」指把内容往左拉出，也就是要把屏幕左侧没显示出来的关卡拉出来，
        // 所以指针轨迹是从左往右。layout 里 SwipeFrom 在左、SwipeTo 在右。
        await ActAsync("向右拖动关卡列表以露出左侧关卡", async frame =>
        {
            try
            {
                await context.Input.DragAsync(frame, new ClientPoint(layout.SwipeFrom.X, layout.SwipeFrom.Y),
                    new ClientPoint(layout.SwipeTo.X, layout.SwipeTo.Y), token);
            }
            catch (NotSupportedException ex)
            {
                throw new InputUnavailableException("当前输入后端不支持拖动，无法滑动关卡列表：" + ex.Message);
            }
            await context.Execution.DelayAsync(ActionSettle, token);
        }, token);
    }

    public async Task<int?> ReadKiboPageNumberAsync(CancellationToken token)
    {
        var frame = await FrameAsync(token);
        var region = layout.PageTitleRegion;
        var texts = await ocr.ReadAsync(frame, token,
            new PixelRegion(region.X, region.Y, region.Width, region.Height), scale: 2);
        foreach (var text in texts)
        {
            if (KiboFarmPlan.ParsePageName(text.Text) is { } page) return page;
        }
        // 有些渲染会把「奇波小屋」和「N号」拆成两段，拼起来再试一次。
        var joined = string.Concat(texts.Select(text => text.Text));
        return KiboFarmPlan.ParsePageName(joined);
    }

    public async Task TurnKiboPageAsync(bool next, CancellationToken token) =>
        await ClickAsync(next ? layout.NextPageArrow : layout.PreviousPageArrow, token);

    public Task TapReplaceSlotAsync(int slot, CancellationToken token) =>
        ClickAsync(layout.SlotCenter(slot), token);

    public Task TapCellAsync(int cell, CancellationToken token) =>
        ClickAsync(new ClientPoint(
            KiboFarmPlan.CellCenter(cell, layout.Grid.FirstCellX, layout.Grid.FirstCellY,
                layout.Grid.ColumnStep, layout.Grid.RowStep).X,
            KiboFarmPlan.CellCenter(cell, layout.Grid.FirstCellX, layout.Grid.FirstCellY,
                layout.Grid.ColumnStep, layout.Grid.RowStep).Y), token);

    /// <summary>号位图标的粗指纹：把采样区降成 8×8 灰度并量化，够判断「有没有变」。</summary>
    public async Task<string> SampleSlotIconAsync(int slot, CancellationToken token)
    {
        var frame = await FrameAsync(token);
        return Fingerprint(frame, layout.IconRegion(slot));
    }

    internal static string Fingerprint(FrameSnapshot frame, KiboFarmRegion region)
    {
        const int cells = 8;
        var sums = new long[cells * cells];
        var counts = new int[cells * cells];
        var pixels = frame.Pixels.Span;
        for (var y = 0; y < region.Height; y++)
        {
            var targetY = (int)((long)y * cells / region.Height);
            for (var x = 0; x < region.Width; x++)
            {
                var index = ((region.Y + y) * frame.Width + region.X + x) * 4;
                var luminance = (pixels[index] * 114 + pixels[index + 1] * 587 + pixels[index + 2] * 299) / 1000;
                var cell = targetY * cells + (int)((long)x * cells / region.Width);
                sums[cell] += luminance;
                counts[cell]++;
            }
        }
        var builder = new System.Text.StringBuilder(cells * cells);
        for (var cell = 0; cell < sums.Length; cell++)
        {
            var average = counts[cell] == 0 ? 0 : sums[cell] / counts[cell];
            // 每格量化到 16 级，抗噪又足够区分不同奇波图标。
            builder.Append((char)('a' + Math.Clamp(average / 16, 0, 15)));
        }
        return builder.ToString();
    }

    public async Task TapStartChallengeAsync(CancellationToken token)
    {
        await ClickAsync(layout.StartChallenge, token);
        await WaitUntilAsync("等待进入局内",
            frame => IsLevelIntroVisible(frame) || DetectPage(frame) == KiboFarmPage.LevelInside,
            LoadTimeout, token);
    }

    public async Task DismissLevelIntroAsync(CancellationToken token)
    {
        var frame = await FrameAsync(token);
        if (!IsLevelIntroVisible(frame)) return;
        await ClickAsync(layout.IntroDismiss, token);
        await WaitUntilAsync("等待开场横幅消失", current => !IsLevelIntroVisible(current), PageTimeout, token);
    }

    public async Task TapRestartAsync(CancellationToken token)
    {
        await ClickAsync(layout.Restart, token);
        // 重新挑战本间没有二次确认，直接回到局内开场横幅。
        await WaitUntilAsync("等待重开进入局内",
            frame => IsLevelIntroVisible(frame) || DetectPage(frame) == KiboFarmPage.LevelInside,
            LoadTimeout, token);
    }

    public async Task ReturnFromLevelAsync(CancellationToken token)
    {
        var frame = await FrameAsync(token);
        if (!IsPaused(frame)) await PressAsync(GameKey.Escape, token);
        await WaitUntilAsync("等待暂停页", current => IsPaused(current), PageTimeout, token);
        await ClickAsync(layout.ReturnFromLevel, token);
        // 编队调整会弹确认框（标题「编队调整」），确认后回到关卡详情页。
        await WaitUntilAsync("等待编队调整确认框",
            current => templates.Match(current, layout.TemplateId("restartConfirm")) is not null, PageTimeout, token);
        await ClickAsync(layout.ReturnConfirm, token);
    }

    public Task HoldForwardAsync(int milliseconds, CancellationToken token) =>
        ActAsync($"按住前进 {milliseconds} 毫秒",
            frame => context.Input.HoldKeyAsync(frame, GameKey.Forward, TimeSpan.FromMilliseconds(milliseconds), token),
            token);

    public Task PressSkillAsync(CancellationToken token) => PressAsync(GameKey.Q, token);

    public Task PressTeamSlotAsync(int slot, CancellationToken token) => slot switch
    {
        1 => PressAsync(GameKey.Slot1, token),
        2 => PressAsync(GameKey.Slot2, token),
        3 => PressAsync(GameKey.Slot3, token),
        _ => throw new ArgumentOutOfRangeException(nameof(slot), "号位应为 1 至 3。"),
    };

    public async Task PressEscapeAsync(CancellationToken token)
    {
        await PressAsync(GameKey.Escape, token);
        await WaitUntilAsync("等待暂停页", frame => IsPaused(frame), PageTimeout, token);
    }
}
