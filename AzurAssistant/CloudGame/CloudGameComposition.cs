using AzurAssistant.Composition;
using AzurAssistant.Runtime;

namespace AzurAssistant.CloudGame;

/// <summary>Cloud-mode wiring used by <see cref="Bootstrapper"/>, kept here so the upstream composition stays a small diff.</summary>
internal sealed class CloudGameComposition(CloudGameHost host)
{
    /// <summary>The features that work on the cloud stream; <see cref="ValidateStart"/> refuses the others.</summary>
    private static readonly HashSet<string> SupportedInCloudMode =
    [
        "claim-mail",
        "claim-activity",
    ];

    /// <summary>Refuses features the browser backend cannot run, with the reason, before any task starts.</summary>
    public string? ValidateStart(string kind, AssistantSettings settings)
    {
        if (Unsupported(kind, settings) is { Length: > 0 } unsupported)
            return $"云游戏模式暂不支持：{string.Join("、", unsupported)}";
        host.NextRunMode = CloudControlMode.Automation;
        if (!host.IsInitialized) return "云游戏面板尚未就绪，请稍候再运行。";
        try { host.EnsureInputReady(); }
        catch (InvalidOperationException ex) { return ex.Message; }
        return null;
    }

    /// <summary>Names of the selected features not in <see cref="SupportedInCloudMode"/>.</summary>
    private static string[] Unsupported(string kind, AssistantSettings settings)
    {
        (bool Selected, string Id, string Name)[] wanted = kind switch
        {
            "realtime" => [(true, kind, "实时辅助")],
            "navigation" => [(true, kind, "导航测试")],
            "route" => [(true, kind, "运行路线")],
            "recording" => [(true, kind, "路线录制")],
            _ => [(settings.LaunchGame, "launch-game", "启动游戏"), (settings.EnterGame, "enter-game", "进入游戏"), (settings.ExitGame, "exit-game", "关闭游戏"),
                .. DailyFeatureOrder.Choices.Select(c => (c.Selected(settings), c.Id, c.Name)),
                (settings.HomeCenter && (settings.HomeCollectHatched || settings.HomeStartHatching), "hatchery", "家园中枢的孵化桩收取 / 孵化"),
                (settings.CustomRoutes, "custom-routes", "自定义路线")],
        };
        return [.. wanted.Where(w => w.Selected && !SupportedInCloudMode.Contains(w.Id)).Select(w => w.Name)];
    }
}
