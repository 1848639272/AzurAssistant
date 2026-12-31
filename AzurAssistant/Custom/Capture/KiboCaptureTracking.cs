using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.Routes;

internal static partial class KiboCapture
{
    internal sealed class RepeatGate
    {
        internal static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(180);
        private TimeSpan _last, _sent;
        public int Throws { get; private set; }
        public bool Step(TimeSpan time, bool inMode, bool approved, TimeSpan checkedAt)
        {
            if (time <= _last) return false;
            _last = time;
            if (!inMode || !approved || checkedAt > time || time-checkedAt > TimeSpan.FromMilliseconds(110)
                || (Throws > 0 && (checkedAt <= _sent || time-_sent < Interval))) return false;
            Throws++;
            _sent = time;
            return true;
        }
    }

    internal static bool SameTarget(SpecialPlate a, SpecialPlate b) =>
        Math.Abs(a.X - b.X) < 35 && Math.Abs(a.Y - b.Y) < 45
        && Math.Abs(a.Width - b.Width) <= Math.Min(a.Width, b.Width) / 3;

    internal static bool UniqueAim(IReadOnlyList<SpecialPlate> plates, int worldMarkers, SpecialPlate current) =>
        worldMarkers == 0 && plates.Count == 1 && plates[0] is { Aligned: true, Confidence: >= .67 } aim
        && current is { Aligned: true, Confidence: >= .67 } && SameTarget(aim, current);

    internal static bool Locked(FrameSnapshot f)
    {
        int aqua=0,gold=0;
        var data=f.Pixels.Span;
        for(int y=472;y<606;y+=2)
        for(int x=900;x<1026;x+=2)
        {
            int d=(x-960)*(x-960)+(y-540)*(y-540);
            if(d is < 2304 or > 4356) continue;
            int i=y*f.Stride+4*x;
            if(data[i+1]>160 && data[i]>122 && data[i+1]-data[i+2]>65) aqua++;
        }
        for(int y=491;y<516;y+=2)
        for(int x=1060;x<1160;x+=2)
        {
            int i=y*f.Stride+4*x;
            if(data[i+2]>174 && data[i+1]>118 && data[i+2]-data[i]>75) gold++;
        }
        if (aqua <= 70) return false;
        if (gold > 60) return true;
        // 蓝色加成栏同样出现在锁定时。另核对左侧概率数字及右侧卡片与次数，水面颜色不能单独作为依据。
        int blue=0, rate=0, digits=0;
        for(int y=491;y<516;y+=2)
        for(int x=1060;x<1160;x+=2)
        {
            int i=y*f.Stride+4*x;
            if(data[i]>145 && data[i]-data[i+2]>65 && data[i+1]>90) blue++;
        }
        if (blue < 160) return false;
        for(int y=477;y<507;y+=2)
        for(int x=870;x<973;x+=2)
        {
            int i=y*f.Stride+4*x;
            if(data[i]>188 && data[i+1]>188 && data[i+2]>188) rate++;
        }
        for(int y=483;y<517;y+=2)
        for(int x=1050;x<1138;x+=2)
        {
            int i=y*f.Stride+4*x;
            if(data[i]>185 && data[i+1]>185 && data[i+2]>185) digits++;
        }
        return aqua >= 200 && rate is >= 110 and <= 350 && digits is >= 40 and <= 180;
    }

    internal static bool SameText(FrameSnapshot a,FrameSnapshot b,int x,int y,int width,int height)
    {
        static bool White(ReadOnlySpan<byte> pixels,int i) => pixels[i]>210 && pixels[i+1]>210 && pixels[i+2]>210;
        int count=0,match=0;
        for(int row=y;row<y+height;row++)
        for(int col=x;col<x+width;col++)
        {
            int i=row*a.Stride+col*4;
            bool left=White(a.Pixels.Span,i), right=White(b.Pixels.Span,i);
            if(left || right) count++;
            if(left && right) match++;
        }
        return count>45 && match*100>=count*68;
    }

