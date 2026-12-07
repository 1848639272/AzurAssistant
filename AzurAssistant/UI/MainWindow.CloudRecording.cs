using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using AzurAssistant.CloudGame;
using AzurAssistant.Runtime;

namespace AzurAssistant.UI;

/// <summary>
/// Route recording while the user plays. The 「记录当前点」 shortcut is registered only while a draft is open, so the key
/// otherwise goes to the game; each press shows its result on the game picture.
/// </summary>
public partial class MainWindow
{
    private const int RecordPointHotkeyId = 0x4162;
    private bool _recordHotkeyRegistered;
    private bool _recordHotkeyFailed;
    private bool _recordingPoint;
    private bool _gameFocusedBeforeTakeover;

    private void InitializeCloudRecording(CloudGameHost host)
    {
        host.TakeoverChanged += text =>
        {
            if (text is not null) { _gameFocusedBeforeTakeover = IsGameFocused(); SyncRecordHotkey(); return; }
            if (_gameFocusedBeforeTakeover && CloudWindowActive) Dispatcher.BeginInvoke(() => RestoreGameFocus(true));
            _gameFocusedBeforeTakeover = false;
        };
        Deactivated += (_, _) => SyncRecordHotkey();
        Activated += (_, _) => SyncRecordHotkey();
        CloudWindow.Activated += (_, _) => SyncRecordHotkey();
        CloudWindow.Deactivated += (_, _) => Dispatcher.BeginInvoke(SyncRecordHotkey);
        ViewModel.CloudHotkeysChanged += () => { UnregisterRecordHotkey(); SyncRecordHotkey(); };
        HotkeyCaptureChanged += _ => SyncRecordHotkey();
    }

    /// <summary>Holds the shortcut only while it is useful: window active, a new recording draft open, not editing shortcuts.</summary>
    private void SyncRecordHotkey()
    {
        if (_cloud is null) return;
        var keys = ViewModel.CloudHotkeys;
        var takenByTaskKeys = new[] { ViewModel.EffectivePauseHotkey, ViewModel.EffectiveStopHotkey }.Any(text =>
            HotkeyBinding.TryParse(text, out var other, out _) && CloudHotkeySet.Same(keys.RecordPoint, other));
        var wanted = CloudWorkspaceActive && ViewModel.IsRouteDraftOpen && !IsCapturingHotkey && !_cloudHotkeyCapture && !takenByTaskKeys;
        if (wanted == _recordHotkeyRegistered) return;
        var handle = new WindowInteropHelper(CloudWindow).Handle;
        if (handle == 0) return;
        if (wanted)
        {
            _recordHotkeyRegistered = true;
            _recordHotkeyFailed = !CloudNative.RegisterHotKey(handle, RecordPointHotkeyId, keys.RecordPoint.Modifiers | 0x4000, keys.RecordPoint.VirtualKey);
            if (_recordHotkeyFailed)
                LogCloud($"提示：「记录当前点」快捷键 {keys.RecordPoint.Text} 已被其他程序占用，只能在助手界面有焦点时使用；也可以点「记录当前点」按钮，或在设置里换一个键");
        }
        else UnregisterRecordHotkey();
    }

    private void UnregisterRecordHotkey()
    {
        if (!_recordHotkeyRegistered) return;
        CloudNative.UnregisterHotKey(new WindowInteropHelper(CloudWindow).Handle, RecordPointHotkeyId);
        _recordHotkeyRegistered = false;
        _recordHotkeyFailed = false;
    }

    /// <summary>WM_HOTKEY for the record shortcut (from CloudInputHook).</summary>
    private bool TryHandleRecordHotkey(nint id)
    {
        if (id != RecordPointHotkeyId) return false;
        _ = RecordPointFromHotkeyAsync();
        return true;
    }

    /// <summary>Fallback when another program holds the key: it still works while WPF has the keyboard.</summary>
    private bool TryHandleRecordKey(uint modifiers, uint virtualKey)
    {
        if (!_recordHotkeyFailed || !ViewModel.IsRouteDraftOpen || !CloudHotkeySet.Matches(ViewModel.CloudHotkeys.RecordPoint, modifiers, virtualKey)) return false;
        _ = RecordPointFromHotkeyAsync();
        return true;
    }

    private async Task RecordPointFromHotkeyAsync()
    {
        if (_cloud is null) return;
        if (_cloud.Takeover is not null) { _cloud.ShowGameNotice("助手正在接管，请等它交还控制后再记录", CloudNoticeKind.Failure, TimeSpan.FromSeconds(3)); return; }
        if (_recordingPoint || !ViewModel.CanCaptureRoutePoint)
        {
            var reason = _recordingPoint ? "上一个点还在记录中，请稍候"
                : ViewModel.IsPaused ? $"录制已暂停，按 {ViewModel.EffectivePauseHotkey} 继续后再记录"
                : "现在不能记录（请在路线管理里开始录制）";
            _cloud.ShowGameNotice(reason, CloudNoticeKind.Failure, TimeSpan.FromSeconds(3));
            return;
        }
        _recordingPoint = true;
        var before = ViewModel.RecordedPoints.Count;
        var number = before + 1;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        _cloud.ShowGameNotice($"正在记录第 {number} 个点…请停下站稳", CloudNoticeKind.Info, TimeSpan.FromSeconds(15));
        try { await ViewModel.CaptureRoutePointAsync(); }
        finally { _recordingPoint = false; }
        if (ViewModel.RecordedPoints.Count > before && ViewModel.RecordedPoints[^1].Point is { } point)
        {
            var where = point.X is { } x && point.Y is { } y ? $"（{x:0.0}, {y:0.0}" + (point.FacingDegrees is { } f ? $"，朝向 {f:0}°）" : "）") : "";
            _cloud.ShowGameNotice($"已记录第 {ViewModel.RecordedPoints.Count} 个点{where}", CloudNoticeKind.Success, TimeSpan.FromSeconds(4));
            LogCloud($"快捷键记录第 {ViewModel.RecordedPoints.Count} 个点{where}，用时 {watch.Elapsed.TotalSeconds:0.0} 秒");
        }
        else
        {
            var message = ViewModel.RouteMessage;
            _cloud.ShowGameNotice($"第 {number} 个点没有记录：{Shorten(message)}", CloudNoticeKind.Failure, TimeSpan.FromSeconds(6));
            LogCloud($"快捷键记录第 {number} 个点失败（{watch.Elapsed.TotalSeconds:0.0} 秒）：{message}");
        }
    }

    /// <summary>Timeout messages list the last diagnostic; one line on the picture is enough.</summary>
    private static string Shorten(string message)
    {
        var cut = message.IndexOf('（');
        var text = cut > 0 ? message[..cut] : message;
        if (message.Contains("秒内未确认", StringComparison.Ordinal)) text += "，请停下站稳后再按";
        return text.Length > 60 ? text[..60] + "…" : text;
    }
}
