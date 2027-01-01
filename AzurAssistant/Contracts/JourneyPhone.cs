namespace AzurAssistant.Contracts;

/// <summary>任务组只持有游戏可见的号码片段，不保留手机号中段。</summary>
internal static class JourneyPhone
{
    public static string? FromInput(string? input)
    {
        var value = input?.Trim();
        return value is { Length: 11 } && value[0] == '1' && value.All(char.IsAsciiDigit)
            ? value[..3] + "****" + value[^4..] : null;
    }

    public static bool IsMask(string? value) => value is { Length: 11 } && value[0] == '1' &&
        value.AsSpan(3, 4).SequenceEqual("****") && value[..3].All(char.IsAsciiDigit) && value[^4..].All(char.IsAsciiDigit);

    public static string? FromScreen(string text)
    {
        var value = string.Concat(text.Where(c => !char.IsWhiteSpace(c))).Replace('＊', '*');
        return IsMask(value) ? value : FromInput(value);
    }
}
