namespace AzurAssistant.Features.KiboFarm;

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
}

/// <summary>
/// 速刷流程用到的全部画面操作。把识别与输入收敛到这一层，状态机本身不碰画面，
/// 便于脱离游戏校验流程，也便于以后换到云游戏模式。
/// </summary>
public interface IKiboFarmDriver
{
    /// <summary>在大世界点击右下角「委托」。</summary>
    Task TapCommissionEntryAsync(CancellationToken token);

    /// <summary>等到指定页面出现；超时抛出异常。</summary>
    Task WaitForPageAsync(KiboFarmPage page, CancellationToken token);

    /// <summary>点击进入目标页面的入口。</summary>
    Task TapEntryAsync(KiboFarmPage page, CancellationToken token);

    /// <summary>关卡列表向左滑动，让「塑流圆影 I」露出来。</summary>
    Task SwipeLevelListAsync(CancellationToken token);

    /// <summary>读取「奇波小屋 N号」的面号；读不到返回 null。</summary>
    Task<int?> ReadKiboPageNumberAsync(CancellationToken token);

    /// <summary>翻到前一面或后一面。</summary>
    Task TurnKiboPageAsync(bool next, CancellationToken token);

    /// <summary>点击角色头像右下角的小奇波图标，选中该号位作为替换目标。</summary>
    Task TapReplaceSlotAsync(int slot, CancellationToken token);

    /// <summary>点击左侧奇波栏位。</summary>
    Task TapCellAsync(int cell, CancellationToken token);

    /// <summary>采样号位奇波图标的指纹，用于判断替换是否生效。</summary>
    Task<string> SampleSlotIconAsync(int slot, CancellationToken token);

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

    /// <summary>按 ESC 打开暂停页。</summary>
    Task PressEscapeAsync(CancellationToken token);
}
