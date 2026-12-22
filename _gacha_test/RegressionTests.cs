using AzurAssistant.Contracts;
using AzurAssistant.Features.Gacha;
using AzurAssistant.Runtime;

namespace GachaTest;

static partial class Program
{
    private sealed class LeaseInput : IGameInput
    {
        public int Moves, Clicks, Releases;
        public Task ActivateAsync(CancellationToken token) => Task.CompletedTask;
        public Task ClickAsync(FrameSnapshot frame, ClientPoint point, CancellationToken token)
        { Clicks++; return Task.CompletedTask; }
        public Task MovePointerAsync(FrameSnapshot frame, ClientPoint point, CancellationToken token)
        { Moves++; return Task.CompletedTask; }
        public void ReleaseAll() => Releases++;
    }

    private sealed class LeaseExecution : TaskExecution
    {
        public bool Current = true;
        public override bool IsObservationCurrent(FrameSnapshot frame) => Current;
    }

    private sealed class LeaseFrames(FrameSnapshot frame) : IFrameFeed
    {
        public TimeSpan LastRequested;
        public Task<FrameSnapshot> ReadAfterAsync(TimeSpan timestamp, CancellationToken token)
        { LastRequested = timestamp; return Task.FromResult(frame); }
    }

    private static async Task TestGachaLease()
    {
        var backend = new LeaseInput();
        var coordinator = new InputCoordinator(backend);
        var execution = new LeaseExecution();
        var lease = coordinator.Acquire(execution: execution);
        var frame = new FrameSnapshot(1, TimeSpan.FromSeconds(1), DateTimeOffset.UtcNow,
            10, 10, 1, 0, new byte[400]);
        var frames = new LeaseFrames(frame);
        using (var session = new GachaGameSession(new TaskContext(frames, lease, _ => { }, ExecutionControl: execution)))
        {
            var busy = false;
            try { coordinator.Acquire().Dispose(); }
            catch (InvalidOperationException) { busy = true; }
            Check(busy, "OCR 会话期间官方输入租约排斥其他任务");
            await session.CaptureAsync(CancellationToken.None);
            await session.CaptureAsync(CancellationToken.None);
            Check(frames.LastRequested == frame.SystemTimestamp, "OCR 会话按共享帧源水位获取下一帧");
            await session.ClickAsync(frame, new(1, 1), CancellationToken.None);
            await session.MovePointerAsync(frame, new(2, 2), CancellationToken.None);
            Check(backend.Clicks == 1 && backend.Moves == 1, "OCR 点击与绝对鼠标移动均转发到共享租约");
            execution.Current = false;
            var invalid = false;
            try { await session.MovePointerAsync(frame, new(2, 2), CancellationToken.None); }
            catch (ObservationInvalidatedException) { invalid = true; }
            Check(invalid && backend.Moves == 1, "OCR 绝对鼠标移动被租约拒绝过期帧，后端未收到输入");
        }
        Check(backend.Releases == 0, "OCR 会话不提前释放 TaskRunner 持有的输入");
        lease.Dispose();
        using var next = coordinator.Acquire();
        Check(backend.Releases == 1, "任务清理后释放输入并允许后续任务获得租约");
    }

    private static async Task TestSameMinuteNewDraws()
    {
        var game = new FakeGame();
        var pool = "弦定观测";
        var time = new DateTime(2026, 12, 3, 19, 38, 0);
        var first = MakeRecordPage("桃笺为契", time, 0, 5, 1, 3);
        var second = MakeRecordPage("桃笺为契", time, 5, 5, 2, 3);
        for (var i = 0; i < 5; i++)
        {
            first.Rows[i] = first.Rows[i] with { Time = time.ToString("yyyy-MM-dd HH:mm") };
            second.Rows[i] = second.Rows[i] with { Time = time.ToString("yyyy-MM-dd HH:mm") };
        }
        var third = MakeRecordPage("桃笺为契", time.AddMinutes(-1), 1, 5, 3, 3);
        game.Pools[pool] = [first, second, third];
        var old = new[] { first.Rows[0] }.Concat(third.Rows).Select(row =>
        {
            var (name, stars) = GachaOcrText.SplitStars(row.Name);
            return $"{row.Time}|{row.Type}|{name}|{stars}";
        }).ToList();
        using var session = new FakeGameSession(game);
        using var ocr = new FakeSceneOcr(game);
        var initial = game.Capture();
        var panel = GachaPanelLayout.FindPanel(initial)!.Value;
        var walker = new GachaWalker(GachaMappings.Load(), ocr, session, FastWalkerOptions());
        var scans = await walker.ScanAllAsync(initial, panel, [pool], null, CancellationToken.None,
            new Dictionary<string, IReadOnlyList<string>> { [pool] = old });
        Check(scans[pool].Rows.Count == 15 && scans[pool].Reason == "overlap" && game.Clicks.Count == 3,
            "同分钟新十连包含旧指纹时仍读取后续新页，直到更早分钟旧记录");
    }
}
