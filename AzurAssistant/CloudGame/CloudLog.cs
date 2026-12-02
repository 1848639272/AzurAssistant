namespace AzurAssistant.CloudGame;

/// <summary>The prefix of the cloud edition's own log lines, added in one place per class; the log-reading tools match on it.</summary>
internal static class CloudLog
{
    public const string Prefix = "[云游戏] ";
    public const string SelfTestPrefix = "[云游戏自检] ";

    public static Action<string> WithPrefix(Action<string> log, string prefix = Prefix) => message => log(prefix + message);
}
