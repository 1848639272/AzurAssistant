namespace AzurAssistant.UI;

public static class HomeShinyBalanceInput
{
    /// <summary>键入与粘贴共用的唯一提示文案。</summary>
    public const string Hint = "只能输入整数数字；「万」请自行换算成数字，如 100万 请填 1000000。";

    public static bool IsDigit(char c) => c is >= '0' and <= '9';

    /// <summary>键入文本是否全部为数字（空文本视为非法）。</summary>
    public static bool IsAllowedTypedText(string? text) =>
        text is { Length: > 0 } && text.All(IsDigit);

    /// <summary>粘贴文本是否全部为数字；含「万」、小数点、负号、空格等一律整段拒绝。</summary>
    public static bool IsAllowedPasteText(string? text) =>
        text is { Length: > 0 } && text.All(IsDigit);
}
