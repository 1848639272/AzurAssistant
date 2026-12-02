namespace AzurAssistant.CloudGame;

internal enum CloudAssistAction { Click, Key }

/// <summary>
/// Coexist mode (real-time assist while the user plays): may the assistant click or press a key right now? Any refusal
/// means nothing was sent; the real-time task waits and observes again (it treats InputUnavailableException that way).
/// </summary>
internal static class CloudCoexistGuard
{
    /// <returns>Null when sending is allowed; otherwise why the assistant waits (shown in the log).</returns>
    public static string? Refusal(CloudAssistAction action, bool userAtGame, bool typing, bool pointerLocked, CloudPhysicalInput input)
    {
        // Like the local client, which waits while the game window is not in the foreground.
        if (!userAtGame) return "助手窗口不在前台或游戏画面没有键盘焦点（回到游戏画面后继续）";
        if (input.Alt) return "你正按住 Alt（在点界面）";
        if (input.Control) return "你正按住 Ctrl";
        if (typing) return "你正在输入文字（聊天框或输入法）";
        if (action == CloudAssistAction.Click)
        {
            if (input.MouseButton) return "你正按住鼠标键";
            if (input.Shift) return "你正按住 Shift";
            // A click while the game holds the mouse would land in the middle of the picture (an attack), and releasing
            // the lock makes the SDK send Esc. Menus, story and map show the cursor, so the click comes then.
            if (pointerLocked) return "鼠标锁定中（视角模式），等游戏显示鼠标";
        }
        return null;
    }
}
