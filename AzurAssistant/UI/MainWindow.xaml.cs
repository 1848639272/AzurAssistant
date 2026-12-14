using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using AzurAssistant.Runtime;
using AzurAssistant.Contracts;
using AzurAssistant.Features.NavigationTest;
using AzurAssistant.Features.Routes;
using AzurAssistant.Platform;

namespace AzurAssistant.UI;

public partial class MainWindow : Window
{
    private readonly DispatcherTimer _refresh;
    private bool _startupHandled;
    private bool _closing;
    private bool _closedCleanly;
    private bool _navigating;
    private readonly Action<string> _showHotkeyMessage;
    public bool IsCapturingHotkey { get; private set; }
    public event Action<bool>? HotkeyCaptureChanged;
    private const int GreenMascotRounds = 5;
    private int _mascotStep;
    private Point _dailyDragStart;
    private Point _dailyDragOffset;
    private string? _dailyDragId;
    private Border? _dailyDragTile;
    private Border? _dailyDropTarget;
    private const string DailyDragFormat = "AzurAssistant.DailyTask";
    private static readonly (string File, string GrayFile, string Label)[] MascotPoses =
    [
        ("cabbird-64.png", "cabbird-gray-leaf-64.png", "小跑"), ("cabbird-hop-64.png", "cabbird-hop-gray-leaf-64.png", "蹦跳"),
        ("cabbird-wave-64.png", "cabbird-wave-gray-leaf-64.png", "招手"), ("cabbird-peek-64.png", "cabbird-peek-gray-leaf-64.png", "探头")
    ];
    public MainViewModel ViewModel { get; }
    private Map3DWindow? _map3D;

