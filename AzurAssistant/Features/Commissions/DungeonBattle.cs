using System.Diagnostics;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Combat;
using AzurAssistant.Runtime;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.Commissions;

/// <summary>Single challenge, under the caller's existing lease. Never issues a reward or settlement click.</summary>
internal sealed class DungeonBattle(TaskContext context, ICommissionRecognizer recognizer, DungeonVision vision)
{
    private DungeonSteering _steering = new();
    private TargetLockProbe _probe = new();
    private FieldCombat _combat = new(CombatTemplates.Default, vision.CanFight, resetAfterGap: false, followLock: true);
    private DungeonGoal _stage;
    private TimeSpan _since, _nextSearch, _probeAfter, _lastEnemy;
    private TimeSpan? _opened;
    private int _stageFrames, _openFrames, _searches, _lostLockFrames;
    private bool _engaged, _locked, _approached;
    private TimeSpan Elapsed => context.Execution.Elapsed;

    internal async Task<CommissionFrame> RunAsync(CommissionFrame initial, Func<CommissionObservation, bool> finish,
        TimeSpan timeout, CancellationToken token)
    {
        using var budget = context.Execution.CreateDeadline(token);
        budget.CancelAfter(timeout);
        var ct = budget.Token;
        var generation = context.Execution.Generation;
        var previous = initial.Frame;
        var after = previous.SystemTimestamp;
        var observed = Elapsed;
        TimeSpan? unknownSince = null;
        var failureCheck = TimeSpan.Zero;
        CommissionFrame? completion = null;
        var handedBack = false;
        try
        {
            while (true)
            {
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(85), ct);
                await context.Execution.WaitAsync(ct);
                if (_opened is { } opened && Elapsed - opened >= TimeSpan.FromSeconds(12))
                    throw new CommissionStepException("开启宝箱后未确认奖励或结算，不重复按 F", false);
                if (Elapsed - observed >= TimeSpan.FromSeconds(8))
                    throw new CommissionStepException("副本接管期间未取得新鲜画面", false);
                using var next = context.Execution.CreateDeadline(ct);
                next.CancelAfter(TimeSpan.FromSeconds(8));
                FrameSnapshot? frame;
                try { frame = await context.Frames.ReadForInputCheckAsync(after, next.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                { throw new CommissionStepException("副本接管取帧超时，已停止输入", false); }
                if (frame is null || frame.Id <= previous.Id || frame.SystemTimestamp <= after ||
                    !frame.IsFreshForNavigation(Stopwatch.GetElapsedTime(0)) || !context.Execution.IsObservationCurrent(frame))
                {
                    ResetTracking();
                    completion = null;
                    continue;
                }
                if (!initial.Frame.SameClientSurface(frame))
                    throw new InputUnavailableException("副本执行中视口已改变，请重新开始。");
                if (generation != context.Execution.Generation || !previous.SameViewport(frame)
                    || frame.SystemTimestamp - previous.SystemTimestamp > TimeSpan.FromMilliseconds(700))
                {
                    generation = context.Execution.Generation;
                    ResetTracking();
                    completion = null;
                }
                previous = frame;
                after = frame.SystemTimestamp;
                observed = Elapsed;
                var hud = await vision.ReadAsync(frame, ct);
                bool Fresh() => generation == context.Execution.Generation && context.Execution.IsObservationCurrent(frame)
                    && frame.IsFreshForNavigation(Stopwatch.GetElapsedTime(0));
                if (hud.Native == NativeBattle.Running) handedBack = true;
                if (handedBack || _opened.HasValue || hud.Native == NativeBattle.Uncertain || hud.Goal == DungeonGoal.Unknown)
                {
                    context.Input.ReleaseAll();
                    _stageFrames = _openFrames = 0;
                    var ui = await recognizer.ObserveAsync(frame, CommissionRead.Details, ct);
                    if (!Fresh()) { completion = null; continue; }
                    unknownSince ??= Elapsed;
                    if (Elapsed - unknownSince > TimeSpan.FromSeconds(12))
                        throw new CommissionStepException($"副本目标中断，最后页面 {ui.Page}，未继续输入", false);
                    // Neither an uncertain result nor a running native controller may be followed by more game input.
                    if (ui.AutoRunning || finish(ui)) handedBack = true;
                    if (finish(ui) || ui.Page == CommissionPage.Battle && ui.AutoRunning)
                    {
                        var current = new CommissionFrame(frame, ui);
                        if (completion is not null && CommissionSession.Same(completion.Ui, ui))
                        {
                            context.Log($"助手停止副本输入，交还 {ui.Page}，托管运行={ui.AutoRunning}");
                            return current;
                        }
                        completion = current;
                        continue;
                    }
                    completion = null;
                    if (Elapsed >= failureCheck && ui.Page == CommissionPage.Unknown)
                    {
                        failureCheck = Elapsed + TimeSpan.FromSeconds(1);
                        if (await vision.FailureAsync(frame, ct))
                            throw new CommissionStepException("副本挑战失败或超时，未重新挑战", false);
                    }
                    continue;
                }
                if (unknownSince.HasValue) { ResetTracking(); unknownSince = null; }
                if (hud.Goal != _stage)
                {
                    _engaged = false;
                    _stage = hud.Goal;
                    _since = Elapsed;
                    ResetTracking();
                    context.Log($"助手副本阶段：{_stage}");
                }
                var limit = _stage == DungeonGoal.Fight ? TimeSpan.FromMinutes(8) : TimeSpan.FromSeconds(50);
                if (Elapsed - _since >= limit) throw new CommissionStepException($"副本阶段 {_stage} 超时", false);
                if (!Fresh() || ++_stageFrames < 2) continue;
                try
                {
                    if (_stage == DungeonGoal.Fight)
                    {
                        if (_approached && hud.Countdown) _engaged = true;
                        await FightAsync(frame, ct);
                    }
                    else
                    {
                        if (_stage == DungeonGoal.Investigate &&
                            (hud.Countdown || EnemyHealthBars.Visible(frame) || TargetLockMarker.Find(frame) is not null))
                        { _stageFrames = 0; _steering = new(); continue; }
                        var guide = await vision.GuideAsync(frame, _stage, _steering.NeedsDistance, ct);
                        if (!Fresh()) { _openFrames = 0; continue; }
                        await ApproachAsync(frame, guide, ct);
                    }
                    // Wait for a picture captured after this input, including cloud dispatch and settling.
                    after = Stopwatch.GetElapsedTime(0);
                }
                catch (ObservationInvalidatedException)
                {
                    ResetTracking();
                    after = Stopwatch.GetElapsedTime(0);
                }
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new CommissionStepException($"副本战斗超时，停止于 {_stage}", false); }
        finally { context.Input.ReleaseAll(); }
    }

    private void ResetTracking()
    {
        context.Input.ReleaseAll();
        _stageFrames = _openFrames = _searches = _lostLockFrames = 0;
        _steering = new();
        _probe = new();
        _combat = new(CombatTemplates.Default, vision.CanFight, resetAfterGap: false, followLock: true);
        _locked = false;
        _lastEnemy = Elapsed;
        _nextSearch = Elapsed + TimeSpan.FromMilliseconds(750);
    }

    private async Task ApproachAsync(FrameSnapshot frame, DungeonGuide guide, CancellationToken token)
    {
        _openFrames = guide.Open ? _openFrames + 1 : 0;
        if (_openFrames >= 2)
        {
            _opened = Elapsed;
            context.Log("已连续确认 F 与开启宝箱在同一行，按一次 F 后等待奖励");
            await context.Input.PressKeyAsync(frame, GameKey.Interact, token);
            return;
        }
        var move = _steering.Next(guide, _stage == DungeonGoal.Investigate);
        if (move == default) return;
        var mark = guide.Marker is { } m ? $"({m.Center.X},{m.Center.Y}) {m.Score:F2}" : "未定位";
        context.Log($"{_stage} 标记 {mark}，距离 {guide.Meters?.ToString() ?? "?"}，转向 ({move.X},{move.Y})，前进 {move.ForwardMs}ms");
        if (move.ForwardMs > 0)
        {
            await context.Input.HoldKeyAsync(frame, GameKey.Forward, TimeSpan.FromMilliseconds(move.ForwardMs), token);
            if (_stage == DungeonGoal.Investigate) _approached = true;
        }
        else
            await context.Input.MovePointerRelativeAsync(frame, move.X, move.Y, token);
    }

    private async Task FightAsync(FrameSnapshot frame, CancellationToken token)
    {
        var bar = EnemyHealthBars.Visible(frame);
        var lockPoint = TargetLockMarker.Find(frame);
        var shield = CombatHud.BreakPrompt(frame);
        _probe.Observe(frame, lockPoint);
        if (!bar && !lockPoint.HasValue && !shield)
        {
            // A confirmed fight can span multiple waves without red health bars. Search only
            // on fresh fight frames. The stage deadline still bounds the whole encounter.
            if (!_engaged && Elapsed - _lastEnemy > TimeSpan.FromSeconds(18))
                throw new CommissionStepException("未能确认副本已开战，停止索敌", false);
            if (_engaged && Elapsed - _lastEnemy >= TimeSpan.FromMilliseconds(750) && Elapsed >= _probeAfter)
            {
                _locked = false;
                _lostLockFrames = 0;
                _probe = new();
                _probe.Observe(frame, null);
                await _probe.PressAsync(context, frame, token);
                _probeAfter = Elapsed + TimeSpan.FromSeconds(2);
                _nextSearch = Elapsed + TimeSpan.FromMilliseconds(650);
                if (_searches == 0) context.Log("战斗波次仍在，未见目标，尝试中键重新锁定");
                return;
            }
            if ((_engaged || _searches < 16) && Elapsed >= _nextSearch)
            {
                await _combat.SearchViewAsync(frame, context, token);
                _nextSearch = Elapsed + TimeSpan.FromMilliseconds(600);
                _searches++;
            }
            return;
        }
        if (!bar && !shield && _probe.Confirmed && !_locked) context.Log("已连续确认副本锁定标记，按锁定目标战斗");
        if (bar || shield || _probe.Confirmed) _engaged = true;
        _lastEnemy = Elapsed;
        _nextSearch = Elapsed + TimeSpan.FromMilliseconds(750);
        _searches = 0;
        if (_probe.Confirmed) _locked = true;
        _lostLockFrames = _locked && !lockPoint.HasValue && bar ? _lostLockFrames + 1 : 0;
        if (!shield && _lostLockFrames >= 3 && Elapsed >= _probeAfter)
        {
            _locked = false;
            _probe = new();
            _probe.Observe(frame, null);
        }
        if (!shield && !_locked && bar && _probe.CanPress && Elapsed >= _probeAfter)
        {
            await _probe.PressAsync(context, frame, token);
            _probeAfter = Elapsed + TimeSpan.FromSeconds(2);
            context.Log("确认副本敌人血条，中键索敌，等待新帧");
            return;
        }
        if (!bar && !shield && !_probe.Confirmed) return;
        await _combat.ObserveAsync(frame, context, token);
    }
}
