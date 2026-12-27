using AzurAssistant.Contracts;

namespace AzurAssistant.Features.KiboFarm;

/// <summary>速刷结束的四种去向：正常刷完、区间内找不到可刷奇波、手动停止、意外中断。</summary>
public enum KiboFarmEndKind { NoMoreKibo, Completed, Stopped, Interrupted }

/// <summary>
/// 星临图志速刷结束的统一判定与提醒文案。把任务结果区分为「正常完成/找不到可刷奇波」和「意外中断/手动停止」，
/// 页面使用统一文案展示结束原因与后续续跑行为。
/// </summary>
public sealed record KiboFarmEndNotice(KiboFarmEndKind Kind, bool Success, string Title, string Body, string UiMessage)
{
    public const string ResultPrefix = "星临图志速刷完成：";
    public const string NoMoreMarker = "没有需要刷取的栏位";

    public static KiboFarmEndNotice FromResult(TaskResult result, bool resumeAvailable = false)
    {
        var raw = string.IsNullOrWhiteSpace(result.Message) ? "未提供原因" : result.Message.Trim();
        if (result.Success)
        {
            if (raw.Contains(NoMoreMarker, StringComparison.Ordinal))
                return new(KiboFarmEndKind.NoMoreKibo, true,
                    "星临图志速刷结束",
                    "区间内已经没有可刷的奇波（剩余栏位为空、已达图鉴上限，或没有读到可上阵的奇波）。",
                    "速刷结束：区间内找不到可刷的奇波（剩余栏位为空、已达图鉴上限或没有读到可上阵的奇波）。");
            var detail = raw.StartsWith(ResultPrefix, StringComparison.Ordinal) ? raw[ResultPrefix.Length..] : raw;
            return new(KiboFarmEndKind.Completed, true,
                "星临图志速刷完成",
                $"{detail}",
                $"速刷完成：{detail}");
        }
        if (result.Stopped || raw == "功能已取消")
            return new(KiboFarmEndKind.Stopped, false,
                "星临图志速刷已停止",
                "已手动停止速刷。",
                "已手动停止速刷。");
        var resume = resumeAvailable
            ? "已保留断点，重新点「开始」会继续上次进度。"
            : "重新点「开始」会重新扫描区间。";
        var reason = raw.TrimEnd('。', '.', '！', '!', '；', ';');
        return new(KiboFarmEndKind.Interrupted, false,
            "星临图志速刷中断",
            $"任务中断：{reason}。{resume}",
            $"速刷中断：{reason}。{resume}");
    }
}
