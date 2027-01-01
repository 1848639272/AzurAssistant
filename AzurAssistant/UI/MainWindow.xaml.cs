using System.ComponentModel;
using System.Diagnostics;
using System.IO;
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
    internal Action? ManagedStart { get; set; }
    internal Func<bool>? ManagedClose { get; set; }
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

    public MainWindow(MainViewModel viewModel, Action<string>? showHotkeyMessage = null)
    {
        InitializeComponent();
        DataContext = ViewModel = viewModel;
        void UpdatePreviewVisibility() => ViewModel.SetPreviewWindowVisible(IsVisible && WindowState != WindowState.Minimized);
        IsVisibleChanged += (_, _) => UpdatePreviewVisibility();
        StateChanged += (_, _) => UpdatePreviewVisibility();
        UpdatePreviewVisibility();
        ViewModel.ConfirmLoginStartup = () => AssistantDialog.Show(this,
            "是否开启开机自启动？当前账户登录 Windows 后，蔚蓝助手将以管理员权限自动启动，无需再次确认。",
            "蔚蓝助手 · 开机自启动", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No, affirmative: "确认开启") == MessageBoxResult.Yes;
        ThemePalette.Apply(this, ViewModel.EffectiveDarkMode);
        ViewModel.ThemeChanged += dark =>
        {
            ThemePalette.Apply(this, dark);
            if (_routePointWindow is { } pane) ThemePalette.Apply(pane, dark);
        };
        InitializeRoutePointWindow();
        InitializeRoutePreview();
        QueueList.Reordered += (from, to) =>
        {
            if (!ViewModel.CanBeginRoute) return;
            ViewModel.RouteQueue.Move(from, to);
            QueueList.SelectedIndex = to;
        };
        _showHotkeyMessage = showHotkeyMessage ?? (message => AssistantDialog.Show(this, message, "蔚蓝助手",
            MessageBoxButton.OK, MessageBoxImage.Information));
        Activated += (_, _) => UpdateHotkeyCapture();
        Deactivated += (_, _) => { ViewModel.CommitHotkeyEdit(); SetHotkeyCapture(false); };
        _refresh = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Background,
            (_, _) => RefreshPresentation(), Dispatcher);
    }

    private void RefreshPresentation()
    {
        ViewModel.RefreshPresentation();
        _gameStatus?.Refresh(DateTimeOffset.UtcNow);
    }

    // 保留本次任务的日志、预览、停止和热键，禁止并行启动或打开交互式设置。
    internal void PrepareManagedDaily()
    {
        Title += " · 托管一条龙";
        NavigationRail.IsEnabled = ConnectionActions.IsEnabled = FeaturePages.IsEnabled = false;
        ElevateButton.IsEnabled = ExportDiagnosticsButton.IsEnabled = false;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_startupHandled) return;
        _startupHandled = true;
        if (ManagedStart is { } start)
        {
            _refresh.Start();
            start();
            return;
        }
        _refresh.Start();
        var firstInstall = ShowFirstInstallNotice();
        if (_requestBorderAccessOnLoad) await RequestCaptureBorderPermissionAsync();
        if (_closing || _closedCleanly) return;
        if (_updateLaunched || ViewModel.RestartRequested) return;
        ViewModel.Initialize();
        await RestoreDownloadedUpdateAsync();
        if (!firstInstall && !_closing && !ViewModel.RestartRequested) await CheckUpdatesAsync(automatic: true);
    }
    private void OnAddTaskGroup(object sender, RoutedEventArgs e)
    {
        AssistantDialog.Input(this, "新增任务组", "请输入任务组名称，最多 6 个汉字或 10 个英文字母。", "", 64,
            "创建任务组", name => name.Length == 0 ? "请填写任务组名称。" : ViewModel.SwitchTaskGroup(name, create: true));
    }
    private void OnDeleteTaskGroup(object sender, RoutedEventArgs e)
    {
        if (AssistantDialog.Show(this, $"删除任务组“{ViewModel.ActiveTaskGroup}”？", "任务组", MessageBoxButton.YesNo, affirmative: "确认删除", danger: true) == MessageBoxResult.Yes
            && ViewModel.SwitchTaskGroup(AssistantSettings.DefaultTaskGroup, removeCurrent: true) is { } error)
            AssistantDialog.Show(this, error, "任务组");
    }
    private void OnDailyRotation(object sender, RoutedEventArgs e) => EditAccounts(false);
    private void OnBindJourneyAccount(object sender, RoutedEventArgs e) => EditAccounts(true);

    private void EditAccounts(bool manage)
    {
        if (!ViewModel.CanConfigure || !ViewModel.ShowDailyRotation) return;
        try
        {
            var dialog = new DailyRotationWindow(ViewModel.RotationSettings, ViewModel.SaveDailyRotation, manage) { Owner = this };
            ThemePalette.Apply(dialog, ViewModel.EffectiveDarkMode);
            dialog.ShowDialog();
        }
        catch (Exception ex) { AssistantDialog.Show(this, ex.Message, "多账号轮换", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }
    private void OnClearJourneyAccount(object sender, RoutedEventArgs e)
    {
        if (AssistantDialog.Show(this, "解除后，定时及单组托管也将使用当前登录账号。已保存的轮换方案不变。确认解除？", "解除旧绑定",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No, affirmative: "解除旧绑定") == MessageBoxResult.Yes
            && ViewModel.ClearLegacyAccount() is { } error)
            AssistantDialog.Show(this, error, "解除旧绑定");
    }
    private void OnConnect(object sender, RoutedEventArgs e) => ViewModel.Connect();
    private async void OnStop(object sender, RoutedEventArgs e) => await ViewModel.StopAsync();
    private void OnStartDaily(object sender, RoutedEventArgs e) {
        if (ViewModel.EmptyDailyRouteQueue)
        {
            AssistantDialog.Show(this, "自定义路线尚未添加任何路线。请添加路线或取消勾选自定义路线。", "无法开始一条龙", MessageBoxButton.OK, MessageBoxImage.Information);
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
        CombatTemplateBox.ItemsSource = Runtime.CombatLibrary.Names();
        CombatTemplateBox.SelectedItem = selected;
    }
    private void OnCombatListLoaded(object sender, RoutedEventArgs e) => RefreshCombatList();
    private void OnCombatListOpened(object sender, EventArgs e) => RefreshCombatList();
    private void OnCombatSelection(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded && CombatTemplateBox.SelectedItem is string name) ViewModel.CombatTemplateName = name;
    }
    private void OnCombatCreate(object sender, RoutedEventArgs e) => EditCombat(null);
    private void OnCombatAdvanced(object sender, RoutedEventArgs e)
    {
        try
        {
            var selected = ViewModel.CombatTemplateName;
            var value = CombatStrategyFiles.Exists(selected) ? CombatStrategyFiles.Load(selected) : null;
            if (OpenStrategy(this, value) is not { } name) return;
            ViewModel.CombatTemplateName = name;
            RefreshCombatList();
        }
        catch (Exception ex) { AssistantDialog.Show(this, ex.Message, "高级战斗策略"); }
    }

    private static string? OpenStrategy(Window owner, CombatStrategy? strategy, bool copy = false)
    {
        var editor = new CombatStrategyWindow(strategy, copy) { Owner = owner };
        if ((owner as MainWindow ?? owner.Owner as MainWindow) is { } main)
            editor.ApplyTheme(main.ViewModel.EffectiveDarkMode);
        return editor.ShowDialog() == true ? editor.SavedName : null;
    }

    private void OnCombatEdit(object sender, RoutedEventArgs e) => EditCombat(ViewModel.CombatTemplateName);
    private void OnCombatDelete(object sender, RoutedEventArgs e)
    {
        try
        {
            var names = CombatLibrary.CustomNames();
            if (names.Length == 0)
            {
                AssistantDialog.Show(this, "当前没有自定义战斗模板。", "删除战斗模板");
                return;
            }

            var page = new StackPanel { Width = 340, Margin = new Thickness(20) };
            var dialog = new Window
            {
                Owner = this, Title = "删除战斗模板", Content = page, SizeToContent = SizeToContent.WidthAndHeight,
                ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false
            };
            AssistantDialog.Theme(dialog, this);
            page.Children.Add(AssistantDialog.Heading(dialog.Title));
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
                if (ViewModel.TryDeleteCombatTemplate(name, () => AssistantDialog.Show(dialog,
                    $"确定删除自定义战斗模板「{name}」？此操作无法撤销。",
                    dialog.Title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No, affirmative: "确认删除", danger: true) == MessageBoxResult.Yes,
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
            actions.Children.Add(AssistantDialog.Primary(remove, danger: true));
            page.Children.Add(actions);
            ThemePalette.Apply(dialog, ViewModel.EffectiveDarkMode);
            if (dialog.ShowDialog() == true) RefreshCombatList();
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            AssistantDialog.Show(this, "无法读取自定义战斗模板。" + ex.Message, "删除战斗模板");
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
        string? result = null;
        AssistantDialog.Input(this, title, label, initial, maxLength, "确定", text =>
        {
            if (!valid(text)) return "请输入范围内的数值。";
            result = text;
            return null;
        }, valid);
        return result;
    }
    private void OnRouteEggSettings(object sender, RoutedEventArgs e)
    {
        var eggs = new CheckBox { Content = "允许记录路线标记的蛋", IsChecked = ViewModel.RecordRouteEggs, Margin = new Thickness(0, 10, 0, 0) };
        eggs.SetResourceReference(StyleProperty, "FeatureOption");
        AssistantDialog.Create(this, "神秘的蛋设置", "适用于已开启标记神秘的蛋的路线。", eggs, "保存", true, false,
            () => ViewModel.SaveRouteEggOptions(eggs.IsChecked == true) ? null : ViewModel.SettingsError ?? "设置保存失败。").ShowDialog();
    }

    private void OnSpecialKiboSettings(object sender, RoutedEventArgs e)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        var screenshot = new CheckBox { Content = "发现时保存截图", IsChecked = ViewModel.ScreenshotOnSpecialKibo };
        screenshot.SetResourceReference(StyleProperty, "FeatureOption");
        panel.Children.Add(screenshot);
        panel.Children.Add(new TextBlock { Text = "发现后的操作", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 14, 0, 4) });
        var nearBoss = new CheckBox { Content = "允许捕捉首领附近 50 米内的特殊奇波", IsChecked = ViewModel.AllowCaptureNearBoss, Margin = new Thickness(0, 8, 0, 0) };
        nearBoss.SetResourceReference(StyleProperty, "FeatureOption");
        var hint = new TextBlock { MaxWidth = 370, TextWrapping = TextWrapping.Wrap, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 10, 0, 0) };
        var mode = ViewModel.SpecialKiboMode;
        void Select(SpecialKiboAction action)
        {
            mode = action;
            nearBoss.Visibility = action == SpecialKiboAction.Capture ? Visibility.Visible : Visibility.Collapsed;
            hint.Text = action switch
            {
                SpecialKiboAction.Pause => $"暂停时可以手动操作。回到大世界后按 {ViewModel.EffectivePauseHotkey} 继续，助手将复核坐骑并重新定位。",
                SpecialKiboAction.Stop => "结束当前任务，不会自动继续跑图。",
                SpecialKiboAction.Capture => "自动捕捉会消耗金色星结卡。请将银边金色星结卡放在当前页或下一页。已内置新芽山谷和弗利斯城邦的地形数据。",
                _ => "沿原路线继续，不会停下或消耗星结卡。"
            };
        }
        void Choice(SpecialKiboAction action, string label)
        {
            var radio = new RadioButton { Content = label, IsChecked = mode == action, Padding = new Thickness(5, 0, 0, 0),
                Margin = new Thickness(0, 6, 0, 6), VerticalContentAlignment = VerticalAlignment.Center };
            radio.SetResourceReference(ForegroundProperty, "Ink");
            radio.Checked += (_, _) => Select(action);
            panel.Children.Add(radio);
        }
        Choice(SpecialKiboAction.Continue, "继续跑图");
        Choice(SpecialKiboAction.Pause, "暂停，等待手动继续");
        Choice(SpecialKiboAction.Stop, "停止任务");
        Choice(SpecialKiboAction.Capture, "自动捕捉并返航");
        panel.Children.Add(nearBoss);
        panel.Children.Add(hint);
        Select(mode);
        AssistantDialog.Create(this, "扫描特殊奇波", "路线与一条龙共用，仅对已开启扫描的路线生效。", panel, "保存", true, false,
            () => ViewModel.SaveSpecialKiboOptions(screenshot.IsChecked == true, mode, nearBoss.IsChecked == true)
                ? null : ViewModel.SettingsError ?? "设置保存失败。").ShowDialog();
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
            foreach (var name in Runtime.CombatLibrary.Names()) choices.Items.Add(name);
            if (selected is not null && !choices.Items.Contains(selected)) choices.Items.Add(selected);
            choices.SelectedIndex = selected is null ? 0 : choices.Items.IndexOf(selected);
        }
        Refresh(ViewModel.DraftCombatTemplateName);
        AssistantDialog.Theme(dialog, this);
        page.MinWidth = 330;
        page.Children.Add(AssistantDialog.Heading(dialog.Title));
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
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        actions.Children.Add(AssistantDialog.Primary(apply));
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
            var original = existing is null ? null : CombatLibrary.Resolve(existing);
            if (original?.Strategy is { } strategy) return OpenStrategy(owner, strategy);
            var editor = new CombatTemplateWindow(original) { Owner = owner };
            AssistantDialog.Theme(editor, owner);
            if (editor.ShowDialog() == true && editor.Result is { } result)
            {
                if (editor.ConvertToStrategy)
                {
                    string copyName = result.Name[..Math.Min(43, result.Name.Length)] + " 高级";
                    return OpenStrategy(owner, CombatStrategyFiles.FromLegacy(result, copyName), true);
                }
                Runtime.CombatTemplates.Save(result, overwrite: existing == result.Name);
                return result.Name;
            }
        }
        catch (Exception ex) { AssistantDialog.Show(owner, ex.Message, "战斗模板"); }
        return null;
    }
    private void OnCombatImport(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "战斗模板 (*.json)|*.json" };
        if (dialog.ShowDialog(this) != true) return;
        try { ViewModel.CombatTemplateName = Runtime.CombatLibrary.Import(dialog.FileName); RefreshCombatList(); }
        catch (Exception ex) { AssistantDialog.Show(this, ex.Message,"导入战斗模板"); }
    }
    private void OnCombatExport(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog { Filter = "战斗模板 (*.json)|*.json", FileName = ViewModel.CombatTemplateName == Runtime.CombatTemplates.BuiltInName ? "默认战斗方案" : ViewModel.CombatTemplateName };
        if (dialog.ShowDialog(this) != true) return;
        try { Runtime.CombatLibrary.Export(ViewModel.CombatTemplateName,dialog.FileName); }
        catch (Exception ex) { AssistantDialog.Show(this, ex.Message,"导出战斗模板"); }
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
    private void OnResumeRoute(object sender, RoutedEventArgs e) => ViewModel.RunResume(route =>
        new RouteRunWindow(this, ViewModel.EffectiveDarkMode, route).ShowDialog() == true);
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
        else if (kind is "attack" or RouteDefinition.HeavyAttackAction or RouteDefinition.SweepAction) ViewModel.AddAction(new(kind));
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
    private void OnRunKiboFarm(object sender, RoutedEventArgs e)
    {
        if (ViewModel.CanRunKiboFarm && new KiboFarmStartWindow(this, ViewModel.EffectiveDarkMode).ShowDialog() == true)
            ViewModel.RunKiboFarm();
    }
    private void OnStopKiboFarm(object sender, RoutedEventArgs e) => ViewModel.StopKiboFarm();
    private async void OnPauseBoss(object sender, RoutedEventArgs e)
    {
        if (ViewModel.BossRunning) await ViewModel.TogglePauseAsync();
    }

    private void OnBossTemplatesLoaded(object sender, EventArgs e)
    {
        BossCombatBox.ItemsSource = Runtime.CombatLibrary.Names();
        BossCombatBox.SelectedItem = ViewModel.BossTemplate;
    }

    private void OnBossTemplateChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded && BossCombatBox.SelectedItem is string name) ViewModel.BossTemplate = name;
    }

    private bool ConfirmBossStart() => ViewModel.BossFarmWalkOnly ||
        AssistantDialog.Show(this, "将自动传送并战斗，可能消耗当日挑战次数。确认开始吗？", "每日 Boss 速刷",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No, affirmative: "开始速刷") == MessageBoxResult.Yes;

    private void OnRunBossFarm(object sender, RoutedEventArgs e)
    {
        if (!ConfirmBossStart()) return;
        ViewModel.RunBossFarm();
        if (ViewModel.BossStartRejected is { Length: > 0 } reason)
            AssistantDialog.Show(this, reason, "每日 Boss 速刷", MessageBoxButton.OK, MessageBoxImage.Warning);
    }
    private void OnStopBossFarm(object sender, RoutedEventArgs e) => ViewModel.StopBossFarm();
    private void OnRecordBossSpot(object sender, RoutedEventArgs e) => ViewModel.RecordBossSpot();
    private void OnTestBossWalk(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string id } && id.Length > 0) ViewModel.TestBossWalk(id);
    }
    private void OnRunBossFrom(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string id } && id.Length > 0)
        {
            if (!ConfirmBossStart()) return;
            ViewModel.RunBossFarmFrom(id);
            if (ViewModel.BossStartRejected is { Length: > 0 } reason)
                AssistantDialog.Show(this, reason, "每日 Boss 速刷", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
    private void OnSelectAllBosses(object sender, RoutedEventArgs e) => ViewModel.SelectAllBosses(true);
    private void OnInvertBosses(object sender, RoutedEventArgs e) => ViewModel.InvertBosses();
    private void OnClearBosses(object sender, RoutedEventArgs e) => ViewModel.SelectAllBosses(false);

    /// <summary>「起飞 X 秒」输入框：失焦就保存（清空恢复 6 秒，错误输入保留原值）。</summary>
    private void OnBossTakeOffChanged(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox { Tag: string id } box && id.Length > 0) ViewModel.SaveBossTakeOff(id, box.Text);
    }
    /// <summary>回车立刻生效，免得以为没保存。</summary>
    private void OnBossTakeOffKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Enter || sender is not TextBox { Tag: string id } box || id.Length == 0) return;
        e.Handled = true;
        ViewModel.SaveBossTakeOff(id, box.Text);
        System.Windows.Input.Keyboard.ClearFocus();
    }
    private void OnRecordBossWaypoint(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string id } && id.Length > 0) ViewModel.RecordBossWaypoints(id);
    }
    private void OnClearBossRoute(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string id } && id.Length > 0) {
            if (AssistantDialog.Show(this, "清空所选点位的全部中转点？", "每日 Boss 速刷", MessageBoxButton.YesNo,
                MessageBoxImage.Question, MessageBoxResult.No, affirmative: "确认清空", danger: true) == MessageBoxResult.Yes) ViewModel.ClearBossRoute(id);
        }
    }
    private void OnTestFirstBossWalk(object sender, RoutedEventArgs e) => ViewModel.TestFirstBossWalk();
    private void OnRecordOneBoss(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string id } && id.Length > 0) ViewModel.RecordBossPoint(id);
    }
    private void OnRunKiboAtlasScan(object sender, RoutedEventArgs e) => ViewModel.RunKiboAtlasScan();
    private void OnStopKiboAtlasScan(object sender, RoutedEventArgs e) => ViewModel.StopKiboAtlasScan();
    private void OnOpenKiboAtlasFile(object sender, RoutedEventArgs e)
    {
        if (ViewModel.KiboAtlasFilePath is { } path && File.Exists(path))
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }
    private void OnRunBackgroundMill(object sender, RoutedEventArgs e) => ViewModel.RunBackgroundMill();
    private async void OnStopBackgroundMill(object sender, RoutedEventArgs e) => await ViewModel.StopBackgroundMillAsync();
    private void OnRunKiboDuel(object sender, RoutedEventArgs e) => ViewModel.RunKiboDuel();
    private async void OnStopKiboDuel(object sender, RoutedEventArgs e) => await ViewModel.StopKiboDuelAsync();
    private void OnRunCharacterGift(object sender, RoutedEventArgs e) => ViewModel.RunCharacterGift();
    private async void OnStopCharacterGift(object sender, RoutedEventArgs e) => await ViewModel.StopCharacterGiftAsync();
    private void OnAddCharacterGiftTarget(object sender, RoutedEventArgs e) => ViewModel.AddCharacterGiftTarget();
    private void OnMoveCharacterGiftTargetUp(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: CharacterGiftTargetRow row }) ViewModel.MoveCharacterGiftTarget(row.Name, -1);
    }
    private void OnMoveCharacterGiftTargetDown(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: CharacterGiftTargetRow row }) ViewModel.MoveCharacterGiftTarget(row.Name, 1);
    }
    private void OnRemoveCharacterGiftTarget(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: CharacterGiftTargetRow row }) ViewModel.RemoveCharacterGiftTarget(row.Name);
    }
    private void OnRunRoute(object sender, RoutedEventArgs e) => ViewModel.RunSelectedRoute(route =>
        new RouteRunWindow(this, ViewModel.EffectiveDarkMode, route).ShowDialog() == true);
    private async void OnTestRoutePoints(object sender, RoutedEventArgs e) => await ViewModel.TestDraftAsync(route =>
        new RouteRunWindow(this, ViewModel.EffectiveDarkMode, route).ShowDialog() == true);
    private Task? _routeImportOperation;
    private void OnOnlineRoutes(object sender, RoutedEventArgs e)
    {
        if (!ViewModel.CanBeginRoute) return;
        var dialog = new OnlineRoutesWindow(ViewModel) { Owner = this };
        ThemePalette.Apply(dialog, ViewModel.EffectiveDarkMode);
        dialog.ShowDialog();
    }

    private void OnImportMenuOpened(object sender, RoutedEventArgs e) =>
        ThemePalette.Apply((ContextMenu)sender, ViewModel.EffectiveDarkMode);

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
        ViewModel.DeleteSelectedRoute(route => AssistantDialog.Show(this,
            $"确定删除本地路线“{route.Name}”？\n{System.IO.Path.GetFileName(route.Path)}\n\n一条龙中引用这条路线的项目也会移除。",
            "删除路线", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No, affirmative: "确认删除", danger: true) == MessageBoxResult.Yes);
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
    private CancellationTokenSource? _diagnosticExport;
    private async void OnExportDiagnostics(object sender, RoutedEventArgs e)
    {
        if (_diagnosticExport is not null) { _diagnosticExport.Cancel(); return; }
        if (ViewModel.DiagnosticDirectory is not { } logs) return;
        if (AssistantDialog.Show(this, "是否将最近 24 小时的日志、截图和当前系统环境信息打包到桌面？\n\n仅保存在本机。日志和截图可能包含游戏 UID、路线和本机路径，请检查后再分享。",
            "问题诊断", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No, affirmative: "开始打包") != MessageBoxResult.Yes) return;
        var button = (Button)sender;
        using var cancel = new CancellationTokenSource();
        _diagnosticExport = cancel;
        button.Content = "取消打包";
        void OnClose(object? s, EventArgs args) => cancel.Cancel();
        Closed += OnClose;
        try
        {
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            var mode = ViewModel.IsCloudRunning ? "云游戏" : "本地客户端";
            var dpi = VisualTreeHelper.GetDpi(this);
            var display = $"主屏 {SystemParameters.PrimaryScreenWidth:0} × {SystemParameters.PrimaryScreenHeight:0} DIP，助手窗口缩放 {dpi.DpiScaleX:P0}，WPF 渲染级别 {RenderCapability.Tier >> 16}";
            var result = await Task.Run(() => DiagnosticBundle.Create(logs, desktop, mode, display, DateTime.Now, cancel.Token));
            if (IsLoaded) AssistantDialog.Show(this, $"已保存到桌面\n{Path.GetFileName(result.Path)}\n最近 24 小时共打包 {result.Count} 个文件，跳过 {result.Skipped} 个。", "问题诊断");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (IsLoaded) AssistantDialog.Show(this, $"打包失败，{ex.Message}", "问题诊断", MessageBoxButton.OK, MessageBoxImage.Warning); }
        finally { Closed -= OnClose; _diagnosticExport = null; button.Content = "问题诊断"; }
    }

    private void OnOpenDailyReports(object sender, RoutedEventArgs e) => ViewModel.OpenDailyReports();
    private void OnOpenLogs(object sender, RoutedEventArgs e) => ViewModel.OpenLogs();
    private async void OnLogLocationClick(object sender, RoutedEventArgs e)
    {
        await ViewModel.SelectLogLocationAsync(sender == ProgramLogOption);
        // RadioButton 在触发 Click 前已改变选中状态，写入失败时按实际偏好复原。
        UserLogOption.GetBindingExpression(RadioButton.IsCheckedProperty)?.UpdateTarget();
        ProgramLogOption.GetBindingExpression(RadioButton.IsCheckedProperty)?.UpdateTarget();
    }
    private void OnRestartElevated(object sender, RoutedEventArgs e) => ViewModel.RestartElevated();

    /// <summary>
    /// 闪亮奇珍余额阈值：非数字键入不吞字（吞掉「万」会让「100万」静默变成 100 存进去），
    /// 字符照常进入输入框，由失焦校验整段拒绝，同时立刻给出可见提示。
    /// </summary>
    private void OnHomeShinyBalancePreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (HomeShinyBalanceInput.IsAllowedTypedText(e.Text)) return;
        e.Handled = false;
        ViewModel.ReportHomeShinyBalanceNonDigitInput();
    }

    /// <summary>闪亮奇珍余额阈值：粘贴内容只要含非数字（含「万」）就整段拒绝，并复用同一句提示。</summary>
    private void OnHomeShinyBalancePasting(object sender, DataObjectPastingEventArgs e)
    {
        var text = e.DataObject.GetDataPresent(DataFormats.UnicodeText)
            ? e.DataObject.GetData(DataFormats.UnicodeText) as string
            : null;
        if (HomeShinyBalanceInput.IsAllowedPasteText(text)) return;
        e.CancelCommand();
        ViewModel.ReportHomeShinyBalanceNonDigitInput();
    }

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
        if (ManagedClose?.Invoke() == true) return;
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
        if (ManagedClose == null)
        {
            await ViewModel.StopAsync();
            await ViewModel.WaitForDailyReportOnCloseAsync();
        }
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
