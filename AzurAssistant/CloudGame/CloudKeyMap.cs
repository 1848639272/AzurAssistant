using AzurAssistant.Contracts;

namespace AzurAssistant.CloudGame;

/// <summary>CDP key parameters. The Welink page reads keyCode (windowsVirtualKeyCode) and ignores key "Unidentified".</summary>
internal readonly record struct CloudKey(string Key, string Code, int VirtualKey, int Location = 0, int Modifiers = 0);

internal static class CloudKeyMap
{
    public static CloudKey For(GameKey key) => key switch
    {
        GameKey.Escape => new("Escape", "Escape", 27),
        GameKey.Interact => new("f", "KeyF", 70),
        GameKey.AutoBattle => new("F1", "F1", 112),
        GameKey.Slot1 => new("1", "Digit1", 49),
        GameKey.Slot2 => new("2", "Digit2", 50),
        GameKey.Slot3 => new("3", "Digit3", 51),
        GameKey.Slot4 => new("4", "Digit4", 52),
        GameKey.Slot5 => new("5", "Digit5", 53),
        GameKey.Q => new("q", "KeyQ", 81),
        GameKey.E => new("e", "KeyE", 69),
        GameKey.R => new("r", "KeyR", 82),
        GameKey.Sprint => new("Shift", "ShiftLeft", 16, Location: 1, Modifiers: 8),
        GameKey.KiboCapture => new("g", "KeyG", 71),
        GameKey.Map => new("m", "KeyM", 77),
        GameKey.Forward => new("w", "KeyW", 87),
        GameKey.Left => new("a", "KeyA", 65),
        GameKey.Backward => new("s", "KeyS", 83),
        GameKey.Right => new("d", "KeyD", 68),
        GameKey.Mount => new("t", "KeyT", 84),
        GameKey.HomePortal => new("h", "KeyH", 72),
        GameKey.Character => new("c", "KeyC", 67),
        GameKey.MovementMode => new("Control", "ControlLeft", 17, Location: 1, Modifiers: 2),
        GameKey.Jump => new(" ", "Space", 32),
        _ => throw new ArgumentOutOfRangeException(nameof(key), $"云游戏模式没有为按键 {key} 配置映射。")
    };
}