    internal static bool IconAim(MarkerHit hit, bool routeVisit=false) => hit.Score >= .84 && (routeVisit
        ? Math.Abs(hit.Center.X-960)<=110 && Math.Abs(hit.Center.Y-540)<=90
        : KiboHover.Correction(hit.Center.X,hit.Center.Y)==default);
    internal sealed class RouteAim
    {
        internal readonly KiboFollow Follow = new();
        private TimeSpan? _nextSweep;
        private int _step;
        private TimeSpan? _noIdentitySince;
        private int _nudges;

        // 星结概率文字和吸附环可能盖住图标。只调整镜头，仍须在投卡帧核对目标。
        internal (int X,int Y) Uncover(TimeSpan now, bool obscured)
        {
            if (!obscured) { _noIdentitySince=null; _nudges=0; return default; }
            _noIdentitySince ??= now;
            if(now-_noIdentitySince.Value<TimeSpan.FromMilliseconds(500) || _nudges>=8) return default;
            _noIdentitySince=now;
            return (_nudges++ % 4) switch { 0 => (-7,5), 1 => (7,-5), 2 => (7,5), _ => (-7,-5) };
        }
        // Relative pulses return to the starting bearing and pitch after each scan.
        private static readonly (int X,int Y)[] Sweep =
            [(0,12),(18,0),(18,0),(0,-12),(-18,0),(-18,0),(-18,0),(-18,0),
             (0,-12),(18,0),(18,0),(18,0),(18,0),(0,12),(-18,0),(-18,0)];

        internal void Reset()
        {
            Follow.Lost();
            Uncover(default,false);
            _nextSweep=null;
            _step=0;
        }

        internal (int X,int Y) Track(int x,int y,TimeSpan now,bool locked)
        {
            _nextSweep=null;
            _step=0;
            Uncover(default,false);
            return Follow.TrackRoute(x,y,now,locked || (Math.Abs(x-960)<=16 && Math.Abs(y-540)<=16),false);
        }

        internal (int X,int Y) Missing(TimeSpan now,bool clear)
        {
            if (!clear) { Reset(); return default; }
            _nextSweep ??= now+TimeSpan.FromMilliseconds(330);
            if (now<_nextSweep.Value) return default;
            Follow.Lost();
            _nextSweep=now+TimeSpan.FromMilliseconds(180);
            var move=Sweep[_step];
            _step=(_step+1)%Sweep.Length;
            return move;
        }
    }

    internal sealed class ThrowRange
    {
        private TimeSpan? farSince;
        private TimeSpan last;
        private int hits;
        private double latest;
        internal bool Paused => farSince.HasValue;
        internal bool ReturnToTarget(TimeSpan now) => farSince is {} first &&
            ((hits>=2 && latest>30) || now-first>=TimeSpan.FromSeconds(2));
        internal void Observe(double? meters,TimeSpan stamp,bool locked)
        {
            if(locked || meters is >0 and <=CaptureTurn.EntryMeters)
            {
                farSince=null;
                hits=0;
                last=stamp;
                return;
            }
            if(stamp<=last || meters is not (>CaptureTurn.EntryMeters and <=100)) return;
            farSince??=stamp;
            latest=meters.Value;
            last=stamp;
            hits++;
        }
    }

    private sealed record Reading(FrameSnapshot Frame, bool Mode, Evidence Evidence, bool Blocked, double? Range);

