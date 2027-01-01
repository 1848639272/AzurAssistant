using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using AzurAssistant.Composition;
using AzurAssistant.Contracts;
using AzurAssistant.Runtime;

namespace AzurAssistant.UI;

internal partial class DailyRotationWindow : Window
{
    private readonly AssistantSettings _settings;
    private readonly RotationGroup[] _groups;
    private readonly Func<DailyRotationOptions, bool, string?> _save;
    private readonly ObservableCollection<Row> _accounts = [];
    private readonly ObservableCollection<Row> _queue = [];
    private bool _ready;
    private bool _manage;

    public DailyRotationWindow(AssistantSettings settings, Func<DailyRotationOptions, bool, string?> save, bool manage = false)
    {
        _settings = settings;
        _save = save;
        _groups = RotationGroup.List(settings);
        var saved = DailyRotationOptions.Read(settings);
        InitializeComponent();
        foreach (var profile in saved.Accounts)
        {
            var slot = saved.Queue.Single(x => x.AccountId == profile.Id);
            _accounts.Add(new(profile, _groups, slot, Refresh));
        }
        foreach (var slot in saved.Queue) _queue.Add(_accounts.Single(x => x.Id == slot.AccountId));
        GroupList.ItemsSource = _queue;
        AccountList.ItemsSource = _accounts;
        GroupList.SelectionDropped += index => Move(GroupList, _queue, index);
        AccountList.SelectionDropped += index => Move(AccountList, _accounts, index);
        OnFailure.SelectedIndex = saved.SkipFailed ? 1 : 0;
        MainAccount.ItemsSource = _accounts;
        MainAccount.SelectedValue = saved.MainAccountId;
        MainAccount.SelectionChanged += (_, _) => Refresh();
        FinishAction.SelectedIndex = saved.Finish switch { "main" => 1, "exit" => 2, _ => 0 };
        _ready = true;
        Switch(manage);
    }

    private void OnHandleLoaded(object sender, RoutedEventArgs e) =>
        ((Border)sender).Tag = RouteDragList.SelectionDragHandle;

    private void Move(RouteDragList list, ObservableCollection<Row> rows, int insertion)
    {
        var from = list.SelectedIndex;
        if (from < 0 || insertion < 0 || insertion > rows.Count) return;
        var to = insertion > from ? insertion - 1 : insertion;
        if (from == to) return;
        var main = MainAccount.SelectedValue;
        rows.Move(from, to);
        MainAccount.SelectedValue = main;
        list.SelectedIndex = to;
        Refresh();
    }

    private void Switch(bool manage)
    {
        _manage = manage;
        QueueTab.Tag = manage ? null : "active";
        AccountsTab.Tag = manage ? "active" : null;
        AccountList.Visibility = AccountActions.Visibility = manage ? Visibility.Visible : Visibility.Collapsed;
        GroupList.Visibility = Policies.Visibility = RunButton.Visibility = manage ? Visibility.Collapsed : Visibility.Visible;
        Hint.Text = manage ? "拖动右侧手柄排列账号。此处排序不改变已设定的轮换顺序。" :
            "勾选要执行的账号，拖动右侧手柄调整顺序。多个账号可以共用一个任务组。";
        FooterHint.Text = manage ? "账号与轮换方案一起保存" : "按账号分别保存报告";
        Refresh();
    }

    private DailyRotationOptions Options() => new(_accounts.Select(r => r.Profile).ToArray(),
        _queue.Select(r => new RotationSlot(r.Id, r.Group?.Info.Id, r.Included)).ToArray(),
        OnFailure.SelectedIndex == 1, FinishAction.SelectedIndex switch { 1 => "main", 2 => "exit", _ => "stay" },
        MainAccount.SelectedValue as string);

    private void Refresh()
    {
        if (!_ready) return;
        var count = 0;
        foreach (var row in _queue) row.Update(row.Included ? (++count).ToString("D2") : "—");
        CountLabel.Text = _manage ? $"{_accounts.Count} / 10 个账号" : $"已选 {count} / {_accounts.Count} 个账号";
        Empty.Visibility = _accounts.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        AddButton.Visibility = _accounts.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        AddButton.IsEnabled = _accounts.Count < 10;
        string? error = null;
        if (FinishAction.SelectedIndex == 1 && MainAccount.SelectedItem is null) error = "请选择切回的主号。";
        else if (_queue.Any(r => r.Included && r.Group is null)) error = "原任务组已删除，请为对应账号重新选择任务组。";
        else if (count >= 2)
        {
            try { DailyRotationPlan.Create(_settings, Options()); }
            catch (InvalidDataException ex) { error = ex.Message; }
        }
        RunButton.IsEnabled = count >= 2 && error is null;
        WarningLabel.Text = error ?? (count < 2 ? "开始轮换前，请至少勾选两个账号。" : "");
    }

    private void OnFinishChanged(object sender, SelectionChangedEventArgs e)
    {
        if (MainPanel is null) return;
        MainPanel.Visibility = FinishAction.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        Refresh();
    }

    private void OnQueue(object sender, RoutedEventArgs e) => Switch(false);
    private void OnAccounts(object sender, RoutedEventArgs e) => Switch(true);
    private void OnSave(object sender, RoutedEventArgs e) => Submit(false);
    private void OnRun(object sender, RoutedEventArgs e) => Submit(true);

