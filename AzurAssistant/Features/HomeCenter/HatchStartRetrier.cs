using AzurAssistant.Contracts;
using AzurAssistant.Game.Ui;

namespace AzurAssistant.Features.HomeCenter;

/// <summary>开始孵化的一次尝试结果。StageEnded=true 表示命中需求内的终止条件（星结卡不足），整段停止。</summary>
internal readonly record struct HatchStartResult(bool Started, string SkipReason, bool StageEnded);

/// <summary>
/// 点「开始孵化」的重试器：每次尝试都要求先取一帧新画面并重新定位按钮（按钮位置以当帧为准）。
/// 单次定位上限 <see cref="AttemptTimeout"/>（3s，导航轮询 200ms），整张蛋总预算 <see cref="TotalBudget"/>（9s）；
/// 定位失败/帧过期/按钮缺失/超时都只算本张蛋失败（返回可跳过原因），绝不把整段孵化判失败。
/// </summary>
internal sealed class HatchStartRetrier(Func<CancellationToken, Task<ObservedUi?>> locate,
    Func<ObservedUi, CancellationToken, Task<HatchStartResult>> click, Action<string> log,
    Func<CancellationToken, Task>? delay = null)
{
    public const int MaxAttempts = 3;
    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan TotalBudget = TimeSpan.FromSeconds(9);
    public const string TemplateId = "start";

    public async Task<HatchStartResult> RunAsync(CancellationToken token)
    {
        var reason = "开始孵化按钮未识别";
        var startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        var attempts = 0;
        while (attempts < MaxAttempts &&
               System.Diagnostics.Stopwatch.GetElapsedTime(startedAt) < TotalBudget)
        {
            attempts++;
            if (attempts > 1)
                await (delay ?? DefaultDelay)(token);
            using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            var remaining = TotalBudget - System.Diagnostics.Stopwatch.GetElapsedTime(startedAt);
            var timeout = remaining < AttemptTimeout ? remaining : AttemptTimeout;
            if (timeout <= TimeSpan.Zero) break;
            attemptCts.CancelAfter(timeout);
            log($"第 {attempts}/{MaxAttempts} 次定位「开始孵化」：模板 id={TemplateId}，"
                + $"单次上限 {timeout.TotalSeconds:0.#}s，总预算 {TotalBudget.TotalSeconds:0}s");
            ObservedUi? fresh;
            try
            {
                fresh = await locate(attemptCts.Token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                reason = $"开始孵化按钮未识别（等待 {timeout.TotalSeconds:0.#}s 超时）";
                log($"第 {attempts}/{MaxAttempts} 次取新帧定位「开始孵化」超时（{timeout.TotalSeconds:0.#}s）：{reason}；"
                    + "取消选中后跳过该蛋");
                continue;
            }
            catch (UiStepException error)
            {
                reason = "开始孵化按钮未识别（" + error.Message + "）";
                log($"第 {attempts}/{MaxAttempts} 次取新帧定位「开始孵化」失败：{error.Message}；重新取帧后重试");
                continue;
            }
            if (fresh is null || !fresh.Ui.Has(TemplateId))
            {
                reason = "开始孵化按钮未识别";
                log($"第 {attempts}/{MaxAttempts} 次新帧里没有「开始孵化」（id={TemplateId}，可能仍是过渡态）；重试");
                continue;
            }
            HatchStartResult result;
            try
            {
                result = await click(fresh, attemptCts.Token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                result = new HatchStartResult(false, "开始孵化点击等待超时", false);
            }
            catch (UiStepException error)
            {
                result = new HatchStartResult(false, "开始孵化点击失败（" + error.Message + "）", false);
            }
            if (result.Started || result.StageEnded) return result;
            reason = result.SkipReason.Length > 0 ? result.SkipReason : "开始孵化未确认（队列未变化）";
            log($"第 {attempts}/{MaxAttempts} 次点「开始孵化」未确认：{reason}；重试");
        }
        return new HatchStartResult(false, reason, false);
    }

    private static async Task DefaultDelay(CancellationToken token)
    {
        await Task.Delay(TimeSpan.FromMilliseconds(500), token);
    }
}
