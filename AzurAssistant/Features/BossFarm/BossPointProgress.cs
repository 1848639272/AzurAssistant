namespace AzurAssistant.Features.BossFarm;

/// <summary>到达战位后每一步该做什么。</summary>
public enum BossWaitVerdict
{
    /// <summary>Boss 在场上，开打。</summary>
    Fight,
    /// <summary>暂时看不到 Boss 血条，继续等（复活中）。</summary>
    Wait,
    Retry,
    /// <summary>这个点位今天已经刷完，跳到下一个点位。</summary>
    Done,
}

/// <summary>
/// 按面板次数判断是否完成。未见血条只能说明等待超时。
/// </summary>
public sealed class BossPointProgress
{
    /// <summary>每天每点位可击杀次数。</summary>
    public const int DailyKills = 5;
    /// <summary>
    /// **面板"今日剩余次数"降到这个数就换下一个 Boss 点位**。
    /// 正式版必须是 **0**：打到 0/5（今天的次数刷完）才换下一个点位。
    /// （曾经为了测战斗流程临时改成过 3 —— "剩余 3/5 就走"，**发版/提 PR 时一定要保持 0**。）
    /// </summary>
    public const int StopRemaining = 0;
    public static readonly TimeSpan ArrivalWindow = BossFarmTask.ArrivalGuard;
    /// <summary>从确认击杀起算，包含开图和回中心时间。</summary>
    public static readonly TimeSpan RespawnWindow = TimeSpan.FromSeconds(60);

    private TimeSpan? killedAt;
    public TimeSpan? RespawnDeadline => killedAt + RespawnWindow;
    private readonly int _startRemaining = 0;

    /// <summary>本次要打几次：从"面板剩余"打到"剩余 <see cref="StopRemaining"/>"所需次数。</summary>
    private readonly int _target;

    /// <param name="remaining">面板上读到的当日剩余次数；读到就按它来，读不到不执行战斗。</param>
    public BossPointProgress(int? remaining = null)
    {
        if (remaining is > 0 and var value && value <= DailyKills) _startRemaining = value;
        // 从"面板剩余"打到"剩余 StopRemaining（正式 = 0）"所需的次数：5/5 → 打 5 次。
        _target = Math.Max(0, _startRemaining - StopRemaining);
    }

    /// <summary>这个点位本次要打到几次。无可信次数时为零。</summary>
    public int Target => _target;

    /// <summary>本次运行在这个点位上的击杀次数。</summary>
    public int Kills { get; private set; }
    /// <summary>击杀这么多次之后，面板上还剩几次（"面板剩余 N/5"）。</summary>
    public int RemainingAfterKills => Math.Max(0, _startRemaining - Kills);
    public bool NeedsCentreReturn => Kills > 0 && Kills < Target;
    /// <summary>判定完成的原因，日志用。</summary>
    public string Reason { get; private set; } = "";

    public void Kill(TimeSpan now)
    {
        if(Kills>=_target) return;
        Kills++;
        killedAt = now;
    }

    /// <summary>每次（重新）走到战位时调用：重新开始"看不到血条"的计时。</summary>
    public void Rearmed() => killedAt = null;

    /// <param name="bossVisible">当前帧是否识别到 Boss 血条。</param>
    /// <param name="now">单调时间（<c>context.Execution.Elapsed</c>）。</param>
    /// <param name="arrivedAt">精确到达战位的时刻。</param>
    public BossWaitVerdict Observe(bool bossVisible, TimeSpan now, TimeSpan arrivedAt)
    {
        // 达到本次击杀上限即切换点位，避免因血条仍可见而重复挑战。
        if (Kills >= _target)
        {
            Reason = $"已击杀 {Kills} 次（面板剩余 {Math.Max(0, _startRemaining - Kills)}/{DailyKills}，已刷完）";
            return BossWaitVerdict.Done;
        }
        if (bossVisible) return BossWaitVerdict.Fight;
        if (now < (RespawnDeadline ?? arrivedAt + ArrivalWindow)) return BossWaitVerdict.Wait;
        Reason = killedAt.HasValue
            ? $"确认击杀后 {RespawnWindow.TotalSeconds:0} 秒未识别到 Boss 血条"
            : $"到达后 {ArrivalWindow.TotalSeconds:0} 秒未识别到 Boss 血条";
        return BossWaitVerdict.Retry;
    }
}
