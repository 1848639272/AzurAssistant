using System.IO;
using AzurAssistant.Contracts;
using AzurAssistant.Vision;
using AzurAssistant.Game.Navigation;
using AzurAssistant.Runtime;

namespace AzurAssistant.Features.BossFarm;

// 只保留本次点位的游戏帧，取帧中断时仍能记录最后一帧，不截桌面。
internal sealed class BossDiagnostics(IFrameFeed source, string? directory = null, string? logDirectory = null) : IFrameFeed
{
    internal bool Enabled { get; } = directory != null ||
        File.Exists(Path.Combine(AppContext.BaseDirectory, "BossFarm.Diagnostics.enabled"));
    private FrameSnapshot? last;
    private string point = "unknown";

    internal void Begin(string name)
    {
        point = name;
        last = null;
    }

    public async Task<FrameSnapshot> ReadAfterAsync(TimeSpan timestamp, CancellationToken token)
    {
        var frame = await source.ReadAfterAsync(timestamp, token);
        last = frame;
        return frame;
    }

    public async Task<FrameSnapshot?> ReadForInputCheckAsync(TimeSpan timestamp, CancellationToken token)
    {
        var frame = await source.ReadForInputCheckAsync(timestamp, token);
        if (frame != null) last = frame;
        return frame;
    }

    internal async Task<bool> BeforeRetryAsync(TaskContext ctx, INavigationRecognizer recognizer,
        string reason, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Enabled) return false;
        var original = last;
        var generation = ctx.Execution.Generation;
        var session = new NavigationSession(ctx, recognizer)
        {
            ObserveFrame = f =>
            {
                if (ctx.Execution.IsObservationCurrent(f) && EnemyHealthBars.BossFrameOnly(f))
                    throw new BossOnScreenException();
            }
        };
        using var timeout = ctx.Execution.CreateDeadline(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        var ct = timeout.Token;
        FrameSnapshot? world = null, localMap = null;
        bool returnedToWorld = false;
        var key = Guid.NewGuid().ToString("N")[..8];
        void Store(FrameSnapshot frame, bool map)
        {
            if (map) localMap = frame; else world = frame;
            Write(ctx.Log, reason, frame, map ? "大地图" : "大世界", key);
        }
        void Guard()
        {
            ct.ThrowIfCancellationRequested();
            if (generation != ctx.Execution.Generation) throw new ObservationInvalidatedException();
        }
        async Task<NavigationObservation> ReadPageAsync(NavigationPage? expected = null)
        {
            Guard();
            var page = await session.WaitAsync(o => expected.HasValue ? o.Page == expected :
                o.Page is NavigationPage.World or NavigationPage.LocalMap, "重跑前确认截图页面",
                ct, 4, 150, NavigationStability.Page, observationOnly:true, requestFreshFrame:true,
                observe:(f,t) => BossBattleGate.PageAsync(recognizer,f,t));
            Guard();
            return page;
        }
        async Task PressAsync(NavigationObservation page, GameKey key)
        {
            Guard();
            await session.ActAsync(page, o => o.Page == page.Page, (o,t) =>
            {
                Guard();
                return ctx.Input.PressKeyAsync(o.Frame,key,t);
            }, "重跑前切换截图页面", ct, NavigationStability.Page, stableMilliseconds:0,
                observeForInput:key == GameKey.Map ? recognizer.ObserveWorldPageAsync : recognizer.ObserveTeleportAsync);
        }
        try
        {
            ctx.Input.ReleaseAll();
            var page = await ReadPageAsync();
            if (page.Page == NavigationPage.World)
            {
                Store(page.Frame, false);
                await PressAsync(page,GameKey.Map);
                page = await ReadPageAsync(NavigationPage.LocalMap);
            }
            Store(page.Frame, true);
            await PressAsync(page,GameKey.Escape);
            var returned = await ReadPageAsync(NavigationPage.World);
            returnedToWorld = true;
            if (world == null) Store(returned.Frame, false);
        }
        catch (BossOnScreenException)
        {
            ctx.Log("截图时已见 Boss，取消重传");
            return true;
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is not OutOfMemoryException)
        {
            ctx.Log($"重跑前截图或返回大世界未完成：{ex.Message}");
        }
        token.ThrowIfCancellationRequested();
        if (localMap != null && !returnedToWorld && generation == ctx.Execution.Generation)
        {
            try
            {
                var recovered = await BossBattleGate.ReturnToWorldAsync(ctx,recognizer,token);
                if (EnemyHealthBars.BossGauge(recovered)) return true;
                if (world == null) Store(recovered,false);
            }
            catch (Exception ex) when (ex is NavigationException or InputUnavailableException)
            { ctx.Log($"补拍大世界失败，保留已保存的地图：{ex.Message}"); }
        }
        if (world == null || localMap == null)
        {
            ctx.Log($"重跑前截图不完整：{point}，大世界 {world != null}，大地图 {localMap != null}");
            if (world == null && localMap == null) Write(ctx.Log,reason,original ?? last,"现场",key);
        }
        return false;
    }

    internal static void Save(TaskContext ctx, string reason, FrameSnapshot? observed = null)
    {
        if (ctx.Frames is not BossDiagnostics recorder) return;
        recorder.Write(ctx.Log, reason, observed ?? recorder.last);
    }

    private void Write(Action<string> log, string reason, FrameSnapshot? frame, string kind="现场", string? key=null)
    {
        if (!Enabled) return;
        if (frame == null)
        {
            log($"异常截图不可用：{point}，{reason}，本轮未取得游戏帧");
            return;
        }
        key ??= Guid.NewGuid().ToString("N")[..8];
        try
        {
            var root = directory ?? Path.Combine(logDirectory ?? AssistantPaths.Current.DefaultLogDirectory, "BossFarm");
            var path = DiagnosticScreenshotStore.TrySave(root,frame,"boss",point,
                $"{key}-{kind}-{reason}",out var error);
            log($"Boss 截图：{point}，{reason}，{kind}采集于 {frame.CapturedAt:HH:mm:ss.fff}，{path ?? error}");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            log($"保存异常截图失败：{point}，{reason}，{ex.Message}");
        }
    }
}

internal sealed class BossOnScreenException : Exception;

internal sealed class FightDiagnostics(TimeSpan start)
{
    private TimeSpan next = TimeSpan.FromSeconds(60);

    internal void Sample(TaskContext ctx, TimeSpan now, FrameSnapshot frame, bool red, bool gauge,
        DateTimeOffset? attack)
    {
        var elapsed = now - start;
        if (elapsed < next) return;
        next = TimeSpan.FromSeconds((Math.Floor(elapsed.TotalSeconds / 15) + 1) * 15);
        string when = attack?.ToString("HH:mm:ss.fff") ?? "未发出";
        var title = $"战斗 {elapsed.TotalSeconds:F0}秒";
        ctx.Log($"{title}，帧 {frame.Id}，血槽 {gauge}，红血达标 {red}，最后攻击指令 {when}");
        BossDiagnostics.Save(ctx,title,frame);
    }
}
