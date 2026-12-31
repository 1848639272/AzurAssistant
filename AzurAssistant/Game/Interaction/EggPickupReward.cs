using System.Diagnostics;
using AzurAssistant.Contracts;
using AzurAssistant.Vision;

namespace AzurAssistant.Game.Interaction;

public enum EggPickupPage { Unknown, Showcase, World }

internal static class EggPickupReward
{
    internal const string ItemName = "神秘的蛋";

    internal static async Task<EggPickupPage> ReadAsync(PpOcrReader ocr, FrameSnapshot frame, CancellationToken token)
    {
        async Task<string> Text(PixelRegion region)
        {
            var lines = await ocr.ReadAsync(frame, token, region, 2);
            return lines.Count == 1 && lines[0].Confidence >= .80
                ? string.Concat(lines[0].Text.Where(c => !char.IsWhiteSpace(c))) : "";
        }

        var title = await Text(new(840, 235, 240, 92));
        if (title.TrimEnd('!', '！') != "获得") return EggPickupPage.Unknown;
        var name = await Text(new(814, 700, 292, 66));
        if (name.Length > 1 && name.EndsWith('蛋')) return EggPickupPage.Showcase;
        var prompt = await Text(new(772, 985, 376, 70));
        return prompt == "点击界面任意处关闭" ? EggPickupPage.Showcase : EggPickupPage.Unknown;
    }

    internal static async Task DismissAsync(TaskContext context, FrameSnapshot input, IPickupSelection reader, CancellationToken token)
    {
        var after = input.SystemTimestamp;
        var clicks = 0;
        var allowClickAt = TimeSpan.Zero;
        var sawShowcase = false;
        TimeSpan? worldSince = null;
        using var deadline = context.Execution.CreateDeadline(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            while (true)
            {
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(120), deadline.Token);
                var frame = await context.Frames.ReadForInputCheckAsync(after, deadline.Token);
                if (frame is null || frame.SystemTimestamp <= after) continue;
                if (frame.SystemTimestamp - after > TimeSpan.FromMilliseconds(600)) worldSince = null;
                after = frame.SystemTimestamp;
                if (!frame.SameClientSurface(input)) throw new InputUnavailableException("领取蛋期间游戏窗口已变化。");
                if (!context.Execution.IsObservationCurrent(frame)) continue;
                var page = await reader.ReadEggPageAsync(frame, deadline.Token);
                if (!context.Execution.IsObservationCurrent(frame) || Stopwatch.GetElapsedTime(0) - after > TimeSpan.FromMilliseconds(650)) continue;
                if (page == EggPickupPage.World)
                {
                    worldSince ??= after;
                    if (after - worldSince >= TimeSpan.FromSeconds(sawShowcase ? 1 : 5)) return;
                    continue;
                }
                worldSince = null;
                sawShowcase |= page == EggPickupPage.Showcase;
                if (page != EggPickupPage.Showcase || context.Execution.Elapsed < allowClickAt || clicks >= 3) continue;
                try { await context.Input.ClickMenuAsync(frame, new(960, 935), deadline.Token, TimeSpan.FromMilliseconds(650), retry: clicks > 0); }
                catch (ObservationInvalidatedException) { continue; }
                clicks++;
                context.Log("点击空白处关闭蛋的获得页面");
                allowClickAt = context.Execution.Elapsed + TimeSpan.FromMilliseconds(750);
                after = Stopwatch.GetElapsedTime(0);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new InvalidOperationException(clicks == 0 ? "未确认蛋的获得页面，已停止采集。" : "关闭蛋的获得页面后未确认返回大世界。");
        }
    }
}
