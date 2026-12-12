using System.Diagnostics;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;

namespace AzurAssistant.Features.BossFarm;

/// <summary>
/// 按键组合走位：**全程不用鼠标**。
/// <para>
/// 为什么放弃鼠标：日志里连续 9 次各发 240 像素的相对鼠标位移，实测朝向一度都不变——
/// 相对鼠标输入在游戏里经常发不出效果（或干脆没收到），靠它转向就是不可靠的地基。
/// 而 WASD 是确定有效的（W 一直被证明能走），所以改成用「8 个方向键组合」对准目标：
/// 每一小步按住某个组合 400ms，量出它真实往哪个方向走，记下来；
/// 之后挑"实测方向最接近目标方位"的那个组合继续走。不需要灵敏度、不需要方向符号。
/// </para>
/// </summary>
public sealed class BossKeyMover(TaskContext context, INavigationRecognizer recognizer, BossWalkProfile? profile = null)
{
    /// <summary>一小步按住多久。</summary>
    private static readonly TimeSpan StepHold = TimeSpan.FromMilliseconds(400);
    /// <summary>按完一小步等画面稳定多久。</summary>
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(180);
    /// <summary>离目标多近算到了。</summary>
    public double ArrivalRadius { get; } = Math.Max(10, (profile ?? BossWalkProfile.Load()).ArrivalRadius);
    /// <summary>最多走多少小步（400ms 一步，够走很远）。</summary>
    private const int MaxSteps = 220;

    private readonly MountHud _hud = new();

    /// <summary>每个组合实测到的绝对前进方向（度），会边走边更新。</summary>
    private readonly Dictionary<string, double> _directions = new();

    private static readonly string[] Combos = ["W", "WD", "D", "SD", "S", "SA", "A", "WA"];

    public async Task WalkToAsync(string mapId, MapPosition target, CancellationToken token)
    {
        var session = new NavigationSession(context, recognizer);
        var world = await session.PrepareRouteAsync(token, mapId);
        if (world.Position is not { } start) throw new NavigationException("没能读出当前位置，无法开始按键走位。");
        context.Log($"按键走位：从 ({start.X:0}, {start.Y:0}) 到 ({target.X:0}, {target.Y:0})，直线 {start.DistanceTo(target):0}");
        await MountAsync(session, mapId, token);

        var position = start;
        var clock = Stopwatch.StartNew();
        var lastDistance = position.DistanceTo(target);
        var noProgress = 0;
        for (var step = 1; step <= MaxSteps; step++)
        {
            token.ThrowIfCancellationRequested();
            if (lastDistance <= ArrivalRadius)
            {
                context.Log($"到达目标（剩 {lastDistance:F1}），共走 {step - 1} 步");
                await DismountAsync(session, mapId, token);
                return;
            }
            if (clock.Elapsed > TimeSpan.FromMinutes(4)) throw new NavigationException("按键走位超过 4 分钟仍未到达，已停止。");
            var wanted = CameraSteering.Bearing(position, target);
            var combo = Choose(wanted);
            var before = position;
            var beforeFrame = (await session.WorldForInputAsync((await LocateAsync(session, mapId, token)).Frame, token)).Frame;
            await HoldComboAsync(beforeFrame, combo, token);
            await context.Execution.DelayAsync(Settle, token);
            var after = await LocateAsync(session, mapId, token);
            if (after.Position is not { } moved)
            {
                context.Log($"第 {step} 步（{combo}）：这一步没读到位置，重试");
                continue;
            }
            position = moved;
            var travelled = before.DistanceTo(position);
            var distance = position.DistanceTo(target);
            if (travelled >= .8)
            {
                var actual = CameraSteering.Bearing(before, position);
                _directions[combo] = actual;
                if (distance < lastDistance - .8)
                {
                    noProgress = 0;
                    if (step % 5 == 1)
                        context.Log($"第 {step} 步 {combo}：实际方向 {actual:F0}°（想要 {wanted:F0}°），距目标 {distance:F0}");
                }
                else
                {
                    noProgress++;
                    context.Log($"第 {step} 步 {combo}：方向 {actual:F0}° 没靠近（{lastDistance:F0} → {distance:F0}），换个组合");
                    Invalidate(combo);
                }
            }
            else
            {
                noProgress++;
                context.Log($"第 {step} 步 {combo}：几乎没动（{travelled:F2}），抬升一下");
                await ClimbAsync(session, mapId, token);
            }
            lastDistance = distance;
            if (noProgress >= 6)
                throw new NavigationException($"连续 {noProgress} 步都没能靠近目标（最后位置 {position.X:F0}, {position.Y:F0}，剩 {distance:F0}），已停止。");
        }
        throw new NavigationException("按键走位步数用完，仍未到达目标。");
    }

