using System.Diagnostics;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.BossFarm;

internal static class BossBattleGate
{
    internal static async Task<FrameSnapshot?> ProbeAsync(TaskContext ctx,CancellationToken token)
    {
        for(int attempt=0;attempt<5;attempt++)
        {
            await ctx.Execution.WaitAsync(token);
            var epoch=ctx.Execution.Generation;
            var frame=await ctx.Frames.ReadForInputCheckAsync(Stopwatch.GetElapsedTime(0),token);
            if(frame!=null && NavigationSession.Fresh(frame) && epoch==ctx.Execution.Generation &&
                ctx.Execution.IsObservationCurrent(frame))
                return EnemyHealthBars.BossFrameOnly(frame) ? frame : null;
            await ctx.Execution.DelayAsync(TimeSpan.FromMilliseconds(150),token);
        }
        throw new ObservationInvalidatedException();
    }

    // 只辨认页面，避免把关图依赖于遮挡中的角色箭头。
    internal static async Task<NavigationObservation> PageAsync(INavigationRecognizer recognizer,
        FrameSnapshot frame, CancellationToken token)
    {
        var page = await recognizer.ObserveMarkerPageAsync(frame, token);
        if (page.Page == NavigationPage.LocalMap)
            return await recognizer.ObserveTeleportAsync(frame, token);
        return page.Page == NavigationPage.Unknown
            ? await recognizer.ObserveWorldPageAsync(frame, token) : page;
    }

    // M 可能已送达，血条却来自开图动画前的最后一帧。仅在确认地图已打开时退出。
    internal static async Task<FrameSnapshot> ReturnToWorldAsync(TaskContext ctx,INavigationRecognizer recognizer,
        CancellationToken token)
    {
        ctx.Input.ReleaseAll();
        var generation=ctx.Execution.Generation;
        var session=new NavigationSession(ctx,recognizer);
        void Guard()
        {
            if (generation!=ctx.Execution.Generation) throw new ObservationInvalidatedException();
        }
        await ctx.Execution.DelayAsync(TimeSpan.FromMilliseconds(400),token);
        var page=await session.WaitAsync(o=>o.Page is NavigationPage.World or NavigationPage.LocalMap,
            "战斗接管前确认页面",token,5,180,NavigationStability.Page,observationOnly:true,
            requestFreshFrame:true,observe:(f,t) => PageAsync(recognizer,f,t));
        Guard();
        if(page.Page==NavigationPage.LocalMap)
        {
            await session.ActAsync(page,o=>o.Page==NavigationPage.LocalMap,(o,t)=>
            {
                Guard();
                return ctx.Input.PressKeyAsync(o.Frame,GameKey.Escape,t);
            },"战斗接管前关图",token,NavigationStability.Page,stableMilliseconds:0,
                observeForInput:recognizer.ObserveTeleportAsync);
        }
        var world=await session.WaitAsync(o=>o.Page==NavigationPage.World,"确认回到大世界后接管战斗",
            token,5,100,NavigationStability.Page,requestFreshFrame:true,observe:recognizer.ObserveWorldPageAsync);
        Guard();
        return world.Frame;
    }
}
