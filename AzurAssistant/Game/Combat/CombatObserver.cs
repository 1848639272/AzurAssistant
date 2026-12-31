using AzurAssistant.Contracts;
using AzurAssistant.Vision;

namespace AzurAssistant.Game.Combat;

/// <summary>单帧观测。锁星、浮动血条和首领槽分开保存，任务自行选择目标依据。</summary>
internal sealed record CombatObservation(long FrameId, TimeSpan Timestamp, long Viewport, long Generation,
    bool WorldHud, CombatPanel Panel, CombatPanelIssue Issue, bool BreakPrompt,
    ClientPoint? Marker, bool? ConfirmedLock, bool FloatingBar, bool BossBar, bool BossGauge)
{
    // 只记录可见的血条。未读到不能作为阵亡依据。
    internal int VisibleHealth { get; init; }
}

/// <summary>由单个战斗会话持有。仅消费传入的新帧，切换视口或恢复任务时断开连续性。</summary>
internal sealed class CombatObserver(Func<FrameSnapshot, bool> hasWorldHud)
{
    private FrameSnapshot? _previous;
    private CombatObservation? _last;
    private long _generation = long.MinValue;

    internal void Reset() { _previous = null; _last = null; _generation = long.MinValue; }

    internal CombatObservation? Observe(FrameSnapshot frame, long generation)
    {
        if (generation < _generation) return null;
        CombatObservation? previous = null;
        if (generation == _generation && _previous is { } prior)
        {
            if (ReferenceEquals(frame, prior)) return _last;
            bool same = frame.SameViewport(prior);
            if (frame.SystemTimestamp <= prior.SystemTimestamp || (same && frame.Id <= prior.Id)) return null;
            if (same) previous = _last;
        }
        _generation = generation;
        _previous = frame;
        _last = null;
        if (Math.Abs((long)frame.Width - 1920) > 40 || Math.Abs((long)frame.Height - 1080) > 40 ||
            frame.Pixels.Length < frame.Stride * frame.Height)
            return null;

        var panel = CombatHud.Read(frame, out var issue);
        bool world = hasWorldHud(frame);
        if (!world && panel.Slot == 0) issue |= CombatPanelIssue.HudUnavailable;
        bool observable = (world || panel.Slot != 0) && frame.Width == 1920 && frame.Height == 1080;
        var marker = observable ? TargetLockMarker.Find(frame) : null;
        bool? locked = !observable ? null :
            marker is null ? false :
            previous is not null && TargetLockProbe.Continuous(previous.Marker, previous.FrameId,
                previous.Timestamp, marker, frame.Id, frame.SystemTimestamp) ? true : null;
        var bars = EnemyHealthBars.Read(frame);
        var result = new CombatObservation(frame.Id, frame.SystemTimestamp, frame.ViewportVersion, generation,
            world, panel, issue, CombatHud.BreakPrompt(frame), marker, locked,
            bars.Floating, bars.Boss, bars.Gauge)
            { VisibleHealth = panel.Slot == 0 ? 0 : CombatHud.HealthBars(frame) };
        return _last = result;
    }
}
