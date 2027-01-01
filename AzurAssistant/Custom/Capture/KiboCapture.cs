using System.Diagnostics;
using System.Text.RegularExpressions;
using AzurAssistant.Contracts;
using AzurAssistant.Features.WorldMap;
using AzurAssistant.Game.Navigation;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.Routes;

/// <summary>PC 星结。保留飞行或步行状态，使用当前卡，确认再次就绪后可补投。</summary>
internal static partial class KiboCapture
{
    // 国服 pc_button_hint / guide_words：MainPetCatch 进入或退出，MainKiboCatchShoot 单独投掷。
    // 以下距离和屏幕容差是保守的操作窗口，不代表游戏射程。
    internal static bool Near(MapPosition here, MapPosition target) => here.SameMap(target)
        && WorldMapRegion.ByMapId(target.MapId) is { } region
        && here.DistanceTo(target) * region.MetersPerPixel <= 18;

    internal static (int X, int Y)? Single(IReadOnlyList<(int X, int Y)> centers)
    {
        if (centers.Count != 1) return null;
        var p = centers[0];
        return p.X is >= 400 and <= 1520 && p.Y is >= 160 and <= 800 ? p : null;
    }

    internal readonly record struct EntryTarget(int X, int Y, bool IsPlate)
    {
        internal bool Matches(EntryTarget other) => IsPlate == other.IsPlate
            && Math.Abs(X - other.X) <= 30 && Math.Abs(Y - other.Y) <= 45;
    }

    internal static EntryTarget? Entry(IReadOnlyList<SpecialPlate> plates, IReadOnlyList<(int X, int Y)> markers)
    {
        // 世界图标先居中，靠近后用连续名牌接替图标确认。
        if (plates.Count > 1 || markers.Count > 1) return null;
        if (plates.Count == 1)
        {
            var p = plates[0];
            return new(p.X, p.Y, true);
        }
        return Single(markers) is { } point ? new(point.X, point.Y, false) : null;
    }

    internal enum Evidence { None, Aim, Failure, Success }

    internal sealed class Confirmation
    {
        private int _streak;
        public bool Observe(Evidence result, bool markerGone)
        {
            _streak = result == Evidence.Success && markerGone ? _streak + 1 : 0;
            return _streak >= 2;
        }
    }

    internal static Evidence Classify(IReadOnlyList<TextRegion> lines)
    {
        var result = Evidence.None;
        foreach (var line in lines)
        {
            var text = Compact(line.Text);
            if (text.Contains("星结失败") || text.Contains("星结卡不足") || text.Contains("未持有任何星结卡")
                || text.Contains("无法星结") || text.Contains("无法进行星结") || text.Contains("不适配")
                || text.Contains("星结冷却中") || text.Contains("没有可星结") || text.Contains("连结紊乱")
                || text.Contains("请选择一个目标") || text.Contains("星结次数已达上限")) return Evidence.Failure;
            if (line.Confidence is not (>= .83 and <= 1)) continue;
            // 「星结成功可获取」「星结成功率」在投掷前就可能出现，禁止子串判断。
            if (text.TrimEnd('!', '！', '。') is "星结成功" or "奇波星结成功" or "获得新奇波" or "获得奇波")
                result = Evidence.Success;
            if (result == Evidence.None && Math.Abs(line.X + line.Width / 2 - 960) <= 360
                && line.Y is >= 180 and <= 780 && (text == "必定成功" || Regex.IsMatch(text,
                    @"^(?:星结(?:成功率|概率)[:：]?)?(?:100(?:\.0+)?|[1-9][0-9]?(?:\.[0-9]+)?)[%％]$")))
                result = Evidence.Aim;
        }
        return result;
    }

    private static string Compact(string text) => string.Concat(text.Where(c => !char.IsWhiteSpace(c)));

    internal static bool CanEnter(bool flying, MountHud.State state) =>
        state == (flying ? MountHud.State.Flying : MountHud.State.OnFoot);

    internal static bool Mode(string text) => text.Contains("退出星结模式") && text.Contains("切换星结卡");

    internal static bool RetryObservation(Exception ex, CancellationToken token) => !token.IsCancellationRequested
        && ex is not UserContentionException && ex is InputUnavailableException or TimeoutException or OperationCanceledException;

    internal static bool ReturnedHud(FrameSnapshot frame,bool travel,bool mode)
    {
        if(mode || !travel || !MountHud.CanRead(frame) || ResultBand(frame)) return false;
        return !HasAimHud(frame) || new MountHud().Read(frame) is MountHud.State.Flying or MountHud.State.OnFoot or MountHud.State.Ground;
    }

