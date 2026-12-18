namespace AzurAssistant.Features.KiboFarm;

/// <summary>一轮局内动作结束时的结果。</summary>
public enum KiboRoundExit
{
    /// <summary>按 ESC 就出现了暂停页，这一轮正常完成。</summary>
    Normal,
    /// <summary>暂停页没出现，补按了 ESC 才出来——整个过程异常，这一轮不算数。</summary>
    EscapeRetried,
    /// <summary>中途出现关卡结算（挑战失败）框，点过重新挑战——这一轮不算数。</summary>
    DefeatRecovered,
}

/// <summary>速刷流程中需要确认或点击的页面。</summary>
public enum KiboFarmPage
{
    /// <summary>大世界主界面（底部有「委托」）。</summary>
    World,
    /// <summary>委托页（地区委托页签）。</summary>
    Commission,
    /// <summary>委托页的星协集会页签。</summary>
    StarMeeting,
    /// <summary>日渡尘影，默认落在汐变圆影。</summary>
    DuskShadow,
    /// <summary>日渡尘影的副本总选页。</summary>
    DuskShadowHome,
    /// <summary>塑流圆影的关卡列表。</summary>
    PlasticShadow,
    /// <summary>关卡详情页（塑流圆影 I）。</summary>
    LevelDetail,
    /// <summary>奇波上阵页（标题为「奇波小屋 N号」）。</summary>
    KiboReplace,
    /// <summary>局内。</summary>
    LevelInside,
    /// <summary>局内按 ESC 打开的「时序暂停」页（有 编队调整 / 重新挑战本间 / 继续挑战）。</summary>
    Paused,
}

/// <summary>
/// 速刷流程用到的全部画面操作。把识别与输入收敛到这一层，状态机本身不碰画面，
/// 便于脱离游戏校验流程，也便于以后换到云游戏模式。
/// </summary>
public interface IKiboFarmDriver
{
    /// <summary>
    /// 确保停在目标页面：当前页已是目标就直接返回，否则沿固定路径向前推进；
    /// 只在遇到无法识别的浮层时才按 ESC（次数有限），绝不主动退回主菜单。
    /// </summary>
    Task EnsurePageAsync(KiboFarmPage page, CancellationToken token);

    /// <summary>等到指定页面出现；超时抛出异常。</summary>
    Task WaitForPageAsync(KiboFarmPage page, CancellationToken token);

    /// <summary>读取「奇波小屋 N号」的面号；读不到返回 null。</summary>
    Task<int?> ReadKiboPageNumberAsync(CancellationToken token);

    /// <summary>翻到前一面或后一面。</summary>
    Task TurnKiboPageAsync(bool next, CancellationToken token);

    /// <summary>点击角色头像右下角的小奇波图标，选中该号位作为替换目标。</summary>
    Task TapReplaceSlotAsync(int slot, CancellationToken token);

    /// <summary>点击左侧奇波栏位；空栏位会被直接跳过并返回 false。</summary>
    Task<bool> TapCellAsync(int cell, CancellationToken token);

    /// <summary>采样号位奇波图标的指纹，用于判断替换是否生效。</summary>
    Task<string> SampleSlotIconAsync(int slot, CancellationToken token);

    /// <summary>号位是否已经空了（没有奇波）。用于识别「再点同一只 = 下阵」的情况。</summary>
    Task<bool> IsSlotEmptyAsync(int slot, CancellationToken token);

    /// <summary>最近一次判空时「空奇波占位图标」的匹配得分，写进日志便于排查。</summary>
    double SlotEmptyScore { get; }

    /// <summary>点击「开始挑战」并等待进入局内。</summary>
    Task TapStartChallengeAsync(CancellationToken token);

    /// <summary>关掉局内开场的「星沙瘢痕」横幅（点任意处）。</summary>
    Task DismissLevelIntroAsync(CancellationToken token);

    /// <summary>在暂停页点「重新挑战本间」并等待重新进入局内。</summary>
    Task TapRestartAsync(CancellationToken token);

    /// <summary>退出关卡：ESC →「编队调整」→「确认」，回到关卡详情页。</summary>
    Task ReturnFromLevelAsync(CancellationToken token);

    /// <summary>按住前进键指定毫秒数后释放。</summary>
    Task HoldForwardAsync(int milliseconds, CancellationToken token);

    /// <summary>按奇波技键。</summary>
    Task PressSkillAsync(CancellationToken token);

    /// <summary>按切换角色键（1–3 号位）。</summary>
    Task PressTeamSlotAsync(int slot, CancellationToken token);

    /// <summary>确保奇波上阵页的「显示名字」开关处于开启状态。</summary>
    Task EnsureShowNameEnabledAsync(CancellationToken token) => Task.CompletedTask;

    /// <summary>识别目标栏位所在行最多 5 格的奇波名称（空栏位或未读出为 null）。</summary>
    Task<IReadOnlyDictionary<int, string?>> ReadVisibleRowNamesAsync(int targetCell, CancellationToken token) =>
        Task.FromResult<IReadOnlyDictionary<int, string?>>(new Dictionary<int, string?>());

    /// <summary>
    /// 结束本轮的局内部分：按 ESC 打开暂停页。返回值说明这一轮是否正常结束——
    /// 只有 <see cref="KiboRoundExit.Normal"/> 才算一轮完成，异常时调用方应重打这一轮。
    /// </summary>
    Task<KiboRoundExit> ExitRoundAsync(CancellationToken token);
}
