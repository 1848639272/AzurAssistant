using System.Globalization;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AzurAssistant.Features.Gacha;
using Microsoft.Win32;

namespace AzurAssistant.UI;

/// <summary>
/// 「抽卡分析」页：移植自开源项目 33kurumi/AP-Url 的观测档案分析页（MIT）。
/// 支持导入抽卡记录 JSON / 读取 AP-Url 数据目录 / 自动同步 AP-Url 目录，展示运气评级、总览、五星汇总、各池出金条带、卡片模式与数据统计。
/// 界面配色全部取自助手主题语义色（ThemePalette 的 Gacha* 与通用键），浅色/深色主题随窗口动态切换。
/// </summary>
public partial class GachaPage : UserControl
{
    private const string AccentKey = "GachaAccent";
    private const string AccentInkKey = "GachaAccentForeground";
    private const string MutedKey = "Muted";
    private const string InkKey = "Ink";
    private const string PanelKey = "TileBackground";
    private const string BorderKey = "BorderBrush";
    private const string CardKey = "CardBackground";
    private static readonly string[] ModeNames = ["抽卡总结", "卡片模式", "数据统计"];
    private static readonly string[] DetailLabels = ["隐藏条目小字", "显示出金详情", "显示四星角色数"];
    private static readonly JsonSerializerOptions ExportOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly GachaStore _store = new();
    private GachaAutoSyncService? _autoSync;
    private GachaMappings? _mappings;
    private GachaBannerCatalog _bannerCatalog = new();
    private GachaPolicy _policy = new();
    private GachaArchive _archive = new();
    private GachaStats _stats = new() { Empty = true };
    private IReadOnlyList<string> _uids = [];
    private string _currentUid = "";
    private string _notice = "";
    private string? _loadError;
    private int _mode;
    private int _rowDetail;
    private int _poolIndex;
    private bool _accountInitialized;
    private bool _initialized;
    private bool _building;
    private bool _ocrRunning;
    private CancellationTokenSource? _ocrCts;
    private bool _suppressAccountChange;
    private static readonly Dictionary<string, BitmapImage?> AvatarCache = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, BitmapImage?> BannerIconCache = new(StringComparer.Ordinal);
    /// <summary>查看详情页裁出的角色头像目录（data/gacha/avatars），仅在没有随程序附带头像时兜底（裁切矩形有偏差，可能不完整）。</summary>
    private static string _avatarRoot = "";

    /// <summary>写助手日志（由主窗口注入）；用于记录 OCR 采集停因等诊断信息。</summary>
    internal Action<string>? Logger { get; set; }
    internal Func<GachaStore, GachaMappings, IProgress<string>?, CancellationToken, Task<GachaOcrOutcome>>? Collect { get; set; }

    internal void DisposeBackgroundSync()
    {
        if (_autoSync is null) return;
        _autoSync.BackgroundSynced -= OnBackgroundSynced;
        _autoSync.Dispose();
        _autoSync = null;
    }

    /// <summary>当前全局「停止」快捷键文案（默认 F10），用于 OCR 状态提示。</summary>
    internal Func<string>? StopHotkeyProvider { get; set; }

    private string StopHotkeyLabel => StopHotkeyProvider?.Invoke() ?? "F10";

    /// <summary>按全局停止快捷键或停止按钮时调用：取消正在进行的 OCR 采集。须在界面线程调用。</summary>
    internal void StopOcrCollection()
    {
        if (!_ocrRunning || _ocrCts is null) return;
        _ocrCts.Cancel();
        OcrCollectButton.IsEnabled = false;
        OcrStatusText.Text = "正在停止 OCR 采集…";
    }
    private StackPanel? _modeBody;
    private StackPanel? _poolDetail;

