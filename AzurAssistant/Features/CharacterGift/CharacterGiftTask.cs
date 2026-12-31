using AzurAssistant.Contracts;
using AzurAssistant.Game.Ui;

namespace AzurAssistant.Features.CharacterGift;

/// <summary>角色送礼任务：可作为一条龙每日任务执行，也可在主界面单独一键启动。</summary>
public sealed class CharacterGiftTask(
    IDailyUiRecognizer dailyRecognizer,
    ICharacterGiftRecognizer giftRecognizer,
    CharacterGiftSettings settings,
    DailyUiTiming? timing = null,
    bool keepMenuOpen = false,
    CombatMenuRecovery? combat = null,
    string? logDirectory = null) : IGameTask
{
    public string Id => "character-gift";
    public string Name => "角色送礼";

    public async Task<TaskResult> ExecuteAsync(TaskContext context, CancellationToken token)
    {
        var resolvedTiming = timing ?? DailyUiTiming.Default;
        var workflow = new CharacterGiftWorkflow(giftRecognizer, settings, resolvedTiming, logDirectory);
        var summary = await workflow.RunAsync(context, token);
        if (!summary.Succeeded)
            return new(false, summary.Message);

        if (keepMenuOpen)
        {
            try
            {
                var navigator = new UiNavigator(context, dailyRecognizer, resolvedTiming, combat);
                await navigator.FinishAtBoundaryAsync(keepMenuOpen: true, token);
            }
            catch (UiStepException ex)
            {
                context.Log($"角色送礼已完成，保持主菜单衔接时未确认：{ex.Message}");
            }
        }

        return new(true, summary.Message);
    }
}