    public MainWindow(MainViewModel viewModel, Action<string>? showHotkeyMessage = null)
    {
        InitializeComponent();
        DataContext = ViewModel = viewModel;
        ThemePalette.Apply(this, ViewModel.EffectiveDarkMode);
        ViewModel.ThemeChanged += dark =>
        {
            ThemePalette.Apply(this, dark);
            if (_routePointWindow is { } pane) ThemePalette.Apply(pane, dark);
        };
        InitializeRoutePointWindow();
        QueueList.Reordered += (from, to) =>
        {
            if (!ViewModel.CanBeginRoute) return;
            ViewModel.RouteQueue.Move(from, to);
            QueueList.SelectedIndex = to;
        };
        _showHotkeyMessage = showHotkeyMessage ?? (message => MessageBox.Show(this, message, "蔚蓝助手",
            MessageBoxButton.OK, MessageBoxImage.Information));
        Activated += (_, _) => UpdateHotkeyCapture();
        Deactivated += (_, _) => { ViewModel.CommitHotkeyEdit(); SetHotkeyCapture(false); };
        _refresh = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Background,
            (_, _) => RefreshPresentation(), Dispatcher);
        ViewModel.Map3DToggleRequested += SetMap3DOpen;
        ViewModel.Map3DRefreshRequested += () => _map3D?.Refresh();
        Closed += (_, _) => _map3D?.Close();
    }

    private void RefreshPresentation()
    {
        ViewModel.Refresh();
        _gameStatus?.Refresh(DateTimeOffset.UtcNow);
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_startupHandled) return;
        _startupHandled = true;
        _refresh.Start();
        var firstInstall = ShowFirstInstallNotice();
        if (_requestBorderAccessOnLoad) await RequestCaptureBorderPermissionAsync();
        if (_closing || _closedCleanly) return;
        if (_updateLaunched || ViewModel.RestartRequested) return;
        ViewModel.Initialize();
        _ = StartObserveWhenReadyAsync();
        RestoreMap3D();
        await RestoreDownloadedUpdateAsync();
        if (!firstInstall && !_closing && !ViewModel.RestartRequested) await CheckUpdatesAsync(automatic: true);
    }
    /// <summary>
    /// 连上游戏后自动挂只读观察（让「实时定位」不用先开 3D 浮窗也能出数）。
    /// </summary>
    private async Task StartObserveWhenReadyAsync()
    {
        for (var i = 0; i < 45 && !_closing && !_closedCleanly; i++)
        {
            if (_updateLaunched || ViewModel.RestartRequested) return;
            if (ViewModel.CanStartNavigation)
            {
                ViewModel.EnsureNavigationObserve();
                return;
            }
            await Task.Delay(2000);
        }
    }
    private void OnAddTaskGroup(object sender, RoutedEventArgs e)
    {
        var name = Microsoft.VisualBasic.Interaction.InputBox("输入新任务组名称", "新增任务组");
        if (!string.IsNullOrWhiteSpace(name) && ViewModel.SwitchTaskGroup(name, create: true) is { } error)
            MessageBox.Show(this, error, "任务组");
    }
    private void OnDeleteTaskGroup(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, $"删除任务组“{ViewModel.ActiveTaskGroup}”？", "任务组", MessageBoxButton.YesNo) == MessageBoxResult.Yes
            && ViewModel.SwitchTaskGroup(AssistantSettings.DefaultTaskGroup, removeCurrent: true) is { } error)
            MessageBox.Show(this, error, "任务组");
    }
    private void OnConnect(object sender, RoutedEventArgs e) => ViewModel.Connect();
    private async void OnStop(object sender, RoutedEventArgs e) => await ViewModel.StopAsync();
    private void OnStartDaily(object sender, RoutedEventArgs e) {
        if (ViewModel.EmptyDailyRouteQueue)
        {
            MessageBox.Show(this, "自定义路线尚未添加任何路线。请添加路线或取消勾选自定义路线。", "无法开始一条龙", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (ViewModel.CanStartDaily) ViewModel.StartDaily();
    }
    private void OnSaveCommissions(object sender, RoutedEventArgs e) => ViewModel.SaveCommissionSettings();
    private void OnAddDailyCommission(object sender, RoutedEventArgs e) => ViewModel.AddDailyEntry();
    private void OnRemoveDailyCommission(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is MainViewModel.DailyCommissionRow row) ViewModel.RemoveDailyEntry(row);
    }
    private void OnMoveDailyCommission(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: MainViewModel.DailyCommissionRow row } button)
            ViewModel.MoveDailyEntry(row, string.Equals(button.Tag as string, "up", StringComparison.Ordinal) ? -1 : 1);
    }
    private void OnResetWeekly(object sender, RoutedEventArgs e) => ViewModel.ResetWeeklyProgress();
    private void RefreshCombatList()
    {
        var selected = ViewModel.CombatTemplateName;
        CombatTemplateBox.ItemsSource = Runtime.CombatTemplates.Names();
        CombatTemplateBox.SelectedItem = selected;
    }
    private void OnCombatListLoaded(object sender, RoutedEventArgs e) => RefreshCombatList();
    private void OnCombatListOpened(object sender, EventArgs e) => RefreshCombatList();
    private void OnCombatSelection(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded && CombatTemplateBox.SelectedItem is string name) ViewModel.CombatTemplateName = name;
    }
    private void OnCombatCreate(object sender, RoutedEventArgs e) => EditCombat(null);
    private void OnCombatEdit(object sender, RoutedEventArgs e) => EditCombat(ViewModel.CombatTemplateName);
    private void OnCombatDelete(object sender, RoutedEventArgs e)
    {
        try
        {
            var names = CombatTemplates.CustomNames();
            if (names.Length == 0)
            {
                MessageBox.Show(this, "当前没有自定义战斗模板。", "删除战斗模板");
                return;
            }

            var page = new StackPanel { Width = 340, Margin = new Thickness(20) };
            var dialog = new Window
            {
                Owner = this, Title = "删除战斗模板", Content = page, SizeToContent = SizeToContent.WidthAndHeight,
                ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false
            };
            page.Children.Add(new TextBlock { Text = "选择要删除的自定义模板" });
            var choices = new ComboBox { ItemsSource = names, Margin = new Thickness(0, 6, 0, 0) };
            AutomationProperties.SetName(choices, "要删除的自定义模板");
            page.Children.Add(choices);
            var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed };
            AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
            page.Children.Add(status);
            var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
            actions.Children.Add(new Button { Content = "取消", IsCancel = true, Margin = new Thickness(0, 0, 8, 0) });
            var remove = new Button { Content = "删除", IsEnabled = false };
            choices.SelectionChanged += (_, _) =>
            {
                remove.IsEnabled = choices.SelectedItem is string;
                status.Visibility = Visibility.Collapsed;
            };
            remove.Click += (_, _) =>
            {
                if (choices.SelectedItem is not string name) return;
                if (ViewModel.TryDeleteCombatTemplate(name, () => MessageBox.Show(dialog,
                    $"确定删除自定义战斗模板「{name}」？此操作无法撤销。",
                    dialog.Title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes,
                    out var message))
                {
                    dialog.DialogResult = true;
                }
                else if (message is not null)
                {
                    status.Text = message;
                    status.Visibility = Visibility.Visible;
                }
            };
            actions.Children.Add(remove);
            page.Children.Add(actions);
            ThemePalette.Apply(dialog, ViewModel.EffectiveDarkMode);
            if (dialog.ShowDialog() == true) RefreshCombatList();
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, "无法读取自定义战斗模板。" + ex.Message, "删除战斗模板");
        }
    }
    private void OnRouteSwitchSettings(object sender, RoutedEventArgs e)
    {
        if (!ViewModel.CanEnableDraftSwitch) return;
        var interval = PromptRouteNumber("定时切换角色", $"切换间隔（1–{RouteDefinition.MaxCharacterSwitchSeconds} 秒）",
            ViewModel.DraftSwitchSeconds, 4, text => int.TryParse(text, out var seconds) && seconds is >= 1 and <= RouteDefinition.MaxCharacterSwitchSeconds);
        if (interval is not null) ViewModel.DraftSwitchSeconds = interval;
    }

    private string? PromptRouteNumber(string title, string label, string initial, int maxLength, Func<string, bool> valid)
    {
        var panel = new StackPanel { Margin = new Thickness(20), MinWidth = 230 };
        var input = new TextBox { Text = initial, Width = 100, MaxLength = maxLength, HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetName(input, label);
        panel.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 0, 0, 6) });
        panel.Children.Add(input);
        var dialog = new Window
        {
            Owner = this, Title = title, Content = panel, SizeToContent = SizeToContent.WidthAndHeight,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            FontFamily = FontFamily, FontSize = FontSize
        };
        ThemePalette.Apply(dialog, ViewModel.EffectiveDarkMode);
        dialog.SetResourceReference(BackgroundProperty, "WindowBackground");
        dialog.SetResourceReference(ForegroundProperty, "Ink");
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        buttons.Children.Add(new Button { Content = "取消", IsCancel = true, MinWidth = 64, Margin = new Thickness(0, 0, 8, 0) });
        var save = new Button { Content = "确定", IsDefault = true, MinWidth = 64, IsEnabled = valid(input.Text) };
        input.TextChanged += (_, _) => save.IsEnabled = valid(input.Text);
        save.Click += (_, _) =>
        {
            if (valid(input.Text)) dialog.DialogResult = true;
        };
        buttons.Children.Add(save);
        panel.Children.Add(buttons);
        dialog.Loaded += (_, _) => { input.Focus(); input.SelectAll(); };
        return dialog.ShowDialog() == true ? input.Text.Trim() : null;
    }
    private void OnSpecialKiboSettings(object sender, RoutedEventArgs e)
    {
        var screenshot = new CheckBox { Content = "识别到特殊奇波后截图", IsChecked = ViewModel.ScreenshotOnSpecialKibo, Margin = new Thickness(0, 0, 0, 12) };
        var stop = new CheckBox { Content = "识别到特殊奇波后停止", IsChecked = ViewModel.StopOnSpecialKibo };
        var panel = new StackPanel { Margin = new Thickness(20), MinWidth = 250 };
        var dialog = new Window
        {
            Owner = this, Title = "特殊奇波设置", Content = panel, SizeToContent = SizeToContent.WidthAndHeight,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            FontFamily = FontFamily, FontSize = FontSize
        };
        ThemePalette.Apply(dialog, ViewModel.EffectiveDarkMode);
        dialog.SetResourceReference(BackgroundProperty, "WindowBackground");
        dialog.SetResourceReference(ForegroundProperty, "Ink");
        panel.Children.Add(screenshot);
        panel.Children.Add(stop);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        var cancel = new Button { Content = "取消", IsCancel = true, MinWidth = 64, Margin = new Thickness(0, 0, 8, 0) };
        var save = new Button { Content = "保存", IsDefault = true, MinWidth = 64 };
        save.Click += (_, _) =>
        {
            if (ViewModel.SaveSpecialKiboOptions(screenshot.IsChecked == true, stop.IsChecked == true)) dialog.DialogResult = true;
            else MessageBox.Show(dialog, ViewModel.SettingsError ?? "设置保存失败。", dialog.Title);
        };
        buttons.Children.Add(cancel);
        buttons.Children.Add(save);
        panel.Children.Add(buttons);
        dialog.ShowDialog();
    }
    private void OnRouteCombatSettings(object sender, RoutedEventArgs e)
    {
        var choices = new ComboBox { MinWidth = 230, Margin = new Thickness(0, 6, 0, 16) };
        var page = new StackPanel { Margin = new Thickness(20) };
        var dialog = new Window { Owner = this, Title = "路线战斗模板", Content = page,
            SizeToContent = SizeToContent.WidthAndHeight, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner };
        void Refresh(string? selected)
        {
            if (selected is not null) selected = Runtime.CombatTemplates.ResolveName(selected);
            choices.Items.Clear();
            choices.Items.Add($"跟随实时辅助（{ViewModel.CombatTemplateName}）");
            foreach (var name in Runtime.CombatTemplates.Names()) choices.Items.Add(name);
            if (selected is not null && !choices.Items.Contains(selected)) choices.Items.Add(selected);
            choices.SelectedIndex = selected is null ? 0 : choices.Items.IndexOf(selected);
        }
        Refresh(ViewModel.DraftCombatTemplateName);
        page.Children.Add(new TextBlock { Text = "战斗模板" });
        page.Children.Add(choices);
        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        var edit = new Button { Content = "编辑模板", Margin = new Thickness(0, 0, 8, 0) };
        edit.Click += (_, _) =>
        {
            var name = choices.SelectedIndex == 0 ? ViewModel.CombatTemplateName : (string)choices.SelectedItem;
            if (EditCombatTemplate(name, dialog) is { } saved)
                Refresh(choices.SelectedIndex == 0 && saved == name ? null : saved);
        };
        var apply = new Button { Content = "确定", IsDefault = true };
        apply.Click += (_, _) => dialog.DialogResult = true;
        actions.Children.Add(edit);
        actions.Children.Add(apply);
        page.Children.Add(actions);
        ThemePalette.Apply(dialog, ViewModel.EffectiveDarkMode);
        if (dialog.ShowDialog() == true)
            ViewModel.DraftCombatTemplateName = choices.SelectedIndex == 0 ? null : (string)choices.SelectedItem;
    }

    private void EditCombat(string? existing)
    {
        if (EditCombatTemplate(existing, this) is not { } name) return;
        ViewModel.CombatTemplateName = name;
        RefreshCombatList();
    }

    private static string? EditCombatTemplate(string? existing, Window owner)
    {
        try
        {
            var original = existing is null ? null : Runtime.CombatTemplates.Load(existing);
            var editor = new CombatTemplateWindow(original) { Owner = owner };
            if (editor.ShowDialog() == true && editor.Result is { } result)
            {
                Runtime.CombatTemplates.Save(result, overwrite: existing == result.Name);
                return result.Name;
            }
        }
        catch (Exception ex) { MessageBox.Show(owner, ex.Message, "战斗模板"); }
        return null;
    }
    private void OnCombatImport(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "战斗模板 (*.json)|*.json" };
        if (dialog.ShowDialog(this) != true) return;
        try { var value = Runtime.CombatTemplates.Read(dialog.FileName); Runtime.CombatTemplates.Save(value, false); ViewModel.CombatTemplateName = value.Name; RefreshCombatList(); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message,"导入战斗模板"); }
    }
    private void OnCombatExport(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog { Filter = "战斗模板 (*.json)|*.json", FileName = ViewModel.CombatTemplateName == Runtime.CombatTemplates.BuiltInName ? "默认战斗方案" : ViewModel.CombatTemplateName };
        if (dialog.ShowDialog(this) != true) return;
        try { Runtime.CombatTemplates.Export(ViewModel.CombatTemplateName,dialog.FileName); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message,"导出战斗模板"); }
    }
    private void OnStartRealtime(object sender, RoutedEventArgs e) => ViewModel.StartRealtime();
    private void OnOpenPickupAllowlist(object sender, RoutedEventArgs e)
    {
        var window = new PickupAllowlistWindow(ViewModel, (sender as Button)?.Tag as string) { Owner = this };
        ThemePalette.Apply(window, ViewModel.EffectiveDarkMode);
        window.ShowDialog();
    }
    private void OnNavigationObserve(object sender, RoutedEventArgs e) => ViewModel.StartNavigation(NavigationTestMode.Observe);
    private void OnNavigationTeleport(object sender, RoutedEventArgs e) => ViewModel.StartNavigation(NavigationTestMode.Teleport);
    private void OnNavigationMove(object sender, RoutedEventArgs e) => ViewModel.StartNavigation(NavigationTestMode.Move);
    private void OnUseObservedCoordinate(object sender, RoutedEventArgs e) => ViewModel.UseObservedCoordinate();
    private void OnAddDailyRoute(object sender, RoutedEventArgs e) => ViewModel.AddDailyRoute();
    private void OnRemoveDailyRoute(object sender, RoutedEventArgs e)
    { if (sender is FrameworkElement { DataContext: DailyRouteRow row }) ViewModel.RemoveDailyRoute(row.Index); }
    private void OnMoveDailyRoute(object sender, RoutedEventArgs e)
    { if (sender is FrameworkElement { DataContext: DailyRouteRow row, Tag: string direction }) ViewModel.MoveDailyRoute(row.Index, direction == "up" ? -1 : 1); }
    private void OnBeginRouteRecording(object sender, RoutedEventArgs e) => ViewModel.BeginRouteRecording();
    private async void OnCaptureRoutePoint(object sender, RoutedEventArgs e)
    {
        await ViewModel.CaptureRoutePointAsync();
        if (!_closing) Activate();
    }
    private async void OnRecordTeleport(object sender, RoutedEventArgs e)
    {
        if (!ViewModel.CanRecordTeleport) return;
        var picker = new RouteTeleportWindow { Owner = this, DataContext = ViewModel };
        ThemePalette.Apply(picker, ViewModel.EffectiveDarkMode);
        if (picker.ShowDialog() != true || ViewModel.SelectedTeleport is null) return;
        await ViewModel.CaptureRoutePointAsync(teleport: true);
        if (!_closing) Activate();
    }
    private async void OnCancelRouteRecording(object sender, RoutedEventArgs e) => await ViewModel.CancelRouteRecordingAsync();
    private void OnSaveRecordedRoute(object sender, RoutedEventArgs e) => ViewModel.SaveRecordedRoute((name, description) =>
    {
        var dialog = new RouteSaveWindow(name, description, ViewModel.SavedRoutes.Select(r => r.Name),
            ViewModel.SavedRoutes.Where(r => r.IsBuiltIn).Select(r => r.Name), ViewModel.EditingBuiltIn) { Owner = this };
        ThemePalette.Apply(dialog, ViewModel.EffectiveDarkMode);
        return dialog.ShowDialog() == true ? (dialog.RouteName, dialog.Description, dialog.Overwrite) : null;
    });
    private void OnOpenRouteDirectory(object sender, RoutedEventArgs e) => ViewModel.OpenRouteDirectory();
    private void OnEditRoute(object sender, RoutedEventArgs e) => ViewModel.EditSelectedRoute();
    private void OnAddQueue(object sender, RoutedEventArgs e) { if (ViewModel.SelectedRoute is { } item) ViewModel.RouteQueue.Add(item); }
    private void OnRemoveQueue(object sender, RoutedEventArgs e) { if (QueueList.SelectedIndex is var i && i >= 0) ViewModel.RouteQueue.RemoveAt(i); }
    private void OnRunQueue(object sender, RoutedEventArgs e) => ViewModel.RunQueue();
    private void OnRouteMountChoiceClosed(object? sender, EventArgs e)
    {
        var kind = TakeRouteChoice(sender);
        if (kind is null || !ViewModel.CanChangeDraft) return;
        if (kind is "flying" or "ground")
        {
            var slot = PromptRouteNumber("骑乘奇波", "骑乘栏位（1–8，从轮盘顶部顺时针编号）", "1", 1,
                text => int.TryParse(text, out var index) && index is >= 1 and <= 8);
            if (slot is not null) ViewModel.AddAction(new("mount", kind, int.Parse(slot)));
        }
        else if (kind == "dismount") ViewModel.AddAction(new(kind));
        else if (kind is "ascend" or "descend") AddTimedRouteStep(kind, kind == "ascend" ? "飞行上升" : "飞行下降", 180, "1");
    }
    private void OnRouteCharacterChoiceClosed(object? sender, EventArgs e)
    {
        var kind = TakeRouteChoice(sender);
        if (kind is null || !ViewModel.CanChangeDraft) return;
        if (kind is "1" or "2" or "3") ViewModel.AddAction(new("switch", Slot: kind[0] - '0'));
        else if (kind is "Q" or "E" or "R") ViewModel.AddAction(new("skill", Key: kind));
        else if (kind == "attack") ViewModel.AddAction(new(kind));
        else if (kind == RouteDefinition.SweepAction) ViewModel.AddAction(new(kind));
        else if (kind == "wait") AddTimedRouteStep(kind, "原地等待", RouteDefinition.WaitLimitSeconds, "60");
    }

    private static string? TakeRouteChoice(object? sender)
    {
        if (sender is not ComboBox { SelectedItem: ComboBoxItem { Tag: string choice } } picker) return null;
        picker.SelectedIndex = 0;
        return choice;
    }

    private void AddTimedRouteStep(string kind, string title, double longest, string initial)
    {
        var value = PromptRouteNumber(title, $"持续秒数（大于 0，最多 {longest:g} 秒）", initial, 8,
            text => double.TryParse(text, out var seconds) && seconds > 0 && seconds <= longest);
        if (value is null) return;
        var seconds = double.Parse(value);
        ViewModel.AddAction(new(kind, Seconds: kind == "wait" ? Math.Max(.1, Math.Round(seconds, 1)) : seconds));
    }
    /// <summary>定位调参页的「保存」：把页面上的值写进 nav-tuning.json（失败原因会显示在页面上）。</summary>
    private void OnSaveNavTuning(object sender, RoutedEventArgs e) => ViewModel?.SaveNavTuning();

    /// <summary>从本地 zip 安装定位模型包（GitHub 连不上时的备选）。</summary>
    private async void OnInstallLocateModelPackFromFile(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择 locate-model-pack.zip",
            Filter = "定位模型包 (*.zip)|*.zip",
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            await ViewModel.InstallModelPackFromFileAsync(dialog.FileName);
        }
        catch (Exception ex)
        {
            ViewModel.ReportLocateModelPackError(ex.Message);
        }
    }

    /// <summary>下载可选的定位模型包（GitHub Release 附件）；进度和状态都显示在「定位调参」页。</summary>
    private async void OnDownloadLocateModelPack(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;
        try
        {
            await ViewModel.DownloadModelPackAsync();
        }
        catch (Exception ex)
        {
            ViewModel.ReportLocateModelPackError(ex.Message);
        }
    }

    /// <summary>暂停/继续模型包下载（暂停保留断点，继续走 Range 续传）。</summary>
    private void OnPauseLocateModelPack(object sender, RoutedEventArgs e)
    {
        ViewModel?.TogglePauseModelPack();
    }

    /// <summary>打开模型包目录（不存在就先建）。</summary>
    private void OnOpenLocateModelPackFolder(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;
        try
        {
            var dir = ViewModel.EnsureModelPackDirectory();
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = dir,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            ViewModel.ReportLocateModelPackError(ex.Message);
        }
    }

    /// <summary>下载 AI 视觉模型（唯一需要下载的东西；高度场/特征边已内置）。</summary>
    private async void OnDownloadAiModel(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;
        try { await ViewModel.DownloadAiModelAsync(); }
        catch (Exception ex) { ViewModel.ReportAiModelError(ex.Message); }
    }

    private void OnPauseAiModel(object sender, RoutedEventArgs e) => ViewModel?.TogglePauseAiModel();

    private void OnOpenAiModelFolder(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;
        try
        {
            var dir = ViewModel.EnsureAiModelDirectory();
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = dir, UseShellExecute = true });
        }
        catch (Exception ex) { ViewModel.ReportAiModelError(ex.Message); }
    }

    private async void OnInstallAiModelFromFile(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择 AI 模型包 zip（ai-locate-model.zip）",
            Filter = "AI 模型包 (*.zip)|*.zip",
        };
        if (dialog.ShowDialog(this) != true) return;
        try { await ViewModel.InstallAiModelFromFileAsync(dialog.FileName); }
        catch (Exception ex) { ViewModel.ReportAiModelError(ex.Message); }
    }

    /// <summary>把用户选的 .onnx 装进当前所选的帧间特征模型档位（XFeat / SuperPoint / LoFTR / DINOv2）。</summary>
    private async void OnInstallFeatureModel(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择帧间特征模型（.onnx）",
            Filter = "ONNX 模型 (*.onnx)|*.onnx",
        };
        if (dialog.ShowDialog(this) != true) return;
        try { await ViewModel.InstallFeatureModelAsync(dialog.FileName); }
        catch (Exception ex) { ViewModel.ReportAiModelError(ex.Message); }
    }

    private async void OnInstallDepthVitl(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择 depth_anything_v2_vitl_quantized.onnx",
            Filter = "ONNX 模型 (*.onnx)|*.onnx",
        };
        if (dialog.ShowDialog(this) != true) return;
        try { await ViewModel.InstallDepthVitlAsync(dialog.FileName); }
        catch (Exception ex) { ViewModel.ReportAiModelError(ex.Message); }
    }

    /// <summary>
    /// 打开/关闭 3D 地图浮窗。窗口是**本进程**里的 WPF 窗口，主程序退出它自然一起消失，
    /// 不需要额外看护进程；开关状态落盘，下次启动按保存的偏好恢复。
    /// </summary>
    private void SetMap3DOpen(bool open)
    {
        if (open)
        {
            if (_map3D is { IsLoaded: true }) { _map3D.Activate(); return; }
            _map3D = new Map3DWindow();
            _map3D.Closed += (_, _) => { _map3D = null; ViewModel.Overlay3DOpen = false; };
            _map3D.Show();
            // 打开浮窗就顺手挂只读观察循环，否则地图只能显示预览占位位姿
            Map3DWindow.AutoObserve = ViewModel.EnsureNavigationObserve;
            ViewModel.EnsureNavigationObserve();
            return;
        }
        _map3D?.Close();
        _map3D = null;
    }

    /// <summary>启动时按调参文件恢复 3D 浮窗（默认关闭，所以多数情况这里什么都不做）。</summary>
    private void RestoreMap3D()
    {
        if (!Runtime.NavigationTuning.Current.Overlay3DOpen) return;
        SetMap3DOpen(true);
    }

    private void OnRunKiboFarm(object sender, RoutedEventArgs e)
    {
        if (ViewModel.CanRunKiboFarm && new KiboFarmStartWindow(this, ViewModel.EffectiveDarkMode).ShowDialog() == true)
            ViewModel.RunKiboFarm();
    }
    private void OnStopKiboFarm(object sender, RoutedEventArgs e) => ViewModel.StopKiboFarm();
    private void OnRunRoute(object sender, RoutedEventArgs e) => ViewModel.RunSelectedRoute(route =>
        new RouteRunWindow(this, ViewModel.EffectiveDarkMode, route).ShowDialog() == true);
    private async void OnTestRoutePoints(object sender, RoutedEventArgs e) => await ViewModel.TestDraftAsync(route =>
        new RouteRunWindow(this, ViewModel.EffectiveDarkMode, route).ShowDialog() == true);
    private Task? _routeImportOperation;
    private void OnRouteImportMenu(object sender, RoutedEventArgs e)
    {
        if (ViewModel.CancelRouteImport()) return;
        var button = (Button)sender;
        button.ContextMenu.PlacementTarget = button;
        button.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        button.ContextMenu.IsOpen = true;
    }
    private async void OnImportRoute(object sender, RoutedEventArgs e)
    {
        if (!ViewModel.CanBeginRoute) return;
        var dialog = new OpenFileDialog { Title = "选择路线文件", Filter = "路线 JSON (*.json)|*.json", Multiselect = true };
        if (dialog.ShowDialog(this) == true) await (_routeImportOperation = ViewModel.ImportRoutesAsync(dialog.FileNames));
    }
    private async void OnImportRouteFolder(object sender, RoutedEventArgs e)
    {
        if (!ViewModel.CanBeginRoute) return;
        var dialog = new OpenFolderDialog { Title = "选择路线文件夹（包含子文件夹）" };
        if (dialog.ShowDialog(this) == true) await (_routeImportOperation = ViewModel.ImportRouteFolderAsync(dialog.FolderName));
    }
    private void OnExportRoute(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedRoute is not { } route) return;
        var dialog = new SaveFileDialog { Title = "导出路线", Filter = "路线 JSON (*.json)|*.json", FileName = System.IO.Path.GetFileName(route.Path), DefaultExt = ".json" };
        if (dialog.ShowDialog(this) == true) ViewModel.ExportSelectedRoute(dialog.FileName);
    }
    private void OnDeleteRoute(object sender, RoutedEventArgs e) =>
        ViewModel.DeleteSelectedRoute(route => MessageBox.Show(this,
            $"确定删除本地路线“{route.Name}”？\n{System.IO.Path.GetFileName(route.Path)}\n\n一条龙中引用这条路线的项目也会移除。",
            "删除路线", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes);
    private void OnNavigate(object sender, RoutedEventArgs e)
    {
        if (_navigating || _closing || sender is not FrameworkElement { Tag: string page }) return;
        ViewModel.CommitHotkeyEdit();
        _navigating = true;
        try
        {
            ViewModel.Navigate(page);
        }
        finally { _navigating = false; }
    }
    private void OnChooseGameExecutable(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择游戏启动器", Filter = "启动器 (*.exe)|*.exe", CheckFileExists = true,
            Multiselect = false, FileName = ViewModel.GameExecutablePath
        };
        if (dialog.ShowDialog(this) == true) ViewModel.GameExecutablePath = dialog.FileName;
    }
    private async void OnCancelTask(object sender, RoutedEventArgs e) => await ViewModel.StopTaskAsync();
    public async Task TogglePauseFromHotkeyAsync()
    {
        if (_closing || IsCapturingHotkey || ViewModel.IsRestarting) return;
        if (await ViewModel.TogglePauseAsync() == PauseToggleResult.None && !ViewModel.CanStopTask)
            _showHotkeyMessage("当前无暂停中任务");
    }
    public void ShowHotkeyFailure(string message)
    {
        if (!_closing && !ViewModel.IsRestarting) _showHotkeyMessage(message);
    }
    private void OnHotkeyFocusChanged(object sender, KeyboardFocusChangedEventArgs e)
    {
        // GotKeyboardFocus must suspend registration before the next key is pressed. Lost focus settles after routing.
        if (e.RoutedEvent == Keyboard.GotKeyboardFocusEvent) UpdateHotkeyCapture();
        else
        {
            ViewModel.CommitHotkeyEdit();
            Dispatcher.BeginInvoke(UpdateHotkeyCapture, DispatcherPriority.Input);
        }
    }
    private void OnWindowMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!IsCapturingHotkey) return;
        for (var element = e.OriginalSource as DependencyObject; element is not null;
            element = element is Visual ? VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element))
            if (element == PauseHotkeyBox || element == StopHotkeyBox) return;
        ViewModel.CommitHotkeyEdit();
        Keyboard.ClearFocus();
        SetHotkeyCapture(false);
    }
    private void UpdateHotkeyCapture() => SetHotkeyCapture(!_closing && IsActive && ViewModel.IsSettingsPage
        && (PauseHotkeyBox.IsKeyboardFocusWithin || StopHotkeyBox.IsKeyboardFocusWithin));
    private void SetHotkeyCapture(bool capturing)
    {
        if (capturing == IsCapturingHotkey) return;
        IsCapturingHotkey = capturing;
        HotkeyCaptureChanged?.Invoke(capturing);
    }
    private void OnHotkeyKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox { Tag: string target }) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var modifiers = Keyboard.Modifiers;
        e.Handled = true;
        if (e.IsRepeat) return;
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift) return;
        uint flags = 0;
        if ((modifiers & ModifierKeys.Control) != 0) flags |= HotkeyBinding.Control;
        if ((modifiers & ModifierKeys.Alt) != 0) flags |= HotkeyBinding.Alt;
        if ((modifiers & ModifierKeys.Shift) != 0) flags |= HotkeyBinding.Shift;
        if ((modifiers & ModifierKeys.Windows) != 0 || key is Key.LWin or Key.RWin) flags |= 8;
        if (HotkeyBinding.TryFromVirtualKey(flags, (uint)KeyInterop.VirtualKeyFromKey(key), out var binding, out var error))
            ViewModel.RecordHotkey(target == "pause", binding.Text);
        else ViewModel.ShowHotkeyValidationError(error!);
    }
    private void OnOpenLogs(object sender, RoutedEventArgs e) => ViewModel.OpenLogs();
    private void OnRestartElevated(object sender, RoutedEventArgs e) => ViewModel.RestartElevated();

    private void OnDailyDragStart(object sender, MouseButtonEventArgs e)
    {
        _dailyDragStart = e.GetPosition(this);
        _dailyDragId = (sender as FrameworkElement)?.DataContext is DailyTaskOption row ? row.Id : null;
        _dailyDragTile = null;
        for (var parent = sender as DependencyObject; parent is not null; parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is not Border { Name: "DailyTaskTile" } tile) continue;
            _dailyDragTile = tile;
            _dailyDragOffset = e.GetPosition(tile);
            break;
        }
    }

    private void OnDailyDragMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) { _dailyDragId = null; _dailyDragTile = null; return; }
        if (_dailyDragId is null || sender is not DependencyObject source) return;
        var position = e.GetPosition(this);
        if (Math.Abs(position.X - _dailyDragStart.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(position.Y - _dailyDragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        try
        {
            if (_dailyDragTile is { } tile)
                ShowDailyDragPreview(tile, _dailyDragOffset, e.GetPosition(DailyDragSurface));
            DragDrop.DoDragDrop(source, new DataObject(DailyDragFormat, _dailyDragId), DragDropEffects.Move);
        }
        finally
        {
            _dailyDragId = null;
            _dailyDragTile = null;
            ClearDailyDragPreview();
            ClearDailyDrop();
        }
    }

    private void ShowDailyDragPreview(Border tile, Point grabPoint, Point pointer)
    {
        if (tile.ActualWidth <= 0 || tile.ActualHeight <= 0) return;
        var size = new Size(tile.ActualWidth, tile.ActualHeight);
        var dpi = VisualTreeHelper.GetDpi(tile);
        var bounds = new Rect(size);
        // Collapsed settings can retain larger descendant bounds; capture the current card in local DIP coordinates.
        var brush = new VisualBrush(tile)
        {
            ViewboxUnits = BrushMappingMode.Absolute,
            Viewbox = bounds,
            ViewportUnits = BrushMappingMode.Absolute,
            Viewport = bounds,
            Stretch = Stretch.None
        };
        var drawing = new DrawingVisual();
        using (var context = drawing.RenderOpen())
            context.DrawRectangle(brush, null, bounds);
        // Capture once in the source DPI; pointer positions stay in WPF device-independent units.
        var snapshot = new RenderTargetBitmap((int)Math.Ceiling(size.Width * dpi.DpiScaleX),
            (int)Math.Ceiling(size.Height * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        snapshot.Render(drawing);
        snapshot.Freeze();
        _dailyDragOffset = grabPoint;
        DailyDragImage.Source = snapshot;
        DailyDragImage.Width = size.Width;
        DailyDragImage.Height = size.Height;
        MoveDailyDragPreview(pointer);
    }

    private void MoveDailyDragPreview(Point pointer)
    {
        Canvas.SetLeft(DailyDragImage, pointer.X - _dailyDragOffset.X);
        Canvas.SetTop(DailyDragImage, pointer.Y - _dailyDragOffset.Y);
        DailyDragOverlay.Visibility = Visibility.Visible;
    }

    private void OnDailyPreviewDragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DailyDragFormat)) return;
        // Only a sortable row's bubbling handler may authorize a move; fixed rows and blank space cannot.
        e.Effects = DragDropEffects.None;
        if (DailyDragImage.Source is not null && e.Data.GetData(DailyDragFormat) as string == _dailyDragId)
            MoveDailyDragPreview(e.GetPosition(DailyDragSurface));
    }

    private void OnDailyPreviewDragLeave(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DailyDragFormat)) return;
        DailyDragOverlay.Visibility = Visibility.Collapsed;
        ClearDailyDrop();
    }

    private void OnDailyDragOutside(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DailyDragFormat)) return;
        e.Effects = DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDailyPreviewDrop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DailyDragFormat)) return;
        e.Effects = DragDropEffects.None;
        ClearDailyDragPreview();
        ClearDailyDrop();
    }

    private void OnDailyQueryContinueDrag(object sender, QueryContinueDragEventArgs e)
    {
        if (!e.EscapePressed && e.KeyStates.HasFlag(DragDropKeyStates.LeftMouseButton)) return;
        ClearDailyDragPreview();
        ClearDailyDrop();
    }

    private void ClearDailyDragPreview()
    {
        DailyDragOverlay.Visibility = Visibility.Collapsed;
        DailyDragImage.Source = null;
    }

    private void OnDailyDragOver(object sender, DragEventArgs e)
    {
        var source = e.Data.GetData(DailyDragFormat) as string;
        var accepts = source is not null && ViewModel.OrderedDailyTasks.Any(x => x.Id == source);
        e.Effects = accepts ? DragDropEffects.Move : DragDropEffects.None;
        ClearDailyDrop();
        if (sender is Border border && accepts)
        {
            var after = e.GetPosition(border).Y >= border.ActualHeight / 2;
            DropIndicator(border, after ? "DropAfter" : "DropBefore").Visibility = Visibility.Visible;
            _dailyDropTarget = border;
        }
        e.Handled = true;
    }

    private static Border DropIndicator(Border row, string name)
        => ((Grid)row.Child).Children.OfType<Border>().Single(x => x.Name == name);

    private void OnDailyDragLeave(object sender, DragEventArgs e) => ClearDailyDrop();
    private void ClearDailyDrop()
    {
        if (_dailyDropTarget is null) return;
        DropIndicator(_dailyDropTarget, "DropBefore").Visibility = Visibility.Collapsed;
        DropIndicator(_dailyDropTarget, "DropAfter").Visibility = Visibility.Collapsed;
        _dailyDropTarget = null;
    }
    private void OnDailyDrop(object sender, DragEventArgs e)
    {
        ClearDailyDrop();
        if (sender is Border { DataContext: DailyTaskOption row } border
            && e.Data.GetData(DailyDragFormat) is string source
            && ViewModel.OrderedDailyTasks.Any(x => x.Id == source))
        {
            ViewModel.MoveDailyTask(source, row.Id, e.GetPosition(border).Y >= border.ActualHeight / 2);
            e.Effects = DragDropEffects.Move;
        }
        e.Handled = true;
    }

    private void OnChangeMascotPose(object sender, RoutedEventArgs e)
    {
        var grayStart = GreenMascotRounds * MascotPoses.Length;
        _mascotStep++;
        if (_mascotStep >= grayStart + MascotPoses.Length) _mascotStep = grayStart;
        var gray = _mascotStep >= grayStart;
        var pose = MascotPoses[_mascotStep % MascotPoses.Length];
        var file = gray ? pose.GrayFile : pose.File;
        var mascot = gray ? "灰叶菜鸡" : "菜鸡";
        MascotImage.Source = new BitmapImage(new Uri($"/AzurAssistant;component/assets/branding/{file}", UriKind.Relative));
        AutomationProperties.SetName(MascotButton, $"{mascot}：{pose.Label}，点击切换动作");
        var bounce = new DoubleAnimation(0.92, 1, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        };
        MascotScale.BeginAnimation(ScaleTransform.ScaleXProperty, bounce);
        MascotScale.BeginAnimation(ScaleTransform.ScaleYProperty, bounce);
    }

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_closedCleanly) return;
        e.Cancel = true;
        if (_closing) return;
        ViewModel.CommitHotkeyEdit();
        _closing = true;
        RefreshRoutePointWindow();
        ViewModel.CancelRouteImport();
        _updateCancellation?.Cancel();
        ClearDailyDragPreview();
        ClearDailyDrop();
        IsEnabled = false;
        _refresh.Stop();
        _gameStatus?.Dispose();
        DisposeTray();
        if (_routeImportOperation is { IsCompleted: false } import) await import;
        if (_updateOperation is { IsCompleted: false } operation) await operation;
        await ViewModel.StopAsync();
        _closedCleanly = true;
        // A stopped session may complete synchronously; never reenter Window.Close from its Closing event.
        _ = Dispatcher.BeginInvoke(Close);
    }
}

/// <summary>A mixed selection is completed on the next click or keyboard toggle.</summary>
public sealed class SelectAllCheckBox : CheckBox
{
    protected override void OnToggle() => SetCurrentValue(IsCheckedProperty, IsChecked != true);
}
