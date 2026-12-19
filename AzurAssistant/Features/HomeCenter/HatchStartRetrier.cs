using AzurAssistant.Contracts;
using AzurAssistant.Game.Ui;

namespace AzurAssistant.Features.HomeCenter;

/// <summary>开始孵化的一次尝试结果。StageEnded=true 表示命中需求内的终止条件（星结卡不足），整段停止。</summary>
internal readonly record struct HatchStartResult(bool Started, string SkipReason, bool StageEnded);

/// <summary>
/// 点「开始孵化」的重试器：每次尝试都要求先取一帧新画面并重新定位按钮（按钮位置以当帧为准），
/// 定位失败/帧过期/按钮缺失只算本张蛋失败，最多 3 次（首次 + 2 次重试、间隔 400–600ms），
/// 仍不行就返回失败让上层写日志并继续下一张，绝不把整段孵化判失败。
/// </summary>
internal sealed class HatchStartRetrier(Func<CancellationToken, Task<ObservedUi?>> locate,
    Func<ObservedUi, CancellationToken, Task<HatchStartResult>> click, Action<string> log,
    Func<CancellationToken, Task>? delay = null)
{
    public const int MaxAttempts = 3;

    public async Task<HatchStartResult> RunAsync(CancellationToken token)
    {
        var reason = "开始孵化按钮未识别";
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            if (attempt > 1)
                await (delay ?? DefaultDelay)(token);
            ObservedUi? fresh;
            try
            {
                fresh = await locate(token);
            }
            catch (UiStepException error)
            {
                reason = "开始孵化按钮未识别（" + error.Message + "）";
                log($"第 {attempt}/{MaxAttempts} 次取新帧定位「开始孵化」失败：{error.Message}；重新取帧后重试");
                continue;
            }
            if (fresh is null || !fresh.Ui.Has("start"))
            {
                reason = "开始孵化按钮未识别";
                log($"第 {attempt}/{MaxAttempts} 次新帧里没有「开始孵化」按钮（或仍处于过渡态）；重新取帧后重试");
                continue;
            }
            HatchStartResult result;
            try
            {
                result = await click(fresh, token);
            }
            catch (UiStepException error)
            {
                result = new HatchStartResult(false, "开始孵化点击失败（" + error.Message + "）", false);
            }
            if (result.Started || result.StageEnded) return result;
            reason = result.SkipReason.Length > 0 ? result.SkipReason : "开始孵化未确认（队列未变化）";
            log($"第 {attempt}/{MaxAttempts} 次点「开始孵化」未确认：{reason}；重新取帧后重试");
        }
        return new HatchStartResult(false, reason, false);
    }

    private static async Task DefaultDelay(CancellationToken token)
    {
        await Task.Delay(TimeSpan.FromMilliseconds(500), token);
    }
}