    /// <summary>挑实测方向最接近目标方位的组合；没测过的优先试。</summary>
    private string Choose(double wanted)
    {
        string? best = null;
        var bestError = double.MaxValue;
        foreach (var combo in Combos)
        {
            var error = _directions.TryGetValue(combo, out var known)
                ? Math.Abs(CameraSteering.Difference(wanted, known))
                : 45 + Array.IndexOf(Combos, combo) * .01; // 没测过的先试，按既有顺序
            if (error >= bestError) continue;
            bestError = error;
            best = combo;
        }
        return best ?? "W";
    }

    private void Invalidate(string combo) => _directions.Remove(combo);

    /// <summary>按住一个方向组合：W 当主键，其余的键在按住期间补按。</summary>
    private async Task HoldComboAsync(FrameSnapshot frame, string combo, CancellationToken token)
    {
        var key = combo switch
        {
            "W" or "WD" or "WA" or "S" or "SD" or "SA" => GameKey.Forward,
            "D" => GameKey.Right,
            "A" => GameKey.Left,
            _ => GameKey.Forward,
        };
        GameKey? companion = combo switch
        {
            "WD" => GameKey.Right,
            "WA" => GameKey.Left,
            "D" => GameKey.Forward,
            "SD" => GameKey.Forward,
            "SA" => GameKey.Forward,
            "S" => GameKey.Forward,
            _ => null,
        };
        if (combo is "S" or "SD" or "SA")
        {
            // 后退类组合：主键用 S，其它键补按。
            key = GameKey.Backward;
            companion = combo switch { "SD" => GameKey.Right, "SA" => GameKey.Left, _ => null };
        }
        using var hold = await context.Input.BeginKeyHoldAsync(frame, key, token);
        var clock = Stopwatch.StartNew();
        var last = frame;
        if (companion is { } extra)
        {
            var task = hold.TapAsync(last, extra, token, StepHold);
            while (clock.Elapsed < StepHold)
            {
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(80), token);
                var sample = await context.Frames.ReadForInputCheckAsync(last.SystemTimestamp, token);
                if (sample is null || sample.Id <= last.Id || !sample.SameViewport(last)) continue;
                await hold.RefreshAsync(sample, token);
                last = sample;
            }
            await task;
        }
        else
        {
            while (clock.Elapsed < StepHold)
            {
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(80), token);
                var sample = await context.Frames.ReadForInputCheckAsync(last.SystemTimestamp, token);
                if (sample is null || sample.Id <= last.Id || !sample.SameViewport(last)) continue;
                await hold.RefreshAsync(sample, token);
                last = sample;
            }
        }
    }

    private async Task MountAsync(NavigationSession session, string mapId, CancellationToken token)
    {
        var world = await LocateAsync(session, mapId, token);
        if (_hud.IsRiding(world.Frame))
        {
            context.Log("已在骑乘状态，直接用坐骑速度走");
            session.SetMount(true, _hud.IsFlying(world.Frame));
            return;
        }
        context.Log("短按一次 T 上坐骑");
        await context.Input.PressKeyAsync((await session.WorldForInputAsync(world.Frame, token)).Frame, GameKey.Mount, token);
        await context.Execution.DelayAsync(TimeSpan.FromSeconds(2), token);
        var afterMount = await LocateAsync(session, mapId, token);
        session.SetMount(_hud.IsRiding(afterMount.Frame), _hud.IsFlying(afterMount.Frame));
        context.Log(_hud.IsRiding(afterMount.Frame) ? "已确认骑乘状态" : "没确认到骑乘状态，直接按步行速度走");
    }

    private async Task DismountAsync(NavigationSession session, string mapId, CancellationToken token)
    {
        var world = await LocateAsync(session, mapId, token);
        if (!_hud.IsRiding(world.Frame))
        {
            session.SetMount(false);
            return;
        }
        context.Log("短按一次 T 下坐骑");
        await context.Input.PressKeyAsync((await session.WorldForInputAsync(world.Frame, token)).Frame, GameKey.Mount, token);
        await context.Execution.DelayAsync(TimeSpan.FromSeconds(2), token);
        session.SetMount(false);
    }

    private async Task ClimbAsync(NavigationSession session, string mapId, CancellationToken token)
    {
        try
        {
            using var lift = await context.Input.BeginKeyHoldAsync(
                (await session.WorldForInputAsync((await LocateAsync(session, mapId, token)).Frame, token)).Frame,
                GameKey.Jump, token);
            var clock = Stopwatch.StartNew();
            while (clock.Elapsed < TimeSpan.FromSeconds(1))
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(100), token);
            _ = lift;
        }
        catch (Exception ex) when (ex is ObservationInvalidatedException or InvalidOperationException)
        {
            context.Log("抬升时输入失效：" + ex.Message);
        }
    }

    private Task<NavigationObservation> LocateAsync(NavigationSession session, string mapId, CancellationToken token) =>
        session.WaitAsync(o => o.Page == NavigationPage.World && o.Position is not null,
            "走位定位", token, 3, 0, NavigationStability.Position, minimapOnly: true, requestFreshFrame: true);
}
