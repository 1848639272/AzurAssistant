using AzurAssistant.Contracts;
using AzurAssistant.Game.Ui;
using static AzurAssistant.Game.Ui.ChallengeSignals;

namespace AzurAssistant.Features.BossFarm;

internal static class BossSignals
{
    internal static ClientPoint? RewardClose(FrameSnapshot frame)
    {
        if (Match(frame,"reward-title",895,300,130,100,.83) == null ||
            (Match(frame,"reward-close",815,765,290,95,.82) ??
             Match(frame,"reward-faint",815,765,290,95,.71)) is not { } prompt) return null;
        return new ClientPoint(prompt.X,prompt.Y + 90);
    }

    public static ClientPoint? Revive(FrameSnapshot f) => ChallengeSignals.Revive(f);
    // 同区和跨区提示的正文不同。只匹配地图面板、弹窗、取消和确认图标。
    public static ClientPoint? Confirm(FrameSnapshot f)
    {
        if (Math.Abs(f.Width-1920)>8 || Math.Abs(f.Height-1080)>8 || f.Pixels.Length<f.Stride*f.Height) return null;
        int Light(int x,int y)
        {
            int total=0;
            for(int j=0;j<24;j+=3)
                for(int i=0;i<24;i+=3) total+=f.Pixels.Span[(y+j)*f.Stride+4*(x+i)+1];
            return total/64;
        }
        if (Light(510,480)<185 || Light(1350,500)<185 || Light(1045,660)>145) return null;
        // 地图的右侧浅色详情面板仍在遮罩下，剧情跳过弹窗无此面板。
        if (Light(1640,805)<110 || Light(1560,900)<115) return null;
        if (Match(f,"modal-close",1380,390,97,90,.58) is not { } close ||
            Match(f,"modal-cancel",792,620,110,92,.58) is not { } cancel ||
            Match(f,"modal-check",1070,620,110,92,.58) is not { } check) return null;
        if (Math.Abs(cancel.Y-check.Y)>7 || Math.Abs(check.X-cancel.X-275)>12 ||
            Math.Abs(close.Y+237-check.Y)>12) return null;
        return new ClientPoint(check.X+117, check.Y);
    }
    public static ClientPoint? ActionButton(FrameSnapshot f, bool yellow) =>
        Match(f,yellow?"track":"teleport",1602,950,130,100) ?? (yellow ? null : Match(f,"blue",1602,950,130,100));
    public static ClientPoint? DailyLabel(FrameSnapshot f) => Match(f,"daily",1445,407,240,205,.65);
}

internal sealed class KillEvidence
{
    private int seen;
    private TimeSpan? missing, previous;
    public bool Observe(TimeSpan time, bool live, bool empty, bool attacked)
    {
        if (previous is { } last && (time<=last || time-last>TimeSpan.FromSeconds(2))) missing=null;
        previous=time;
        if (live) seen++;
        if (live || empty || seen<2 || !attacked) { missing=null; return false; }
        missing ??= time;
        return time-missing.Value >= TimeSpan.FromSeconds(12);
    }
    public void Interrupt() => missing=null;
}
