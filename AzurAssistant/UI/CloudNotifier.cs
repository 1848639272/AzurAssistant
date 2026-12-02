using System.IO;
using System.Media;
using System.Runtime.InteropServices;
using System.Security;
using Microsoft.Win32;
using AzurAssistant.CloudGame;
using Windows.UI.Notifications;

namespace AzurAssistant.UI;

/// <summary>
/// Windows notifications with sound and taskbar flash. The identity is registered under HKCU, the way for unpackaged
/// apps, so the installer and shortcuts stay unchanged. The toast is silent and the assistant plays the sound itself,
/// which do-not-disturb does not mute. When Windows refuses the toast, a tray balloon is shown instead.
/// </summary>
internal sealed class CloudNotifier(string iconDirectory, Func<bool> enabled, Func<bool> sound, Action<CloudNotification> inApp, Action<string> log) : IDisposable
{
    internal const string AppId = "AzurAssistant.CloudEdition";
    internal const string DisplayName = "蔚蓝助手（云游戏版）";
    private readonly Action<string> _log = CloudLog.WithPrefix(log);
    private ToastNotifier? _notifier;
    private bool _registrationTried;
    private System.Windows.Forms.NotifyIcon? _tray;
    private System.Windows.Threading.DispatcherTimer? _trayTimer;
    private bool _settingLogged;

    /// <summary>How the last notification was shown (the self-test reports it).</summary>
    internal string LastResult { get; private set; } = "尚未发送";

    /// <summary>UI thread.</summary>
    public void Show(CloudNotification notification)
    {
        inApp(notification);
        if (sound()) PlayNotificationSound(notification.Kind is CloudNotifyKind.Critical ? 2 : 1);
        if (!enabled()) { LastResult = "设置里已关闭系统通知（只有面板横幅和提示音）"; return; }
        if (TryToast(notification)) return;
        ShowBalloon(notification);
    }