    internal sealed class WorldReturnGate
    {
        private int _clear;
        internal bool Observe(bool result, bool aiming, bool world, bool fresh)
        {
            _clear = !result && !aiming && world && fresh ? _clear + 1 : 0;
            return _clear >= 2;
        }
    }

    internal sealed class AimState(CruiseAltitude.AirborneFix? height)
    {
        internal bool RouteVisit { get; init; }
        internal KiboFollow? Follow { get; init; }
        internal Action? OnEnter { get; init; }
        internal Action? OnEntered { get; init; }
        internal Action? OnFirstThrow { get; init; }
        internal NavigationObservation? Arrival { get; init; }
        internal CruiseAltitude.AirborneFix? Height { get; } = height;
        internal MapPosition? Origin, Target;
        internal bool Blocked, Sidestepped, ResumeApproach;
        internal FrameSnapshot? Settlement { get; set; }
        internal double TravelMeters;
        internal KiboHover.ApproachProgress Progress { get; } = new();
    }

    internal static async Task<bool> TryAsync(TaskContext context, NavigationSession session, MapPosition target, CancellationToken token,
        KiboHuntVision? shared = null, AimState? aim = null, Action<FrameSnapshot?>? onCaptured = null)
    {
        token.ThrowIfCancellationRequested();
        var flying = session.Flying;
        if (session.Mounted && !flying) return false;
        var ct = token;
        var generation = context.Execution.Generation;
        FrameSnapshot? first = null;
        var opened = false;
        var enteredRoute = false;
        try
        {
            using var suspend = await session.SuspendAmbientAsync(ct);
            using var local = shared is null ? new KiboHuntVision() : null;
            var vision = shared ?? local!;
            var ocr = vision.Ocr;
            var mount = new MountHud();
            var start = aim is { RouteVisit:true, Arrival:{ } arrival } && NavigationSession.Fresh(arrival.Frame,110)
                && context.Execution.IsObservationCurrent(arrival.Frame) ? arrival.Frame : await NextAsync(ct);
            first ??= start;
            var pose = aim?.Arrival is { } arrived && arrived.Frame.SameViewport(start)
                && context.Execution.IsObservationCurrent(arrived.Frame) && NavigationSession.Fresh(arrived.Frame,600)
                ? arrived : aim?.RouteVisit == true ? null : await session.MinimapReader(start, ct);
            if (pose is null || pose.Page != NavigationPage.World || pose.IsAnchorRelative || pose.HasPendingPosition
                || pose.Position is not { } here || !here.SameMap(target)
                || !(here.DistanceTo(target) * CaptureCoordinateMover.MetersPerPixel(here) <=
                    (aim?.RouteVisit == true ? CaptureTurn.EntryMeters + 1e-6 : KiboHover.HoldRange)))
                return Miss("未确认在目标附近");
            Validate(start,ct);
            if (!session.HasTravelHud(start) || !CanEnter(flying,mount.Read(start))) return Miss("骑乘状态已变化");
            enteredRoute = aim?.RouteVisit == true;
            if (enteredRoute) aim!.OnEnter?.Invoke();
            await context.Input.PressKeyAsync(start,GameKey.KiboCapture,ct);
            opened=true;
            aim?.OnEntered?.Invoke();
            try
            {
                context.Log("已按 G，在星结界面跟踪特殊奇波");
                aim ??= new AimState(null);
                aim.Origin = here;
                aim.Target = target;
                if (flying && aim.Height is { } fix)
                {
                    var surface = KiboTravel.For(context).Map(target.MapId);
                    aim.Blocked = surface is null || fix.Generation != generation || !fix.Position.SameMap(here)
                        || KiboSightline.Check(surface,here,target,fix.Height) != KiboSightline.Sight.Clear;
                }
                var route = aim.RouteVisit ? new RouteResult() : null;
                if (route != null) opened = false;
                var caught = await TrackAsync(context, vision, NextAsync, Validate, ct, aim, session.HasTravelHud, route, onCaptured);
                if (!caught) return false;
                if (route == null)
                {
                    onCaptured?.Invoke(aim.Settlement);
                    return true;
                }
                var stable = new WorldReturnGate();
                var nextLog = TimeSpan.Zero;
                context.Log("结算已记录，开始退出并交接返航");
                while (true)
                {
                    try
                    {
                        var f = await NextAsync(ct);
                        var result = ResultBand(f);
                        if (result)
                        {
                            stable = new WorldReturnGate();
                            var known = aim.Settlement is { } saved && ResultBand(saved) && SameFooter(saved,f);
                            if (known || ResultLabels(await ocr.ReadAsync(f,ct,ResultFooter,2)))
                            {
                                var fresh = await NextAsync(ct);
                                if (SameFooter(f,fresh) && route.TryExit(fresh.SystemTimestamp))
                                {
                                    Validate(fresh,ct);
                                    await context.Input.ClickAsync(fresh,DismissPoint,ct);
                                    context.Log("已点击结算页底部空白，复核关页结果");
                                }
                            }
                        }
                        else
                        {
                            var inMode = Mode(await Hints(f,ct));
                            var fresh = await NextAsync(ct);
                            var world = ReturnedHud(fresh,session.HasTravelHud(fresh),inMode);
                            if (stable.Observe(ResultBand(fresh),inMode,world,NavigationSession.Fresh(fresh)))
                            {
                                context.Log("已确认退出结算并返回大世界，允许航线接管");
                                return true;
                            }
                            if (inMode && !ResultBand(fresh) && SameText(f,fresh,1730,784,145,33)
                                && SameText(f,fresh,1730,705,145,38) && route.TryExit(fresh.SystemTimestamp))
                            {
                                Validate(fresh,ct);
                                await context.Input.PressKeyAsync(fresh,GameKey.KiboCapture,ct);
                                context.Log("已退出星结模式，复核大世界");
                            }
                        }
                        if(context.Execution.Elapsed >= nextLog)
                        {
                            nextLog=context.Execution.Elapsed+TimeSpan.FromSeconds(3);
                            context.Log($"返航交接复核 帧 {f.Id}，结算栏={result}，行走界面={session.HasTravelHud(f)}，瞄准特征={HasAimHud(f)}");
                        }
                    }
                    catch (Exception ex) when (RetryObservation(ex,ct))
                    {
                        stable = new WorldReturnGate();
                        if(context.Execution.Elapsed >= nextLog)
                        {
                            nextLog=context.Execution.Elapsed+TimeSpan.FromSeconds(3);
                            context.Log($"退出结算重新取帧 {ex.Message}");
                        }
                        await Task.Delay(100,ct);
                    }
                }
            }
            catch (Exception ex) when (ex is InputUnavailableException or ElevationRequiredException)
            {
                opened = false;
                throw;
            }
            finally
            {
                // 只关闭本次打开且当前仍明确显示的模式。取消、窗口变化时禁止补键。
                if (opened && !token.IsCancellationRequested && context.Execution.Generation == generation)
                {
                    using var cleanup = CancellationTokenSource.CreateLinkedTokenSource(token);
                    cleanup.CancelAfter(TimeSpan.FromSeconds(2));
                    var frame = await NextAsync(cleanup.Token);
                    if (Mode(await Hints(frame, cleanup.Token)))
                    {
                        Validate(frame, cleanup.Token);
                        await context.Input.PressKeyAsync(frame, GameKey.KiboCapture, cleanup.Token);
                    }
                }
            }
            async Task<string> Hints(FrameSnapshot frame, CancellationToken t) => Compact(string.Concat(
                (await ocr.ReadAsync(frame, t, new PixelRegion(1650, 668, 244, 175), 2)).Select(x => x.Text)));
        }
        catch (Exception ex) when (aim?.RouteVisit == true && !enteredRoute && RetryObservation(ex,token))
        {
            return Miss($"进入星结前观察失效（{ex.Message}）");
        }
        catch (OperationCanceledException) when (!enteredRoute && !token.IsCancellationRequested) { return Miss("观察超时"); }
        catch (Exception ex) when (aim?.RouteVisit != true && ex is not (OperationCanceledException or UserContentionException or ElevationRequiredException or CaptureWallStuckException or CaptureResourceException))
        {
            token.ThrowIfCancellationRequested();
            return Miss($"星结中止（{ex.Message}）");
        }

        bool Miss(string reason) { context.Log($"特殊奇波：{reason}"); return false; }
        void Validate(FrameSnapshot frame, CancellationToken t)
        {
            t.ThrowIfCancellationRequested();
            if (generation != context.Execution.Generation || !context.Execution.IsObservationCurrent(frame)
                || !NavigationSession.Fresh(frame) || first?.SameViewport(frame) == false || !MountHud.CanRead(frame)
                || frame.IsJapaneseClient || session.Flying != flying || session.Mounted != flying) throw new ObservationInvalidatedException();
        }
        async Task<FrameSnapshot> NextAsync(CancellationToken t)
        {
            await context.Execution.WaitAsync(t);
            var after = Stopwatch.GetElapsedTime(0);
            var frame = await context.Frames.ReadForInputCheckAsync(after, t);
            if (frame is null || frame.SystemTimestamp <= after) throw new ObservationInvalidatedException();
            if (enteredRoute && generation != context.Execution.Generation)
            {
                generation = context.Execution.Generation;
                first = null;
                throw new ObservationInvalidatedException();
            }
            first ??= frame;
            Validate(frame, t);
            return frame;
        }
    }
}