    private void Submit(bool start)
    {
        Refresh();
        if (start && !RunButton.IsEnabled) return;
        if (_save(Options(), start) is { } error) AssistantDialog.Show(this, error, "多账号轮换");
        else DialogResult = true;
    }

    private void OnAdd(object sender, RoutedEventArgs e)
    {
        if (_accounts.Count >= 10) return;
        var panel = new StackPanel();
        TextBox Field(string name, int max)
        {
            panel.Children.Add(new TextBlock { Text = name, Margin = new Thickness(0, 12, 0, 6) });
            var input = new TextBox { MaxLength = max };
            System.Windows.Automation.AutomationProperties.SetName(input, name);
            panel.Children.Add(input);
            return input;
        }
        var phone = Field("手机号（11 位，仅保存前三位和后四位）", 32);
        phone.IsUndoEnabled = false;
        var alias = Field("账号备注（选填）", 12);
        string? Add()
        {
            var mask = JourneyPhone.FromInput(phone.Text);
            if (mask is null) return "请输入以 1 开头的 11 位手机号。";
            if (_accounts.Any(r => r.Profile.Mask == mask)) return "已有相同的脱敏号码，无法区分，请勿重复添加。";
            var name = alias.Text.Trim();
            if (name.Length == 0) name = "尾号 " + mask[^4..];
            if (!JourneyProfile.ValidName(name)) return "请填写简短备注，不要使用完整手机号。";
            if (_accounts.Any(r => r.Profile.Alias == name)) return "备注已使用，请换一个便于区分的名称。";
            var id = Guid.NewGuid().ToString("N");
            var group = _groups.Single(g => g.Info.IsActive);
            var row = new Row(new(id, name, mask), _groups, new(id, group.Info.Id, false), Refresh);
            _accounts.Add(row);
            _queue.Add(row);
            Refresh();
            return null;
        }
        var dialog = AssistantDialog.Create(this, "添加账号",
            "请使用游戏已记住的账号，并先阅读、接受游戏用户协议与隐私政策。切换时如出现协议弹窗，助手会依次确认两次同意。",
            panel, "添加账号", true, false, Add);
        dialog.Loaded += (_, _) => phone.Focus();
        try { dialog.ShowDialog(); }
        finally { phone.Clear(); }
    }

    private void OnRename(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: Row row }) return;
        AssistantDialog.Input(this, "修改账号备注", row.Profile.Mask, row.Profile.Alias, 12, "保存", name =>
        {
            if (!JourneyProfile.ValidName(name)) return "请填写简短备注，不要使用完整手机号。";
            if (_accounts.Any(r => r != row && r.Profile.Alias == name)) return "备注已使用。";
            row.Rename(name);
            return null;
        });
    }

    private void OnRemove(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: Row row }) return;
        var bindings = _groups.Where(g => g.Settings.JourneyAccount == row.Profile.Mask).Select(g => g.Info.Name).ToArray();
        if (bindings.Length > 0)
        {
            AssistantDialog.Show(this, $"以下任务组仍有旧绑定，请先在一条龙里解除，避免更改原单账号或定时任务的目标。\n{string.Join("、", bindings)}", "移除账号");
            return;
        }
        if (AssistantDialog.Show(this, $"移除「{row.Label}」及其轮换设置？游戏中的账号和任务组都会保留。",
            "移除账号", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No, affirmative: "确认移除", danger: true) != MessageBoxResult.Yes) return;
        if (MainAccount.SelectedValue as string == row.Id) MainAccount.SelectedIndex = -1;
        _accounts.Remove(row);
        _queue.Remove(row);
        Refresh();
    }

    private sealed class Row(JourneyProfile profile, RotationGroup[] choices, RotationSlot slot, Action refresh) : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        public JourneyProfile Profile { get; private set; } = profile;
        public string Id => Profile.Id;
        public string Label => Profile.Label;
        public RotationGroup[] Choices => choices;
        private bool _included = slot.Included;
        private RotationGroup? _group = choices.SingleOrDefault(g => g.Info.Id == slot.GroupId);
        public string Number { get; private set; } = "—";
        public bool Included
        {
            get => _included;
            set { if (_included == value) return; _included = value; Changed(nameof(Included)); refresh(); }
        }
        public RotationGroup? Group
        {
            get => _group;
            set { if (_group == value) return; _group = value; Changed(nameof(Group)); Changed(nameof(Summary)); refresh(); }
        }
        public string Summary
        {
            get
            {
                if (_group is null) return "请选择任务组";
                try
                {
                    var s = _group.Settings;
                    var tasks = DailyFeatureOrder.Resolve(s.DailyTaskOrder).Where(c => c.Selected(s)).Select(c => c.Name).ToList();
                    if (s.CustomRoutes) tasks.Add($"自定义路线 × {s.DailyRoutes.Count}");
                    return tasks.Count == 0 ? "仅进入游戏" : string.Join("、", tasks);
                }
                catch (InvalidDataException) { return "请检查任务顺序"; }
            }
        }
        public void Rename(string name)
        {
            Profile = Profile with { Alias = name };
            Changed(nameof(Profile));
            Changed(nameof(Label));
        }
        public void Update(string number)
        {
            if (Number == number) return;
            Number = number;
            Changed(nameof(Number));
        }
        private void Changed(string property) => PropertyChanged?.Invoke(this, new(property));
    }
}