    private bool TryToast(CloudNotification n)
    {
        try
        {
            var notifier = _notifier ??= CreateNotifier();
            if (notifier is null) return false;
            // Reading the switch can throw for an unpackaged app although showing works; a refusal arrives through Failed.
            NotificationSetting? setting = null;
            try { setting = notifier.Setting; }
            catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException or UnauthorizedAccessException)
            {
                if (!_settingLogged) { _settingLogged = true; _log($"读不到 Windows 通知开关（{Describe(ex)}），照常尝试发送"); }
            }
            if (setting is { } s && s != NotificationSetting.Enabled)
            {
                if (!_settingLogged) { _settingLogged = true; _log($"Windows 通知不可用（{SettingText(s)}），改用托盘气泡；提示音和任务栏闪烁不受影响"); }
                return false;
            }
            var xml = new Windows.Data.Xml.Dom.XmlDocument();
            var duration = n.Kind is CloudNotifyKind.Critical or CloudNotifyKind.Warning ? " duration=\"long\"" : "";
            xml.LoadXml($"<toast{duration}><visual><binding template=\"ToastGeneric\"><text>{SecurityElement.Escape(n.Title)}</text>" +
                $"<text>{SecurityElement.Escape(n.Body)}</text><text placement=\"attribution\">蔚蓝助手 · 云游戏</text></binding></visual>" +
                "<audio silent=\"true\"/></toast>");
            var toast = new ToastNotification(xml);
            toast.Failed += (_, e) =>
            {
                var code = e.ErrorCode?.HResult ?? 0;
                _log($"Windows 通知发送失败（0x{code:X8}），改用托盘气泡");
                System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => ShowBalloon(n));
            };
            notifier.Show(toast);
            LastResult = "Windows 通知";
            return true;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException or UnauthorizedAccessException or IOException)
        {
            _log($"Windows 通知不可用（{Describe(ex)}），改用托盘气泡");
            _notifier = null;
            return false;
        }
    }

    private static string Describe(Exception ex) =>
        $"{ex.GetType().Name} 0x{ex.HResult:X8}" + (string.IsNullOrWhiteSpace(ex.Message) ? "" : "：" + ex.Message.Trim());

    private ToastNotifier? CreateNotifier()
    {
        if (!_registrationTried)
        {
            _registrationTried = true;
            Register();
        }
        return ToastNotificationManager.CreateToastNotifier(AppId);
    }

    /// <summary>The identity Windows shows above the notification (name and icon), for the current user only.</summary>
    private void Register()
    {
        try
        {
            var icon = IconPng();
            using var key = Registry.CurrentUser.CreateSubKey($@"Software\Classes\AppUserModelId\{AppId}");
            key.SetValue("DisplayName", DisplayName);
            if (icon is not null) key.SetValue("IconUri", icon);
            key.SetValue("ShowInSettings", 1, RegistryValueKind.DWord);
            _log($"已登记 Windows 通知身份「{DisplayName}」（当前用户，{AppId}）");
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or SecurityException)
        { _log($"登记 Windows 通知身份失败：{ex.Message}"); }
    }

    private string? IconPng()
    {
        try
        {
            var source = Path.Combine(AppContext.BaseDirectory, "assets", "branding", "app.ico");
            if (!File.Exists(source)) return null;
            Directory.CreateDirectory(iconDirectory);
            var target = Path.Combine(iconDirectory, "notification-icon.png");
            if (!File.Exists(target))
            {
                using var ico = new System.Drawing.Icon(source, 256, 256);
                using var bitmap = ico.ToBitmap();
                bitmap.Save(target, System.Drawing.Imaging.ImageFormat.Png);
            }
            return target;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or ExternalException) { return null; }
    }

    /// <summary>Fallback: a tray balloon (Windows shows it as a notification too), removed again after half a minute.</summary>
    private void ShowBalloon(CloudNotification n)
    {
        try
        {
            if (_tray is null)
            {
                var icon = Path.Combine(AppContext.BaseDirectory, "assets", "branding", "app.ico");
                _tray = new System.Windows.Forms.NotifyIcon
                {
                    Icon = File.Exists(icon) ? new System.Drawing.Icon(icon) : System.Drawing.SystemIcons.Information,
                    Text = DisplayName
                };
            }
            _tray.Visible = true;
            _tray.ShowBalloonTip(15000, n.Title, n.Body, n.Kind switch
            {
                CloudNotifyKind.Critical => System.Windows.Forms.ToolTipIcon.Error,
                CloudNotifyKind.Warning => System.Windows.Forms.ToolTipIcon.Warning,
                _ => System.Windows.Forms.ToolTipIcon.Info
            });
            _trayTimer?.Stop();
            _trayTimer = new System.Windows.Threading.DispatcherTimer(TimeSpan.FromSeconds(30), System.Windows.Threading.DispatcherPriority.Background,
                (_, _) => { _trayTimer?.Stop(); if (_tray is not null) _tray.Visible = false; }, System.Windows.Threading.Dispatcher.CurrentDispatcher);
            _trayTimer.Start();
            LastResult = "托盘气泡";
        }
        catch (Exception ex) when (ex is InvalidOperationException or ExternalException or IOException or ArgumentException)
        {
            LastResult = "失败：" + ex.Message;
            _log($"托盘气泡也无法显示：{ex.Message}（面板横幅、提示音和任务栏闪烁照常）");
        }
    }

    private static string SettingText(NotificationSetting setting) => setting switch
    {
        NotificationSetting.DisabledForApplication => "你在 Windows 设置里关闭了这个应用的通知",
        NotificationSetting.DisabledForUser => "你在 Windows 设置里关闭了全部通知",
        NotificationSetting.DisabledByGroupPolicy => "被组策略关闭",
        NotificationSetting.DisabledByManifest => "应用清单不允许",
        _ => setting.ToString()
    };

    [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
    private static extern bool PlaySound(string? sound, nint module, uint flags);
    private const uint SndAsync = 0x0001, SndNoDefault = 0x0002, SndAlias = 0x00010000;

    /// <summary>The Windows "notification" sound of the user's sound scheme (Asterisk when the scheme has none).</summary>
    internal static void PlayNotificationSound(int times = 1)
    {
        _ = Task.Run(async () =>
        {
            for (var i = 0; i < times; i++)
            {
                if (i > 0) await Task.Delay(1300);
                try { if (!PlaySound("Notification.Default", 0, SndAlias | SndAsync | SndNoDefault)) SystemSounds.Asterisk.Play(); }
                catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { SystemSounds.Asterisk.Play(); }
            }
        });
    }

    public void Dispose()
    {
        _trayTimer?.Stop();
        if (_tray is not null) { _tray.Visible = false; _tray.Dispose(); _tray = null; }
    }
}
