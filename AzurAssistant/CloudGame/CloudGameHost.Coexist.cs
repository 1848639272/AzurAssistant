using System.Runtime.InteropServices;
using System.Text.Json;

namespace AzurAssistant.CloudGame;

/// <summary>Real-time assist and manual play at the same time: the page's keyboard focus, whether the user is at the
/// game, and the pixel ratio for turning under the 1080p lock.</summary>
public sealed partial class CloudGameHost
{
    public bool CoexistMode => ControlMode == CloudControlMode.Coexist;

    /// <summary>The window's DPI scale (1.5 at 150 %), kept current by the main window.</summary>
    internal double WindowDpiScale { get; set; }

    /// <summary>Pixel ratio for turning. The 1080p lock emulates a ratio of 1, so the page's report is ignored while it is
    /// applied; otherwise coexist turning would be 1.5× faster than manual play at 150 % scaling.</summary>
    private double TurningDpr => _appliedScale > 0 && WindowDpiScale > 0 ? WindowDpiScale : _pageDpr;

    private volatile bool _windowActive;
    private volatile bool _pageFocused;
    private volatile bool _pageTyping;
    private volatile bool _pageComposing;

    /// <summary>The main window's foreground state (not minimized and active), set on activation changes and every tick.</summary>
    internal void SetWindowActive(bool active) => _windowActive = active && !IsHostMinimized && !IsHostHidden;

    /// <summary>The assistant window is in the foreground and the page has the keyboard. Like the local client, where the
    /// real-time assist waits while the game window is in the background.</summary>
    internal bool UserAtGame => UserAtGameOverride ?? (_windowActive && !IsHostMinimized && !IsHostHidden && _pageFocused);

    /// <summary>Self-test only: replaces the window / page state and the physical keys with simulated ones.</summary>
    internal bool? UserAtGameOverride { get; set; }
    internal CloudPhysicalInput? PhysicalInputOverride { get; set; }
    internal bool? PointerLockedOverride { get; set; }
    /// <summary>Self-test only: it switches modes itself; the window must not put automatic mode back meanwhile.</summary>
    internal bool SelfTestHoldsMode { get; set; }

    /// <summary>The assist pressed F on this observed frame (the recognition record measures the reaction time).</summary>
    internal event Action<Contracts.FrameSnapshot>? InteractPressed;
    internal void NoteInteractPressed(Contracts.FrameSnapshot frame) => InteractPressed?.Invoke(frame);

    /// <summary>The game holds the mouse (turning); the assist does not click then (simulated during the self-test).</summary>
    internal bool PointerLockedForAssist => PointerLockedOverride ?? PointerLocked;

    /// <summary>The user's held modifiers and mouse buttons (simulated during the self-test).</summary>
    internal CloudPhysicalInput PhysicalInput() => PhysicalInputOverride ?? ReadPhysicalInput();

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _coexistWaits = new();

    /// <summary>Counts one refusal of the assistant's input because of the user (for the 30-second summary).</summary>
    internal void CountCoexistWait(string reason) => _coexistWaits.AddOrUpdate(reason, 1, (_, n) => n + 1);

    internal (string Reason, int Count)[] TakeCoexistWaits()
    {
        var taken = new List<(string, int)>();
        foreach (var key in _coexistWaits.Keys)
            if (_coexistWaits.TryRemove(key, out var count)) taken.Add((key, count));
        return [.. taken.OrderByDescending(t => t.Item2)];
    }

    /// <summary>The page's focused element is a text field (the SDK's chat input) or an IME composition is open.</summary>
    internal bool UserTyping => _pageTyping || _pageComposing;

    /// <summary>Focus report from the page bridge ("inputfocus" messages and every state report).</summary>
    private void OnInputFocus(JsonElement m)
    {
        if (m.TryGetProperty("focus", out var focus) && focus.ValueKind is JsonValueKind.True or JsonValueKind.False)
            _pageFocused = focus.GetBoolean();
        if (m.TryGetProperty("typing", out var typing) && typing.ValueKind is JsonValueKind.True or JsonValueKind.False)
            _pageTyping = typing.GetBoolean();
        if (m.TryGetProperty("composing", out var composing) && composing.ValueKind is JsonValueKind.True or JsonValueKind.False)
            _pageComposing = composing.GetBoolean();
    }

    /// <summary>The user's physical Shift / Ctrl / Alt / mouse buttons right now (any thread).</summary>
    internal static CloudPhysicalInput ReadPhysicalInput() => new(
        Down(0x10), Down(0x11), Down(0x12), Down(0x01) || Down(0x02) || Down(0x04));

    private static bool Down(int virtualKey) => (GetAsyncKeyState(virtualKey) & 0x8000) != 0;

    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int virtualKey);
}

internal readonly record struct CloudPhysicalInput(bool Shift, bool Control, bool Alt, bool MouseButton)
{
    /// <summary>CDP modifier bits (Alt 1, Ctrl 2, Meta 4, Shift 8).</summary>
    public int CdpModifiers => (Alt ? 1 : 0) | (Control ? 2 : 0) | (Shift ? 8 : 0);
}
