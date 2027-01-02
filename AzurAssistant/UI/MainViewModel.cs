using System.Text.Json;
using System.IO;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Globalization;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AzurAssistant.Contracts;
using AzurAssistant.Runtime;
using System.Diagnostics;
using AzurAssistant.Composition;
using AzurAssistant.Features.Commissions;
using AzurAssistant.Features.HomeCenter;
using AzurAssistant.Features.NavigationTest;
using AzurAssistant.Game.Navigation;
using AzurAssistant.Platform;

namespace AzurAssistant.UI;

public sealed partial class MainViewModel(CapturePreviewService preview, DailyLogStore? log = null, TaskRunner? runner = null, IGameTask? task = null,
    Action? restartElevated = null, AutomationController? automation = null, bool runDailyFromCommandLine = false,
    Func<string, string, string?>? applyHotkeys = null, string? routesDirectory = null) : INotifyPropertyChanged
{
    private FrameSnapshot? _displayedFrame;
    private bool _previewWindowVisible = true;
    private bool _sessionPreview, _lastImageVisible;
    private long _nextPresentation;
    private (bool Busy, bool Paused, string Status, PreviewState State, string Message, long Error, string Page) _lastPresentation;

    // Keep the fast control clock. Rendering and collection notifications have a separate cadence.
    internal void RefreshPresentation()
    {
        if (!LowPerformanceMode) { _nextPresentation = 0; Refresh(); return; }
        var current = preview.Current;
        var key = (IsBusy, IsPaused, TaskStatus, current.State, current.Message, log?.LatestErrorId ?? 0, SelectedPage);
        var now = Environment.TickCount64;
        if (key == _lastPresentation && now < _nextPresentation &&
            !(_previewWindowVisible && IsHomePage && ShowPreview && current.Frame is not null &&
              !ReferenceEquals(_displayedFrame, current.Frame) && Stopwatch.GetElapsedTime(0) - _lastPreviewUpdate >= TimeSpan.FromMilliseconds(400))) return;
        _lastPresentation = key;
        _nextPresentation = now + (_previewWindowVisible ? 280 : 950);
        if (_previewWindowVisible && IsDailyPage)
            foreach (var group in AllHomeBuildings()) group.Refresh();
        Refresh(DateTimeOffset.UtcNow, periodic: true);
    }

    internal void SetPreviewWindowVisible(bool visible)
    {
        if (_previewWindowVisible == visible) return;
        _previewWindowVisible = visible;
        if (!visible) ClearPreview();
        else if (LowPerformanceMode) { _nextPresentation = 0; RefreshPresentation(); }
    }

    private void ClearPreview()
    {
        _displayedFrame = null;
        if (PreviewImage is null) return;
        PreviewImage = null;
        Notify(nameof(PreviewImage));
        Notify(nameof(ShowPlaceholder));
    }

    internal static BitmapSource CreatePreviewBitmap(FrameSnapshot frame)
    {
        // WPF 同步复制像素。只有完整且从零开始的紧密数组可以直接传入。
        var pixels = frame.Pixels;
        var data = MemoryMarshal.TryGetArray(pixels, out var segment)
            && segment is { Offset: 0, Array: { } array } && segment.Count == array.Length
            && (long)frame.Stride * frame.Height == array.Length
            ? array : pixels.ToArray();
        var bitmap = BitmapSource.Create(frame.Width, frame.Height, 96, 96, PixelFormats.Bgr32, null, data, frame.Stride);
        bitmap.Freeze();
        return bitmap;
    }
    private PreviewSnapshot? _lastSnapshot;
    private long _lastLog;
    private static readonly TimeSpan ErrorIndicatorDuration = TimeSpan.FromSeconds(10);
    private DateTimeOffset _overlayErrorUntil;
    private DateTimeOffset _dailyErrorUntil;
    private DateTimeOffset _realtimeErrorUntil;
    private string? _lastLogError;
    private bool _initialized;
    private string _selectedPage = "home";
    private AssistantSettings _localSettings = new();
    private TimeSpan _lastPreviewUpdate;
    private string? _displayedDailyOrder;
    private bool _exitGameSettingsExpanded;
    private string? _exitGameDelayText;
    private string? _pauseHotkeyText;
    private string? _stopHotkeyText;
    public ObservableCollection<DailyTaskOption> OrderedDailyTasks { get; } = [];
    private TaskRunner? Runner => automation?.Runner ?? runner;
    private bool IsBusy => automation?.IsBusy ?? (Runner?.IsRunning == true);
    private AssistantSettings Settings => automation?.Settings ?? _localSettings;
    public event Action<bool>? ThemeChanged;
    public bool IsRestarting { get; private set; }
    public bool RestartRequested { get; private set; }
    public event PropertyChangedEventHandler? PropertyChanged;
    public ObservableCollection<string> Logs { get; } = [];
    public BitmapSource? PreviewImage { get; private set; }
    public string StateText { get; private set; } = "未连接";
    public string Message { get; private set; } = "连接游戏后，这里将显示实时画面。";
    public string FrameInfo { get; private set; } = "等待画面";
    public string FrameTime { get; private set; } = "—";
    public bool IsLive { get; private set; }
    public bool CanConnect => !preview.IsRunning && !IsRestarting && !IsBusy && !IsUpdateBusy;
    public bool CanStop => preview.IsRunning;
    public bool ShowPlaceholder => PreviewImage is null;
    public bool IsFaulted { get; private set; }
    public string PreviewHint => IsFaulted ? "画面暂不可用" : "等待游戏画面";
    public string ConnectLabel => IsFaulted ? "重新连接" : "连接游戏";

    public string SelectedPage
    {
        get => _selectedPage;
        set
        {
            if (!IsAvailablePage(value) || value == _selectedPage) return;
            _pointLocationCancellation?.Cancel();
            _selectedPage = value;
            if (!IsHomePage) ClearPreview();
            Notify(string.Empty);
        }
    }
    public bool IsHomePage => SelectedPage == "home";
    public bool IsDailyPage => SelectedPage == "daily";
    public bool IsRealtimePage => SelectedPage == "realtime";
    public bool IsRouteLibraryPage => SelectedPage == "routes";
    internal LogLocation LogPaths { get; init; } = new(AssistantPaths.Current);
    internal bool InitialProgramLogs { get; init; }
    public string ActiveLogPath => log?.DirectoryPath ?? AssistantPaths.Current.DefaultLogDirectory;
    internal string MarkerLogDirectory => ActiveLogPath;
    public bool UseProgramLogs => Settings.SaveLogsInProgramDirectory;
    public bool UseUserLogs => !UseProgramLogs;
    public bool CanChangeLogLocation { get; private set; } = true;
    private string? _logLocationError;
    public string LogLocationHint => string.Join(Environment.NewLine, new[]
    {
        log?.LocationWarning,
        _logLocationError,
        UseProgramLogs ? "程序目录可能由多位 Windows 用户共用，日志和截图可能对其他用户可见。" : null,
        UseProgramLogs != InitialProgramLogs ? "重启助手后生效，历史日志保留在原位置。" : null
    }.Where(x => !string.IsNullOrEmpty(x)));

    internal async Task SelectLogLocationAsync(bool program)
    {
        if (!CanChangeLogLocation || UseProgramLogs == program) return;
        CanChangeLogLocation = false;
        _logLocationError = "正在检查日志目录…";
        Notify(nameof(CanChangeLogLocation));
        Notify(nameof(LogLocationHint));
        try
        {
            _logLocationError = await Task.Run(() => LogPaths.Check(program));
            if (_logLocationError is null)
            {
                if (automation is not null) _logLocationError = automation.SaveLogLocation(program);
                else _localSettings = _localSettings with { SaveLogsInProgramDirectory = program };
            }
            if (_logLocationError is not null) log?.Write(_logLocationError, LogLevel.Warning);
        }
        finally
        {
            CanChangeLogLocation = true;
            Notify(nameof(UseProgramLogs));
            Notify(nameof(UseUserLogs));
            Notify(nameof(CanChangeLogLocation));
            Notify(nameof(LogLocationHint));
        }
    }
    public bool IsRouteEditorPage => SelectedPage == "route-editor";
    public bool IsRoutesPage => IsRouteLibraryPage || IsRouteEditorPage;
    public bool IsCloudPage => SelectedPage == "cloud";
    public bool IsToolsPage => SelectedPage == "tools";
    public bool IsSettingsPage => SelectedPage == "settings";
    private static bool IsAvailablePage(string page) => page is "home" or "daily" or "realtime" or "routes" or "route-editor" or "cloud" or "tools" or "settings";
    public string PageTitle => SelectedPage switch { "daily" => "一条龙", "realtime" => "实时辅助", "routes" => "路线运行", "route-editor" => "路线编辑", "cloud" => "云游戏", "tools" => "实用工具", "settings" => "设置", _ => "控制台" };
    public bool CanConfigure => !IsBusy && !IsRestarting && !IsUpdateBusy;
    public bool IsUpdateBusy { get; private set; }
    public string UpdateStatus { get; private set; } = "GitHub 更新仓库尚未配置";
    public string? PendingUpdateVersion { get; private set; }
    public bool HasPendingUpdate => PendingUpdateVersion is not null;
    public string PendingUpdateLabel => $"安装更新 v{PendingUpdateVersion}";
    public double DownloadPercent { get; private set; }
    public bool IsDownloading { get; private set; }
    internal void SetPendingVersion(string? version)
    {
        PendingUpdateVersion = version;
        Notify(nameof(HasPendingUpdate)); Notify(nameof(PendingUpdateLabel));
    }
    internal void SetDownloadProgress(UpdateDownloadProgress? value)
    {
        IsDownloading = value is not null;
        if (value is { } progress)
        {
            const double mb = 1024 * 1024;
            DownloadPercent = 100d * progress.BytesReceived / Math.Max(1L, progress.TotalBytes);
            var speed = progress.BytesPerSecond >= mb ? $"{progress.BytesPerSecond / mb:0.#} MB/s"
                : $"{progress.BytesPerSecond / 1024d:0.#} KB/s";
            UpdateStatus = $"正在下载安装包　{progress.BytesReceived / mb:0.#} MB / {progress.TotalBytes / mb:0.#} MB　{speed}";
            Notify(nameof(UpdateStatus)); Notify(nameof(DownloadPercent));
        }
        Notify(nameof(IsDownloading));
    }
    public bool CanCheckUpdates => !IsUpdateBusy && !IsRestarting;
    public void SetUpdateStatus(bool busy, string status)
    { IsUpdateBusy = busy; UpdateStatus = status; Notify(string.Empty); }
    public bool CanStartDaily => automation is not null && CanConfigure && !HasSettingsError
        && !(ExitGame && HasExitGameDelayError)
        && (!CustomRoutes || Settings.DailyRoutes.Count > 0)
        && (CustomRoutes || LaunchGame || EnterGame || ExitGame || DailyFeatureOrder.Choices.Any(c => c.Selected(Settings)));
    public bool CanStartRealtime => automation is not null && CanConfigure && Settings.HasRealtimeSelection;
    public GameStatusColor DailyRunStatus { get; private set; }
    public GameStatusColor RealtimeRunStatus { get; private set; }
    public bool CanStartNavigation => automation is not null && CanConfigure && !HasSettingsError;
    private string _navigationX = "";
    private string _navigationY = "";
    public string NavigationX { get => _navigationX; set { _navigationX = value; Notify(); Notify(nameof(CanMoveToCoordinate)); } }
    public string NavigationY { get => _navigationY; set { _navigationY = value; Notify(); Notify(nameof(CanMoveToCoordinate)); } }
    public bool CanMoveToCoordinate => CanStartNavigation && TryNavigationTarget(out _, out _);
    public IReadOnlyList<NavigationMap> NavigationMaps => automation?.NavigationMaps ?? [];
    private NavigationMap? _teleportMap = DefaultTeleportMap(automation);
    private NavigationTeleport? _teleport = DefaultTeleportMap(automation)?.Teleports.FirstOrDefault();
    private static NavigationMap? DefaultTeleportMap(AutomationController? controller) =>
        controller?.NavigationMaps.FirstOrDefault(map => map.Id == "200000") ?? controller?.NavigationMaps.FirstOrDefault();
    public NavigationMap? SelectedTeleportMap
    {
        get => _teleportMap;
        set
        {
            if (value is null || value == _teleportMap || !NavigationMaps.Contains(value)) return;
            // Clear the old selection before replacing its item collection, then select an item from the new collection.
            _teleport = null; Notify(nameof(SelectedTeleport));
            _teleportMap = value; Notify(); Notify(nameof(TeleportChoices));
            _teleport = value.Teleports.FirstOrDefault(); Notify(nameof(SelectedTeleport));
        }
    }
    public IReadOnlyList<NavigationTeleport> TeleportChoices => SelectedTeleportMap?.Teleports ?? [];
    public NavigationTeleport? SelectedTeleport { get => _teleport; set { if (value is null || !TeleportChoices.Contains(value)) return; _teleport = value; Notify(); } }
    private string MapName(string id) => NavigationMaps.FirstOrDefault(m => m.Id == id)?.Name ?? (id == "200000" ? "夏露露村" : id);
    public string NavigationMapText => automation?.NavigationStatus?.Position is { } p ? MapName(p.MapId) : "当前地图未确认";
    public string NavigationCoordinateText => automation?.NavigationStatus is { Position: { } p } state
        ? $"X {p.X:F1}  Y {p.Y:F1}  角度\u00a0{(state.FacingDegrees is { } angle ? angle.ToString("F1", CultureInfo.CurrentCulture) + "°" : "—")}" : "—";
    public string NavigationObservationText => IsPaused ? "已暂停，继续后重新定位"
        : automation?.NavigationStatus is not { } state ? "尚未定位"
        : DateTimeOffset.Now - state.ObservedAt > TimeSpan.FromSeconds(1.5) ? "上次观测，当前坐标待更新"
        : state.Position is null ? "未确认角色坐标" : "定位有效";
    private bool TryNavigationTarget(out double x, out double y)
    {
        y = 0;
        return double.TryParse(NavigationX, NumberStyles.Float, CultureInfo.InvariantCulture, out x)
            && double.TryParse(NavigationY, NumberStyles.Float, CultureInfo.InvariantCulture, out y)
            && double.IsFinite(x) && double.IsFinite(y) && x >= 0 && y >= 0 && x < 8192 && y < 8192;
    }
    public void StartNavigation(NavigationTestMode mode)
    {
        if (!CanStartNavigation) return;
        var x = 0d; var y = 0d;
        if (mode == NavigationTestMode.Move && !TryNavigationTarget(out x, out y)) return;
        automation?.StartNavigation(new(mode, x, y, mode == NavigationTestMode.Teleport ? SelectedTeleportMap?.Id : null,
            mode == NavigationTestMode.Teleport ? SelectedTeleport?.Id : null)); Refresh();
    }
    public void UseObservedCoordinate()
    {
        if (automation?.NavigationStatus is not { Position: { } p }) return;
        NavigationX = p.X.ToString("F1", CultureInfo.InvariantCulture);
        NavigationY = p.Y.ToString("F1", CultureInfo.InvariantCulture);
    }
    private CommissionOptions? _commissionDraft;
    private string? _dailyCategory;
    private readonly Dictionary<string, string> _claimLimitDrafts = new();
    // Keep option collection identities stable through the periodic status refresh so an open popup retains focus.
    private static readonly IReadOnlyList<string> DailyCategories = Array.AsReadOnly(
        Features.Commissions.CommissionOptions.DailyChoices.Select(d => d.Category).Distinct().ToArray());
    private static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> DailyNamesByCategory =
        Features.Commissions.CommissionOptions.DailyChoices.GroupBy(d => d.Category).ToDictionary(
            group => group.Key, group => (IReadOnlyList<string>)Array.AsReadOnly(group.Select(d => d.Name).ToArray()));
    private static readonly IReadOnlyDictionary<string, IReadOnlyList<int>> DailyTiers =
        Features.Commissions.CommissionOptions.DailyChoices.ToDictionary(d => d.Name,
            d => (IReadOnlyList<int>)Array.AsReadOnly(Enumerable.Range(d.MinDifficulty, d.MaxDifficulty - d.MinDifficulty + 1).ToArray()));
    private CommissionOptions CommissionOptions => _commissionDraft ?? Features.Commissions.CommissionOptions.ForEditing(
        Settings.GroupCommission, automation?.CommissionSettings?.Current ?? new(), Settings.DailyCommissions);
    public IReadOnlyList<string> DailyCategoryChoices => DailyCategories;
    public string DailyCategory
    {
        get => _dailyCategory ?? Features.Commissions.CommissionOptions.DailyChoices
            .SingleOrDefault(d => d.Name == DailyDungeon)?.Category ?? "";
        set
        {
            if (!DailyCategoryChoices.Contains(value) || value == DailyCategory) return;
            _dailyCategory = value;
            // Require an explicit target after changing category; never substitute a resource-consuming dungeon.
            if (!DailyDungeonChoices.Contains(DailyDungeon))
                SetCommissionDraft(CommissionOptions with { DailyDungeon = "" });
            Notify(string.Empty);
        }
    }
    public IReadOnlyList<string> DailyDungeonChoices => DailyNamesByCategory.GetValueOrDefault(DailyCategory) ?? Array.Empty<string>();
    public IReadOnlyList<string> WeeklyDungeonChoices => Features.Commissions.CommissionOptions.WeeklyChoices;
    public IReadOnlyList<StoryChapterChoice> StoryChapterChoices => Features.Commissions.CommissionOptions.StoryChapters;
    public IReadOnlyList<string> StoryDungeonChoices => Features.Commissions.CommissionOptions.GetStoryChoices(StoryChapter);
    public int StoryChapter
    {
        get => CommissionOptions.StoryChapter;
        set
        {
            if (!StoryChapterChoices.Any(c => c.Number == value) || value == StoryChapter) return;
            SetCommissionDraft(CommissionOptions with { StoryChapter = value, StoryDungeon = "" });
        }
    }
    public string StoryDungeon
    {
        get => CommissionOptions.StoryDungeon;
        set { if (StoryDungeonChoices.Contains(value)) SetCommissionDraft(CommissionOptions with { StoryDungeon = value }); }
    }
    public string StoryTeam { get => CommissionOptions.StoryTeamName; set => SetCommissionDraft(CommissionOptions with { StoryTeamName = value }); }
    public IReadOnlyList<string> CrisisDungeonChoices => Features.Commissions.CommissionOptions.GetCrisisChoices(CrisisDifficulty);
    public IReadOnlyList<string> SpecialDungeonChoices => Features.Commissions.CommissionOptions.GetSpecialChoices(CrisisDifficulty);
    public bool CrisisSpecialEnabled
    {
        get => CommissionOptions.CrisisSpecialEnabled;
        set => SetCommissionDraft(CommissionOptions with { CrisisSpecialEnabled = value });
    }
    public bool CrisisNormalEnabled
    {
        get => CommissionOptions.CrisisNormalEnabled;
        set => SetCommissionDraft(CommissionOptions with { CrisisNormalEnabled = value });
    }
    public string CrisisOrderDescription => (CrisisSpecialEnabled, CrisisNormalEnabled) switch
    {
        (true, true) => "先刷惊喜副本，再刷普通副本",
        (true, false) => "仅刷惊喜副本",
        (false, true) => "仅刷普通副本",
        _ => "未选择刷取类型，本任务将跳过"
    };
    public bool DailyClaimLimitEnabled { get => CommissionOptions.DailyClaimLimitEnabled; set => SetCommissionDraft(CommissionOptions with { DailyClaimLimitEnabled = value }); }
    public bool WeeklyClaimLimitEnabled { get => CommissionOptions.WeeklyClaimLimitEnabled; set => SetCommissionDraft(CommissionOptions with { WeeklyClaimLimitEnabled = value }); }
    public IReadOnlyList<string> AncestralChapterChoices => Features.Commissions.CommissionOptions.AncestralChapters;
    public string AncestralChapter
    {
        get => CommissionOptions.AncestralChapter;
        set { if (AncestralChapterChoices.Contains(value)) SetCommissionDraft(CommissionOptions with { AncestralChapter = value }); }
    }
    public bool AncestralClaimLimitEnabled { get => CommissionOptions.AncestralClaimLimitEnabled; set => SetCommissionDraft(CommissionOptions with { AncestralClaimLimitEnabled = value }); }
    public bool StoryClaimLimitEnabled { get => CommissionOptions.StoryClaimLimitEnabled; set => SetCommissionDraft(CommissionOptions with { StoryClaimLimitEnabled = value }); }
    public bool CrisisSpecialClaimLimitEnabled { get => CommissionOptions.CrisisSpecialClaimLimitEnabled; set => SetCommissionDraft(CommissionOptions with { CrisisSpecialClaimLimitEnabled = value }); }
    public bool CrisisNormalClaimLimitEnabled { get => CommissionOptions.CrisisNormalClaimLimitEnabled; set => SetCommissionDraft(CommissionOptions with { CrisisNormalClaimLimitEnabled = value }); }
    public string DailyClaimLimitText { get => ClaimLimitText(nameof(DailyClaimLimitText), CommissionOptions.DailyClaimLimit); set => SetClaimLimitText(nameof(DailyClaimLimitText), value); }
    public string WeeklyClaimLimitText { get => ClaimLimitText(nameof(WeeklyClaimLimitText), CommissionOptions.WeeklyClaimLimit); set => SetClaimLimitText(nameof(WeeklyClaimLimitText), value); }
    public string AncestralClaimLimitText { get => ClaimLimitText(nameof(AncestralClaimLimitText), CommissionOptions.AncestralClaimLimit); set => SetClaimLimitText(nameof(AncestralClaimLimitText), value); }
    public string StoryClaimLimitText { get => ClaimLimitText(nameof(StoryClaimLimitText), CommissionOptions.StoryClaimLimit); set => SetClaimLimitText(nameof(StoryClaimLimitText), value); }
    public string CrisisSpecialClaimLimitText { get => ClaimLimitText(nameof(CrisisSpecialClaimLimitText), CommissionOptions.CrisisSpecialClaimLimit); set => SetClaimLimitText(nameof(CrisisSpecialClaimLimitText), value); }
    public string CrisisNormalClaimLimitText { get => ClaimLimitText(nameof(CrisisNormalClaimLimitText), CommissionOptions.CrisisNormalClaimLimit); set => SetClaimLimitText(nameof(CrisisNormalClaimLimitText), value); }
    private string ClaimLimitText(string name, int value) => _claimLimitDrafts.GetValueOrDefault(name) ?? value.ToString(CultureInfo.InvariantCulture);
    private void SetClaimLimitText(string name, string value)
    {
        _claimLimitDrafts[name] = value ?? "";
        _commissionDraft ??= CommissionOptions;
        _commissionError = null;
        CommissionNote = "委托设置尚未保存；运行中的任务保持原设置";
        Notify(name); Notify(nameof(CommissionNote)); Notify(nameof(CommissionError));
    }
    private static int ParseClaimLimit(bool enabled, string text, int saved, string name)
    {
        if (!enabled) return saved;
        if (!int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var count) || count is < 1 or > 999)
            throw new System.IO.InvalidDataException($"{name}领取次数请输入 1–999 的整数，按领取份数计算。");
        return count;
    }
    public IReadOnlyList<int> SixDifficulties { get; } = [1, 2, 3, 4, 5, 6];
    public IReadOnlyList<int> DailyDifficulties => DailyTiers.GetValueOrDefault(DailyDungeon ?? "") ?? Array.Empty<int>();
    public string DailyDungeon
    {
        get => CommissionOptions.DailyDungeon;
        set
        {
            var d = Features.Commissions.CommissionOptions.DailyChoices.SingleOrDefault(x => x.Name == value && x.Category == DailyCategory);
            if (d is not null) SetCommissionDraft(CommissionOptions with { DailyDungeon = value, DailyDifficulty = Math.Clamp(DailyDifficulty, d.MinDifficulty, d.MaxDifficulty) });
        }
    }
    public int DailyDifficulty { get => CommissionOptions.DailyDifficulty; set { if (DailyDifficulties.Contains(value)) SetCommissionDraft(CommissionOptions with { DailyDifficulty = value }); } }
    public string WeeklyDungeon { get => CommissionOptions.WeeklyDungeon; set { if (WeeklyDungeonChoices.Contains(value)) SetCommissionDraft(CommissionOptions with { WeeklyDungeon = value }); } }
    public int WeeklyDifficulty { get => CommissionOptions.WeeklyDifficulty; set { if (SixDifficulties.Contains(value)) SetCommissionDraft(CommissionOptions with { WeeklyDifficulty = value }); } }
    public int CrisisDifficulty
    {
        get => CommissionOptions.CrisisDifficulty;
        set
        {
            if (!SixDifficulties.Contains(value) || value == CrisisDifficulty) return;
            var normal = Features.Commissions.CommissionOptions.GetCrisisChoices(value);
            SetCommissionDraft(CommissionOptions with
            {
                CrisisDifficulty = value,
                CrisisNormal = normal.Contains(CrisisNormal) ? CrisisNormal : "",
                CrisisSpecial = ""
            });
        }
    }
    public string CrisisNormal
    {
        get => CommissionOptions.CrisisNormal;
        set { if (string.IsNullOrEmpty(value) || CrisisDungeonChoices.Contains(value)) SetCommissionDraft(CommissionOptions with { CrisisNormal = value ?? "" }); }
    }
    public string CrisisSpecial
    {
        get => CommissionOptions.CrisisSpecial;
        set { if (SpecialDungeonChoices.Contains(value)) SetCommissionDraft(CommissionOptions with { CrisisSpecial = value }); }
    }
    public string CommissionTeam { get => CommissionOptions.TeamName; set => SetCommissionDraft(CommissionOptions with { TeamName = value }); }
    public string CommissionNote { get; private set; } = "请先手动三星通关所选难度";
    public string? CommissionError => _commissionError ?? automation?.CommissionSettings?.Error;
    private string? _commissionError;
    public string WeeklyProgressText
    {
        get
        {
            try { return $"本周刷取次数：{automation?.WeeklyFor("")?.Claimed ?? 0}/3 次"; }
            catch (System.IO.IOException) { return "周本记录暂时无法读取"; }
            catch (UnauthorizedAccessException) { return "周本记录暂时无法读取"; }
        }
    }
    private void SetCommissionDraft(CommissionOptions value)
    { if (value == CommissionOptions) return; _commissionDraft = value; _commissionError = null; CommissionNote = "委托设置尚未保存；运行中的任务保持原设置"; Notify(string.Empty); }
    private string[] _taskGroupNames = [];
    private bool _switchingTaskGroup;
    public IReadOnlyList<string> TaskGroupNames
    {
        get
        {
            var names = Settings.InactiveTaskGroups.Select(g => g.Name).Append(Settings.ActiveTaskGroup)
                .Where(n => n != AssistantSettings.DefaultTaskGroup).Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(n => n, StringComparer.CurrentCulture).Prepend(AssistantSettings.DefaultTaskGroup).ToArray();
            if (!_taskGroupNames.SequenceEqual(names)) _taskGroupNames = names;
            return _taskGroupNames;
        }
    }
    public bool CanDeleteTaskGroup => Settings.ActiveTaskGroup != AssistantSettings.DefaultTaskGroup;
    public string ActiveTaskGroup
    {
        get => Settings.ActiveTaskGroup;
        set { if (!_switchingTaskGroup && value is not null && value != Settings.ActiveTaskGroup) SwitchTaskGroup(value); }
    }

    public string? SwitchTaskGroup(string name, bool create = false, bool removeCurrent = false)
    {
        if (_switchingTaskGroup || !CanConfigure) return "请先停止当前任务。";
        _switchingTaskGroup = true;
        try { return ChangeTaskGroup(name, create, removeCurrent); }
        finally { _switchingTaskGroup = false; }
    }

    private string? ChangeTaskGroup(string name, bool create, bool removeCurrent)
    {
        name = name.Trim();
        var groups = Settings.InactiveTaskGroups.ToList();
        if (create)
        {
            if (groups.Count >= 9) return "最多可保存十个任务组。";
            if (name.Length is 0 or > 10 || name.Any(char.IsControl) || name.Sum(c => c <= 127 ? 1 : 2) > 12)
                return "名称最多六个汉字或十个英文字母，混合输入最多十二个宽度单位。";
            if (TaskGroupNames.Contains(name, StringComparer.OrdinalIgnoreCase)) return "已有同名任务组。";
        }
        if (removeCurrent && !CanDeleteTaskGroup) return "默认任务组须保留。";
        var target = groups.Find(g => g.Name == name);
        if (!create && target is null) return "任务组不存在。";
        if (!SaveCommissionSettings()) return CommissionError ?? "请检查委托配置。";
        var current = Settings;
        // Serialize as the daily base type so profiles contain only task options.
        var snapshot = System.Text.Json.JsonSerializer.SerializeToElement<DailyTaskSettings>(current)
            .Deserialize<DailyTaskSettings>()! with { GroupCommission = System.Text.Json.JsonSerializer.SerializeToElement(CommissionOptions) };
        if (target is not null) groups.Remove(target);
        if (!removeCurrent) groups.Add(new(current.ActiveTaskGroup, snapshot) { Id = current.ActiveTaskGroupId });
        var next = (target?.Tasks ?? new DailyTaskSettings { EnterGame = false, HomeDining = false, HomeHatchery = false, GroupCommission = System.Text.Json.JsonSerializer.SerializeToElement(new CommissionOptions()) }).ApplyTo(current) with
        {
            ActiveTaskGroup = name, ActiveTaskGroupId = create ? Guid.NewGuid().ToString("N") : target?.Id,
            InactiveTaskGroups = groups.ToArray()
        };
        if (!SaveSettings(next)) return "任务组未能保存。";
        _commissionDraft = null;
        _dailyEntryRows = null;
        _dailyCategory = null;
        _claimLimitDrafts.Clear();
        Notify(string.Empty);
        return null;
    }

    public bool SaveCommissionSettings()
    {
        try
        {
            var options = CommissionOptions with
            {
                CrisisSpecial = (CrisisSpecial ?? "").Trim(),
                WeeklyClaimLimit = ParseClaimLimit(WeeklyClaimLimitEnabled, WeeklyClaimLimitText, CommissionOptions.WeeklyClaimLimit, "往厄残影"),
                AncestralClaimLimit = ParseClaimLimit(AncestralClaimLimitEnabled, AncestralClaimLimitText, CommissionOptions.AncestralClaimLimit, "祖灵战歌"),
                StoryClaimLimit = ParseClaimLimit(StoryClaimLimitEnabled, StoryClaimLimitText, CommissionOptions.StoryClaimLimit, "主线委托"),
                CrisisSpecialClaimLimit = ParseClaimLimit(CrisisSpecialEnabled && CrisisSpecialClaimLimitEnabled, CrisisSpecialClaimLimitText, CommissionOptions.CrisisSpecialClaimLimit, "危机惊喜副本"),
                CrisisNormalClaimLimit = ParseClaimLimit(CrisisNormalEnabled && CrisisNormalClaimLimitEnabled, CrisisNormalClaimLimitText, CommissionOptions.CrisisNormalClaimLimit, "危机普通副本")
            };
            options.Validate();
            if (Settings.GroupCommission is not null || Settings.InactiveTaskGroups.Length > 0)
            {
                if (!SaveSettings(Settings with { GroupCommission = System.Text.Json.JsonSerializer.SerializeToElement(options) })) return false;
                _commissionDraft = null;
            }
            else if (automation?.CommissionSettings is { } store)
            {
                if (!store.Save(options)) { _commissionError = store.Error; Notify(string.Empty); return false; }
                _commissionDraft = null;
            }
            else _commissionDraft = options;
            _dailyCategory = null;
            _commissionError = null; CommissionNote = "委托设置已保存；下次运行生效"; Notify(string.Empty); return true;
        }
        catch (System.IO.InvalidDataException ex) { _commissionError = ex.Message; Notify(string.Empty); return false; }
    }
    public void ResetWeeklyProgress() { automation?.ResetWeeklyProgress(""); Notify(string.Empty); }
    public string DailySelectionText => SelectionText(new[] { (LaunchGame, "启动游戏"), (EnterGame, "进入游戏") }
        .Concat(OrderedDailyTasks.Select(c => (c.IsSelected, c.Name))).Append((CustomRoutes, "自定义路线")).Append((ExitGame, "关闭游戏")).ToArray());
    public string RealtimeSelectionText => RealtimeNames(Settings);
    private static string RealtimeNames(AssistantSettings s) => SelectionText([(s.AutoSkipDialogue, "自动跳过对话"), (s.AutoPickup, "自动拾取采集物"),
        (!s.IsCloudMode && s.MinigamesEnabled && s.AutoLadder,"祖赞卡之梯"), (!s.IsCloudMode && s.MinigamesEnabled && s.AutoRhythm,"花灵演奏"),
        (!s.IsCloudMode && s.MinigamesEnabled && s.AutoLinkGame,"连连看"), (!s.IsCloudMode && s.MinigamesEnabled && s.AutoLockpick,"宝箱开锁"),
        (s.AutoCombat,"自动战斗"), (s.AutoMining, "自动挖矿"), (s.AutoLogging, "自动砍树"), (s.AutoTeleport, "自动点击传送"), (s.HideUid, "隐藏 UID")]);
    public bool ShowGameStatusBorder { get => Settings.ShowGameStatusBorder; set => SaveSettings(Settings with { ShowGameStatusBorder = value }); }
    public bool ShowGameStatusLog { get => Settings.ShowGameStatusLog; set => SaveSettings(Settings with { ShowGameStatusLog = value }); }
    public int GameStatusLogScalePercent
    {
        get => Settings.GameStatusLogScalePercent;
        set { if (value != Settings.GameStatusLogScalePercent && value is >= 50 and <= 200) SaveSettings(Settings with { GameStatusLogScalePercent = value }); }
    }
    public bool MinimizeToTray { get => Settings.MinimizeToTray; set => SaveSettings(Settings with { MinimizeToTray = value }); }
    public bool CloseToTray { get => Settings.CloseToTray; set => SaveSettings(Settings with { CloseToTray = value }); }
    private GameStatusColor IndicatorColor(DateTimeOffset now, DateTimeOffset errorUntil, bool active) =>
        active && IsPaused ? GameStatusColor.Paused : now < errorUntil ? GameStatusColor.Error : active ? GameStatusColor.Active : GameStatusColor.Idle;

    internal GameStatusColor OverlayColor(DateTimeOffset now) => IndicatorColor(now, _overlayErrorUntil, IsBusy);

    private void RecordStatusError(DateTimeOffset time, string? source)
    {
        var until = time + ErrorIndicatorDuration;
        if (until > _overlayErrorUntil) _overlayErrorUntil = until;
        if (source == AutomationController.DailyRunSource && until > _dailyErrorUntil) _dailyErrorUntil = until;
        if (source == AutomationController.RealtimeRunSource && until > _realtimeErrorUntil) _realtimeErrorUntil = until;
    }
    internal string RunningRealtimeNames => automation?.RunningRealtimeSelection is { } started ? RealtimeNames(started) : "";
    internal FrameSnapshot? OverlayFrame => preview.Current.Frame;
    public string GameExecutablePath { get => Settings.GameExecutablePath; set => SaveSettings(Settings with { GameExecutablePath = value }); }
    public string LaunchPathHint => string.IsNullOrWhiteSpace(Settings.GameExecutablePath)
        ? "请先在设置中选择游戏启动器" : Settings.GameExecutablePath;
    public bool AutoConnect { get => Settings.AutoConnect; set => SaveSettings(Settings with { AutoConnect = value }); }
    private LoginStartup? _loginStartup;
    private bool _startAtLogin;
    internal Func<bool>? ConfirmLoginStartup { get; set; }
    private const string LoginHint = "当前账户登录 Windows 后以管理员权限启动助手，无需再次确认。";
    public string LoginStartupHint { get; private set; } = LoginHint;
    internal void AttachLoginStartup(LoginStartup startup)
    {
        _loginStartup = startup;
        try
        {
            var state = startup.Initialize();
            _startAtLogin = state.Enabled;
            LoginStartupHint = state.Notice ?? LoginHint;
        }
        catch (Exception error) { LoginStartupHint = "登录项读取失败：" + error.Message; }
        Notify(nameof(StartAtLogin));
        Notify(nameof(LoginStartupHint));
    }
    public string? LoginRepairTarget { get; private set; }
    public bool CanRepairLogin => LoginRepairTarget is not null;
    private void SetLoginRepair(string? target)
    {
        LoginRepairTarget = target;
        Notify(nameof(LoginRepairTarget));
        Notify(nameof(CanRepairLogin));
    }
    public void CancelLoginRepair()
    {
        SetLoginRepair(null);
        LoginStartupHint = LoginHint;
        Notify(nameof(LoginStartupHint));
    }

    public bool StartAtLogin
    {
        get => _startAtLogin;
        set
        {
            if (value == _startAtLogin) return;
            SetLoginRepair(null);
            try
            {
                if (_loginStartup is null) throw new InvalidOperationException("当前测试环境未连接 Windows 登录项。");
                if (_loginStartup.SetEnabled(value, ConfirmLoginStartup)) _startAtLogin = value;
                LoginStartupHint = LoginHint;
            }
            catch (Exception error)
            {
                try { if (_loginStartup is not null) _startAtLogin = _loginStartup.Enabled; }
                catch (Exception) { /* Keep the last confirmed state when the scheduler cannot be queried. */ }
                LoginStartupHint = "登录项设置失败：" + error.Message;
                log?.Write(LoginStartupHint, LogLevel.Warning);
                if (value && !_startAtLogin)
                {
                    try
                    {
                        if (_loginStartup?.RepairFor(error) is { } target)
                        {
                            SetLoginRepair(target);
                            LoginStartupHint = $"当前安装目录权限不足。将从 GitHub 校验并安装同版本到 {target}，保留个人数据，完成后重启并启用自启动。";
                        }
                    }
                    catch (Exception ex) { LoginStartupHint = "无法准备自启动修复：" + ex.Message; }
                }
            }
            Notify();
            Notify(nameof(LoginStartupHint));
        }
    }

    public bool AutoRunDaily { get => Settings.AutoRunDaily; set => SaveSettings(Settings with { AutoRunDaily = value }); }
    public bool AutoContinueHardwareWarning { get => Settings.AutoContinueHardwareWarning; set => SaveSettings(Settings with { AutoContinueHardwareWarning = value }); }
    public bool RandomInteractionDelay { get => Settings.RandomInteractionDelay; set => SaveSettings(Settings with { RandomInteractionDelay = value }); }
    public bool LowPerformanceMode { get => Settings.LowPerformanceMode; set => SaveSettings(Settings with { LowPerformanceMode = value }); }
    public bool DarkMode
    {
        get => Settings.DarkMode;
        set { if (value != Settings.DarkMode && SaveSettings(Settings with { DarkMode = value })) ThemeChanged?.Invoke(value); }
    }
    public bool AutoUpdate { get => Settings.AutoUpdate; set => SaveSettings(Settings with { AutoUpdate = value }); }
    public bool EffectiveAutoUpdate => Settings.AutoUpdate;
    public bool UseMirrorChyan => Settings.UseMirrorChyan;
    public int UpdateSourceIndex
    {
        get => UseMirrorChyan ? 1 : 0;
        set
        {
            if (value is not (0 or 1) || (value == 1) == UseMirrorChyan) return;
            if (SaveSettings(Settings with { UseMirrorChyan = value == 1 }))
                SetUpdateStatus(false, $"当前更新源为{(UseMirrorChyan ? " Mirror酱" : " GitHub")}。");
        }
    }
    internal string ProtectedMirrorKey => Settings.ProtectedMirrorKey;
    internal bool SaveMirrorKey(string encrypted) => SaveSettings(Settings with { ProtectedMirrorKey = encrypted });

    public async Task<bool> InstallUpdateAsync(Func<bool> launchInstaller)
    {
        if (IsRestarting) return false;
        RestartRequested = true;
        IsRestarting = true;
        Notify(string.Empty);
        var started = false;
        try
        {
            await StopAsync();
            started = launchInstaller();
            return started;
        }
        finally { RestartRequested = started; IsRestarting = false; Notify(string.Empty); }
    }
    public bool EffectiveDarkMode => Settings.DarkMode;
    public string PauseHotkeyText => _pauseHotkeyText ?? Settings.PauseHotkey;
    public string StopHotkeyText => _stopHotkeyText ?? Settings.StopHotkey;
    public string EffectivePauseHotkey => Settings.PauseHotkey;
    public string EffectiveStopHotkey => Settings.StopHotkey;
    public string StopTaskTooltip => $"停止所有任务（{EffectiveStopHotkey}）";
    public string? HotkeyError { get; private set; }
    public bool HasHotkeyError => !string.IsNullOrEmpty(HotkeyError);
    public bool RecordHotkey(bool pause, string value)
    {
        if (pause) _pauseHotkeyText = value; else _stopHotkeyText = value;
        if (!HotkeyBinding.TryParsePair(PauseHotkeyText, StopHotkeyText, out _, out _, out var error))
        { ShowHotkeyValidationError(error!); return false; }
        HotkeyError = null;
        Notify(string.Empty);
        return true;
    }
    public bool CommitHotkeyEdit()
    {
        if (_pauseHotkeyText is null && _stopHotkeyText is null) return true;
        if (!HotkeyBinding.TryParsePair(PauseHotkeyText, StopHotkeyText, out var pauseBinding, out var stopBinding, out var error))
        { ShowHotkeyValidationError(error!); return false; }
        var previous = Settings;
        if (previous.PauseHotkey != pauseBinding.Text || previous.StopHotkey != stopBinding.Text)
        {
            if (applyHotkeys?.Invoke(pauseBinding.Text, stopBinding.Text) is { } registrationError)
            { ShowHotkeyValidationError(registrationError); return false; }
            if (!SaveSettings(previous with { PauseHotkey = pauseBinding.Text, StopHotkey = stopBinding.Text }))
            {
                var restoreError = applyHotkeys?.Invoke(previous.PauseHotkey, previous.StopHotkey);
                ShowHotkeyValidationError(restoreError ?? SettingsError ?? "快捷键保存失败。");
                return false;
            }
        }
        _pauseHotkeyText = null; _stopHotkeyText = null; HotkeyError = null;
        Notify(string.Empty);
        return true;
    }
    public void ShowHotkeyValidationError(string error) { HotkeyError = error; Notify(string.Empty); }
    public bool DisablePreview
    {
        get => !ShowPreview;
        set
        {
            if (!LowPerformanceMode) { SaveSettings(Settings with { ShowPreview = !value }); return; }
            if (value == !_sessionPreview) return;
            _sessionPreview = !value;
            if (value) ClearPreview();
            Notify(nameof(ShowPreview)); Notify(nameof(DisablePreview)); Notify(nameof(ShowPreviewFootnote));
            Refresh();
        }
    }
    public bool ShowPreview => LowPerformanceMode ? _sessionPreview : Settings.ShowPreview;
    public string PreviewPreferenceHint => LowPerformanceMode ? "低配模式默认隐藏预览，可在本次运行中开启" : "关闭后隐藏首页画面预览";
    public bool ShowPreviewFootnote => IsHomePage && ShowPreview;
    public bool ExitGame { get => Settings.ExitGame; set => SaveSettings(Settings with { ExitGame = value }); }
    public bool ExitGameSettingsExpanded
    {
        get => _exitGameSettingsExpanded;
        set { if (_exitGameSettingsExpanded == value) return; _exitGameSettingsExpanded = value; Notify(); }
    }
    public string ExitGameDelayText
    {
        get => _exitGameDelayText ?? Settings.ExitGameDelaySeconds.ToString(CultureInfo.InvariantCulture);
        set
        {
            _exitGameDelayText = value ?? "";
            if (int.TryParse(_exitGameDelayText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
                && seconds is >= 0 and <= 3600)
            {
                ExitGameDelayError = null;
                SaveSettings(Settings with { ExitGameDelaySeconds = seconds });
            }
            else ExitGameDelayError = "关闭前等待时间请输入 0–3600 的整数秒。";
            Notify(nameof(ExitGameDelayText));
            Notify(nameof(ExitGameDelayError));
            Notify(nameof(HasExitGameDelayError));
            Notify(nameof(CanStartDaily)); Notify(nameof(CanClickDaily)); Notify(nameof(DailyStartOpacity));
        }
    }
    public string? ExitGameDelayError { get; private set; }
    public bool HasExitGameDelayError => ExitGameDelayError is not null;
    public bool CloseAssistantAfterExitGame
    {
        get => Settings.CloseAssistantAfterExitGame;
        set => SaveSettings(Settings with { CloseAssistantAfterExitGame = value });
    }
    public bool LaunchGame { get => Settings.LaunchGame; set => SaveSettings(Settings with { LaunchGame = value }); }
    public bool EnterGame { get => Settings.EnterGame; set => SaveSettings(Settings with { EnterGame = value }); }
    public bool HasJourneyAccount => Settings.JourneyAccount.Length > 0;
    public string JourneyAccountHint => HasJourneyAccount
        ? $"手动运行使用当前登录账号。定时及单组托管仍使用旧绑定 {Settings.JourneyAccount}。" : "默认使用当前登录账号。";

    internal string? ClearLegacyAccount()
    {
        if (!CanConfigure || !HasJourneyAccount) return "请先结束当前任务。";
        try
        {
            // 先迁移旧账号和队列，解除定时及托管目标时不能把轮换记录一并丢掉。
            var options = DailyRotationOptions.Read(Settings);
            if (!SaveSettings(Settings with { JourneyAccount = "", DailyRotation = JsonSerializer.SerializeToElement(options) }))
                return "设置保存失败。";
            return null;
        }
        catch (InvalidDataException ex) { return ex.Message; }
    }
    public bool ClaimMail { get => Settings.ClaimMail; set => SaveSettings(Settings with { ClaimMail = value }); }
    public bool HomeDining { get => Settings.HomeDining; set => SaveSettings(Settings with { HomeDining = value }); }
    public bool HomeCakesOnly { get => Settings.HomeCakesOnly; set => SaveSettings(Settings with { HomeCakesOnly = value }); }
    public bool HomeHatchery { get => Settings.HomeHatchery; set => SaveSettings(Settings with { HomeHatchery = value }); }
    public bool HomeCollectHatched { get => Settings.HomeCollectHatched; set => SaveSettings(Settings with { HomeCollectHatched = value }); }
    public bool HomeStartHatching { get => Settings.HomeStartHatching; set => SaveSettings(Settings with { HomeStartHatching = value }); }
    public bool HomeAddSeeds { get => Settings.HomeAddSeeds; set => SaveSettings(Settings with { HomeAddSeeds = value }); }
    public bool HomeCraftMaterials { get => Settings.HomeCraftMaterials; set => SaveSettings(Settings with { HomeCraftMaterials = value }); }
    public bool HomeCraftFood { get => Settings.HomeCraftFood; set => SaveSettings(Settings with { HomeCraftFood = value }); }
    public bool HomeCraftGoods { get => Settings.HomeCraftGoods; set => SaveSettings(Settings with { HomeCraftGoods = value }); }
    public bool HomeCenter { get => Settings.HomeCenter; set => SaveSettings(Settings with { HomeCenter = value }); }
    internal IReadOnlyList<string> SettingsDisabledRecipes => Settings.HomeDisabledRecipes ?? [];
    internal IReadOnlyList<string> SettingsDisabledBuildings => Settings.HomeDisabledBuildings ?? [];
    private IReadOnlyList<HomeBuildingChoice>? _homeMaterialBuildings;
    private IReadOnlyList<HomeBuildingChoice>? _homeFoodBuildings;
    private IReadOnlyList<HomeBuildingChoice>? _homeGoodsBuildings;
    public IReadOnlyList<HomeBuildingChoice> HomeMaterialBuildings => _homeMaterialBuildings ??= CreateHomeBuildings(HomeCraftKind.Materials);
    public IReadOnlyList<HomeBuildingChoice> HomeFoodBuildings => _homeFoodBuildings ??= CreateHomeBuildings(HomeCraftKind.Food);
    public IReadOnlyList<HomeBuildingChoice> HomeGoodsBuildings => _homeGoodsBuildings ??= CreateHomeBuildings(HomeCraftKind.Goods);
    private IReadOnlyList<HomeBuildingChoice> CreateHomeBuildings(HomeCraftKind kind) => HomeCraftCatalog.Buildings
        .Where(building => building.Kind == kind)
        .Select(building => new HomeBuildingChoice(this, building.Name,
            building.Recipes.Select(recipe => new HomeRecipeChoice(this, building.Name, recipe)).ToArray())).ToArray();
    private IEnumerable<HomeBuildingChoice> AllHomeBuildings()
        => new[] { _homeMaterialBuildings, _homeFoodBuildings, _homeGoodsBuildings }.OfType<IReadOnlyList<HomeBuildingChoice>>().SelectMany(list => list);
    internal void SetHomeRecipeEnabled(string building, string name, bool enabled)
    {
        var key = building + "/" + name;
        var disabled = (Settings.HomeDisabledRecipes ?? []).ToList();
        if (enabled) disabled.Remove(key);
        else if (!disabled.Contains(key)) disabled.Add(key);
        SaveSettings(Settings with { HomeDisabledRecipes = disabled.ToArray() });
    }
    internal void SetHomeBuildingEnabled(string building, bool enabled)
    {
        var disabled = (Settings.HomeDisabledBuildings ?? []).ToList();
        if (enabled) disabled.Remove(building);
        else if (!disabled.Contains(building)) disabled.Add(building);
        SaveSettings(Settings with { HomeDisabledBuildings = disabled.ToArray() });
    }
    internal int GetHomeRecipeLimit(string building, string name)
    {
        var key = building + "/" + name;
        return Settings.HomeRecipeLimits is { } limits && limits.TryGetValue(key, out var limit)
            ? limit : DefaultHomeRecipeLimit(building);
    }
    internal static int DefaultHomeRecipeLimit(string building)
        => building == MillLayout.MillBuildingName ? HomeProductionOptions.DefaultMillRecipeLimit : AssistantSettings.DefaultHomeRecipeLimit;
    internal void SetHomeRecipeLimit(string building, string name, int limit)
    {
        if (GetHomeRecipeLimit(building, name) == limit) return;
        var key = building + "/" + name;
        var limits = (Settings.HomeRecipeLimits ?? new Dictionary<string, int>())
            .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);
        if (limit == DefaultHomeRecipeLimit(building)) limits.Remove(key);
        else limits[key] = limit;
        SaveSettings(Settings with { HomeRecipeLimits = limits });
    }
    public bool ClaimActivity { get => Settings.ClaimActivity; set => SaveSettings(Settings with { ClaimActivity = value }); }
    public bool ClaimBattlePass { get => Settings.ClaimBattlePass; set => SaveSettings(Settings with { ClaimBattlePass = value }); }
    public bool IsDailySelected(string id) => DailyFeatureOrder.Choices.Single(c => c.Id == id).Selected(Settings);
    public void SetDailySelected(string id, bool selected) => SaveSettings(DailyFeatureOrder.Choices.Single(c => c.Id == id).SetSelected(Settings, selected));
    public bool MoveDailyTask(string sourceId, string targetId, bool after)
    {
        var ids = OrderedDailyTasks.Select(c => c.Id).ToList();
        if (sourceId == targetId || !ids.Contains(sourceId) || !ids.Contains(targetId)) return false;
        ids.Remove(sourceId);
        ids.Insert(ids.IndexOf(targetId) + (after ? 1 : 0), sourceId);
        return SaveSettings(Settings with { DailyTaskOrder = string.Join(',', ids) });
    }
    public bool AutoSkipDialogue { get => Settings.AutoSkipDialogue; set => SaveSettings(Settings with { AutoSkipDialogue = value }); }
    public bool AutoPickup { get => Settings.AutoPickup; set => SaveSettings(Settings with { AutoPickup = value }); }
    internal PickupPreferences PickupAllowlist => Settings.PickupAllowlist;
    internal bool SavePickupAllowlist(PickupPreferences value) => SaveSettings(Settings with { PickupAllowlist = value });
    public bool MinigamesEnabled { get => Settings.MinigamesEnabled; set => SaveSettings(Settings with { MinigamesEnabled = value }); }
    public bool AutoLinkGame { get => Settings.AutoLinkGame; set => SaveSettings(Settings with { AutoLinkGame = value }); }
    public bool AutoLockpick { get => Settings.AutoLockpick; set => SaveSettings(Settings with { AutoLockpick = value }); }
    public bool MinigamesAvailable => !Settings.IsCloudMode;
    public bool AutoLadder { get => Settings.AutoLadder; set => SaveSettings(Settings with { AutoLadder = value }); }
    public bool AutoRhythm { get => Settings.AutoRhythm; set => SaveSettings(Settings with { AutoRhythm = value }); }
    public bool AutoCombat { get => Settings.AutoCombat; set => SaveSettings(Settings with { AutoCombat = value }); }
    public string CombatTemplateName { get => CombatTemplates.ResolveName(Settings.CombatTemplateName); set => SaveSettings(Settings with { CombatTemplateName = value }); }

    internal bool TryDeleteCombatTemplate(string name, Func<bool> confirm, out string? message)
    {
        try
        {
            message = CombatTemplateDeletionBlock(name);
            if (message is not null || !confirm()) return false;

            message = CombatTemplateDeletionBlock(name);
            if (message is not null) return false;

            CombatLibrary.Delete(name);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            message = "无法删除模板。" + ex.Message;
            return false;
        }
    }

    private string? CombatTemplateDeletionBlock(string name)
    {
        if (!CombatLibrary.CustomNames().Contains(name, StringComparer.OrdinalIgnoreCase))
            return "请选择已经保存的自定义战斗模板。";
        if (UsesTemplate(CombatTemplateName))
            return "实时辅助正在选用这个模板。请先切换到其他方案，再删除。";
        if (UsesTemplate(BossTemplate))
            return "每日 Boss 速刷正在选用这个模板，请先切换到其他方案。";
        if (IsRouteDraftOpen && UsesTemplate(DraftCombatTemplateName))
            return "当前路线草稿正在选用这个模板。请先切换到其他方案，再删除。";

        if (Directory.Exists(Routes.DirectoryPath))
        {
            foreach (var path in Directory.EnumerateFiles(Routes.DirectoryPath, "*.json"))
            {
                try
                {
                    var route = Routes.Read(path);
                    if (UsesTemplate(route.CombatTemplateName))
                        return $"路线「{route.Name}」正在选用这个模板。请先在路线里切换到其他方案，再删除。";
                }
                catch (Exception ex) when (ex is InvalidDataException or JsonException)
                {
                    // Only routes that can be loaded can select a template.
                }
            }
        }
        return CanConfigure ? null : "请先停止当前任务，再删除模板。";

        bool UsesTemplate(string? selected) => selected is not null &&
            string.Equals(CombatTemplates.ResolveName(selected), name, StringComparison.OrdinalIgnoreCase);
    }
    public bool AutoMining { get => Settings.AutoMining; set => SaveSettings(Settings with { AutoMining = value }); }
    public bool HideUid { get => Settings.HideUid; set => SaveSettings(Settings with { HideUid = value }); }
    public int RealtimeModeIndex { get => Settings.RealtimeFastMode ? 1 : 0; set { if (value is 0 or 1) SaveSettings(Settings with { RealtimeFastMode = value == 1 }); } }
    public bool PreferTeleportInList { get => Settings.PreferTeleportInList; set => SaveSettings(Settings with { PreferTeleportInList = value }); }
    public bool AutoTeleport { get => Settings.AutoTeleport; set => SaveSettings(Settings with { AutoTeleport = value }); }
    public bool AutoLogging { get => Settings.AutoLogging; set => SaveSettings(Settings with { AutoLogging = value }); }
    public string? SettingsError => automation?.SettingsError;
    public bool HasSettingsError => !string.IsNullOrWhiteSpace(SettingsError);
    public void Initialize()
    {
        if (_initialized) return;
        _initialized = true;
        automation?.StartConfigured(runDailyFromCommandLine);
        Refresh();
    }
    public bool ShowDailyRotation => automation?.RotationAvailable == true;
    internal AssistantSettings RotationSettings => Settings;
    internal string? SaveDailyRotation(DailyRotationOptions options, bool start)
    {
        if (automation is null || !ShowDailyRotation || !CanConfigure) return "当前无法设置多账号轮换。";
        if (HasSettingsError) return automation.SettingsError ?? "请先检查助手设置。";
        if (start && _commissionDraft is not null && !SaveCommissionSettings())
            return CommissionError ?? "请先检查当前组的委托设置。";
        try { options.Check(); }
        catch (InvalidDataException ex) { return ex.Message; }
        if (!SaveSettings(Settings with { DailyRotation = JsonSerializer.SerializeToElement(options) }))
            return "轮换方案保存失败，请检查设置文件。";
        if (!start) return null;
        var error = automation.StartRotation(options);
        Refresh();
        return error;
    }

    public void StartDaily()
    {
        if (IsRestarting || IsBusy || IsUpdateBusy) return;
        if (ExitGame && HasExitGameDelayError)
        {
            ExitGameSettingsExpanded = true;
            Report(ExitGameDelayError!);
            return;
        }
        if (_commissionDraft is not null && !SaveCommissionSettings()) return;
        automation?.StartDaily();
        Refresh();
    }
    public void StartRealtime() { if (IsRestarting || IsBusy || IsUpdateBusy) return; automation?.StartRealtime(); Refresh(); }

    public void Navigate(string page)
    {
        if (!IsAvailablePage(page) || page == SelectedPage) return;
        SelectedPage = page;
        if (page is "routes" or "route-editor" or "daily" && !IsRouteDraftOpen) LoadRoutes();
        Refresh();
    }
    private bool SaveSettings(AssistantSettings settings)
    {
        if (Settings == settings && !HasSettingsError) return true;
        var wasLow = LowPerformanceMode;
        var saved = true;
        if (automation is not null) saved = automation.SaveSettings(settings);
        else _localSettings = settings;
        if (LowPerformanceMode != wasLow)
        {
            _sessionPreview = false;
            _nextPresentation = 0;
            preview.RefreshIdleMode(LowPerformanceMode);
        }
        Refresh();
        Notify(string.Empty);
        return saved;
    }
    private static string SelectionText((bool Selected, string Name)[] choices)
    {
        var selected = choices.Where(x => x.Selected).Select(x => x.Name).ToArray();
        return selected.Length == 0 ? "尚未选择功能" : string.Join(" · ", selected);
    }

    public void Connect() { if (IsRestarting || IsBusy) return; preview.Start(); Refresh(); }
    public async Task StopAsync() { await StopTaskAsync(); var stop = preview.StopAsync(); Refresh(); await stop; Refresh(); }
    internal Task WaitForDailyReportOnCloseAsync() => automation?.WaitForDailyReportOnCloseAsync() ?? Task.CompletedTask;
    public bool CanStartTask => Runner is not null && !IsBusy && !IsRestarting;
    public bool CanStopTask => Runner?.IsRunning == true;
    public bool IsPaused => Runner?.IsPaused == true;
    public bool RequiresElevation => Runner?.RequiresElevation == true;
    public void RestartElevated() => restartElevated?.Invoke();
    public void Report(string message) { log?.Write(message); Refresh(); }
    public string TaskStatus => IsPaused ? $"{Runner?.PauseReason ?? "功能已暂停"}，按 {EffectivePauseHotkey} 继续" : Runner?.Status ?? "等待开始";
    public string? LogError => log?.StorageError;
    public bool HasLogError => !string.IsNullOrEmpty(LogError);
    public void StartTask() { if (!IsRestarting && !IsBusy && task is not null) Runner?.Start(task); Refresh(); }
    public async Task StopTaskAsync() { _pointLocationCancellation?.Cancel(); if (automation is not null) await automation.StopAsync(); else if (Runner is not null) await Runner.StopAsync(); Refresh(); }
    public async Task<PauseToggleResult> TogglePauseAsync()
    {
        _pointLocationCancellation?.Cancel();
        var result = Runner is not null && !IsRestarting ? await Runner.TogglePauseAsync() : PauseToggleResult.None;
        Refresh();
        return result;
    }
    internal string? DiagnosticDirectory => log?.DirectoryPath;

    internal string? DailyReportRoot { get; init; }

    public void OpenDailyReports()
    {
        try
        {
            var path = DailyRunReport.ReadableDirectory(DailyReportRoot ?? AssistantPaths.Current.UserDirectory);
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex) { log?.Write($"无法打开一条龙报告文件夹：{ex.Message}"); }
    }

    public void OpenLogs()
    {
        if (log is null) return;
        try { log.Maintain(); Process.Start(new ProcessStartInfo(log.DirectoryPath) { UseShellExecute = true }); }
        catch (Exception ex) { log.Write($"无法打开日志文件夹：{ex.Message}"); }
    }

    public void Refresh()
    {
        foreach (var group in AllHomeBuildings())
            group.Refresh();
        Refresh(DateTimeOffset.UtcNow);
    }

    internal void Refresh(DateTimeOffset statusTime) => Refresh(statusTime, periodic: false);

    private void Refresh(DateTimeOffset statusTime, bool periodic)
    {
        if (_displayedDailyOrder != Settings.DailyTaskOrder)
        {
            _displayedDailyOrder = Settings.DailyTaskOrder;
            var expanded = OrderedDailyTasks.Where(x => x.IsExpanded).Select(x => x.Id).ToHashSet();
            OrderedDailyTasks.Clear();
            try { foreach (var choice in DailyFeatureOrder.Resolve(Settings.DailyTaskOrder)) OrderedDailyTasks.Add(new(choice, this) { IsExpanded = expanded.Contains(choice.Id) }); }
            catch (System.IO.InvalidDataException) { /* SettingsError reports the invalid order; execution stays disabled. */ }
            Notify(nameof(DailySelectionText));
        }
        if (!periodic || (_previewWindowVisible && IsDailyPage))
            foreach (var choice in OrderedDailyTasks) choice.Refresh();
        RefreshBackgroundMill();
        RefreshKiboDuel();
        RefreshCharacterGift();
        var current = preview.Current;
        // A busy UI must not show a previously received frame as live after it ages out.
        var now = TimeSpan.FromSeconds((double)System.Diagnostics.Stopwatch.GetTimestamp() / System.Diagnostics.Stopwatch.Frequency);
        var frame = current.Frame;
        if (frame is not null && now - frame.SystemTimestamp > TimeSpan.FromSeconds(1)) frame = null;
        IsLive = current.State == PreviewState.Live && frame is not null;
        IsFaulted = current.State == PreviewState.Faulted;
        StateText = current.State switch
        {
            PreviewState.Live => IsLive ? "已连接" : "等待新画面",
            PreviewState.Connecting => "连接中",
            PreviewState.Stopping => "停止中",
            PreviewState.Faulted => "连接中断",
            _ => "未连接"
        };
        Message = current.Message;
        // Preview rendering is independent of the frame feed used by running tasks.
        var displayFrame = _previewWindowVisible && IsHomePage && ShowPreview ? frame : null;
        var previewInterval = TimeSpan.FromMilliseconds(Settings.LowPerformanceMode ? 400 : 200);
        if (displayFrame is null || !ReferenceEquals(_displayedFrame, displayFrame)
            && (PreviewImage is null || now - _lastPreviewUpdate >= previewInterval))
        {
            _displayedFrame = displayFrame;
            PreviewImage = null;
            if (displayFrame is not null)
            {
                PreviewImage = CreatePreviewBitmap(displayFrame);
                _lastPreviewUpdate = now;
            }
        }
        if (!periodic || displayFrame is not null)
        {
            FrameInfo = frame is null ? "等待画面"
            : frame.IsNormalized
                ? $"{frame.ContentWidth} × {frame.ContentHeight} → {frame.Width} × {frame.Height}  ·  帧 #{frame.Id}"
                : $"{frame.Width} × {frame.Height}  ·  帧 #{frame.Id}";
            FrameTime = frame is null ? "—" : $"更新于 {frame.CapturedAt:HH:mm:ss}";
        }
        if (log is not null)
        {
            log.Maintain(onlyIfDue: true);
            foreach (var entry in log.ReadAfter(_lastLog))
            {
                Logs.Insert(0, entry.ToString());
                _lastLog = entry.Id;
                if (entry.Level == LogLevel.Error && !entry.IsUserCancellation)
                    RecordStatusError(entry.Time, entry.TaskSource);
            }
            while (Logs.Count > 200) Logs.RemoveAt(Logs.Count - 1);
        }
        else if (_lastSnapshot?.State != current.State || _lastSnapshot.Message != current.Message)
        {
            Logs.Insert(0, $"{DateTime.Now:HH:mm:ss}   {current.Message}");
            if (Logs.Count > 80) Logs.RemoveAt(Logs.Count - 1);
        }
        var dailyRunning = automation?.IsDailyRunning == true;
        var realtimeRunning = automation?.RunningRealtimeSelection is not null;
        if (current.State == PreviewState.Faulted && (_lastSnapshot?.State != current.State || _lastSnapshot.Message != current.Message))
            RecordStatusError(statusTime, dailyRunning ? AutomationController.DailyRunSource
                : realtimeRunning ? AutomationController.RealtimeRunSource : null);
        if (LogError is not null && _lastLogError != LogError)
            RecordStatusError(statusTime, null);
        var dailyStatus = IndicatorColor(statusTime, _dailyErrorUntil, dailyRunning);
        var realtimeStatus = IndicatorColor(statusTime, _realtimeErrorUntil, realtimeRunning);
        if (DailyRunStatus != dailyStatus) { DailyRunStatus = dailyStatus; Notify(nameof(DailyRunStatus)); }
        if (RealtimeRunStatus != realtimeStatus) { RealtimeRunStatus = realtimeStatus; Notify(nameof(RealtimeRunStatus)); }
        _lastSnapshot = current;
        _lastLogError = LogError;
        // IME composition defers text source updates; polling must not push old editable values back into controls.
        if (!periodic || displayFrame is not null || _lastImageVisible)
        {
            Notify(nameof(PreviewImage));
            Notify(nameof(FrameInfo));
            Notify(nameof(FrameTime));
        }
        _lastImageVisible = displayFrame is not null;
        Notify(nameof(StateText));
        Notify(nameof(Message));
        Notify(nameof(IsLive));
        Notify(nameof(CanConnect));
        Notify(nameof(CanStop));
        Notify(nameof(ShowPlaceholder));
        Notify(nameof(IsFaulted));
        Notify(nameof(PreviewHint));
        Notify(nameof(ConnectLabel));
        Notify(nameof(CanConfigure));
        Notify(nameof(CanStartDaily)); Notify(nameof(CanClickDaily)); Notify(nameof(DailyStartOpacity));
        Notify(nameof(CanStartRealtime));
        Notify(nameof(CanStartNavigation));
        Notify(nameof(BossRunning));
        Notify(nameof(BossMessage));
        Notify(nameof(CanRunBossFarm));
        Notify(nameof(BossPauseLabel));
        Notify(nameof(CanMoveToCoordinate));
        Notify(nameof(NavigationCoordinateText));
        Notify(nameof(NavigationMapText));
        RefreshRouteState();
        Notify(nameof(NavigationObservationText));
        Notify(nameof(IsRestarting));
        Notify(nameof(RestartRequested));
        Notify(nameof(CanStartTask));
        Notify(nameof(CanStopTask));
        Notify(nameof(IsPaused));
        Notify(nameof(RequiresElevation));
        Notify(nameof(TaskStatus));
        Notify(nameof(LogError));
        Notify(nameof(HasLogError));
        Notify(nameof(SettingsError));
        Notify(nameof(HasSettingsError));
        Notify(nameof(WeeklyProgressText));
        Notify(nameof(CommissionError));
        CheckKiboFarmCompletion();
        SyncKiboAtlasWithBattle(statusTime);
    }

    private void Notify([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
