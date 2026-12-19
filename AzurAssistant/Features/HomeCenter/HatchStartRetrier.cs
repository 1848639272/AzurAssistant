using System.Diagnostics;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Ui;

namespace AzurAssistant.Features.HomeCenter;

/// <summary>开始孵化的一次尝试结果。StageEnded=true 表示命中需求内的终止条件（星结卡不足），整段停止。</summary>
internal readonly record struct HatchStartResult(bool Started, string SkipReason, bool StageEnded);

/// <summary>
/// 点「开始孵化」的重试器：每次尝试都要求先拿新鲜帧并重新定位按钮（按钮位置以当帧为准，不做整页稳定等待）。
/// 单次定位上限 <see cref="AttemptTimeout"/>（3s），定位命中后点击/确认阶段可用剩余总预算
/// <see cref="TotalBudget"/>（9s）；定位失败/帧过期/按钮缺失/超时只算本张蛋失败（返回可跳过原因），绝不把整段孵化判失败。
/// </summary>
internal sealed class HatchStartRetrier(Func<CancellationToken, Task<ObservedUi?>> locate,
    Func<ObservedUi, CancellationToken, Task<HatchStartResult>> click, Action<string> log,
    Func<CancellationToken, Task>? delay = null)
{
    public const int MaxAttempts = 3;
    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan TotalBudget = TimeSpan.FromSeconds(9);
    public const string TemplateId = "start";

    private static TimeSpan ElapsedSince(long startedAt) => Stopwatch.GetElapsedTime(startedAt);

    public async Task<HatchStartResult> RunAsync(CancellationToken token)
    {
        var reason = "开始孵化按钮未识别";
        var startedAt = Stopwatch.GetTimestamp();
        var attempts = 0;
        while (attempts < MaxAttempts && ElapsedSince(startedAt) < TotalBudget)
        {
            attempts++;
            if (attempts > 1)
                await (delay ?? DefaultDelay)(token);
            var remaining = TotalBudget - ElapsedSince(startedAt);
            if (remaining <= TimeSpan.Zero) break;
            var locateTimeout = remaining < AttemptTimeout ? remaining : AttemptTimeout;
            log($"第 {attempts}/{MaxAttempts} 次定位「开始孵化」：模板 id={TemplateId}，"
                + $"单次上限 {locateTimeout.TotalSeconds:0.#}s，总预算 {TotalBudget.TotalSeconds:0}s");
            ObservedUi? fresh;
            using (var locateCts = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                locateCts.CancelAfter(locateTimeout);
                try
                {
                    fresh = await locate(locateCts.Token);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    reason = $"开始孵化按钮未识别（等待 {locateTimeout.TotalSeconds:0.#}s 超时）";
                    log($"第 {attempts}/{MaxAttempts} 次取新帧定位「开始孵化」超时（{locateTimeout.TotalSeconds:0.#}s）："
                        + $"{reason}；重试");
                    continue;
                }
                catch (UiStepException error)
                {
                    reason = "开始孵化按钮未识别（" + error.Message + "）";
                    log($"第 {attempts}/{MaxAttempts} 次取新帧定位「开始孵化」失败：{error.Message}；重新取帧后重试");
                    continue;
                }
            }
            if (fresh is null || !fresh.Ui.Has(TemplateId))
            {
                // 按钮本身就是「取消孵化」：该蛋已在孵化中，重试无意义，直接按跳过返回（不点 cancel-egg）。
                if (fresh is not null && fresh.Ui.Has("cancel-egg"))
                    return new HatchStartResult(false, "按钮为取消孵化（该蛋已在孵化中/busy）", false);
                reason = "开始孵化按钮未识别";
                log($"第 {attempts}/{MaxAttempts} 次新帧里没有「开始孵化」（id={TemplateId}，可能仍是过渡态）；重试");
                continue;
            }
            var clickBudget = TotalBudget - ElapsedSince(startedAt);
            if (clickBudget <= TimeSpan.Zero)
            {
                reason = "开始孵化按钮点击等待超时";
                break;
            }
            HatchStartResult result;
            using (var clickCts = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                clickCts.CancelAfter(clickBudget);
                try
                {
                    result = await click(fresh, clickCts.Token);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    result = new HatchStartResult(false, "开始孵化点击等待超时", false);
                }
                catch (UiStepException error)
                {
                    result = new HatchStartResult(false, "开始孵化点击失败（" + error.Message + "）", false);
                }
            }
            if (result.Started || result.StageEnded) return result;
            reason = result.SkipReason.Length > 0 ? result.SkipReason : "开始孵化未确认（队列未变化）";
            // 按钮本身就是「取消孵化」（该蛋已在孵化中）：重试没有意义，直接按跳过返回。
            if (reason.StartsWith("按钮为取消孵化", StringComparison.Ordinal)
                || reason.Contains("已在孵化中", StringComparison.Ordinal))
                return new HatchStartResult(false, reason, false);
            log($"第 {attempts}/{MaxAttempts} 次点「开始孵化」未确认：{reason}；重试");
        }
        return new HatchStartResult(false, reason, false);
    }

    private static async Task DefaultDelay(CancellationToken token)
    {
        await Task.Delay(TimeSpan.FromMilliseconds(500), token);
    }
}
