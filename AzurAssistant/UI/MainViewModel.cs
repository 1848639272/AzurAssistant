using System.Text.Json;
using System.IO;
using System.Collections.ObjectModel;
using System.IO;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Globalization;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AzurAssistant.Contracts;
using AzurAssistant.Runtime;
using System.Diagnostics;
using AzurAssistant.Composition;
using AzurAssistant.Vision;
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
            _selectedPage = value;
            Notify(string.Empty);
        }
    }
    public bool IsHomePage => SelectedPage == "home";
    public bool IsDailyPage => SelectedPage == "daily";
    public bool IsRealtimePage => SelectedPage == "realtime";
    public bool IsRouteLibraryPage => SelectedPage == "routes";
    internal string MarkerLogDirectory => log?.DirectoryPath ?? System.IO.Path.Combine(AppContext.BaseDirectory, "logs");
    public bool IsRouteEditorPage => SelectedPage == "route-editor";
    public bool IsRoutesPage => IsRouteLibraryPage || IsRouteEditorPage;
    public bool IsCloudPage => SelectedPage == "cloud";
    public bool IsToolsPage => SelectedPage == "tools";
    public bool IsSettingsPage => SelectedPage == "settings";
    public bool IsNavTuningPage => SelectedPage == "navtuning";
    private static bool IsAvailablePage(string page) => page is "home" or "daily" or "realtime" or "routes" or "route-editor" or "cloud" or "tools" or "settings" or "navtuning";
    public string PageTitle => SelectedPage switch { "daily" => "一条龙", "realtime" => "实时辅助", "routes" => "路线运行", "route-editor" => "路线编辑", "cloud" => "云游戏", "tools" => "实用工具", "settings" => "设置", "navtuning" => "定位调参", _ => "控制台" };
    public bool CanConfigure => !IsBusy && !IsRestarting && !IsUpdateBusy;
    public bool IsUpdateBusy { get; private set; }
    public string UpdateStatus { get; private set; } = "GitHub 更新仓库尚未配置";
    public string? PendingUpdateVersion { get; private set; }
    public bool HasPendingUpdate => PendingUpdateVersion is not null;
    public string PendingUpdateLabel => $"安装更新 v{PendingUpdateVersion}";
    // ── 定位调参页（Runtime/NavigationTuning）──────────────────────────
    private static Runtime.NavigationTuning Tuning => Runtime.NavigationTuning.Current;

    public string NavPanoramaMode
    {
        get => Tuning.PanoramaMode;
        set { Tuning.PanoramaMode = value; Notify(); }
    }

    private string Matcher => (Tuning.LocateMatcher ?? "ai").Trim().ToLowerInvariant();

    /// <summary>识别模型：混用（小地图定粗位、天际线+特征边精修，默认）。</summary>
    public bool LocateHybridMode
    {
        get => Matcher is "hybrid" or "terrain" or "";
        set
        {
            if (!value) return;
            Tuning.LocateMatcher = "hybrid";
            NotifyMatcher();
        }
    }

    /// <summary>识别模型：仅天际线（精度优先；遮挡/树林下可能长时间不出结果）。</summary>
    public bool LocateSkylineOnlyMode
    {
        get => Matcher == "skyline";
        set
        {
            if (!value) return;
            Tuning.LocateMatcher = "skyline";
            NotifyMatcher();
        }
    }

    /// <summary>识别模型：仅小地图（省 CPU，完全依赖小地图）。</summary>
    public bool LocateMinimapMode
    {
        get => Matcher == "minimap";
        set
        {
            if (!value) return;
            Tuning.LocateMatcher = "minimap";
            PersistTuning();
            NotifyMatcher();
        }
    }

    /// <summary>AI 视觉模型：当前版本未提供，界面上禁用。</summary>
    private void NotifyMatcher()
    {
        Notify(nameof(LocateHybridMode));
        Notify(nameof(LocateSkylineOnlyMode));
        Notify(nameof(LocateMinimapMode));
        Notify(nameof(LocateAiMode));
    }

    /// <summary>高度识别：true = 高精度 1 m 高度场（内置 valley-heightfield-hi.bin，缺图时回落 2 m）。</summary>
    public bool HeightQualityHigh
    {
        get => !string.Equals(Tuning.HeightQuality, "fast", StringComparison.OrdinalIgnoreCase);
        set
        {
            if (!value) return;
            Tuning.HeightQuality = "high";
            PersistTuning();
            Notify(); Notify(nameof(HeightQualityFast)); Notify(nameof(HeightQualitySummary));
        }
    }

    /// <summary>高度识别：true = 内置 2 m 高度场（不依赖模型包）。</summary>
    public bool HeightQualityFast
    {
        get => string.Equals(Tuning.HeightQuality, "fast", StringComparison.OrdinalIgnoreCase);
        set
        {
            if (!value) return;
            Tuning.HeightQuality = "fast";
            PersistTuning();
            Notify(); Notify(nameof(HeightQualityHigh)); Notify(nameof(HeightQualitySummary));
        }
    }

    /// <summary>当前高度识别档位的实际数据来源（装没装模型包）。</summary>
    public string HeightQualitySummary
    {
        get
        {
            var high = !string.Equals(Tuning.HeightQuality, "fast", StringComparison.OrdinalIgnoreCase);
            var pack = LocateModelPack.Inspect();
            if (!high) return "当前：快速 2 m（内置 2 m 高度场）。";
            return "当前：高精度 1 m（内置 1 m 高度场；该图没有 1 m 数据时自动回落 2 m）。";
        }
    }

    /// <summary>可选定位模型包的安装状态（按地图替换高度场/特征边）。</summary>
    public string LocateModelPackStatus => LocateModelPack.Inspect().Describe();

    public string LocateModelPackHint =>
        "装了才能用「高精度 1 m」；已装则自动切换，不用再点。来源：GitHub Release 附件 locate-model-pack.zip。";

    public bool IsDownloadingModelPack { get; private set; }

    public double LocateModelPackProgress { get; private set; }

    /// <summary>上一次下载/安装模型包失败的原因（空表示没有错误）；直接显示在「下载模型包」下面。</summary>
    public string LocateModelPackError { get; private set; } = string.Empty;

    public bool CanDownloadModelPack => CanConfigure && !IsDownloadingModelPack;

    private CancellationTokenSource? _modelPackCts;
    private bool _modelPackPauseRequested;

    /// <summary>下载是否处于「暂停」状态（暂停后保留断点文件，点「继续」续传）。</summary>
    public bool IsModelPackPaused { get; private set; }

    public bool CanPauseModelPack => IsDownloadingModelPack;

    public string PauseModelPackText => IsModelPackPaused ? "继续" : "暂停";

    /// <summary>暂停/继续当前下载（暂停不丢已下字节，续传走 HTTP Range）。</summary>
    public void TogglePauseModelPack()
    {
        if (!IsDownloadingModelPack)
        {
            if (!IsModelPackPaused) return;
            _ = DownloadModelPackAsync();
            return;
        }
        _modelPackPauseRequested = true;
        try { _modelPackCts?.Cancel(); } catch (ObjectDisposedException) { }
    }

    public async Task DownloadModelPackAsync()
    {
        if (IsDownloadingModelPack) return;
        _modelPackPauseRequested = false;
        _modelPackCts?.Dispose();
        _modelPackCts = new CancellationTokenSource();
        IsDownloadingModelPack = true;
        IsModelPackPaused = false;
        LocateModelPackProgress = 0;
        LocateModelPackError = string.Empty;
        Notify(nameof(IsDownloadingModelPack));
        Notify(nameof(CanDownloadModelPack));
        Notify(nameof(CanPauseModelPack));
        Notify(nameof(IsModelPackPaused));
        Notify(nameof(PauseModelPackText));
        Notify(nameof(LocateModelPackProgress));
        Notify(nameof(LocateModelPackError));
        var progress = new Progress<double>(value =>
        {
            LocateModelPackProgress = value;
            Notify(nameof(LocateModelPackProgress));
        });
        string? error;
        try
        {
            error = await LocateModelPack.DownloadAsync(progress, _modelPackCts.Token);
        }
        catch (OperationCanceledException)
        {
            error = "已暂停；点「继续」会从断点续传。";
        }
        var paused = _modelPackPauseRequested;
        _modelPackPauseRequested = false;
        IsDownloadingModelPack = false;
        IsModelPackPaused = paused;
        LocateModelPackError = paused ? string.Empty : error ?? string.Empty;
        Notify(nameof(IsDownloadingModelPack));
        Notify(nameof(CanDownloadModelPack));
        Notify(nameof(CanPauseModelPack));
        Notify(nameof(IsModelPackPaused));
        Notify(nameof(PauseModelPackText));
        Notify(nameof(LocateModelPackError));
        Notify(nameof(LocateModelPackStatus));
        NavTuningStatus = paused
            ? $"模型包下载已暂停（已下 {LocateModelPack.PartialBytes / 1024.0 / 1024.0:F1} MB），点「继续」从断点续传。"
            : error ?? $"定位模型包：{LocateModelPack.Inspect().Describe()}";
        Notify(nameof(NavTuningStatus));
    }

    /// <summary>打开模型包目录（不存在就先建），供「打开目录」按钮用。</summary>
    public string EnsureModelPackDirectory()
    {
        Directory.CreateDirectory(LocateModelPack.DirectoryPath);
        return LocateModelPack.DirectoryPath;
    }

    /// <summary>把模型包下载/安装的异常原因显示到页面（不吞）。</summary>
    /// <summary>从本地 zip 安装定位模型包（GitHub 连不上时的备选）。</summary>
    public async Task InstallModelPackFromFileAsync(string zipPath)
    {
        if (IsDownloadingModelPack) return;
        IsDownloadingModelPack = true;
        LocateModelPackProgress = 0;
        LocateModelPackError = string.Empty;
        Notify(nameof(IsDownloadingModelPack));
        Notify(nameof(CanDownloadModelPack));
        Notify(nameof(LocateModelPackError));
        var error = await Task.Run(() => LocateModelPack.InstallFromFile(zipPath));
        LocateModelPackError = error ?? string.Empty;
        IsDownloadingModelPack = false;
        Notify(nameof(IsDownloadingModelPack));
        Notify(nameof(CanDownloadModelPack));
        Notify(nameof(LocateModelPackError));
        Notify(nameof(LocateModelPackStatus));
        NavTuningStatus = error is null ? $"定位模型包：{LocateModelPack.Inspect().Describe()}" : error;
        Notify(nameof(NavTuningStatus));
    }

    public void ReportLocateModelPackError(string message)
    {
        NavTuningStatus = $"下载定位模型包失败：{message}";
        Notify(nameof(NavTuningStatus));
        LocateModelPackError = message;
        Notify(nameof(LocateModelPackError));
    }

    // ── AI 视觉定位模型（只有它会下载；高度场/特征边已内置）──────────
    public string AiModelStatus => AiModelPack.Inspect().Describe();

    public bool IsAiModelInstalled => AiModelPack.Inspect().AnyInstalled;

    /// <summary>AI 视觉模型模式：模型装好后可选；推理未接入前在跟踪器里按混用执行并写一条说明日志。</summary>
    public bool LocateAiMode
    {
        get => Matcher == "ai";
        set
        {
            if (!value) return;
            Tuning.LocateMatcher = "ai";
            PersistTuning();
            NotifyMatcher();
        }
    }

    /// <summary>AI 视觉模型装好后才允许选；没装就一直是灰色并引导下载。</summary>
    public bool AiModelAvailable => IsAiModelInstalled;

    public string AiModelHint => IsAiModelInstalled
        ? "已安装 AI 模型，可选用。"
        : "AI 视觉模型：需先下载（模型文件较大）；不下载就一直用上面的混用/天际线/小地图。";

    // ── AI 深度模型档位（ViT-S 内置 / ViT-L 可选）────────────────────
    public bool DepthVitsMode
    {
        get => Tuning.DepthModel != "vitl";
        set
        {
            if (!value) return;
            Tuning.DepthModel = "vits";
            PersistTuning();
            Notify(nameof(DepthVitsMode)); Notify(nameof(DepthVitlMode));
            Notify(nameof(DepthModelStatus));
        }
    }

    public bool DepthVitlMode
    {
        get => Tuning.DepthModel == "vitl";
        set
        {
            if (!value) return;
            Tuning.DepthModel = "vitl";
            PersistTuning();
            Notify(nameof(DepthVitsMode)); Notify(nameof(DepthVitlMode));
            Notify(nameof(DepthModelStatus));
        }
    }

    public bool DepthVitlAvailable => Vision.DepthEstimator.IsAvailable("vitl");

    public string DepthModelStatus => DepthVitlAvailable
        ? "ViT-L 已安装（348 MB 量化版），下次定位生效"
        : "ViT-L 未安装：可从本地选 depth_anything_v2_vitl_quantized.onnx（约 348 MB）";

    /// <summary>把用户选的 .onnx 拷进 assets/ai-model 并切成 ViT-L。</summary>
    public async Task InstallDepthVitlAsync(string sourcePath)
    {
        if (!File.Exists(sourcePath)) throw new FileNotFoundException("模型文件不存在", sourcePath);
        var target = Vision.DepthEstimator.PathFor("vitl");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        await Task.Run(() => File.Copy(sourcePath, target, overwrite: true));
        Tuning.DepthModel = "vitl";
        Notify(nameof(DepthVitsMode)); Notify(nameof(DepthVitlMode));
        Notify(nameof(DepthModelStatus)); Notify(nameof(DepthVitlAvailable));
        NavTuningStatus = "ViT-L 模型已安装并启用";
        Notify(nameof(NavTuningStatus));
    }

    // ── 帧间特征模型（ORB / XFeat / SuperPoint / LoFTR / DINOv2）──────────
    public bool FeatureOrbMode
    {
        get => Vision.FeatureModelCatalog.Parse(Tuning.FeatureModel) == Vision.FeatureModelKind.Orb;
        set { if (!value) return; SetFeatureModel("orb"); }
    }

    public bool FeatureXFeatMode
    {
        get => Vision.FeatureModelCatalog.Parse(Tuning.FeatureModel) == Vision.FeatureModelKind.XFeat;
        set { if (!value) return; SetFeatureModel("xfeat"); }
    }

    public bool FeatureSuperPointMode
    {
        get => Vision.FeatureModelCatalog.Parse(Tuning.FeatureModel) == Vision.FeatureModelKind.SuperPoint;
        set { if (!value) return; SetFeatureModel("superpoint"); }
    }

    public bool FeatureLoftrMode
    {
        get => Vision.FeatureModelCatalog.Parse(Tuning.FeatureModel) == Vision.FeatureModelKind.LoFTR;
        set { if (!value) return; SetFeatureModel("loftr"); }
    }

    /// <summary>AKAZE 是 OpenCV 内置、免模型文件的经典匹配器，比 ORB 稳。</summary>
    public bool FeatureAkazeMode
    {
        get => NavigationTuning.Current.FeatureModel == "akaze";
        set { if (!value) return; SetFeatureModel("akaze"); }
    }

    public bool FeatureDinoMode
    {
        get => Vision.FeatureModelCatalog.Parse(Tuning.FeatureModel) == Vision.FeatureModelKind.DinoV2;
        set { if (!value) return; SetFeatureModel("dinov2"); }
    }

    public string FeatureModelStatus
    {
        get
        {
            var kind = Vision.FeatureModelCatalog.Parse(Tuning.FeatureModel);
            var info = Vision.FeatureModelCatalog.Get(kind);
            var installed = Vision.FeatureModelCatalog.Available(kind);
            var extra = kind != Vision.FeatureModelKind.Orb && !installed ? "（当前回落 ORB）" : string.Empty;
            return $"{info.Name}：{Vision.FeatureModelCatalog.StatusText(kind)}{extra}";
        }
    }

    private void SetFeatureModel(string id)
    {
        Tuning.FeatureModel = id;
        PersistTuning();
        Notify(nameof(FeatureOrbMode)); Notify(nameof(FeatureAkazeMode)); Notify(nameof(FeatureXFeatMode));
        Notify(nameof(FeatureSuperPointMode)); Notify(nameof(FeatureLoftrMode));
        Notify(nameof(FeatureDinoMode)); Notify(nameof(FeatureModelStatus));
    }

    /// <summary>把本地 .onnx 按当前所选模型的名字拷进 assets/ai-model/feature。</summary>
    public async Task InstallFeatureModelAsync(string sourcePath, string? kindId = null)
    {
        if (!File.Exists(sourcePath)) throw new FileNotFoundException("模型文件不存在", sourcePath);
        var kind = Vision.FeatureModelCatalog.Parse(kindId ?? Tuning.FeatureModel);
        if (kind == Vision.FeatureModelKind.Orb) throw new InvalidOperationException("ORB 是内置的，不需要安装模型文件");
        var target = Vision.FeatureModelCatalog.PathFor(kind);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        await Task.Run(() => File.Copy(sourcePath, target, overwrite: true));
        Notify(nameof(FeatureModelStatus));
        NavTuningStatus = $"{Vision.FeatureModelCatalog.Get(kind).Name} 模型已安装";
        Notify(nameof(NavTuningStatus));
    }

    public bool IsDownloadingAiModel { get; private set; }

    public double AiModelProgress { get; private set; }

    public string AiModelError { get; private set; } = string.Empty;

    public bool CanDownloadAiModel => CanConfigure && !IsDownloadingAiModel;

    private CancellationTokenSource? _aiModelCts;
    private bool _aiModelPauseRequested;

    public bool IsAiModelPaused { get; private set; }

    public bool CanPauseAiModel => IsDownloadingAiModel;

    public string PauseAiModelText => IsAiModelPaused ? "继续" : "暂停";

    public void TogglePauseAiModel()
    {
        if (!IsDownloadingAiModel)
        {
            if (!IsAiModelPaused) return;
            _ = DownloadAiModelAsync();
            return;
        }
        _aiModelPauseRequested = true;
        try { _aiModelCts?.Cancel(); } catch (ObjectDisposedException) { }
    }

    public async Task DownloadAiModelAsync()
    {
        if (IsDownloadingAiModel) return;
        _aiModelPauseRequested = false;
        _aiModelCts?.Dispose();
        _aiModelCts = new CancellationTokenSource();
        IsDownloadingAiModel = true;
        IsAiModelPaused = false;
        AiModelProgress = 0;
        AiModelError = string.Empty;
        Notify(nameof(IsDownloadingAiModel));
        Notify(nameof(CanDownloadAiModel));
        Notify(nameof(CanPauseAiModel));
        Notify(nameof(IsAiModelPaused));
        Notify(nameof(PauseAiModelText));
        Notify(nameof(AiModelProgress));
        Notify(nameof(AiModelError));
        var progress = new Progress<double>(value =>
        {
            AiModelProgress = value;
            Notify(nameof(AiModelProgress));
        });
        string? error;
        try
        {
            error = await AiModelPack.DownloadAsync(progress, _aiModelCts.Token);
        }
        catch (OperationCanceledException)
        {
            error = "已暂停；点「继续」会从断点续传。";
        }
        var paused = _aiModelPauseRequested;
        _aiModelPauseRequested = false;
        IsDownloadingAiModel = false;
        IsAiModelPaused = paused;
        AiModelError = paused ? string.Empty : error ?? string.Empty;
        Notify(nameof(IsDownloadingAiModel));
        Notify(nameof(CanDownloadAiModel));
        Notify(nameof(CanPauseAiModel));
        Notify(nameof(IsAiModelPaused));
        Notify(nameof(PauseAiModelText));
        Notify(nameof(AiModelError));
        Notify(nameof(AiModelStatus));
        Notify(nameof(IsAiModelInstalled));
        Notify(nameof(AiModelHint));
        Notify(nameof(AiModelAvailable));
        NavTuningStatus = paused
            ? $"AI 模型下载已暂停（已下 {AiModelPack.PartialBytes / 1024.0 / 1024.0:F1} MB），点「继续」从断点续传。"
            : error ?? $"AI 模型：{AiModelPack.Inspect().Describe()}";
        Notify(nameof(NavTuningStatus));
    }

    public async Task InstallAiModelFromFileAsync(string zipPath)
    {
        if (IsDownloadingAiModel) return;
        IsDownloadingAiModel = true;
        AiModelError = string.Empty;
        Notify(nameof(IsDownloadingAiModel));
        Notify(nameof(CanDownloadAiModel));
        var error = await Task.Run(() => AiModelPack.InstallFromFile(zipPath));
        AiModelError = error ?? string.Empty;
        IsDownloadingAiModel = false;
        Notify(nameof(IsDownloadingAiModel));
        Notify(nameof(CanDownloadAiModel));
        Notify(nameof(AiModelError));
        Notify(nameof(AiModelStatus));
        Notify(nameof(IsAiModelInstalled));
        Notify(nameof(AiModelHint));
        Notify(nameof(AiModelAvailable));
    }

    public void ReportAiModelError(string message)
    {
        AiModelError = message;
        Notify(nameof(AiModelError));
        NavTuningStatus = $"AI 模型处理失败：{message}";
        Notify(nameof(NavTuningStatus));
    }

    public string EnsureAiModelDirectory()
    {
        Directory.CreateDirectory(AiModelPack.DirectoryPath);
        return AiModelPack.DirectoryPath;
    }

    public string NavLightRefreshText
    {
        get => Tuning.LightRefreshMs.ToString();
        set { if (long.TryParse(value, out var v) && v > 0) { Tuning.LightRefreshMs = v; Notify(); } }
    }

    public string NavHeavyRefreshText
    {
        get => Tuning.HeavyRefreshMs.ToString();
        set { if (long.TryParse(value, out var v) && v > 0) { Tuning.HeavyRefreshMs = v; Notify(); } }
    }

    public string NavSelfCheckText
    {
        get => Tuning.SelfCheckMs.ToString();
        set { if (long.TryParse(value, out var v)) { Tuning.SelfCheckMs = v; Notify(); } }
    }

    public string NavMountPauseText
    {
        get => Tuning.MountPauseMs.ToString();
        set { if (long.TryParse(value, out var v) && v >= 0) { Tuning.MountPauseMs = v; Notify(); } }
    }

    public bool NavEscalateEnabled
    {
        get => Tuning.EscalateEnabled;
        set { Tuning.EscalateEnabled = value; Notify(); }
    }

    public string NavEscalateWindowText
    {
        get => Tuning.EscalateWindowMs.ToString();
        set { if (long.TryParse(value, out var v) && v > 0) { Tuning.EscalateWindowMs = v; Notify(); } }
    }

    public string NavEscalateCooldownText
    {
        get => Tuning.EscalateCooldownMs.ToString();
        set { if (long.TryParse(value, out var v) && v > 0) { Tuning.EscalateCooldownMs = v; Notify(); } }
    }

    // ── 3D 地图（定位调参页新增一块）────────────────────────────────
    /// <summary>3D 地图可选的地图（第一项是"自动"）。</summary>
    public sealed record Map3DChoice(string Id, string Name);

    public IReadOnlyList<Map3DChoice> Map3DChoices
    {
        get
        {
            var list = new List<Map3DChoice> { new("auto", "自动（跟随当前地图）") };
            foreach (var map in NavigationMaps) list.Add(new Map3DChoice(map.Id, map.Name));
            return list;
        }
    }

    public Map3DChoice? SelectedMap3D
    {
        get => Map3DChoices.FirstOrDefault(c => c.Id == Tuning.Map3DLoad) ?? Map3DChoices[0];
        set
        {
            if (value is null) return;
            Tuning.Map3DLoad = value.Id;
            PersistTuning();
            Notify();
            Map3DRefreshRequested?.Invoke();
        }
    }

    /// <summary>朝向跟随：0 = 固定正北朝上，1 = 完全跟摄像头转。</summary>
    public double ViewYawFollow
    {
        get => Tuning.ViewYawFollow;
        set { Tuning.ViewYawFollow = Runtime.NavigationTuning.Clamp01(value); PersistTuning(); Notify(); Map3DRefreshRequested?.Invoke(); }
    }

    /// <summary>俯仰倾角：0 = 接近正俯视，1 = 贴身斜视。</summary>
    public double ViewPitchTilt
    {
        get => Tuning.ViewPitchTilt;
        set { Tuning.ViewPitchTilt = Runtime.NavigationTuning.Clamp01(value); PersistTuning(); Notify(); Map3DRefreshRequested?.Invoke(); }
    }

    /// <summary>「固定正北」选项（与 ViewYawFollowIsCamera 二选一）。</summary>
    public bool ViewYawFixedNorth
    {
        get => Tuning.ViewYawFollow < 0.5;
        set { if (value) SetViewYawFollow(0.0); }
    }

    /// <summary>「跟摄像头」选项。</summary>
    public bool ViewYawFollowIsCamera
    {
        get => Tuning.ViewYawFollow >= 0.5;
        set { if (value) SetViewYawFollow(1.0); }
    }

    /// <summary>「正俯视」选项（与 ViewPitchOblique 二选一）。</summary>
    public bool ViewPitchTopDown
    {
        get => Tuning.ViewPitchTilt < 0.5;
        set { if (value) SetViewPitchTilt(0.0); }
    }

    /// <summary>「斜视」选项。</summary>
    public bool ViewPitchOblique
    {
        get => Tuning.ViewPitchTilt >= 0.5;
        set { if (value) SetViewPitchTilt(1.0); }
    }

    private void SetViewYawFollow(double value)
    {
        Tuning.ViewYawFollow = Runtime.NavigationTuning.Clamp01(value);
        Notify(nameof(ViewYawFollow));
        Notify(nameof(ViewYawFixedNorth));
        Notify(nameof(ViewYawFollowIsCamera));
        Notify(nameof(View3DSummary));
        Map3DRefreshRequested?.Invoke();
    }

    private void SetViewPitchTilt(double value)
    {
        Tuning.ViewPitchTilt = Runtime.NavigationTuning.Clamp01(value);
        Notify(nameof(ViewPitchTilt));
        Notify(nameof(ViewPitchTopDown));
        Notify(nameof(ViewPitchOblique));
        Notify(nameof(View3DSummary));
        Map3DRefreshRequested?.Invoke();
    }

    /// <summary>3D 浮窗开关（界面切换就立即开/关，不用点保存）。</summary>
    public bool Overlay3DOpen
    {
        get => Tuning.Overlay3DOpen;
        set
        {
            if (Tuning.Overlay3DOpen == value) return;
            Tuning.Overlay3DOpen = value;
            Notify();
            Map3DToggleRequested?.Invoke(value);
        }
    }

    /// <summary>请求 3D 浮窗按新参数重画（由窗口订阅）。</summary>
    public event Action? Map3DRefreshRequested;

    /// <summary>请求开/关 3D 浮窗（由窗口订阅）。</summary>
    public event Action<bool>? Map3DToggleRequested;

    public string View3DSummary =>
        $"朝向跟随 {ViewYawFollow:P0} / 俯仰倾角 {ViewPitchTilt:P0}（{map3dNote}）";

    private string map3dNote => Tuning.Map3DLoad == "auto" ? "自动选图" : $"固定 {Tuning.Map3DLoad}";

    /// <summary>调参页的保存结果提示（成功/失败原因）。</summary>
    public string NavTuningStatus { get; private set; } = "改完点保存才会落盘；改完立即生效的只有页面里的值。";

    public bool CanSaveNavTuning => CanConfigure;

    /// <summary>把页面上的调参写盘（失败时把真实原因显示出来，不吞）。</summary>
    public void SaveNavTuning()
    {
        var error = Tuning.Save();
        NavTuningStatus = error ?? $"已保存到 nav-tuning.json（{Tuning.PanoramaMode}，轻型 {Tuning.LightRefreshMs}ms，"
                                   + $"重型 {Tuning.HeavyRefreshMs}ms，自检 {Tuning.SelfCheckMs}ms）";
        Notify(nameof(NavTuningStatus));
    }

    /// <summary>选项改动即存盘：别让用户每次重开助手都要重选一遍。</summary>
    private void PersistTuning()
    {
        try
        {
            var error = Tuning.Save();
            if (error is { Length: > 0 }) Console.WriteLine("[tuning] 保存失败：" + error);
        }
        catch (Exception ex)
        {
            Console.WriteLine("[tuning] 保存异常：" + ex.Message);
        }
    }

    /// <summary>运行时真实解出的位姿（x/y/z/yaw），本页只读，不做本地解算。</summary>
    public string NavPoseText { get; private set; } = "x=—  y=—  z=—  yaw=—";

    /// <summary>位姿连续输出速率（键鼠积分把锚点补连续）。</summary>
    public string NavPoseCadenceText { get; private set; } = "连续输出：—";

    private DateTimeOffset _lastCadenceAt;
    private double _cadenceMs;

    /// <summary>小地图识别出的地图名（id 兜底）。</summary>
    public string NavPoseMapText { get; private set; } = "小地图识别：—";

    private IReadOnlyDictionary<string, string>? _mapNames;

    private string MapNameOf(string mapId)
    {
        try
        {
            _mapNames ??= Game.Navigation.NavigationMapCatalog
                .Load(verifyFiles: false)
                .Maps.ToDictionary(m => m.Id, m => m.Name);
            return _mapNames.TryGetValue(mapId, out var name) ? name : mapId;
        }
        catch (Exception ex)
        {
            Console.WriteLine("[nav] 地图名读取失败 " + ex.Message);
            return mapId;
        }
    }

    /// <summary>位姿细节或"为什么还没有位姿"。</summary>
    public string NavPoseDetail { get; private set; } = "还没有收到定位结果（需要小地图先出坐标）。";

    private string _navPoseSignature = string.Empty;

    private void RefreshNavPose()
    {
        var snapshot = LocalizationReadout.Current;
        var note = LocalizationReadout.Note;
        var text = snapshot is { } p
            ? $"x={p.X:F1}  y={p.Y:F1}  z={p.Z:F1}  yaw={p.Yaw:F1}°"
            : "x=—  y=—  z=—  yaw=—";
        var detail = snapshot is { } q
            ? $"{q.Source}  pitch={q.Pitch:F1}°  离地 {q.Height:F1}m  更新于 {q.At:HH:mm:ss}"
              + (note is { Length: > 0 } ? $"；当前：{note}" : string.Empty)
            : note is { Length: > 0 } ? note : "还没有收到定位结果（需要小地图先出坐标）。";

        // Refresh() 很频繁，值没变就不通知，避免无谓重绘。
        if (snapshot is { } cad)
        {
            if (_lastCadenceAt != default && cad.At > _lastCadenceAt)
            {
                var ms = (cad.At - _lastCadenceAt).TotalMilliseconds;
                if (ms is > 1 and < 5000)
                {
                    _cadenceMs = _cadenceMs == 0 ? ms : _cadenceMs * 0.8 + ms * 0.2;
                }
            }
            _lastCadenceAt = cad.At;
        }
        var cadenceText = _cadenceMs > 0
            ? $"连续输出：{1000.0 / _cadenceMs:F1} 次/秒（键鼠积分补间）"
            : "连续输出：—";

        var mapText = LocalizationReadout.MapId is { Length: > 0 } mapId
            ? $"小地图识别：{MapNameOf(mapId)}（{mapId}）"
            : "小地图识别：—";
        var signature = text + "|" + detail + "|" + mapText + "|" + cadenceText;
        if (signature == _navPoseSignature) return;
        _navPoseSignature = signature;
        NavPoseText = text;
        NavPoseDetail = detail;
        NavPoseMapText = mapText;
        NavPoseCadenceText = cadenceText;
        Notify(nameof(NavPoseText));
        Notify(nameof(NavPoseDetail));
        Notify(nameof(NavPoseMapText));
        Notify(nameof(NavPoseCadenceText));
    }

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
    /// <summary>3D 浮窗打开时自动挂一个只读观察循环：只识别、不发输入；已有任务在跑就不打扰。</summary>
    public void EnsureNavigationObserve()
    {
        Map3DDiag.Write("observe request");
        if (!CanStartNavigation || IsBusy) return;
        automation?.StartNavigation(new(NavigationTestMode.Observe));
        Refresh();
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
    private CommissionOptions CommissionOptions => _commissionDraft ?? Features.Commissions.CommissionOptions.ForGroup(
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
    public bool StoryClaimLimitEnabled { get => CommissionOptions.StoryClaimLimitEnabled; set => SetCommissionDraft(CommissionOptions with { StoryClaimLimitEnabled = value }); }
    public bool CrisisSpecialClaimLimitEnabled { get => CommissionOptions.CrisisSpecialClaimLimitEnabled; set => SetCommissionDraft(CommissionOptions with { CrisisSpecialClaimLimitEnabled = value }); }
    public bool CrisisNormalClaimLimitEnabled { get => CommissionOptions.CrisisNormalClaimLimitEnabled; set => SetCommissionDraft(CommissionOptions with { CrisisNormalClaimLimitEnabled = value }); }
    public string DailyClaimLimitText { get => ClaimLimitText(nameof(DailyClaimLimitText), CommissionOptions.DailyClaimLimit); set => SetClaimLimitText(nameof(DailyClaimLimitText), value); }
    public string WeeklyClaimLimitText { get => ClaimLimitText(nameof(WeeklyClaimLimitText), CommissionOptions.WeeklyClaimLimit); set => SetClaimLimitText(nameof(WeeklyClaimLimitText), value); }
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
            try { return $"本周刷取次数：{automation?.WeeklyProgress?.Claimed ?? 0}/3 次"; }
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
        if (!removeCurrent) groups.Add(new(current.ActiveTaskGroup, snapshot));
        var next = (target?.Tasks ?? new DailyTaskSettings { EnterGame = false, HomeDining = false, HomeHatchery = false, GroupCommission = System.Text.Json.JsonSerializer.SerializeToElement(new CommissionOptions()) }).ApplyTo(current) with { ActiveTaskGroup = name, InactiveTaskGroups = groups.ToArray() };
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
    public void ResetWeeklyProgress() { automation?.ResetWeeklyProgress(); Notify(string.Empty); }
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
    public bool AutoRunDaily { get => Settings.AutoRunDaily; set => SaveSettings(Settings with { AutoRunDaily = value }); }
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
    public bool DisablePreview { get => !Settings.ShowPreview; set => SaveSettings(Settings with { ShowPreview = !value }); }
    public bool ShowPreview => Settings.ShowPreview;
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
            ? limit : AssistantSettings.DefaultHomeRecipeLimit;
    }
    internal void SetHomeRecipeLimit(string building, string name, int limit)
    {
        if (GetHomeRecipeLimit(building, name) == limit) return;
        var key = building + "/" + name;
        var limits = (Settings.HomeRecipeLimits ?? new Dictionary<string, int>())
            .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);
        if (limit == AssistantSettings.DefaultHomeRecipeLimit) limits.Remove(key);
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

            CombatTemplates.DeleteCustom(name);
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
        if (!CombatTemplates.CustomNames().Contains(name, StringComparer.OrdinalIgnoreCase))
            return "请选择已经保存的自定义战斗模板。";
        if (UsesTemplate(CombatTemplateName))
            return "实时辅助正在选用这个模板。请先切换到其他方案，再删除。";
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
        var saved = true;
        if (automation is not null) saved = automation.SaveSettings(settings);
        else _localSettings = settings;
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
    public bool CanStartTask => Runner is not null && !IsBusy && !IsRestarting;
    public bool CanStopTask => Runner?.IsRunning == true;
    public bool IsPaused => Runner?.IsPaused == true;
    public bool RequiresElevation => Runner?.RequiresElevation == true;
    public void RestartElevated() => restartElevated?.Invoke();
    public void Report(string message) { log?.Write(message); Refresh(); }
    public string TaskStatus => IsPaused ? $"功能已暂停；按 {EffectivePauseHotkey} 继续" : Runner?.Status ?? "等待开始";
    public string? LogError => log?.StorageError;
    public bool HasLogError => !string.IsNullOrEmpty(LogError);
    public void StartTask() { if (!IsRestarting && !IsBusy && task is not null) Runner?.Start(task); Refresh(); }
    public async Task StopTaskAsync() { if (automation is not null) await automation.StopAsync(); else if (Runner is not null) await Runner.StopAsync(); Refresh(); }
    public async Task<PauseToggleResult> TogglePauseAsync()
    {
        var result = Runner is not null && !IsRestarting ? await Runner.TogglePauseAsync() : PauseToggleResult.None;
        Refresh();
        return result;
    }
    public void OpenLogs()
    {
        if (log is null) return;
        try { log.Maintain(); Process.Start(new ProcessStartInfo(log.DirectoryPath) { UseShellExecute = true }); }
        catch (Exception ex) { log.Write($"无法打开日志文件夹：{ex.Message}"); }
    }

    public void Refresh()
    {
        RefreshNavPose();
        foreach (var group in AllHomeBuildings())
            group.Refresh();
        Refresh(DateTimeOffset.UtcNow);
    }

    internal void Refresh(DateTimeOffset statusTime)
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
        foreach (var choice in OrderedDailyTasks) choice.Refresh();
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
        var displayFrame = ShowPreview ? frame : null;
        var previewInterval = TimeSpan.FromMilliseconds(Settings.LowPerformanceMode ? 400 : 200);
        if (displayFrame is null || !ReferenceEquals(_displayedFrame, displayFrame)
            && (PreviewImage is null || now - _lastPreviewUpdate >= previewInterval))
        {
            _displayedFrame = displayFrame;
            PreviewImage = null;
            if (displayFrame is not null)
            {
                PreviewImage = BitmapSource.Create(displayFrame.Width, displayFrame.Height, 96, 96, PixelFormats.Bgr32, null,
                    displayFrame.Pixels.ToArray(), displayFrame.Stride);
                PreviewImage.Freeze();
                _lastPreviewUpdate = now;
            }
        }
        FrameInfo = frame is null ? "等待画面"
            : frame.IsNormalized
                ? $"{frame.ContentWidth} × {frame.ContentHeight} → {frame.Width} × {frame.Height}  ·  帧 #{frame.Id}"
                : $"{frame.Width} × {frame.Height}  ·  帧 #{frame.Id}";
        FrameTime = frame is null ? "—" : $"更新于 {frame.CapturedAt:HH:mm:ss}";
        if (log is not null)
        {
            log.Maintain();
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
        Notify(nameof(PreviewImage));
        Notify(nameof(StateText));
        Notify(nameof(Message));
        Notify(nameof(FrameInfo));
        Notify(nameof(FrameTime));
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
    }

    private void Notify([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
