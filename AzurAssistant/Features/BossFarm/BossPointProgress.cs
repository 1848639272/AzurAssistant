namespace AzurAssistant.Features.BossFarm;

/// <summary>到达战位后每一步该做什么。</summary>
public enum BossWaitVerdict
{
    /// <summary>Boss 在场上，开打。</summary>
    Fight,
    /// <summary>暂时看不到 Boss 血条，继续等（复活中）。</summary>
    Wait,
    /// <summary>这个点位今天已经刷完，跳到下一个点位。</summary>
    Done,
}

/// <summary>
/// 「这个 Boss 点位今天是否已经刷完」的判定，只吃「Boss 血条是否可见 + 时间」，便于离线校验。
/// 规则（按优先级）：
/// 1. 精确到达后已击杀 5 次 → 完成（最常见）；
/// 2. 精确到达后 10 秒内一次都没看到 Boss 血条 → 视为开跑前就已刷完；
/// 3. 已击杀 1–4 次后，连续 75 秒看不到血条 → 视为今天已经刷满（复活是 60 秒，留 15 秒余量）。
/// </summary>
public sealed class BossPointProgress
{
    /// <summary>每天每点位可击杀次数。</summary>
    public const int DailyKills = 5;
    /// <summary>
    /// **测试用的击杀上限**（用户 12-14 要求，用于测试战斗流程）：一次只打到 3 次就换下一个 Boss 点位。
    /// 正式跑的时候把它改回 <see cref="DailyKills"/>（或删掉这一行和构造函数里的 Math.Min）。
    /// </summary>
    public const int TestKillTarget = 3;
    /// <summary>
    /// 到达后多少秒看不到血条就判定「本来就已经刷完」。
    /// 12-14 按用户要求从 10 秒放宽到 30 秒（"落地后 30 秒内不许切下个点位"）：
    /// 云游戏帧慢一点、Boss 飘远一点，10 秒就判走会白白漏点位。
    /// </summary>
    public static readonly TimeSpan ArrivalWindow = BossFarmTask.ArrivalGuard;
    /// <summary>击杀后等复活的窗口：复活 60 秒 + 15 秒余量。</summary>
    public static readonly TimeSpan RespawnWindow = TimeSpan.FromSeconds(75);

    private TimeSpan? _absentSince;
    private bool _barSeen;
    private readonly int _target = DailyKills;

    /// <param name="remaining">面板上读到的当日剩余次数；读到就按它来，读不到按 <see cref="DailyKills"/> 兜底。</param>
    public BossPointProgress(int? remaining = null)
    {
        if (remaining is > 0 and var value && value <= DailyKills) _target = value;
        // 测试模式：不管面板读到几次，最多只打 3 次就换下一个点位。
        _target = Math.Min(_target, TestKillTarget);
    }

    /// <summary>这个点位本次要打到几次（面板读到的剩余次数，或每天 5 次）。</summary>
    public int Target => _target;

    /// <summary>本次运行在这个点位上的击杀次数。</summary>
    public int Kills { get; private set; }
    /// <summary>判定完成的原因，日志用。</summary>
    public string Reason { get; private set; } = "";

    public void Kill()
    {
        Kills++;
        _absentSince = null;
    }

    /// <summary>每次（重新）走到战位时调用：重新开始"看不到血条"的计时。</summary>
    public void Rearmed() => _absentSince = null;

    /// <param name="bossVisible">当前帧是否识别到 Boss 血条。</param>
    /// <param name="now">单调时间（<c>context.Execution.Elapsed</c>）。</param>
    /// <param name="arrivedAt">精确到达战位的时刻。</param>
    public BossWaitVerdict Observe(bool bossVisible, TimeSpan now, TimeSpan arrivedAt)
    {
        if (bossVisible)
        {
            _barSeen = true;
            _absentSince = null;
            return BossWaitVerdict.Fight;
        }
        _absentSince ??= now;
        if (Kills >= _target)
        {
            Reason = $"已击杀 {Kills}/{_target} 次";
            return BossWaitVerdict.Done;
        }
        if (Kills == 0 && !_barSeen && now - arrivedAt >= ArrivalWindow)
        {
            Reason = $"到达后 {ArrivalWindow.TotalSeconds:0} 秒内没有 Boss 血条";
            return BossWaitVerdict.Done;
        }
        if (Kills > 0 && now - _absentSince.Value >= RespawnWindow)
        {
            Reason = $"已击杀 {Kills} 次，之后 {RespawnWindow.TotalSeconds:0} 秒没有 Boss 血条";
            return BossWaitVerdict.Done;
        }
        return BossWaitVerdict.Wait;
    }

    /// <summary>距离下一次「该开打了」还要等多久；用于日志与轮询节奏。</summary>
    public TimeSpan Waited(TimeSpan now) => _absentSince is { } since ? now - since : TimeSpan.Zero;
}
