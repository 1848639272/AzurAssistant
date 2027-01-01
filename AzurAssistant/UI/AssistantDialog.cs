using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace AzurAssistant.UI;

/// <summary>与主窗口共用调色板的模态提示、确认及输入表单。</summary>
internal static class AssistantDialog
{
    internal static void Theme(Window dialog, Window? owner)
    {
        var dark = owner?.TryFindResource("WindowBackground") is SolidColorBrush brush && brush.Color.R < 128;
        ThemePalette.Apply(dialog, dark);
        dialog.SetResourceReference(Control.BackgroundProperty, "WindowBackground");
        dialog.SetResourceReference(Control.ForegroundProperty, "Ink");
        dialog.FontFamily = owner?.FontFamily ?? new FontFamily("Microsoft YaHei UI, Segoe UI");
        dialog.FontSize = 13;
        dialog.UseLayoutRounding = true;
        dialog.ShowInTaskbar = false;
    }

    internal static Button Primary(Button button, bool danger = false)
    {
        button.SetResourceReference(Control.BackgroundProperty, danger ? "Danger" : "Accent");
        button.SetResourceReference(Control.BorderBrushProperty, danger ? "Danger" : "Accent");
        button.SetResourceReference(Control.ForegroundProperty, "AccentForeground");
        button.SetResourceReference(ContentControl.ContentTemplateProperty, "DialogActionText");
        return button;
    }

    internal static TextBlock Heading(string title) => new()
    {
        Text = title, FontSize = 19, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 0, 0, 12)
    };

    internal static Window Create(Window? owner, string title, string message, UIElement? form,
        string action, bool cancel, bool danger, Func<string?>? apply, MessageBoxImage icon = MessageBoxImage.None, bool defaultYes = false, Func<string, bool>? valid = null)
    {
        var window = new Window
        {
            Title = title, Width = 428, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
            MaxWidth = SystemParameters.WorkArea.Width * .94, MaxHeight = SystemParameters.WorkArea.Height * .92,
            WindowStartupLocation = WindowStartupLocation.CenterScreen
        };
        if (owner?.IsVisible == true)
        {
            window.Owner = owner;
            window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        Theme(window, owner);
        var content = new StackPanel();
        content.Children.Add(Heading(title));
        var body = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, LineHeight = 22 };
        body.SetResourceReference(TextBlock.ForegroundProperty, icon is MessageBoxImage.Warning or MessageBoxImage.Error ? "WarningInk" : "Ink");
        var details = new Border { CornerRadius = new CornerRadius(9), Padding = new Thickness(14, 11, 14, 11), Child = body };
        details.SetResourceReference(Border.BackgroundProperty, "CardBackground");
        details.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
        details.BorderThickness = new Thickness(1);
        if (message.Length > 0) content.Children.Add(details);
        if (form != null) content.Children.Add(form);

        var panel = new DockPanel { Margin = new Thickness(22, 20, 22, 18) };
        var footer = new StackPanel { Margin = new Thickness(0, 16, 0, 0) };
        DockPanel.SetDock(footer, Dock.Bottom);
        panel.Children.Add(footer);
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed,
            Margin = new Thickness(0, 0, 0, 10) };
        AutomationProperties.SetLiveSetting(error, AutomationLiveSetting.Polite);
        error.SetResourceReference(TextBlock.ForegroundProperty, "WarningInk");
        footer.Children.Add(error);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var confirm = Primary(new Button { Content = action, MinWidth = 86, IsDefault = !cancel || form != null || defaultYes }, danger);
        if (form is TextBox input && valid != null)
        {
            confirm.IsEnabled = valid(input.Text);
            input.TextChanged += (_, _) => confirm.IsEnabled = valid(input.Text);
        }
        if (cancel)
        {
            var back = new Button { Content = "取消", IsCancel = true, MinWidth = 78, Margin = new Thickness(0, 0, 9, 0),
                IsDefault = form is null && !defaultYes };
            buttons.Children.Add(back);
            if (form is null) window.Loaded += (_, _) => (defaultYes ? confirm : back).Focus();
        }
        else confirm.IsCancel = true;
        confirm.Click += (_, _) =>
        {
            if (apply?.Invoke() is { } reason)
            {
                error.Text = reason;
                error.Visibility = Visibility.Visible;
                return;
            }
            window.DialogResult = true;
        };
        buttons.Children.Add(confirm);
        footer.Children.Add(buttons);
        panel.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = content });
        window.Content = panel;
        return window;
    }

    internal static MessageBoxResult Show(Window? owner, string message, string title,
        MessageBoxButton buttons = MessageBoxButton.OK, MessageBoxImage icon = MessageBoxImage.None,
        MessageBoxResult defaultResult = MessageBoxResult.None, string? affirmative = null, bool danger = false)
    {
        var ask = buttons == MessageBoxButton.YesNo;
        var action = ask ? affirmative ?? "确认" : "知道了";
        var window = Create(owner, title, message, null, action, ask, danger, null, icon,
            defaultYes: ask && defaultResult is MessageBoxResult.Yes or MessageBoxResult.None);
        var accepted = window.ShowDialog() == true;
        return ask ? accepted ? MessageBoxResult.Yes : MessageBoxResult.No : MessageBoxResult.OK;
    }

    internal static bool Input(Window owner, string title, string hint, string value, int max,
        string action, Func<string, string?> apply, Func<string, bool>? valid = null)
    {
        var input = new TextBox { Text = value, MaxLength = max, Margin = new Thickness(0, 12, 0, 0) };
        AutomationProperties.SetName(input, title);
        var dialog = Create(owner, title, hint, input, action, true, false, () => apply(input.Text.Trim()), valid: valid);
        dialog.Loaded += (_, _) => { input.Focus(); input.SelectAll(); };
        return dialog.ShowDialog() == true;
    }
}
