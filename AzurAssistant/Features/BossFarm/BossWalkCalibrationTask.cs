using System.Diagnostics;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;

namespace AzurAssistant.Features.BossFarm;

/// <summary>
/// 走位标定：在你机器上实测出「鼠标灵敏度、鼠标方向符号、箭头与真实运动方向的夹角、飞行速度、
/// 三个键是否生效」，结果写进 <c>assets/boss/walk.json</c>。
/// <para>
/// 为什么要它：之前几轮失败全是这几个数没量过——灵敏度未知导致转向甩飞、箭头与运动方向差 180° 导致反向飞、
/// 飞行速度未知导致"穿过目标还不算到"。量一次，后面全是确定的算术。
/// </para>
/// 站大世界任意位置，点一次，30~60 秒出结果，全程只读画面 + 少量按键。
/// </summary>
public sealed class BossWalkCalibrationTask(INavigationRecognizer recognizer) : IGameTask
{
    public string Id => "boss-walk-calibrate";
    public string Name => "走位标定";

    private static readonly TimeSpan ProbeHold = TimeSpan.FromMilliseconds(400);

    public async Task<TaskResult> ExecuteAsync(TaskContext context, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var session = new NavigationSession(context, recognizer);
        var hud = new MountHud();
        context.Log("走位标定开始：请在游戏里站到空旷地面，接下来会自动按几次 W / 空格 / T，请不要动键盘鼠标。");
        var world = await session.PrepareRouteAsync(token);
        if (world.Position is not { } start) return new(false, "没能读出当前位置，请确认角色在大世界且窗口未最小化。");
        var mapId = start.MapId;
        var notes = new List<string>();

        // ① 箭头方向 vs 真实运动方向
        var arrowOffset = 0.0;
        if (await MeasureArrowAsync(session, mapId, context, token) is { } offset)
        {
            arrowOffset = offset;
            notes.Add($"箭头与运动方向差 {offset:F1}°");
        }
        else notes.Add("箭头与运动方向：没量到（位移太小或箭头不可见）");

        // ② 鼠标灵敏度与方向符号
        var gain = .07;
        var sign = 1;
        if (await MeasureMouseAsync(session, mapId, context, token) is { } mouse)
        {
            (gain, sign) = mouse;
            notes.Add($"鼠标 {gain:F3}°/px，方向符号 {(sign > 0 ? "+" : "-")}");
        }
        else notes.Add("鼠标灵敏度：没量到，沿用 0.07");

        // ③ 上坐骑 / 起飞 / 加速 / 飞行速度
        var mountWorks = false;
        var takeOffWorks = false;
        var boostWorks = false;
        var speed = 0.0;
        var riding = false;
        try
        {
            var profile0 = new BossWalkProfile(BossWalkProfile.CurrentSchema, gain, sign, arrowOffset, 0, false, false, false, "pending");
            var mover = new BossFlyMover(context, recognizer, profile0);
            mountWorks = await mover.MountForCalibrationAsync(session, mapId, token);
            riding = mountWorks;
            if (mountWorks)
            {
                takeOffWorks = await mover.TakeOffForCalibrationAsync(session, mapId, token);
                speed = await MeasureFlightSpeedAsync(session, mapId, context, token);
                if (speed > 0) notes.Add($"飞行速度 {speed:F0} 像素/秒");
                else notes.Add("飞行速度：没量到（可能没飞起来）");
                boostWorks = await mover.BoostForCalibrationAsync(session, mapId, token);
                notes.Add(boostWorks ? "Shift 加速：已确认生效" : "Shift 加速：没确认到效果");
            }
        }
        catch (Exception ex) when (ex is NavigationException or ObservationInvalidatedException or InputUnavailableException)
        {
            notes.Add("骑乘测量中断：" + ex.Message);
        }
        finally
        {
            if (riding)
            {
                try { await new BossFlyMover(context, recognizer, BossWalkProfile.Default).DismountForCalibrationAsync(session, mapId, token); }
                catch (Exception ex) when (ex is NavigationException or ObservationInvalidatedException) { context.Log("下坐骑失败：" + ex.Message); }
            }
        }

        var profile = new BossWalkProfile(BossWalkProfile.CurrentSchema, gain, sign, arrowOffset, speed,
            mountWorks, takeOffWorks, boostWorks, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
        profile.Save();
        context.Log("标定结果：");
        foreach (var note in notes) context.Log("  · " + note);
        context.Log($"  减速距离 {profile.BrakeDistance:F0}，到达半径 {profile.ArrivalRadius:F0}（已写入 {BossWalkProfile.FilePath}）");
        return new(true, "走位标定完成：" + string.Join("；", notes));
    }

    /// <summary>按一小段 W，比较"真实位移方向"和"画面箭头方向"，差值就是标定里的偏移量。</summary>
    private async Task<double?> MeasureArrowAsync(NavigationSession session, string mapId, TaskContext context, CancellationToken token)
    {
        var samples = new List<double>();
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var before = await LocateAsync(session, mapId, token);
            if (before.Position is not { } from || before.FacingDegrees is not { } facing) continue;
            var arrowHeading = CameraSteering.Difference(facing - 90, 0);
            await context.Input.HoldKeyAsync((await session.WorldForInputAsync(before.Frame, token)).Frame,
                GameKey.Forward, ProbeHold, token);
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(180), token);
            var after = await LocateAsync(session, mapId, token);
            if (after.Position is not { } to || from.DistanceTo(to) < 1.2) continue;
            var motion = CameraSteering.Bearing(from, to);
            samples.Add(CameraSteering.Difference(motion, arrowHeading));
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(200), token);
        }
        if (samples.Count == 0) return null;
        samples.Sort();
        return samples[samples.Count / 2];
    }

    /// <summary>发已知的鼠标增量，看箭头转了多少 → 灵敏度与符号。</summary>
    private async Task<(double Gain, int Sign)?> MeasureMouseAsync(NavigationSession session, string mapId, TaskContext context, CancellationToken token)
    {
        foreach (var dx in new[] { 160, 240 })
        {
            var before = await LocateAsync(session, mapId, token);
            if (before.FacingDegrees is not { } facing) continue;
            var heading = CameraSteering.Difference(facing - 90, 0);
            await context.Input.MovePointerRelativeAsync((await session.WorldForInputAsync(before.Frame, token)).Frame, dx, 0, token);
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(260), token);
            var after = await LocateAsync(session, mapId, token);
            if (after.FacingDegrees is not { } turned) continue;
            var change = CameraSteering.Difference(CameraSteering.Difference(turned - 90, 0), heading);
            if (Math.Abs(change) < 1.5) continue;
            var gain = Math.Abs(change / dx);
            if (gain is < .005 or > .6) continue;
            context.Log($"鼠标标定：发 dx={dx}，朝向变化 {change:F1}° → {gain:F3}°/px");
            return (gain, Math.Sign(change));
        }
        return null;
    }

    /// <summary>按住 W 两秒，量真实位移速度。</summary>
    private async Task<double> MeasureFlightSpeedAsync(NavigationSession session, string mapId, TaskContext context, CancellationToken token)
    {
        var before = await LocateAsync(session, mapId, token);
        if (before.Position is not { } from) return 0;
        var frame = (await session.WorldForInputAsync(before.Frame, token)).Frame;
        var clock = Stopwatch.StartNew();
        using (var hold = await context.Input.BeginKeyHoldAsync(frame, GameKey.Forward, token))
        {
            var last = frame;
            while (clock.Elapsed < TimeSpan.FromSeconds(2))
            {
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(100), token);
                var sample = await context.Frames.ReadForInputCheckAsync(last.SystemTimestamp, token);
                if (sample is null || sample.Id <= last.Id || !sample.SameViewport(last)) continue;
                await hold.RefreshAsync(sample, token);
                last = sample;
            }
        }
        var seconds = clock.Elapsed.TotalSeconds;
        await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(200), token);
        var after = await LocateAsync(session, mapId, token);
        if (after.Position is not { } to || seconds <= .2) return 0;
        return from.DistanceTo(to) / seconds;
    }

    private static Task<NavigationObservation> LocateAsync(NavigationSession session, string mapId, CancellationToken token) =>
        session.WaitAsync(o => o.Page == NavigationPage.World && o.Position is not null,
            "标定定位", token, 3, 0, NavigationStability.Position, minimapOnly: true, requestFreshFrame: true);
}
