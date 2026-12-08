using AzurAssistant.Contracts;

namespace AzurAssistant.Features.KiboFarm;

/// <summary>速刷流程中需要确认或点击的页面。</summary>
public enum KiboFarmPage
{
    /// <summary>按 F4 后的委托总览。</summary>
    Commission,
    /// <summary>星协集会。</summary>
    StarMeeting,
    /// <summary>日渡尘影。</summary>
    DuskShadow,
    /// <summary>日渡尘影的关卡列表。</summary>
    LevelList,
    /// <summary>奇波小屋（出战准备页）。</summary>
    KiboHouse,
    /// <summary>关卡内。</summary>
    LevelInside,
}

/// <summary>
/// 速刷流程用到的全部画面操作。把识别与输入收敛到这一层，状态机本身不碰画面，
/// 便于脱离游戏校验流程，也便于以后换到云游戏模式。
/// </summary>
public interface IKiboFarmDriver
{
    /// <summary>在大世界按「进入委托」键。</summary>
    Task PressCommissionKeyAsync(CancellationToken token);

    /// <summary>等到指定页面出现；超时抛出异常。</summary>
    Task WaitForPageAsync(KiboFarmPage page, CancellationToken token);

    /// <summary>点击进入目标页面的入口（星协集会、日渡尘影或关卡项）。</summary>
    Task TapEntryAsync(KiboFarmPage page, CancellationToken token);

    /// <summary>读取「奇波小屋 N号」的面号；读不到返回 null。</summary>
    Task<int?> ReadKiboPageNumberAsync(CancellationToken token);

    /// <summary>翻到前一面或后一面。</summary>
    Task TurnKiboPageAsync(bool next, CancellationToken token);

    /// <summary>点击右侧号位，使其成为替换目标。</summary>
    Task TapReplaceSlotAsync(int slot, CancellationToken token);

    /// <summary>点击左侧奇波栏位。</summary>
    Task TapCellAsync(int cell, CancellationToken token);

    /// <summary>采样号位奇波图标的指纹，用于判断替换是否生效。</summary>
    Task<string> SampleSlotIconAsync(int slot, CancellationToken token);

    /// <summary>点击「开始挑战」并等待进入关卡。</summary>
    Task TapStartChallengeAsync(CancellationToken token);

    /// <summary>点击「退回关卡」回到奇波小屋。</summary>
    Task TapReturnFromLevelAsync(CancellationToken token);

    /// <summary>按住前进键指定毫秒数后释放。</summary>
    Task HoldForwardAsync(int milliseconds, CancellationToken token);

    /// <summary>按奇波技键。</summary>
    Task PressSkillAsync(CancellationToken token);

    /// <summary>按切换角色键（1–3 号位）。</summary>
    Task PressTeamSlotAsync(int slot, CancellationToken token);

    /// <summary>按 ESC 打开菜单。</summary>
    Task PressEscapeAsync(CancellationToken token);

    /// <summary>在菜单里点击「重开」并等待关卡重新加载。</summary>
    Task TapRestartAsync(CancellationToken token);
}