    private static async Task<bool> TrackAsync(TaskContext context, KiboHuntVision vision,
        Func<CancellationToken,Task<FrameSnapshot>> next,Action<FrameSnapshot,CancellationToken> validate,CancellationToken token, AimState state,
        Func<FrameSnapshot,bool> travelHud, RouteResult? route, Action<FrameSnapshot?>? save)
    {
        var world = new WorldReturnGate();
        var gate = new RepeatGate();
        var routeAim = route is null ? null : new RouteAim();
        var follow = routeAim?.Follow ?? state.Follow ?? new KiboFollow();
        var nextAimLog = TimeSpan.Zero;
        var exitAt = TimeSpan.Zero;
        bool? cardExit = null;
        bool targetExit = false;
        TimeSpan? exitDeadline = null;
        TimeSpan? missingSince = null, unverifiedSince = null;
        var pager = new GoldCard.Pager();
        var nextSelect = TimeSpan.Zero;
        var cardLogged = false;
        int scans=0, lockFrames=0, sweeps=0, corrections=0;
        var confirmation = new Confirmation();
        SpecialPlate? last = null;
        TimeSpan start=default, firstThrow=default, centeredSince=default, movementEnded=default;
        FrameSnapshot? modeFrame = null;
        Task<Reading>? pending = null;
        var confirming = false;
        var lastKind = state.Follow is null ? "" : "图标";
        var frames = 0;
        var rangeHits = 0;
        var throwRange=new ThrowRange();
        var lastRange = 0d;
        var lastRangeAt = TimeSpan.Zero;
        var nextPlateSearch = TimeSpan.Zero;
        FrameSnapshot? resultFrame = null;
        TimeSpan dismissed = default;
        int retries = 0, recovered = 0;
        using var work = CancellationTokenSource.CreateLinkedTokenSource(token);

        async Task<Reading> Inspect(FrameSnapshot f, bool afterThrow, MarkerHit? marker)
        {
            var hints=await vision.Ocr.ReadAsync(f,work.Token,new PixelRegion(1650,668,244,175),2);
            var mode=Mode(Compact(string.Concat(hints.Select(x=>x.Text))));
            var area=afterThrow ? new PixelRegion(490,105,940,770) : new PixelRegion(780,340,500,260);
            var lines=await vision.Ocr.ReadAsync(f,work.Token,area);
            var words=Compact(string.Concat(lines.Select(x=>x.Text)));
            var blocked=words.Contains("星结卡不足") || words.Contains("未持有任何星结卡")
                || words.Contains("星结次数已达上限") || words.Contains("当前星结卡不适配");
            double? range = null;
            if (mode && marker is { } icon && (route!=null || IconAim(icon)) && !Locked(f))
                range = await KiboHover.ReadRangeAsync(vision.Ocr,f,icon.Center.X,icon.Center.Y,work.Token);
            var evidence=Classify(lines);
            if (route != null)
            {
                blocked |= words.Contains("星结卡不适配");
                if (evidence == Evidence.Failure && !lines.Any(t => t.Confidence is >= .83 and <= 1
                    && Compact(t.Text).TrimEnd('!', '！', '。') == "星结失败")) evidence = Evidence.None;
            }
            return new(f,mode,evidence,blocked,range);
        }

        bool Stop(string reason)
        {
            context.Log($"星结中断，检查 {frames} 帧，投卡请求 {gate.Throws} 次，{reason}");
            return false;
        }
        try
        {
            while (true)
            try
            {
                var f=await next(token);
                var now=f.SystemTimestamp;
                frames++;
                if (start==default) start=now;
                if (route != null && gate.Throws == 0 && now - start > TimeSpan.FromSeconds(35))
                {
                    if (!state.ResumeApproach)
                    {
                        targetExit=true;
                        state.ResumeApproach=true;
                        world=new WorldReturnGate();
                        context.Log("35 秒内未同时确认吸附、特殊目标与卡片，未投卡，退出复核");
                    }
                    exitDeadline ??= now+TimeSpan.FromSeconds(8);
                    if (now>=exitDeadline.Value) return Stop("退出星结后未确认大世界");
                }
                // The full-screen capture result has no "星结成功" text in the centre.
                // Never use a pre-result OCR response to authorize another throw.
                if (gate.Throws > 0 && now > firstThrow && ResultBand(f))
                {
                    var footer = await vision.Ocr.ReadAsync(f,token,ResultFooter,2);
                    if (ResultLabels(footer))
                    {
                        if (route != null)
                        {
                            world = new WorldReturnGate();
                            if (resultFrame != null && SameFooter(resultFrame,f))
                            {
                                state.Settlement = f with { Pixels = f.Pixels.ToArray(), DeferRegion = null };
                                route.SaveOnce(state.Settlement,save);
                                return true;
                            }
                            resultFrame=f;
                            continue;
                        }
                        if (pending != null) { await pending; pending=null; }
                        modeFrame=null;
                        recovered=0;
                        if (dismissed != default && now-dismissed > TimeSpan.FromSeconds(6))
                            return Stop("捕获结算仍未关闭，停止点击");
                        var stable = resultFrame != null && SameFooter(resultFrame,f);
                        resultFrame=f;
                        if (!stable || retries >= 2 || (dismissed != default && now-dismissed < TimeSpan.FromSeconds(2))) continue;
                        var fresh=await next(token);
                        if (!SameFooter(f,fresh)) { resultFrame=null; continue; }
                        state.Settlement = fresh with { Pixels = fresh.Pixels.ToArray(), DeferRegion = null };
                        validate(fresh,token);
                        await context.Input.ClickAsync(fresh,DismissPoint,token);
                        if (dismissed==default) dismissed=fresh.SystemTimestamp;
                        retries++;
                        context.Log($"连续确认捕获结算页，点击底部空白区关闭（第 {retries} 次）");
                        continue;
                    }
                }
                resultFrame=null;
                if (dismissed != default)
                {
                    if (now-dismissed > TimeSpan.FromSeconds(8)) return Stop("结算关闭后未确认游戏界面");
                    bool backInAim = HasAimHud(f) && Mode(Compact(string.Concat(
                        (await vision.Ocr.ReadAsync(f,token,new PixelRegion(1650,668,244,175),2)).Select(t=>t.Text))));
                    recovered = backInAim || travelHud(f) ? recovered+1 : 0;
                    if (recovered < 2) continue;
                    if (vision.ReadMarkers(f,token).World.Length==0 && vision.LocateSpecial(f).Count==0)
                    {
                        context.Log($"已关闭捕获结算，确认游戏界面恢复，投卡请求 {gate.Throws} 次");
                        return true;
                    }
                    if (!backInAim) return Stop("结算后仍有特殊标记，未确认目标捕获");
                    context.Log("结算后特殊目标仍在，继续星结");
                    state.Settlement = null;
                    dismissed=default;
                    retries=recovered=0;
                    confirming=false;
                    modeFrame=f;
                    last=null;
                    follow.Lost();
                    rangeHits=0;
                    continue;
                }
                if (pending is { IsCompleted:true })
                {
                    var read=await pending;
                    pending=null;
                    var stamp=read.Frame.SystemTimestamp;
                    if (read.Mode) modeFrame=read.Frame;
                    if (gate.Throws>0 && stamp>firstThrow)
                    {
                        // Only explicit result text can finish the visit. A nearby catch can leave the special in view.
                        confirming=read.Evidence==Evidence.Success && vision.ReadMarkers(read.Frame,token).World.Length==0
                            && vision.LocateSpecial(read.Frame).Count==0;
                        if (confirmation.Observe(read.Evidence,confirming))
                        {
                            if (vision.ReadMarkers(f,token).World.Length==0 && vision.LocateSpecial(f).Count==0)
                            {
                                state.Settlement = read.Frame with { Pixels = read.Frame.Pixels.ToArray(), DeferRegion = null };
                                route?.SaveOnce(state.Settlement,save);
                                context.Log($"连续两帧确认捕获结算，投卡请求 {gate.Throws} 次");
                                return true;
                            }
                            confirming=false;
                        }
                    }
                    if (read.Blocked && !confirming)
                    {
                        if (route != null)
                        {
                            cardExit=true;
                            state.ResumeApproach=true;
                            context.Log("星结卡不足、不适配或次数已达上限，退出星结并停用本航线自动捕捉");
                        }
                        else return Stop("卡片不足或投卡次数已达上限");
                    }
                    if(route!=null)
                    {
                        if(read.Evidence==Evidence.Failure && stamp>firstThrow && gate.Throws>0)
                        {
                            routeAim?.Reset();
                            last=null;
                            centeredSince=default;
                            nextPlateSearch=default;
                            rangeHits=0;
                            context.Log("星结失败，重新识别原目标并继续投卡");
                        }
                        var waiting=state.ResumeApproach || now-(modeFrame?.SystemTimestamp ?? start)>TimeSpan.FromSeconds(3);
                        var clear=waiting && !read.Mode && !confirming && !ResultBand(read.Frame)
                            && read.Frame.SameViewport(f) && ReturnedHud(f,travelHud(f),false);
                        if(world.Observe(ResultBand(f) || confirming,read.Mode,clear,NavigationSession.Fresh(f)))
                        {
                            if (cardExit is { } missing) throw new CardExitException(missing);
                            if (targetExit && gate.Throws==0) throw new TargetUnverifiedException();
                            return Stop("已返回大世界，未收到结算，重新接近原目标");
                        }
                        if(clear) { modeFrame=null; continue; }
                    }
                    if (read.Range is { } range && stamp>movementEnded && now-stamp<TimeSpan.FromMilliseconds(900))
                    {
                        rangeHits = Math.Abs(range-lastRange)<=2 && stamp-lastRangeAt<TimeSpan.FromMilliseconds(1200) ? rangeHits+1 : 1;
                        lastRange=range;
                        lastRangeAt=stamp;
                        if (rangeHits==2) context.Log($"星结场景距离 {range:0.#} 米，{(range>20 ? "尝试追近" : "保持位置连投")}");
                    }
                    else rangeHits=0;
                }
                var locked=Locked(f);
                var mode=modeFrame is { } reference && now-reference.SystemTimestamp<TimeSpan.FromMilliseconds(1800)
                    && SameText(reference,f,1730,784,145,33) && SameText(reference,f,1730,705,145,38);
                if (!mode && locked && HasAimHud(f)) mode=true;
                if(route!=null && state.ResumeApproach)
                {
                    if(now>=nextAimLog)
                    {
                        nextAimLog=now+TimeSpan.FromSeconds(2);
                        context.Log($"星结退出复核，模式={mode}，世界控件={travelHud(f)}，亮字={HasAimHud(f)}，结算={ResultBand(f)}");
                    }
                    if(pending==null) pending=Inspect(f,gate.Throws>0,null);
                    if(mode && !confirming && !ResultBand(f) && modeFrame is {} verified && verified.SystemTimestamp>exitAt
                        && NavigationSession.Fresh(f,180) && route.TryExit(now))
                    {
                        validate(f,token);
                        await context.Input.PressKeyAsync(f,GameKey.KiboCapture,token);
                        exitAt=now;
                        modeFrame=null;
                    }
                    continue;
                }
                var ready = route == null || route.CanThrow(ResultBand(f));
                if(route!=null) throwRange.Observe(locked ? null : lastRange,locked ? now : lastRangeAt,locked);
                var tooFar=route!=null && throwRange.Paused;
                if(tooFar && ready && !confirming && mode && throwRange.ReturnToTarget(now)
                    && NavigationSession.Fresh(f,180) && !ResultBand(f)
                    && route!.TryExit(now))
                {
                    validate(f,token);
                    await context.Input.PressKeyAsync(f,GameKey.KiboCapture,token);
                    state.ResumeApproach=true;
                    exitAt=now;
                    world=new WorldReturnGate();
                    context.Log($"星结超距 {lastRange:F0} 米，已请求退出，等待复核原目标");
                    modeFrame=null;
                    rangeHits=0;
                    continue;
                }
                var goldReady = route == null;
                if (route != null && mode && ready && !confirming && !tooFar && NavigationSession.Fresh(f,180))
                {
                    if (now < nextSelect) continue;
                    var card = GoldCard.Read(f);
                    goldReady = card.State == GoldCard.Status.Ready;
                    if (goldReady)
                    {
                        if (!cardLogged) context.Log($"已确认第 {card.Slot} 槽金色星结卡");
                        cardLogged = true;
                        missingSince = unverifiedSince = null;
                    }
                    else
                    {
                        cardLogged = false;
                        var delta = pager.Next(f,now);
                        if (delta != 0)
                        {
                            validate(f,token);
                            await context.Input.ScrollMenuAsync(f,delta,token);
                            nextSelect = now + TimeSpan.FromMilliseconds(650);
                            missingSince = unverifiedSince = null;
                            context.Log($"星结卡槽 {GoldCard.SelectedSlot(f)} 单步滚动 {delta}，等待新卡面确认");
                            continue;
                        }
                        unverifiedSince ??= now;
                        if (card.State == GoldCard.Status.Missing) missingSince ??= now;
                        else missingSince = null;
                        var absent = missingSince is { } since && now-since >= TimeSpan.FromMilliseconds(300);
                        if (absent || now-unverifiedSince.Value >= TimeSpan.FromSeconds(4))
                        {
                            cardExit = absent;
                            state.ResumeApproach = true;
                            world = new WorldReturnGate();
                            context.Log(absent ? "未找到金色星结卡，停止投卡并退出星结" : "未确认金色星结卡，停止投卡并退出星结");
                            continue;
                        }
                    }
                }
                var markers=vision.ReadMarkers(f,token).World;
                pending ??= Inspect(f,gate.Throws>0,markers is [var unique] ? unique : null);
                if (routeAim != null && (!ready || confirming || !mode))
                {
                    routeAim.Reset();
                    last=null;
                    centeredSince=default;
                    rangeHits=0;
                    continue;
                }
                if (!mode)
                {
                    if (route is null || modeFrame is not null) follow.Lost();
                    last=null;
                    centeredSince=default;
                    if(route == null && !confirming && now-(modeFrame?.SystemTimestamp ?? start)>TimeSpan.FromSeconds(10))
                        return Stop("已失去投卡界面，未收到捕获结算");
                    continue;
                }
                int x,y;
                bool centered;
                string kind;
                if (locked) lockFrames++;
                List<SpecialPlate>? plates=null;
                if ((markers.Length==0 || routeAim!=null && markers.Length==1) && (last!=null || now>=nextPlateSearch))
                {
                    scans++;
                    plates=vision.LocateSpecial(f,last);
                    if (plates.Count==0 && last==null)
                        nextPlateSearch=System.Diagnostics.Stopwatch.GetElapsedTime(0)+TimeSpan.FromMilliseconds(markers.Length==0 ? 95 : 220);
                    else nextPlateSearch=default;
                }
                if (plates is [var plate] && (markers.Length==0 || plate.Confidence>=.67))
                {
                    kind="名牌";
                    last=plate;
                    x=plate.X;
                    y=plate.BodyY;
                    centered=plate.Aligned && plate.Confidence>=.67;
                }
                else if (markers is [var hit] && plates is not { Count: >1 })
                {
                    kind="图标";
                    last=null;
                    x=hit.Center.X;
                    y=hit.Center.Y;
                    centered=IconAim(hit,route != null);
                }
                else
                {
                    last=null;
                    if (routeAim==null) follow.Lost();
                    centeredSince=default;
                    rangeHits=0;
                    if (routeAim!=null)
                    {
                        var nudge=routeAim.Uncover(now,locked && markers.Length==0 && plates is not { Count: >0 }
                            && gate.Throws==0 && goldReady && ready && mode && !tooFar && !confirming);
                        if (locked)
                        {
                            if(nudge!=default && NavigationSession.Fresh(f,180))
                            {
                                validate(f,token);
                                await context.Input.MovePointerRelativeAsync(f,nudge.X,nudge.Y,token);
                                context.Log("星结吸附区未识别特殊目标，微调镜头后复核");
                            }
                            continue;
                        }
                        var clear=markers.Length==0 && plates is not { Count: >1 };
                        if (!clear || plates is { Count: 0 } && NavigationSession.Fresh(f,180))
                        {
                            var pulse=routeAim.Missing(now,clear);
                            if (pulse!=default)
                            {
                                validate(f,token);
                                await context.Input.MovePointerRelativeAsync(f,pulse.X,pulse.Y,token);
                                sweeps++;
                            }
                        }
                        if (now>=nextAimLog)
                        {
                            nextAimLog=now+TimeSpan.FromSeconds(2);
                            context.Log($"星结寻标 { (now-start).TotalSeconds:0.0}秒，图标={markers.Length} 名牌={plates?.Count ?? -1} 扫描={scans} 扫视={sweeps} 吸附帧={lockFrames}");
                        }
                    }
                    continue;
                }
                if (lastKind!=kind)
                {
                    follow.Lost();
                    centeredSince=default;
                    rangeHits=0;
                    lastKind=kind;
                    context.Log($"跟踪{kind} ({x},{y})，保持星结");
                }
                // 只在当前画面同时确认目标、吸附与卡片时发出请求。失标帧仅寻标。
                if (gate.Step(now,mode,locked && centered && markers.Length <= 1 && ready && goldReady && !tooFar && !confirming && NavigationSession.Fresh(f,110),now))
                {
                    validate(f,token);
                    if (gate.Throws==1) firstThrow=now;
                    await context.Input.ClickCurrentAsync(f,token);
                    if (gate.Throws==1) state.OnFirstThrow?.Invoke();
                    if (gate.Throws==1 || gate.Throws%25==0)
                        context.Log($"星结持续投卡，帧 {f.Id}，第 {gate.Throws} 次请求，吸附={locked}");
                    continue;
                }
                if (confirming) continue;
                if (centered)
                {
                    if (centeredSince==default) centeredSince=now;
                    if (!locked && rangeHits>=2 && lastRange is >= KiboHover.NearBoundary and <= 60
                        && now-lastRangeAt<TimeSpan.FromMilliseconds(800) && lastRangeAt>movementEnded
                        && now-centeredSince>TimeSpan.FromSeconds(lastRange>KiboHover.HoldRange ? .15 : 2))
                    {
                        rangeHits=0;
                        if (await KiboHover.ChaseAsync(context,state,f,lastRange,token))
                        {
                            movementEnded=System.Diagnostics.Stopwatch.GetElapsedTime(0);
                            centeredSince=default;
                            follow.Lost();
                            continue;
                        }
                    }
                }
                else { centeredSince=default; rangeHits=0; }
                if (!NavigationSession.Fresh(f,180)) continue;
                var move = routeAim != null ? routeAim.Track(x,y,now,locked)
                    : follow.Update(x,y,now,centered,28);
                if (routeAim!=null && now>=nextAimLog)
                {
                    nextAimLog=now+TimeSpan.FromSeconds(2);
                    context.Log($"星结跟随 {(now-start).TotalSeconds:0.0}秒，{kind} 偏差=({x-960},{y-540}) 修正=({move.X},{move.Y}) 已修正={corrections} 扫描={scans} 吸附帧={lockFrames}");
                }
                if (move!=default)
                {
                    validate(f,token);
                    await context.Input.MovePointerRelativeAsync(f,move.X,move.Y,token);
                    corrections++;
                }
            }
            catch (Exception ex) when (route != null && !route.Saved && RetryObservation(ex,token))
            {
                if (pending?.IsFaulted == true || pending?.IsCanceled == true) pending=null;
                modeFrame=resultFrame=null;
                world=new WorldReturnGate();
                confirmation=new Confirmation();
                follow.Lost();
                last=null;
                rangeHits=0;
                await Task.Delay(250,token);
            }
        }
        finally
        {
            work.Cancel();
            if (pending!=null) try { await pending; } catch(OperationCanceledException) when(work.IsCancellationRequested) { }
        }
    }

    internal static bool HasAimHud(FrameSnapshot f)
    {
        static int Bright(FrameSnapshot frame,int x,int y,int width,int height)
        {
            var pixels=frame.Pixels.Span;
            int count=0;
            for(int row=y;row<y+height;row++)
            for(int col=x;col<x+width;col++)
            {
                int i=row*frame.Stride+col*4;
                if(pixels[i]>210 && pixels[i+1]>210 && pixels[i+2]>210) count++;
            }
            return count;
        }
        return Bright(f,1730,784,145,33)>65 && Bright(f,1730,705,145,38)>65 && Bright(f,1841,789,20,24)>85;
    }
}