    public GachaPage()
    {
        InitializeComponent();
        _avatarRoot = _store.AvatarsDirectory;
        DetailButton.Click += (_, _) =>
        {
            _rowDetail = (_rowDetail + 1) % 3;
            UpdateDetailLabel();
            if (!_stats.Empty) BuildModeBody();
        };
        RefreshButton.Click += OnRefreshRecords;
        OcrCollectButton.Click += OnOcrCollect;
        ImportJsonButton.Click += OnImportJson;
        LimitedButton.Click += OnEditLimited;
        ExportJsonButton.Click += OnExportJson;
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) EnsureInit();
        };
    }

    internal void EnsureInit()
    {
        StartBackgroundSync();
        if (!_initialized)
        {
            _initialized = true;
            RefreshAll();
        }
        TryAutoSync();
    }

    internal void RefreshAll()
    {
        try
        {
            // 查看详情页新裁出的角色头像要立即生效，不能让静态缓存挡住。
            AvatarCache.Clear();
            _mappings ??= GachaMappings.Load();
            _bannerCatalog = GachaBannerCatalog.Load(_store.PoolCatalogPath);
            foreach (var pool in _bannerCatalog.Pools) _mappings.RegisterPool(pool.Name, pool.Category);
            _policy = GachaPolicy.Load(_store.BannersPath);
            _uids = _store.AvailableUids();
            // 启动时没有记住的 UID：默认打开最近写入的账号档案，而不是空的「本地通用档案」。
            if (!_accountInitialized)
            {
                _accountInitialized = true;
                if (_currentUid.Length == 0 && _uids.Count > 0) _currentUid = _uids[0];
            }
            if (_currentUid.Length > 0 && !_uids.Contains(_currentUid) && !File.Exists(_store.RecordsPath(_currentUid)))
                _currentUid = "";
            _archive = _store.Load(_currentUid);
            _stats = GachaReport.Build(_archive, _policy);
            _loadError = null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException)
        {
            _stats = new GachaStats { Empty = true };
            _archive = new GachaArchive { Uid = _currentUid };
            _loadError = ex.Message;
        }
        BuildAccountButtons();
        BuildBannerStrip();
        BuildBody();
        UpdateRefreshUi();
    }

    private void UpdateDetailLabel() => DetailButton.Content = DetailLabels[Math.Clamp(_rowDetail, 0, 2)];

    private void BuildAccountButtons()
    {
        _suppressAccountChange = true;
        AccountPanel.Children.Clear();
        var choices = new List<string> { "" };
        choices.AddRange(_uids);
        if (_currentUid.Length > 0 && !choices.Contains(_currentUid)) choices.Add(_currentUid);
        foreach (var uid in choices)
        {
            var radio = new RadioButton
            {
                Style = (Style)Resources["GachaRadio"],
                GroupName = "GachaAccount",
                Content = uid.Length == 0 ? "本地通用档案" : $"UID {uid}",
                IsChecked = uid == _currentUid,
                Tag = uid,
                Margin = new Thickness(0, 0, 6, 4),
                FontSize = 12,
                Padding = new Thickness(11, 5, 11, 5),
            };
            radio.Checked += OnAccountChecked;
            AccountPanel.Children.Add(radio);
        }
        _suppressAccountChange = false;
    }

    private void OnAccountChecked(object sender, RoutedEventArgs e)
    {
        if (_suppressAccountChange || sender is not RadioButton { Tag: string uid } || uid == _currentUid) return;
        _currentUid = uid;
        _notice = "";
        RefreshAll();
    }

    /// <summary>
    /// 展示从游戏观测界面自动读取到的卡池名称、截图图标，以及概率说明页同步来的「概率提升对象」UP 名单与卡片图
    /// （最近读取的在前）。UP 卡片图来自 data/gacha/banner-up/&lt;池名&gt;/&lt;角色名&gt;.png。
    /// </summary>
    private void BuildBannerStrip()
    {
        BannerPanel.Children.Clear();
        if (_bannerCatalog.Pools.Count == 0)
        {
            BannerPanel.Visibility = Visibility.Collapsed;
            return;
        }
        BannerPanel.Visibility = Visibility.Visible;
        foreach (var pool in _bannerCatalog.Pools.Take(6))
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var icon = LoadBannerIcon(pool.Icon);
            if (icon is not null)
                row.Children.Add(new Image
                {
                    Source = icon, Height = 36, MaxWidth = 132, Stretch = Stretch.Uniform,
                    VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 9, 0),
                });
            var caption = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            caption.Children.Add(Label(pool.Name, 13, InkKey, true));
            var stamp = pool.Updated.Length >= 16 ? $" · 读取于 {pool.Updated[5..16].Replace('T', ' ')}" : "";
            caption.Children.Add(Label($"{pool.Category}{stamp}", 11, MutedKey));
            row.Children.Add(caption);

            var body = new StackPanel();
            body.Children.Add(row);
            var upRow = BuildUpRow(pool);
            if (upRow is not null) body.Children.Add(upRow);

            var card = new Border
            {
                Child = body, CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1),
                Padding = new Thickness(8, 6, 12, 6), Margin = new Thickness(0, 0, 8, 6),
                ToolTip = DescribeBannerTip(pool, icon is not null),
            };
            card.SetResourceReference(Border.BackgroundProperty, CardKey);
            card.SetResourceReference(Border.BorderBrushProperty, BorderKey);
            BannerPanel.Children.Add(card);
        }
    }

    private static string DescribeBannerTip(GachaBannerInfo pool, bool hasIcon)
    {
        var tip = $"从游戏观测界面自动读取的当前卡池：{pool.Name}（{pool.Category}）" + (hasIcon ? "；右侧为截取的卡池图标" : "；图标暂未截取");
        if (pool.Up5.Count > 0) tip += "；五星 UP：" + FormatUpList(pool.Up5);
        if (pool.Up4.Count > 0) tip += "；四星 UP：" + FormatUpList(pool.Up4);
        return tip;
    }

    private static string FormatUpList(IReadOnlyList<GachaUpInfo> ups) =>
        string.Join("、", ups.Select(up => up.Rate.Length > 0 ? $"{up.Name}（占出率 {up.Rate}）" : up.Name));

    /// <summary>概率提升对象一行：每张 UP 卡片显示截取的卡片图（高 34），没有图时退回纯文字小标签。</summary>
    private WrapPanel? BuildUpRow(GachaBannerInfo pool)
    {
        var ups = new List<(GachaUpInfo Up, int Stars)>();
        foreach (var up in pool.Up5) ups.Add((up, 5));
        foreach (var up in pool.Up4) ups.Add((up, 4));
        if (ups.Count == 0) return null;
        var row = new WrapPanel { Margin = new Thickness(0, 5, 0, 0) };
        foreach (var (up, stars) in ups)
        {
            var rate = up.Rate.Length > 0 ? $"占{StarName(stars)}出率的{up.Rate}" : "";
            var tip = $"概率提升对象 · {stars} 星 UP：{up.Name}" + (rate.Length > 0 ? $"（{rate}）" : "");
            var image = LoadBannerImage(_store.BannerUpDirectory, up.Image);
            if (image is not null)
            {
                row.Children.Add(new Image
                {
                    Source = image, Height = 34, MaxWidth = 200, Stretch = Stretch.Uniform,
                    VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 4), ToolTip = tip,
                });
                continue;
            }
            var chip = new Border
            {
                Child = Label(up.Name, 11, MutedKey), CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1),
                Padding = new Thickness(7, 3, 7, 3), Margin = new Thickness(0, 0, 6, 4), ToolTip = tip,
            };
            chip.SetResourceReference(Border.BorderBrushProperty, BorderKey);
            row.Children.Add(chip);
        }
        return row;
    }

    private static string StarName(int stars) => stars switch { 5 => "五星", 4 => "四星", 3 => "三星", _ => $"{stars}星" };

    private BitmapImage? LoadBannerIcon(string? file) => LoadBannerImage(_store.BannerIconsDirectory, file);

    private BitmapImage? LoadBannerImage(string directory, string? file)
    {
        if (string.IsNullOrWhiteSpace(file) || file.Contains("..", StringComparison.Ordinal)) return null;
        // 允许「池名/角色名.png」这样的多级相对路径：按段校验，逐段拒绝非法文件名与目录跳转。
        var segments = file.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(segment => segment is "." or ".." || segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
            return null;
        var path = Path.Combine([directory, .. segments]);
        if (!File.Exists(path)) return null;
        string key;
        try { key = path + "|" + File.GetLastWriteTimeUtc(path).Ticks.ToString(CultureInfo.InvariantCulture); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        if (BannerIconCache.TryGetValue(key, out var cached)) return cached;
        BitmapImage? image = null;
        try
        {
            image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.UriSource = new Uri(path, UriKind.Absolute);
            image.EndInit();
            image.Freeze();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or UriFormatException or NotSupportedException or ArgumentException)
        {
            image = null;
        }
        BannerIconCache[key] = image;
        return image;
    }

    /// <summary>展示提示消息：默认折叠成一行摘要（超宽自动省略号），点击展开看全文；空消息时整块隐藏。</summary>
    private void SetNotice()
    {
        if (string.IsNullOrEmpty(_notice))
        {
            NoticeExpander.Visibility = Visibility.Collapsed;
            NoticeHeader.Text = "";
            NoticeText.Text = "";
            return;
        }
        NoticeHeader.Text = _notice;
        NoticeText.Text = _notice;
        NoticeExpander.IsExpanded = false;
        NoticeExpander.Visibility = Visibility.Visible;
    }

    private void BuildBody()
    {
        _building = true;
        BodyPanel.Children.Clear();
        UpdateDetailLabel();
        SetNotice();
        if (_stats.Empty)
        {
            var stack = new StackPanel { Margin = new Thickness(4, 12, 4, 12) };
            stack.Children.Add(Label(_loadError is not null ? "档案暂时无法读取" : "还没有观测记录", 24, AccentKey, true));
            stack.Children.Add(Label(_loadError is not null
                ? $"请检查数据文件：{_loadError}"
                : "在游戏任意界面点上方「OCR 采集…」：助手会自动打开「观测 → 观测详情 → 历史记录」并识别记录（新卡池会从概率说明页自动同步 UP 名单与卡片图，并读取卡池名、截取图标）；也可以点「导入 JSON…」导入记录，或让助手后台同步 AP-Url 的新记录。",
                13, MutedKey, wrap: true, margin: new Thickness(0, 10, 0, 0)));
            BodyPanel.Children.Add(Panel(stack));
            _building = false;
            return;
        }

        BodyPanel.Children.Add(BuildHero());
        if (_stats.UnverifiedPools.Count > 0)
            BodyPanel.Children.Add(Label($"以下卡池的记录没有连续抽卡序号，出金间隔暂不显示：{string.Join("、", _stats.UnverifiedPools)}。已导入条目数不代表完整抽数。",
                12, AccentKey, wrap: true, margin: new Thickness(2, 0, 2, 10)));

        var modes = new UniformGrid { Columns = 3, Margin = new Thickness(0, 4, 0, 14) };
        for (var i = 0; i < ModeNames.Length; i++)
        {
            var index = i;
            var radio = new RadioButton
            {
                Style = (Style)Resources["GachaRadio"],
                GroupName = "GachaMode",
                Content = ModeNames[i],
                IsChecked = _mode == i,
                Margin = new Thickness(0, 0, 10, 0),
                Padding = new Thickness(14, 9, 14, 9),
                FontSize = 13.5,
            };
            radio.Checked += (_, _) =>
            {
                if (_building || _mode == index) return;
                _mode = index;
                BuildModeBody();
            };
            modes.Children.Add(radio);
        }
        BodyPanel.Children.Add(modes);
        _modeBody = new StackPanel();
        BodyPanel.Children.Add(_modeBody);
        BuildModeBody();
        BodyPanel.Children.Add(Label($"最新记录在上 · 数据仅保存在本机 · 更新于 {_stats.ExportedAt}", 11, MutedKey, wrap: true, margin: new Thickness(0, 6, 0, 6)));
        _building = false;
    }

    private void BuildModeBody()
    {
        if (_modeBody is null) return;
        var wasBuilding = _building;
        _building = true;
        try
        {
            _modeBody.Children.Clear();
            switch (_mode)
            {
                case 1: BuildCards(); break;
                case 2: BuildStatistics(); break;
                default: BuildSummary(); break;
            }
        }
        finally { _building = wasBuilding; }
    }

    // ---------------- 抽卡总结 ----------------

    private void BuildSummary()
    {
        if (_modeBody is null) return;
        _modeBody.Children.Add(BuildRoster());
        _modeBody.Children.Add(BuildHistory());
    }

    private Border BuildRoster()
    {
        var stack = new StackPanel();
        var banner = _stats.Banner;
        var text = $"已获得五星 {_stats.Totals.Five} 个  ·  限定 {banner.Limited} 个  ·  常驻 {banner.Standard} 个";
        if (banner.Unknown > 0) text += $"  ·  待确认 {banner.Unknown} 个";
        stack.Children.Add(Label(text, 15, InkKey, margin: new Thickness(0, 0, 0, 12)));
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var five in _stats.Fives) counts[five.Name] = counts.GetValueOrDefault(five.Name) + 1;
        var names = _stats.Fives.Reverse().Select(f => f.Name).Distinct(StringComparer.Ordinal).Take(8).ToList();
        var avatars = new WrapPanel();
        foreach (var name in names)
        {
            var item = new StackPanel { Margin = new Thickness(0, 0, 16, 10) };
            var avatar = Avatar(name, 54);
            avatar.HorizontalAlignment = HorizontalAlignment.Center;
            item.Children.Add(avatar);
            item.Children.Add(Label($"{name} ×{counts.GetValueOrDefault(name)}", 11, MutedKey, margin: new Thickness(0, 6, 0, 0), align: TextAlignment.Center, center: true));
            avatars.Children.Add(item);
        }
        if (names.Count == 0) avatars.Children.Add(Label("暂无五星记录", 13, MutedKey));
        stack.Children.Add(avatars);
        return Panel(stack);
    }

    private Border BuildHistory()
    {
        var stack = new StackPanel();
        var tabs = new UniformGrid { Columns = 5, Margin = new Thickness(0, 0, 0, 10) };
        for (var i = 0; i < GachaCategories.All.Count; i++)
        {
            var index = i;
            var radio = new RadioButton
            {
                Style = (Style)Resources["GachaTab"],
                GroupName = "GachaPoolTab",
                Content = GachaCategories.All[i],
                IsChecked = _poolIndex == i,
            };
            radio.Checked += (_, _) =>
            {
                if (_building || _poolIndex == index) return;
                _poolIndex = index;
                BuildPoolDetail();
            };
            tabs.Children.Add(radio);
        }
        stack.Children.Add(tabs);
        _poolDetail = new StackPanel();
        stack.Children.Add(_poolDetail);
        BuildPoolDetail();
        return Panel(stack);
    }

    private void BuildPoolDetail()
    {
        if (_poolDetail is null) return;
        var wasBuilding = _building;
        _building = true;
        try
        {
            _poolDetail.Children.Clear();
            var category = GachaCategories.All[Math.Clamp(_poolIndex, 0, GachaCategories.All.Count - 1)];
            var pool = _stats.Pools.FirstOrDefault(p => p.Name == category);
            var avgText = pool is not null && pool.AvgPity > 0 ? pool.AvgPity.ToString("0.0", CultureInfo.InvariantCulture) : "—";
            _poolDetail.Children.Add(Label($"共 {pool?.Pulls ?? 0} 抽 · {pool?.Five ?? 0} 金    平均 {avgText} 抽", 13, MutedKey, margin: new Thickness(0, 4, 0, 8)));
            _poolDetail.Children.Add(PullRow("?", pool is null ? 0 : pool.CurrentPity, pending: true, pool: category, four: pool?.CurrentFourCharacters));
            foreach (var five in _stats.Fives.Reverse())
                if (five.Pool == category)
                    _poolDetail.Children.Add(PullRow(five.Name, five.Pity, five: five, pool: category));
            _poolDetail.Children.Add(Label("● 欧（<45 抽）    ● 平（45–64 抽）    ● 非（≥65 抽）", 11, MutedKey, margin: new Thickness(0, 8, 0, 0)));
        }
        finally { _building = wasBuilding; }
    }

    private UIElement PullRow(string name, int? count, bool pending = false, GachaFive? five = null, string pool = "", Dictionary<string, int>? four = null)
    {
        var grid = new Grid { Margin = new Thickness(0, 2, 0, 2) };
        if (five is not null) grid.ToolTip = $"{five.Name} · {five.Time} · {five.Pool}";
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var avatar = Avatar(name, 50);
        avatar.Margin = new Thickness(0, 0, 12, 0);
        avatar.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(avatar);
        var content = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        content.Children.Add(new GachaPityBar { Count = count, Pending = pending, Pool = pool });
        if (five is not null && _rowDetail == 1)
        {
            var badge = five.Limited ? " · UP" : five.Off ? " · 歪" : "";
            content.Children.Add(Label($"{name}{badge}  ·  {five.Time}", 11, MutedKey, margin: new Thickness(0, 3, 0, 0)));
        }
        if (_rowDetail == 2)
        {
            var counts = five is not null ? five.FourCharacters : four ?? [];
            var text = "四星角色：" + (counts.Count > 0 ? string.Join("  ·  ", counts.Select(pair => $"{pair.Key} ×{pair.Value}")) : "本段暂无");
            content.Children.Add(Label(text, 12, "GachaExpected", wrap: true, margin: new Thickness(0, 3, 0, 0)));
        }
        Grid.SetColumn(content, 1);
        grid.Children.Add(content);
        return grid;
    }

    // ---------------- 卡片模式 ----------------

    private void BuildCards()
    {
        if (_modeBody is null) return;
        var stack = new StackPanel();
        stack.Children.Add(Label("全部卡池 · 五星从新到旧", 13, MutedKey, align: TextAlignment.Center, center: true, margin: new Thickness(0, 0, 0, 4)));
        foreach (var category in GachaCategories.All)
        {
            var pool = _stats.Pools.FirstOrDefault(p => p.Name == category);
            var section = new StackPanel { Margin = new Thickness(14, 14, 14, 14) };
            var header = new Grid();
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var grade = CardGrade(pool);
            var gradeText = new TextBlock { Text = grade, FontSize = 16, FontWeight = FontWeights.Bold };
            gradeText.SetResourceReference(TextBlock.ForegroundProperty, AccentInkKey);
            var gradeBadge = new Border
            {
                CornerRadius = new CornerRadius(11), Padding = new Thickness(11, 6, 11, 6), VerticalAlignment = VerticalAlignment.Center,
                Child = gradeText,
            };
            gradeBadge.SetResourceReference(Border.BackgroundProperty, AccentKey);
            left.Children.Add(gradeBadge);
            left.Children.Add(Label(category, 16, InkKey, true, margin: new Thickness(12, 0, 0, 0)));
            header.Children.Add(left);
            var cells = new UniformGrid { Columns = 3, HorizontalAlignment = HorizontalAlignment.Right };
            var avg = pool is not null && pool.Five > 0 && pool.SequenceVerified ? $"{pool.AvgPity.ToString("0.0", CultureInfo.InvariantCulture)} 抽" : "—";
            foreach (var (value, title) in new[] { ((pool?.Pulls ?? 0).ToString(CultureInfo.InvariantCulture), "总抽数"), (avg, "每金花费"), ((pool?.Five ?? 0).ToString(CultureInfo.InvariantCulture), "五星数") })
            {
                var cell = new StackPanel { Margin = new Thickness(14, 0, 14, 0), MinWidth = 64 };
                cell.Children.Add(Label(value, 24, AccentKey, true, align: TextAlignment.Center, center: true));
                cell.Children.Add(Label(title, 11, MutedKey, align: TextAlignment.Center, center: true, margin: new Thickness(0, 3, 0, 0)));
                cells.Children.Add(cell);
            }
            Grid.SetColumn(cells, 1);
            header.Children.Add(cells);
            section.Children.Add(header);
            var flow = new WrapPanel { Margin = new Thickness(0, 14, 0, 0) };
            var currentPity = pool?.CurrentPity;
            flow.Children.Add(PortraitTile("?", currentPity is null ? "待校准" : $"垫{currentPity.Value}", "当前已垫抽数"));
            foreach (var five in _stats.Fives.Reverse())
                if (five.Pool == category)
                    flow.Children.Add(PortraitTile(five.Name, five.Pity?.ToString(CultureInfo.InvariantCulture) ?? "待校准", $"{five.Name} · {(five.Pity?.ToString(CultureInfo.InvariantCulture) ?? "待校准")} 抽 · {five.Time}"));
            section.Children.Add(flow);
            stack.Children.Add(section);
            var divider = new Border { Height = 1 };
            divider.SetResourceReference(Border.BackgroundProperty, BorderKey);
            stack.Children.Add(divider);
        }
        stack.Children.Add(Label("● 欧（<45 抽）    ● 平（45–64 抽）    ● 非（≥65 抽）", 11, MutedKey, align: TextAlignment.Center, center: true, margin: new Thickness(0, 12, 0, 4)));
        var panel = Panel(stack, padX: 0, padY: 12);
        _modeBody.Children.Add(panel);
    }

    private static string CardGrade(GachaPoolStats? pool)
    {
        if (pool is null) return "欧非守恒";
        if (pool.Unknown > 0 || (pool.Five > 0 && pool.AvgPity <= 0)) return "部分待确认";
        if (!pool.SequenceVerified) return "待校准";
        return pool.AvgPity > 0 ? GachaStats.Grade(pool.AvgPity).Name : "欧非守恒";
    }

    private static UIElement PortraitTile(string name, string text, string tooltip, int? count = null)
    {
        var tile = new Grid { Width = 76, Height = 101, Margin = new Thickness(0, 0, 9, 10), ToolTip = tooltip };
        var column = new StackPanel();
        var avatar = Avatar(name, 76);
        column.Children.Add(avatar);
        var caption = new TextBlock
        {
            Text = text, FontSize = count is not null ? 11 : 16, FontWeight = FontWeights.Bold,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(2, 0, 2, 0),
        };
        caption.SetResourceReference(TextBlock.ForegroundProperty, InkKey);
        var bottom = new Border
        {
            Height = 25, CornerRadius = new CornerRadius(0, 0, 7, 7), Child = caption,
        };
        bottom.SetResourceReference(Border.BackgroundProperty, CardKey);
        column.Children.Add(bottom);
        tile.Children.Add(column);
        if (count is not null)
        {
            var countText = new TextBlock
            {
                Text = count.Value.ToString(CultureInfo.InvariantCulture), FontSize = 12, FontWeight = FontWeights.Bold,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            };
            countText.SetResourceReference(TextBlock.ForegroundProperty, "GachaBadgeInk");
            var badge = new Border
            {
                Width = 26, Height = 20, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 2, 2, 0), CornerRadius = new CornerRadius(4), Child = countText,
            };
            badge.SetResourceReference(Border.BackgroundProperty, "GachaBadge");
            tile.Children.Add(badge);
        }
        return tile;
    }

    // ---------------- 数据统计 ----------------

    private void BuildStatistics()
    {
        if (_modeBody is null) return;
        var panel = Panel(new StackPanel(), padX: 22, padY: 18);
        var stack = (StackPanel)panel.Child;
        stack.Children.Add(Label("卡池统计", 18, AccentKey, true, margin: new Thickness(0, 0, 0, 12)));
        stack.Children.Add(BuildPoolTable());
        var totals = _stats.Totals;
        stack.Children.Add(Label($"五星率 {totals.FiveRate.ToString("0.0#", CultureInfo.InvariantCulture)}%    四星 {totals.Four} 个    三星 {totals.Three} 个", 15, InkKey, margin: new Thickness(0, 12, 0, 0)));

        var rates = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        var banner = _stats.Banner;
        rates.Children.Add(Label(banner.Judged ? $"不歪率 {banner.UpRate.ToString("0.0#", CultureInfo.InvariantCulture)}%" : "不歪率 —（尚无可判定记录）", 13, MutedKey, margin: new Thickness(0, 0, 24, 4)));
        foreach (var text in new[] { "角色池期望 58.3抽", "灵子池期望 46.7抽" })
        {
            var item = Label(text, 13, AccentKey, margin: new Thickness(0, 0, 24, 4));
            item.ToolTip = "固定参考期望值；不代表本账号的实际平均出金。";
            rates.Children.Add(item);
        }
        stack.Children.Add(rates);
        stack.Children.Add(Label("统计仅基于已导入记录；历史不完整时，最早一段出金抽数可能偏低。运气分级仅供参考。", 12, MutedKey, wrap: true, margin: new Thickness(0, 8, 0, 0)));
        _modeBody.Children.Add(panel);

        _modeBody.Children.Add(BuildDistribution());
        _modeBody.Children.Add(BuildMetrics());
        _modeBody.Children.Add(BuildCommonFour());
        _modeBody.Children.Add(BuildActivity());
    }

    private UIElement BuildPoolTable()
    {
        var table = new Grid();
        for (var i = 0; i < 6; i++) table.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        string[] headers = ["卡池", "总抽数", "五星", "四星", "平均出金（抽/金）", "当前已垫"];
        var rows = new List<string[]> { headers };
        foreach (var category in new[] { "弦定观测", "羁点观测", "角色常驻", "灵子常驻" })
        {
            var pool = _stats.Pools.FirstOrDefault(p => p.Name == category);
            var avg = pool is not null && pool.AvgPity > 0 ? pool.AvgPity.ToString("0.0", CultureInfo.InvariantCulture) : "—";
            rows.Add([
                category, (pool?.Pulls ?? 0).ToString(CultureInfo.InvariantCulture), (pool?.Five ?? 0).ToString(CultureInfo.InvariantCulture),
                (pool?.Four ?? 0).ToString(CultureInfo.InvariantCulture), avg,
                pool is null ? "0" : pool.CurrentPity?.ToString(CultureInfo.InvariantCulture) ?? "—",
            ]);
        }
        for (var r = 0; r < rows.Count; r++) table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (var r = 0; r < rows.Count; r++)
        {
            for (var c = 0; c < 6; c++)
            {
                var header = r == 0;
                var text = new TextBlock
                {
                    Text = rows[r][c], FontSize = 13, FontWeight = header ? FontWeights.SemiBold : FontWeights.Normal,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                };
                text.SetResourceReference(TextBlock.ForegroundProperty, header ? InkKey : InkKey);
                var cell = new Border { Padding = new Thickness(4, 10, 4, 10), Child = text };
                cell.SetResourceReference(Border.BackgroundProperty, header ? "SelectedBackground" : r % 2 == 1 ? CardKey : "WindowBackground");
                Grid.SetRow(cell, r);
                Grid.SetColumn(cell, c);
                table.Children.Add(cell);
            }
        }
        return table;
    }

    private Border BuildDistribution()
    {
        var distribution = GachaProbability.GoldDistribution(_stats.Fives);
        var stack = new StackPanel();
        var head = new Grid();
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.Children.Add(Label("出金分布", 17, InkKey, true));
        var legend = Label("柱：你的五星  ·  横虚线：各区间期望个数", 12, MutedKey, margin: new Thickness(16, 0, 0, 0));
        Grid.SetColumn(legend, 1);
        head.Children.Add(legend);
        var sample = Label($"不含新手池 · 样本 {distribution.Samples} 金（角色 {distribution.Role} / 灵子 {distribution.Weapon}）", 12, MutedKey);
        Grid.SetColumn(sample, 2);
        head.Children.Add(sample);
        stack.Children.Add(head);
        stack.Children.Add(new GachaDistributionChart { Distribution = distribution, Margin = new Thickness(0, 12, 0, 0) });
        return Panel(stack);
    }

    private UIElement BuildMetrics()
    {
        var grid = new UniformGrid { Columns = 4, Margin = new Thickness(0, 0, 0, 14) };
        var insights = _stats.Insights;
        var metrics = new (string Value, string Caption, string ColorKey)[]
        {
            (insights.Fastest is { } fastest ? $"{fastest} 抽" : "—", "最快出金", "GachaGood"),
            (insights.Longest is { } longest ? $"{longest} 抽" : "—", "最久出金", "GachaBad"),
            (_stats.Totals.Four.ToString(CultureInfo.InvariantCulture), $"四星 · 每 {(insights.FourInterval is { } interval ? interval.ToString("0.0", CultureInfo.InvariantCulture) : "—")} 抽", "GachaExpected"),
            (insights.CloseGolds.ToString(CultureInfo.InvariantCulture), "十抽内连金", AccentKey),
        };
        for (var i = 0; i < metrics.Length; i++)
        {
            var cell = new StackPanel();
            cell.Children.Add(Label(metrics[i].Value, 24, metrics[i].ColorKey, true, align: TextAlignment.Center, center: true));
            cell.Children.Add(Label(metrics[i].Caption, 12, MutedKey, align: TextAlignment.Center, center: true, margin: new Thickness(0, 6, 0, 0)));
            var card = new Border
            {
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(12, 13, 12, 13),
                Margin = new Thickness(0, 0, i < 3 ? 10 : 0, 0), Child = cell,
            };
            card.SetResourceReference(Border.BackgroundProperty, CardKey);
            card.SetResourceReference(Border.BorderBrushProperty, BorderKey);
            if (i == 3) card.ToolTip = "同一卡池相邻五星间隔不超过 10 抽的次数。记录没有十连批次 ID，因此不据此判定实际十连多金。";
            grid.Children.Add(card);
        }
        return grid;
    }

    private Border BuildCommonFour()
    {
        var stack = new StackPanel();
        var common = _stats.Insights.CommonFour;
        stack.Children.Add(Label($"常见四星角色 · {common.Count} 种", 17, InkKey, true, margin: new Thickness(0, 0, 0, 12)));
        if (common.Count > 0)
        {
            var flow = new WrapPanel();
            foreach (var (name, count) in common.Take(12))
                flow.Children.Add(PortraitTile(name, name, $"{name} ×{count}", count));
            stack.Children.Add(flow);
            if (common.Count > 12) stack.Children.Add(Label("按数量展示前 12 种", 11, MutedKey, margin: new Thickness(0, 4, 0, 0)));
        }
        else stack.Children.Add(Label("暂无四星角色记录", 13, MutedKey));
        return Panel(stack);
    }

    private Border BuildActivity()
    {
        var stack = new StackPanel();
        var days = _stats.Insights.Activity;
        var activeDays = days.Count(day => day.Pulls > 0);
        stack.Children.Add(Label("观测节奏", 17, InkKey, true));
        stack.Children.Add(Label($"最近最多 180 个自然日 · {activeDays} 天有抽卡 · 强调色为当天出金", 12, MutedKey, margin: new Thickness(0, 8, 0, 0)));
        stack.Children.Add(new GachaActivityChart { Days = days, Margin = new Thickness(0, 10, 0, 0) });
        return Panel(stack);
    }

    // ---------------- 顶部 hero ----------------

    private Border BuildHero()
    {
        var totals = _stats.Totals;
        var main = new StackPanel();
        main.Children.Add(Label("经分析，你的抽卡运气为", 13, MutedKey));
        main.Children.Add(Label(string.IsNullOrEmpty(totals.Grade) ? "数据太少" : totals.Grade, 32, AccentKey, true, margin: new Thickness(0, 2, 0, 8)));
        main.Children.Add(HeroLine("总抽卡数", $"{totals.Pulls} 抽"));
        var avg = totals.AvgPity > 0 ? totals.AvgPity.ToString("0.0", CultureInfo.InvariantCulture) : "—";
        var avgLine = HeroLine("平均出金", $"{avg} 抽/金");
        avgLine.ToolTip = "排除新手池；仅统计已确认的完整出金区间，未知区间不参与平均。";
        main.Children.Add(avgLine);
        main.Children.Add(HeroLine(totals.Unknown > 0 ? "已确认五星" : "五星总数", $"{totals.Five} 金"));

        var latest = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(16, 0, 0, 0) };
        var up = _stats.Fives.Reverse().FirstOrDefault(f => f.Pool is "弦定观测" or "羁点观测");
        var standard = _stats.Fives.Reverse().FirstOrDefault(f => f.Pool is "角色常驻" or "灵子常驻" or "新手观测");
        latest.Children.Add(LatestTile("最新 UP", up));
        latest.Children.Add(LatestTile("最新常驻", standard));

        var top = new Grid();
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.Children.Add(main);
        Grid.SetColumn(latest, 1);
        top.Children.Add(latest);

        var layout = new StackPanel();
        layout.Children.Add(top);
        var perPool = new UniformGrid { Columns = 5, Margin = new Thickness(0, 16, 0, 0) };
        foreach (var category in GachaCategories.All)
        {
            var pool = _stats.Pools.FirstOrDefault(p => p.Name == category);
            var cell = new StackPanel { Margin = new Thickness(0, 0, 0, 4) };
            var values = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
            var value = pool is not null && pool.AvgPity > 0 ? pool.AvgPity.ToString("0.0", CultureInfo.InvariantCulture) : "—";
            var valueText = new TextBlock { Text = value, FontSize = 24, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Bottom };
            valueText.SetResourceReference(TextBlock.ForegroundProperty, AccentKey);
            values.Children.Add(valueText);
            var unit = new TextBlock { Text = "抽/金", FontSize = 12, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(3, 0, 0, 3) };
            unit.SetResourceReference(TextBlock.ForegroundProperty, AccentKey);
            values.Children.Add(unit);
            cell.Children.Add(values);
            cell.Children.Add(Label(category, 12, MutedKey, align: TextAlignment.Center, center: true, margin: new Thickness(0, 4, 0, 0)));
            perPool.Children.Add(cell);
        }
        layout.Children.Add(perPool);
        return HeroPanel(layout);
    }

    private static StackPanel HeroLine(string caption, string value)
    {
        var line = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 3, 0, 0) };
        var captionBlock = Label(caption, 15, MutedKey);
        captionBlock.Margin = new Thickness(0, 0, 12, 0);
        line.Children.Add(captionBlock);
        line.Children.Add(Label(value, 23, AccentKey, true));
        return line;
    }

    private static Border LatestTile(string title, GachaFive? five)
    {
        var tile = new StackPanel { Width = 140, Margin = new Thickness(0, 0, 12, 0) };
        var avatar = Avatar(five?.Name ?? "?", 106);
        avatar.HorizontalAlignment = HorizontalAlignment.Center;
        tile.Children.Add(avatar);
        tile.Children.Add(Label(title, 14, AccentKey, align: TextAlignment.Center, center: true, margin: new Thickness(0, 10, 0, 0)));
        tile.Children.Add(Label(five?.Name ?? "暂无记录", 16, InkKey, true, wrap: true, align: TextAlignment.Center, center: true, margin: new Thickness(0, 4, 0, 0)));
        return new Border { Child = tile, ToolTip = five is not null ? $"{five.Pool} · {five.Time}" : "当前档案没有这类五星记录" };
    }

    // ---------------- 交互：导入 / 限定角色 / 导出 ----------------

    private void OnImportJson(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "导入抽卡记录 JSON",
            Filter = "JSON 文件 (*.json)|*.json|所有文件 (*.*)|*.*",
            Multiselect = true,
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        ImportFiles(dialog.FileNames, null);
    }

    // ---------------- AP-Url 自动同步（后台服务 + 一键刷新抽卡记录） ----------------

    /// <summary>主窗口加载时调用：启动后台自动同步，页面不可见也持续监视 AP-Url 目录。可重复调用。</summary>
    internal void StartBackgroundSync()
    {
        if (_autoSync is not null) return;
        _autoSync = new GachaAutoSyncService(_store);
        _autoSync.BackgroundSynced += OnBackgroundSynced;
        _autoSync.Start();
    }

    // ---------------- 内置 OCR 采集（移植自 AP-Url 的自动翻页识别） ----------------

    /// <summary>点「OCR 采集…」：后台线程读取游戏观测历史并识别；运行中再点一次取消。</summary>
    private async void OnOcrCollect(object sender, RoutedEventArgs e)
    {
        if (_ocrRunning)
        {
            StopOcrCollection();
            return;
        }
        if (_mappings is null)
        {
            try { _mappings = GachaMappings.Load(); }
            catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or FileNotFoundException)
            {
                _notice = $"OCR 采集无法启动：{ex.Message}";
                RefreshAll();
                return;
            }
        }
        var cts = new CancellationTokenSource();
        _ocrCts = cts;
        _ocrRunning = true;
        OcrCollectButton.Content = "停止采集";
        OcrCollectButton.IsEnabled = true;
        OcrStatusText.Text = $"准备 OCR 采集：正在查找游戏窗口并自动打开「观测 → 观测详情 → 历史记录」（任意界面均可）；按 {StopHotkeyLabel} 或点「停止采集」可随时中止…";
        var progress = new Progress<string>(message => { if (_ocrRunning) OcrStatusText.Text = message; });
        var store = _store;
        var mappings = _mappings;
        var logger = Logger;
        try
        {
            var collect = Collect ?? throw new InvalidOperationException("抽卡采集任务调度尚未就绪。");
            var outcome = await collect(store, mappings, progress, cts.Token);
            _currentUid = outcome.Uid;
            _notice = DescribeOcrOutcome(outcome);
        }
        catch (OperationCanceledException)
        {
            _notice = "已停止 OCR 采集；未完成的记录扫描尚未合并，既有档案保留。";
        }
        catch (Exception ex)
        {
            // 失败必须进日志：此前只写界面通知，日志里毫无痕迹，用户说「点了没反应」时无从排查
            //（真机 2026-12-20 22:34 两次失败 56 秒零日志）。
            logger?.Invoke($"[抽卡 OCR] 采集失败：{ex}");
            _notice = $"OCR 采集失败：{ex.Message}";
        }
        finally
        {
            _ocrRunning = false;
            _ocrCts = null;
            cts.Dispose();
            OcrCollectButton.Content = "OCR 采集…";
            OcrCollectButton.IsEnabled = true;
            OcrStatusText.Text = "";
            RefreshAll();
        }
    }

    private static string DescribeOcrOutcome(GachaOcrOutcome outcome)
    {
        var parts = new List<string>
        {
            $"OCR 采集完成（UID {outcome.Uid}）：识别 {outcome.Valid}/{outcome.Parsed} 条，新增 {outcome.Added} 条",
        };
        if (outcome.AlreadyPresent > 0) parts.Add($"已存在 {outcome.AlreadyPresent} 条");
        if (outcome.Skipped > 0) parts.Add($"待核验跳过 {outcome.Skipped} 条");
        if (outcome.BannerName.Length > 0)
            parts.Add($"当前卡池：{outcome.BannerName}" + (outcome.BannerCategory.Length > 0 ? $"（{outcome.BannerCategory}）" : "") + "，名称与图标已更新");
        if (outcome.ProbabilitySummary.Length > 0) parts.Add(outcome.ProbabilitySummary);
        if (outcome.CompletePools.Count > 0) parts.Add($"完整：{string.Join("、", outcome.CompletePools)}");
        if (outcome.IncrementalPools.Count > 0) parts.Add($"增量：{string.Join("、", outcome.IncrementalPools)}");
        if (outcome.EmptyPools.Count > 0) parts.Add($"无记录：{string.Join("、", outcome.EmptyPools)}");
        if (outcome.IncompletePools.Count > 0)
        {
            var details = outcome.IncompletePools.Select(pool =>
            {
                var reason = outcome.PoolReasons.TryGetValue(pool, out var why) ? why : "";
                if (reason == "last_page") reason = "有条目待核验";
                return reason.Length > 0 ? $"{pool}（{DescribeOcrReason(reason)}）" : pool;
            });
            parts.Add($"未完整：{string.Join("、", details)}");
        }
        return string.Join("；", parts);
    }

    private static string DescribeOcrReason(string reason) => reason switch
    {
        "last_page" => "已到末页",
        "empty" => "暂无记录",
        "panel_not_found" => "画面未出现面板",
        "page_gap" => "页码不连续",
        "page_not_changed" => "翻页后画面未变化",
        "arrow_disabled" => "已到末页",
        "max_pages" => "超过最大页数",
        "incomplete_scan" => "扫描不完整",
        "no_rows" => "未识别到行",
        "gold_conflict" => "星级冲突",
        "rarity_unverified" => "星级待核验",
        "time_unverified" => "时间待核验",
        "time_order_changed" => "时间顺序异常",
        "user_stop" => "已停止",
        _ => reason,
    };

    /// <summary>记住 AP-Url 的 data 目录并立即同步（内部/测试入口；界面不弹目录选择框，正常使用由后台自动发现）。</summary>
    internal GachaSyncOutcome? ConfigureDataDirectory(string folder)
    {
        var dataDir = GachaSync.ResolveDataDir(folder);
        if (dataDir is null) return null;
        StartBackgroundSync();
        var outcome = _autoSync!.Configure(dataDir, _currentUid);
        UpdateRefreshUi();
        return outcome;
    }

    /// <summary>点「刷新抽卡记录」：自动发现/沿用 AP-Url 的 data 目录并立即同步一次，不需要选目录。</summary>
    private void OnRefreshRecords(object sender, RoutedEventArgs e)
    {
        StartBackgroundSync();
        GachaSyncOutcome? outcome;
        try
        {
            outcome = _autoSync!.RefreshNow(_currentUid);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or JsonException)
        {
            _notice = $"刷新抽卡记录失败：{ex.Message}";
            RefreshAll();
            return;
        }
        if (outcome is null)
        {
            _notice = "没找到 AP-Url 数据目录（data/user/<UID>/records.json）。请先用 AP-Url 采集一次，之后点这里会自动发现并读取；也可以点「导入 JSON…」。";
            RefreshAll();
            return;
        }
        ApplySyncOutcome(outcome, _autoSync!.Settings, manualRefresh: true);
    }

    /// <summary>后台服务发现 AP-Url 有新记录时回调（线程池线程），切回界面线程刷新。</summary>
    private void OnBackgroundSynced(GachaSyncOutcome outcome, GachaSyncSettings settings)
    {
        try
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!_initialized) return;
                ApplySyncOutcome(outcome, settings, manualRefresh: false);
            }));
        }
        catch (Exception ex) when (ex is InvalidOperationException or TaskCanceledException) { }
    }

    /// <summary>进入页面 / 启动时按签名检查一次（后台服务也会独立检查）。</summary>
    internal void TryAutoSync()
    {
        StartBackgroundSync();
        var outcome = _autoSync!.CheckNow(_currentUid);
        if (outcome is not null) ApplySyncOutcome(outcome, _autoSync.Settings, manualRefresh: false);
        else UpdateRefreshUi();
    }

    private void ApplySyncOutcome(GachaSyncOutcome outcome, GachaSyncSettings settings, bool manualRefresh)
    {
        var saveError = _autoSync?.SaveError;
        var prefix = manualRefresh ? "已刷新抽卡记录" : "自动同步";
        if (outcome.Added > 0)
        {
            if (outcome.FirstAddedUid is not null) _currentUid = outcome.FirstAddedUid;
            var time = settings.LastSyncAt.Length >= 19 ? $"（{settings.LastSyncAt[11..]}）" : "";
            _notice = $"{prefix}{time}：新增 {outcome.Added} 条"
                + (outcome.AlreadyPresent > 0 ? $"，已存在 {outcome.AlreadyPresent} 条" : "")
                + (outcome.Errors.Count > 0 ? $"；{outcome.Errors.Count} 处无法识别（{string.Join("；", outcome.Errors.Take(2))}）" : "")
                + (saveError is null ? "" : $"；设置保存失败：{saveError}");
            RefreshAll();
            return;
        }
        if (outcome.BannersCopied)
        {
            _notice = $"{prefix}：已复制 AP-Url 的限定角色名单";
            RefreshAll();
            return;
        }
        if (outcome.Errors.Count > 0)
        {
            _notice = $"{prefix}：{outcome.Errors.Count} 处无法识别（{string.Join("；", outcome.Errors.Take(2))}）";
            RefreshAll();
            return;
        }
        if (manualRefresh)
        {
            _notice = outcome.ImportedFiles > 0
                ? $"已刷新抽卡记录：{outcome.ImportedFiles} 个账号档案已是最新（已存在 {outcome.AlreadyPresent} 条，没有新增）"
                : "已刷新抽卡记录：AP-Url 目录里还没有账号记录";
            RefreshAll();
        }
        else UpdateRefreshUi();
    }

    private void UpdateRefreshUi()
    {
        var settings = _autoSync?.Settings ?? new GachaSyncSettings();
        var tip = "点一下立即从 AP-Url 的 data 目录读取最新抽卡记录并刷新统计；无需选择目录，助手在后台也会自动同步";
        if (settings.ApUrlDataDir.Length > 0)
        {
            var dir = settings.ApUrlDataDir;
            var state = !Directory.Exists(Path.Combine(dir, "user"))
                ? "当前不可用"
                : settings.LastSyncAt.Length > 0 ? $"上次同步 {settings.LastSyncAt}" : "尚未同步";
            tip = $"AP-Url 数据目录：{dir}（{state}）\n{tip}";
        }
        else
        {
            tip += "\n尚未找到 AP-Url 数据目录：点这里会自动查找";
        }
        RefreshButton.ToolTip = tip;
    }

    private void ImportFiles(IReadOnlyList<string> files, string? targetUid)
    {
        var importedFiles = 0;
        var added = 0;
        var skipped = 0;
        var errors = new List<string>();
        string? firstUid = null;
        foreach (var file in files)
        {
            var outcome = ImportSingle(file, targetUid, errors);
            if (outcome is null) continue;
            importedFiles++;
            added += outcome.Value.Added;
            skipped += outcome.Value.AlreadyPresent;
            if (firstUid is null && outcome.Value.Uid.Length > 0) firstUid = outcome.Value.Uid;
        }
        if (firstUid is not null) _currentUid = firstUid;
        _notice = importedFiles == 0
            ? (errors.Count > 0 ? errors[0] : "没有可导入的记录")
            : $"已导入 {importedFiles} 个文件：新增 {added} 条，已存在 {skipped} 条" + (errors.Count > 0 ? $"；{errors.Count} 条无法识别（{string.Join("；", errors.Take(2))}）" : "");
        RefreshAll();
    }

    private (int Added, int AlreadyPresent, string Uid)? ImportSingle(string path, string? targetUid, List<string> errors)
    {
        GachaMappings? mappings;
        try { mappings = EnsureMappings(); }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            errors.Add(ex.Message);
            return null;
        }
        if (mappings is null) return null;
        string text;
        try { text = File.ReadAllText(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            errors.Add($"{Path.GetFileName(path)}：{ex.Message}");
            return null;
        }
        var preview = GachaImporter.Parse(text, mappings, targetUid ?? "");
        if (preview.Errors.Count > 0) errors.AddRange(preview.Errors.Take(2).Select(message => $"{Path.GetFileName(path)} {message}"));
        if (preview.Rows.Count == 0) return null;
        try
        {
            var target = preview.Uid.Length > 0 ? preview.Uid : _currentUid;
            var outcome = GachaImporter.Merge(_store, target, preview.Rows);
            return (outcome.Added, outcome.AlreadyPresent, target);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            errors.Add($"{Path.GetFileName(path)}：{ex.Message}");
            return null;
        }
    }

    private GachaMappings? EnsureMappings()
    {
        if (_mappings is not null) return _mappings;
        _mappings = GachaMappings.Load();
        return _mappings;
    }

    private void OnEditLimited(object sender, RoutedEventArgs e)
    {
        _policy = GachaPolicy.Load(_store.BannersPath);
        var box = new TextBox
        {
            AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Height = 220, Margin = new Thickness(0, 0, 0, 12), Text = string.Join(Environment.NewLine, _policy.Limited),
            VerticalContentAlignment = VerticalAlignment.Top,
        };
        var window = new Window
        {
            Title = "限定角色名单", Width = 400, Height = 380, Owner = Window.GetWindow(this), ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
        };
        var layout = new StackPanel { Margin = new Thickness(16) };
        layout.Children.Add(new TextBlock { Text = "每行一个当前 UP 的限定角色名（也支持顿号、逗号或空格分隔）。出金命中名单算「中 UP（不歪）」，未命中算「歪」。", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) });
        layout.Children.Add(box);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Content = "取消", MinWidth = 76, Margin = new Thickness(0, 0, 8, 0), IsCancel = true };
        var save = new Button { Content = "保存", MinWidth = 76, IsDefault = true };
        save.Click += (_, _) => { window.DialogResult = true; };
        buttons.Children.Add(cancel);
        buttons.Children.Add(save);
        layout.Children.Add(buttons);
        window.Content = layout;
        if (window.ShowDialog() != true) return;
        var names = box.Text.Split(['\r', '\n', '、', ',', '，', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        _policy.Limited = names.Select(GachaPolicy.Clean).Where(name => name.Length > 0).Distinct(StringComparer.Ordinal).OrderBy(name => name, StringComparer.Ordinal).ToList();
        try
        {
            _policy.Save(_store.BannersPath);
            _notice = $"已保存限定角色名单（{_policy.Limited.Count} 个）";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _notice = $"保存限定角色名单失败：{ex.Message}";
        }
        RefreshAll();
    }

    private void OnExportJson(object sender, RoutedEventArgs e)
    {
        if (_stats.Empty)
        {
            _notice = "当前账号没有可导出的记录";
            SetNotice();
            return;
        }
        var dialog = new SaveFileDialog
        {
            Title = "导出抽卡记录", Filter = "JSON 文件 (*.json)|*.json",
            FileName = $"gacha-records-{(_currentUid.Length > 0 ? _currentUid : "local")}.json",
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        try
        {
            File.WriteAllText(dialog.FileName, JsonSerializer.Serialize(_archive, ExportOptions));
            _notice = $"已导出 {_archive.Records.Count} 条记录：{dialog.FileName}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _notice = $"导出失败：{ex.Message}";
        }
        SetNotice();
    }

    // ---------------- 构建辅助 ----------------

    private static BitmapImage? LoadAvatarImage(string name)
    {
        if (string.IsNullOrEmpty(name) || name is "." or ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
        if (AvatarCache.TryGetValue(name, out var cached)) return cached;
        BitmapImage? image = null;
        try
        {
            // 优先级：随程序附带的头像资源（wiki 整人像，干净完整）→ 查看详情页裁出的角色头像（data/gacha/avatars，
            // 只给没有内置图的角色兜底；OCR 推算的卡片矩形有偏差，裁出的人像可能不完整，真机 2026-12-20 实测）。
            var path = Path.Combine(AppContext.BaseDirectory, "assets", "gacha", "avatars", name + ".png");
            if (!File.Exists(path) && _avatarRoot.Length > 0)
                path = Path.Combine(_avatarRoot, name + ".png");
            if (File.Exists(path))
            {
                image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.DecodePixelWidth = 192;
                image.UriSource = new Uri(path, UriKind.Absolute);
                image.EndInit();
                image.Freeze();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or UriFormatException or NotSupportedException or ArgumentException)
        {
            image = null;
        }
        AvatarCache[name] = image;
        return image;
    }

    private static Border Avatar(string name, double size)
    {
        var image = LoadAvatarImage(name);
        if (image is not null)
        {
            // 横幅裁切（查看详情页截的人像横幅，宽>高）完整缩放显示，能看到整段人像；
            // 竖版资源图（wiki 立绘）撑满裁齐，顶部对齐保住头。
            var landscape = image.PixelWidth > image.PixelHeight;
            var brush = new ImageBrush(image)
            {
                Stretch = landscape ? Stretch.Uniform : Stretch.UniformToFill,
                AlignmentY = AlignmentY.Top,
            };
            var framed = new Border
            {
                Width = size, Height = size, CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1),
                Background = brush,
            };
            framed.SetResourceReference(Border.BorderBrushProperty, "GachaAvatarBorder");
            return framed;
        }
        var first = string.IsNullOrEmpty(name) || name == "?" ? "✦" : name[..1];
        var initial = new TextBlock
        {
            Text = first, FontSize = Math.Max(18, size / 3), FontWeight = FontWeights.Bold,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        initial.SetResourceReference(TextBlock.ForegroundProperty, AccentKey);
        var avatar = new Border
        {
            Width = size, Height = size, CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1), Child = initial,
        };
        avatar.SetResourceReference(Border.BackgroundProperty, "GachaAvatar");
        avatar.SetResourceReference(Border.BorderBrushProperty, "GachaAvatarBorder");
        return avatar;
    }

    private static TextBlock Label(string text, double size, string colorKey, bool bold = false, bool wrap = false,
        Thickness margin = default, TextAlignment align = TextAlignment.Left, bool center = false)
    {
        var block = new TextBlock
        {
            Text = text, FontSize = size,
            FontWeight = bold ? FontWeights.Bold : FontWeights.Normal,
            TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
            Margin = margin, TextAlignment = align, VerticalAlignment = VerticalAlignment.Center,
        };
        block.SetResourceReference(TextBlock.ForegroundProperty, colorKey);
        if (center) block.HorizontalAlignment = HorizontalAlignment.Center;
        return block;
    }

    private static Border Panel(UIElement child, double padX = 20, double padY = 16)
    {
        var border = new Border
        {
            Child = child, Padding = new Thickness(padX, padY, padX, padY), Margin = new Thickness(0, 0, 0, 14),
            CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1),
        };
        border.SetResourceReference(Border.BackgroundProperty, PanelKey);
        border.SetResourceReference(Border.BorderBrushProperty, BorderKey);
        return border;
    }

    private Border HeroPanel(UIElement child)
    {
        var border = new Border
        {
            Child = child, Padding = new Thickness(22, 16, 22, 14), Margin = new Thickness(0, 0, 0, 14),
            Style = (Style)Resources["GachaHero"],
        };
        return border;
    }
}
