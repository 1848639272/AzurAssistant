using System.Diagnostics;
using AzurAssistant.Contracts;
using AzurAssistant.Features.Realtime;

namespace AzurAssistant.Features.LinkGame;

/// <summary>
/// Low-priority realtime minigame coordinator for 奇波好伙伴 (Lianliankan).
/// Plays with human-like smooth pointer movement and pacing, never resets automatically on deadlock,
/// and yields immediately until the user leaves and re-enters the minigame whenever user contention is detected.
/// </summary>
public sealed class LinkGameCoordinator(LinkGamePageGate pageGate, LinkGameBoardRecognizer recognizer,
    LinkGameTiming? timing = null, Func<TimeSpan>? clock = null, ILinkGameDebugCapture? debug = null) : IRealtimeMiniGame
{
    private enum Stage { InitialScan, ReadyToPlan, ClickFirst, ClickSecond, VerifyPair, BoardCleared }

    private readonly LinkGameTiming _timing = timing ?? LinkGameTiming.Default;
    private readonly Func<TimeSpan> _clock = clock ?? (() => TimeSpan.FromSeconds((double)Stopwatch.GetTimestamp() / Stopwatch.Frequency));
    private bool _inside;
    private bool _yieldedUntilExit;
    private int _exitConfirmMisses;
    private int _activeExitMisses;

    private Stage _stage = Stage.InitialScan;
    private LinkGridGeometry? _cachedGrid;
    private TimeSpan _nextActionAt;
    private bool _hasTakenControl;
    private (int X, int Y)? _lastBotDesktopPos;
    private ClientPoint? _lastBotClientPoint;
    private int _lastObservedTileCount;
    private int _lastObservedSelectedCount;

    private LinkPair? _plannedPair;
    private int _verifyRetries;
    private int _pairsCleared;
    private int _nextRescanPauseAt;
    private int _deadlockChecks;
    private bool _deadlockReported;
    private int _emptyBoardChecks;
    private readonly HashSet<(int, int, int, int)> _failedPairs = [];

    public string Id => "link-game";
    public string DisplayName => "连连看";
    public MiniGamePriority Priority => MiniGamePriority.Low;
    public TimeSpan IdleProbeInterval => _timing.IdleProbeInterval;
    public bool IsActive => _inside;

    public async Task<bool> TryHandleAsync(FrameSnapshot frame, TaskContext context, CancellationToken token)
    {
        var now = frame.SystemTimestamp;

        // Yielded state (Policy 1-A): stay silent until the player actually leaves the LinkGame screen.
        if (_yieldedUntilExit)
        {
            if (pageGate.IsActiveFast(frame))
            {
                _exitConfirmMisses = 0;
            }
            else if (++_exitConfirmMisses >= 2)
            {
                _yieldedUntilExit = false;
                _exitConfirmMisses = 0;
            }
            return false;
        }

        if (!_inside)
        {
            if (!pageGate.IsLinkGamePage(frame)) return false;
            var initialBoard = recognizer.Recognize(frame);
            if (initialBoard is null || initialBoard.Tiles.Count < 2) return false;

            EnterSession(frame, initialBoard, now, context);
            return true;
        }

        debug?.Observe(frame);

        // Fast exit check when leaving the board or when a settlement modal covers it.
        if (!pageGate.IsActiveFast(frame))
        {
            if (++_activeExitMisses < 2) return true;
            SaveDebugExit(context, frame, "page-gate-exit", "已离开连连看界面", null);
            ExitSession(context, "已离开连连看界面");
            return false;
        }
        _activeExitMisses = 0;

        // Immediate user contention check on every active frame.
        if (DetectPointerContention(context.Input, out var pointerReason))
        {
            YieldForRound(context, pointerReason);
            return false;
        }

        // Non-blocking human pacing wait: keep checking frames/contention/pause without sleeping in the loop.
        if (now < _nextActionAt) return true;

        var board = recognizer.Recognize(frame, _cachedGrid);
        if (board is null) return true;

        // Board cleared -> stay quiet until player exits or settlement covers the page.
        if (board.Tiles.Count == 0)
        {
            if (++_emptyBoardChecks < 2)
            {
                _nextActionAt = now + TimeSpan.FromMilliseconds(160);
                return true;
            }
            if (_stage != Stage.BoardCleared)
            {
                _stage = Stage.BoardCleared;
                context.Log("连连看盘面已清空，等待退出界面");
            }
            _nextActionAt = now + TimeSpan.FromMilliseconds(400);
            return true;
        }
        _emptyBoardChecks = 0;
        if (_stage == Stage.BoardCleared) return true;

        // Only treat board drift as manual intervention after the bot has actually taken control and is idle between pairs.
        if (_hasTakenControl && _stage == Stage.ReadyToPlan
            && DetectManualBoardChange(board, out var changeCode, out var boardReason))
        {
            SaveDebugExit(context, frame, changeCode, boardReason, board);
            YieldForRound(context, boardReason);
            return false;
        }

        switch (_stage)
        {
            case Stage.InitialScan:
                // Re-infer grid once settled in case entry fade-in obscured outer tiles on the initial frame.
                if (board.Tiles.Count != _lastObservedTileCount)
                {
                    var refreshed = recognizer.Recognize(frame);
                    if (refreshed is not null && refreshed.Tiles.Count >= 2)
                    {
                        board = refreshed;
                        _cachedGrid = refreshed.Grid;
                    }
                }
                _lastObservedTileCount = board.Tiles.Count;
                _lastObservedSelectedCount = board.SelectedCount;
                _stage = Stage.ReadyToPlan;
                PlanNextPair(frame, board, now, context, applyThinkDelay: false);
                return true;

            case Stage.ReadyToPlan:
                _lastObservedTileCount = board.Tiles.Count;
                _lastObservedSelectedCount = board.SelectedCount;
                PlanNextPair(frame, board, now, context, applyThinkDelay: false);
                return true;

            case Stage.ClickFirst:
                return await ExecuteClickFirstAsync(frame, board, context, token);

            case Stage.ClickSecond:
                return await ExecuteClickSecondAsync(frame, board, context, token);

            case Stage.VerifyPair:
                VerifyLastPair(frame, board, now, context);
                return true;

            default:
                return true;
        }
    }

    public void NotifyExternalPage()
    {
        if (!_inside && _yieldedUntilExit)
        {
            _yieldedUntilExit = false;
            _exitConfirmMisses = 0;
        }
    }

    public void Invalidate()
    {
        _inside = false;
        _activeExitMisses = 0;
        _cachedGrid = null;
        _plannedPair = null;
        _hasTakenControl = false;
        _lastBotDesktopPos = null;
        _lastBotClientPoint = null;
        _failedPairs.Clear();
        debug?.Reset();
    }

    public void Dispose() => Invalidate();

    private void EnterSession(FrameSnapshot frame, LinkBoardSnapshot initialBoard, TimeSpan now, TaskContext context)
    {
        _inside = true;
        _activeExitMisses = 0;
        _cachedGrid = initialBoard.Grid;
        _stage = Stage.InitialScan;
        _hasTakenControl = false;
        _lastBotDesktopPos = null;
        _lastBotClientPoint = null;
        _lastObservedTileCount = initialBoard.Tiles.Count;
        _lastObservedSelectedCount = initialBoard.SelectedCount;
        _plannedPair = null;
        _verifyRetries = 0;
        _pairsCleared = 0;
        _nextRescanPauseAt = Random.Shared.Next(4, 8);
        _deadlockChecks = 0;
        _deadlockReported = false;
        _emptyBoardChecks = 0;
        _failedPairs.Clear();
        debug?.Reset();
        debug?.Observe(frame);

        var scanMs = Random.Shared.Next(_timing.InitialScanMinMs, _timing.InitialScanMaxMs + 1);
        _nextActionAt = now + TimeSpan.FromMilliseconds(scanMs);
        context.Log($"已进入连连看（奇波好伙伴），识别到 {initialBoard.Tiles.Count} 只奇波（{initialBoard.Grid.Rows}×{initialBoard.Grid.Cols}）");
    }

    private void ExitSession(TaskContext context, string message)
    {
        Invalidate();
        context.Log(message);
    }

    private void YieldForRound(TaskContext context, string reason)
    {
        Invalidate();
        _yieldedUntilExit = true;
        _exitConfirmMisses = 0;
        context.Log($"已退出本局连连看（{reason}）；离开并重新进入连连看界面后才会再次接管");
    }

    private bool DetectPointerContention(IGameInput input, out string reason)
    {
        if (!input.TryReadPointerState(out var ptr))
        {
            reason = "";
            return false;
        }
        if (ptr.LeftButtonDown || ptr.RightButtonDown || ptr.EscapeDown)
        {
            reason = "检测到用户点击或按键";
            return true;
        }
        if (_hasTakenControl && _lastBotDesktopPos is { } expected)
        {
            var tol = _timing.PointerContentionPixels;
            if (Math.Abs(ptr.X - expected.X) > tol || Math.Abs(ptr.Y - expected.Y) > tol)
            {
                reason = "检测到用户移动鼠标";
                return true;
            }
        }
        reason = "";
        return false;
    }

    private bool DetectManualBoardChange(LinkBoardSnapshot board, out string reasonCode, out string reason)
    {
        if (_lastObservedTileCount > 0 && board.Tiles.Count != _lastObservedTileCount)
        {
            reasonCode = "board-tile-count-changed";
            reason = $"检测到盘面数量变化（{_lastObservedTileCount} -> {board.Tiles.Count}）";
            return true;
        }
        if (_lastObservedSelectedCount == 0 && board.SelectedCount > 0)
        {
            reasonCode = "board-manual-selection";
            reason = $"检测到盘面被手动点选（选中数 {_lastObservedSelectedCount} -> {board.SelectedCount}）";
            return true;
        }
        reasonCode = "";
        reason = "";
        return false;
    }

    private void PlanNextPair(FrameSnapshot frame, LinkBoardSnapshot board, TimeSpan now, TaskContext context, bool applyThinkDelay)
    {
        var pairs = LinkGameSolver.FindValidPairs(board);
        var chosen = LinkGameSolver.ChooseHumanPair(pairs, board.Grid, _lastBotClientPoint, _failedPairs);

        if (chosen is null)
        {
            // If exclusions blocked every pair, try clearing stale exclusions once before declaring deadlock.
            if (_failedPairs.Count > 0)
            {
                _failedPairs.Clear();
                chosen = LinkGameSolver.ChooseHumanPair(pairs, board.Grid, _lastBotClientPoint);
            }
            if (chosen is null)
            {
                if (++_deadlockChecks >= 2 && !_deadlockReported)
                {
                    _deadlockReported = true;
                    const string deadlockReason = "连连看当前未找到可消除配对（可能无解）";
                    context.Log($"{deadlockReason}，请人工处理或点击重置");
                    SaveDebugExit(context, frame, "deadlock", deadlockReason, board);
                }
                _nextActionAt = now + TimeSpan.FromMilliseconds(450);
                return;
            }
        }

        _deadlockChecks = 0;
        _deadlockReported = false;
        _plannedPair = chosen;
        _verifyRetries = 0;
        _stage = Stage.ClickFirst;

        if (applyThinkDelay)
        {
            _nextActionAt = now + ComputeThinkDelay(chosen, board.Tiles.Count);
        }
    }

    private async Task<bool> ExecuteClickFirstAsync(FrameSnapshot frame, LinkBoardSnapshot board, TaskContext context, CancellationToken token)
    {
        if (_plannedPair is not { } pair)
        {
            _stage = Stage.ReadyToPlan;
            return true;
        }

        if (!board.HasTileAt(pair.First.Row, pair.First.Col) || !board.HasTileAt(pair.Second.Row, pair.Second.Col))
        {
            _plannedPair = null;
            _stage = Stage.ReadyToPlan;
            return true;
        }

        // If the first tile is already selected and is the sole selected tile, skip directly to clicking its partner.
        var currentFirst = board.Tiles.FirstOrDefault(t => t.Row == pair.First.Row && t.Col == pair.First.Col);
        if (currentFirst is { IsSelected: true } && board.SelectedCount == 1)
        {
            _stage = Stage.ClickSecond;
            _nextActionAt = frame.SystemTimestamp + TimeSpan.FromMilliseconds(
                Random.Shared.Next(_timing.InterClickMinMs, _timing.InterClickMaxMs + 1));
            return true;
        }

        var target = RandomizeTilePoint(pair.First.Center, board.Grid);
        var clicked = await TryHumanClickAsync(frame, target, context, token);
        if (clicked is null) return _inside;

        _stage = Stage.ClickSecond;
        _nextActionAt = CurrentTimestamp + TimeSpan.FromMilliseconds(
            Random.Shared.Next(_timing.InterClickMinMs, _timing.InterClickMaxMs + 1));
        return true;
    }

    private async Task<bool> ExecuteClickSecondAsync(FrameSnapshot frame, LinkBoardSnapshot board, TaskContext context, CancellationToken token)
    {
        if (_plannedPair is not { } pair)
        {
            _stage = Stage.ReadyToPlan;
            return true;
        }

        if (!board.HasTileAt(pair.Second.Row, pair.Second.Col))
        {
            _plannedPair = null;
            _stage = Stage.ReadyToPlan;
            return true;
        }

        var target = RandomizeTilePoint(pair.Second.Center, board.Grid);
        var clicked = await TryHumanClickAsync(frame, target, context, token);
        if (clicked is null) return _inside;

        _stage = Stage.VerifyPair;
        _verifyRetries = 0;
        _nextActionAt = CurrentTimestamp + TimeSpan.FromMilliseconds(
            Random.Shared.Next(_timing.PostPairSettleMinMs, _timing.PostPairSettleMaxMs + 1));
        return true;
    }

    private void VerifyLastPair(FrameSnapshot frame, LinkBoardSnapshot board, TimeSpan now, TaskContext context)
    {
        if (_plannedPair is not { } pair)
        {
            _stage = Stage.ReadyToPlan;
            return;
        }

        var firstGone = !board.HasTileAt(pair.First.Row, pair.First.Col);
        var secondGone = !board.HasTileAt(pair.Second.Row, pair.Second.Col);
        if (firstGone && secondGone)
        {
            _pairsCleared++;
            _failedPairs.Clear();
            _plannedPair = null;
            _lastObservedTileCount = board.Tiles.Count;
            _lastObservedSelectedCount = board.SelectedCount;
            _stage = Stage.ReadyToPlan;
            PlanNextPair(frame, board, now, context, applyThinkDelay: true);
            return;
        }

        if (++_verifyRetries < 3)
        {
            _nextActionAt = now + TimeSpan.FromMilliseconds(180);
            return;
        }

        // Pair did not disappear (e.g. a mismatched click or pre-existing selection desync).
        _failedPairs.Add(pair.CanonicalKey);
        _plannedPair = null;
        _lastObservedTileCount = board.Tiles.Count;
        _lastObservedSelectedCount = board.SelectedCount;
        _stage = Stage.ReadyToPlan;
        _nextActionAt = now + TimeSpan.FromMilliseconds(Random.Shared.Next(220, 360));
    }

    private async Task<DesktopPointerState?> TryHumanClickAsync(FrameSnapshot frame, ClientPoint target,
        TaskContext context, CancellationToken token)
    {
        try
        {
            var result = await context.Input.HumanClickAsync(frame, target, _timing.ClickOptions, token);
            _hasTakenControl = true;
            _lastBotClientPoint = target;
            if (result is { } state)
            {
                _lastBotDesktopPos = (state.X, state.Y);
                return state;
            }
            if (context.Input.TryReadPointerState(out var fallback))
            {
                _lastBotDesktopPos = (fallback.X, fallback.Y);
                return fallback;
            }
            return new DesktopPointerState(0, 0, false, false, false, null);
        }
        catch (UserContentionException ex)
        {
            YieldForRound(context, ex.Message);
            return null;
        }
        catch (ForegroundLostException)
        {
            SaveDebugExit(context, frame, "foreground-lost", "游戏窗口失焦", null);
            YieldForRound(context, "游戏窗口失焦");
            return null;
        }
        catch (InputUnavailableException)
        {
            _nextActionAt = CurrentTimestamp + TimeSpan.FromMilliseconds(220);
            return null;
        }
    }

    private void SaveDebugExit(TaskContext context, FrameSnapshot frame, string reasonCode, string reasonDetail,
        LinkBoardSnapshot? board)
    {
        if (debug is null) return;
        var selectedCells = board is null
            ? Array.Empty<string>()
            : board.Tiles.Where(tile => tile.IsSelected).Select(tile => $"({tile.Row},{tile.Col})").ToArray();
        var diagnostics = new LinkGameExitDiagnostics(
            _stage.ToString(),
            _hasTakenControl,
            _pairsCleared,
            _lastObservedTileCount,
            board?.Tiles.Count,
            _lastObservedSelectedCount,
            board?.SelectedCount,
            _failedPairs.Count,
            _cachedGrid,
            _plannedPair,
            _lastBotClientPoint,
            selectedCells);
        var gateEvidence = pageGate.Inspect(frame);
        debug.SaveOnExit(context, frame, reasonCode, reasonDetail, gateEvidence, diagnostics);
    }

    private TimeSpan CurrentTimestamp => _clock();

    private TimeSpan ComputeThinkDelay(LinkPair nextPair, int remainingTiles)
    {
        int minMs, maxMs;
        if (nextPair.Turns == 0 && nextPair.ManhattanDistance <= 2)
        {
            minMs = _timing.AdjacentThinkMinMs;
            maxMs = _timing.AdjacentThinkMaxMs;
        }
        else if (nextPair.Turns <= 1)
        {
            minMs = _timing.EasyThinkMinMs;
            maxMs = _timing.EasyThinkMaxMs;
        }
        else
        {
            minMs = _timing.HardThinkMinMs;
            maxMs = _timing.HardThinkMaxMs;
        }

        var delayMs = Random.Shared.Next(minMs, maxMs + 1);

        // Humans speed up slightly near the end when only a few tiles remain.
        if (remainingTiles <= 10) delayMs = (int)Math.Round(delayMs * 0.75);

        // Occasional slightly longer pause every 4-7 cleared pairs to mimic visually re-scanning the board.
        if (_pairsCleared > 0 && _pairsCleared >= _nextRescanPauseAt && remainingTiles > 6)
        {
            delayMs += Random.Shared.Next(_timing.RescanPauseMinMs, _timing.RescanPauseMaxMs + 1);
            _nextRescanPauseAt = _pairsCleared + Random.Shared.Next(4, 8);
        }

        return TimeSpan.FromMilliseconds(delayMs);
    }

    private static ClientPoint RandomizeTilePoint(ClientPoint center, LinkGridGeometry grid)
    {
        var maxOffsetX = Math.Clamp(grid.TileWidth / 5, 6, 13);
        var maxOffsetY = Math.Clamp(grid.TileHeight / 5, 6, 13);
        // Triangular distribution (sum of two uniforms) clusters naturally near center without landing on exact center every time.
        var dx = (int)Math.Round((Random.Shared.NextDouble() + Random.Shared.NextDouble() - 1.0) * maxOffsetX);
        var dy = (int)Math.Round((Random.Shared.NextDouble() + Random.Shared.NextDouble() - 1.0) * maxOffsetY);
        return new ClientPoint(
            Math.Clamp(center.X + dx, 0, LinkGameLayout.ReferenceWidth - 1),
            Math.Clamp(center.Y + dy, 0, LinkGameLayout.ReferenceHeight - 1));
    }
}
