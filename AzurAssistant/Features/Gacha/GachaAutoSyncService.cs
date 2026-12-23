using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;

namespace AzurAssistant.Features.Gacha;

/// <summary>
/// 全局后台自动同步服务：助手启动后就在后台盯住 AP-Url 的 data 目录（没记住时自动查找），
/// records.json / banners.json 一有变动（FileSystemWatcher 去抖）就增量导入，另每 15 秒按签名复查兜底。
/// 不依赖「抽卡分析」页可见，也不需要用户选目录、点刷新或重新进页面。
/// </summary>
public sealed class GachaAutoSyncService : IDisposable
{
    /// <summary>同一进程内串行执行档案写入，避免多个服务实例同时合并同一份 records.json。</summary>
    private static readonly object SyncGate = new();

    private const int DebounceMilliseconds = 900;
    private const int PollMilliseconds = 15_000;

    private readonly GachaStore _store;
    private readonly object _stateGate = new();
    private GachaSyncSettings _settings = new();
    private string _lastSignature = "";
    private FileSystemWatcher? _watcher;
    private string _watcherDir = "";
    private Timer? _debounce;
    private Timer? _poll;
    private bool _started;
    private bool _disposed;
    private readonly object _syncGate = new();

    /// <summary>后台（非界面主动触发）同步到新增记录或限定名单变化时触发；在线程池线程上，UI 需自行切回 Dispatcher。</summary>
    public event Action<GachaSyncOutcome, GachaSyncSettings>? BackgroundSynced;

    /// <summary>最近一次保存设置失败的原因；成功时为 null。</summary>
    public string? SaveError { get; private set; }

    public GachaAutoSyncService(GachaStore store) => _store = store;

    /// <summary>当前同步设置的快照（含目录、开关、上次同步时间）。</summary>
    public GachaSyncSettings Settings
    {
        get { lock (_stateGate) return Clone(_settings); }
    }

    /// <summary>启动后台监视；未配置目录或已关闭时只待命，等 Configure / SetEnabled 后再动。可重复调用。</summary>
    public void Start()
    {
        lock (_stateGate)
        {
            if (_started || _disposed) return;
            _started = true;
            _settings = GachaSync.LoadSettings(_store.SyncSettingsPath);
            _lastSignature = "";
            _debounce = new Timer(_ => BackgroundCheck(), null, Timeout.Infinite, Timeout.Infinite);
            _poll = new Timer(_ => BackgroundPoll(), null, PollMilliseconds, PollMilliseconds);
            ApplyWatcherLocked();
        }
        // 启动即自动找 AP-Url 目录并检查一次：补上助手启动前 AP-Url 已经产出的新记录。
        ThreadPool.QueueUserWorkItem(_ =>
        {
            Discover();
            BackgroundCheck();
        });
    }

    /// <summary>没记住可用目录时自动查找 AP-Url 的 data 目录并写入设置；已可用直接返回 true。</summary>
    public bool Discover()
    {
        lock (_stateGate)
        {
            if (_disposed || !_settings.AutoSync) return false;
            if (HasUsableDirLocked()) return true;
            var discovered = GachaSync.DiscoverDataDir(_settings.ApUrlDataDir);
            if (discovered.Length == 0) return false;
            _settings.ApUrlDataDir = discovered;
            _settings.AutoSync = true;
            SaveLocked();
            ApplyWatcherLocked();
            return true;
        }
    }

    /// <summary>
    /// 点「刷新抽卡记录」：自动找目录（没记住时）并立即完整同步一次并返回结果；
    /// 找不到可用的 AP-Url 目录时返回 null。
    /// </summary>
    public GachaSyncOutcome? RefreshNow(string currentUid = "")
    {
        if (!Discover())
        {
            lock (_stateGate)
            {
                if (_disposed || !HasUsableDirLocked()) return null;
            }
        }
        return SyncCore(force: true, currentUid, notify: false);
    }

    private bool HasUsableDirLocked()
    {
        if (!_settings.AutoSync || _settings.ApUrlDataDir.Length == 0) return false;
        try { return Directory.Exists(Path.Combine(_settings.ApUrlDataDir, "user")); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>记住 AP-Url 的 data 目录、打开自动同步并立即完整同步一次（调用线程同步返回结果）。</summary>
    public GachaSyncOutcome Configure(string dataDir, string currentUid = "")
    {
        lock (_syncGate)
        {
            lock (_stateGate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _settings.ApUrlDataDir = GachaSync.ResolveDataDir(dataDir)
                    ?? throw new InvalidDataException("所选目录中未找到 AP-Url user 目录。");
                _settings.AutoSync = true;
                _lastSignature = "";
                SaveLocked();
                ApplyWatcherLocked();
            }
            return SyncCore(force: true, currentUid, notify: false)
                ?? throw new InvalidOperationException("抽卡同步未完成，请检查目录和抽卡对照表。");
        }
    }

    /// <summary>开关自动同步并保存；开启时按签名检查一次是否有新记录。</summary>
    public void SetEnabled(bool enabled, string currentUid = "")
    {
        bool wasEnabled;
        lock (_stateGate)
        {
            if (_disposed) return;
            wasEnabled = _settings.AutoSync;
            _settings.AutoSync = enabled;
            SaveLocked();
            if (!enabled) _lastSignature = "";
            ApplyWatcherLocked();
        }
        if (enabled && !wasEnabled) SyncCore(force: false, currentUid, notify: false);
    }

    /// <summary>界面主动检查（进入页面 / 点刷新 / 手动选择目录后）：签名有变化才增量导入；没有变化或未开启返回 null。</summary>
    public GachaSyncOutcome? CheckNow(string currentUid = "") => SyncCore(force: false, currentUid, notify: false);

    private void BackgroundCheck()
    {
        lock (_stateGate)
        {
            if (_disposed || !_started) return;
        }
        SyncCore(force: false, "", notify: true);
    }

    private void BackgroundPoll()
    {
        try
        {
            lock (_stateGate)
            {
                if (_disposed || !_started) return;
                // 目录曾被删掉或服务被禁用后重新打开时在这里恢复/关闭监视器。
                ApplyWatcherLocked();
            }
            SyncCore(force: false, "", notify: true);
        }
        catch (ObjectDisposedException) { }
    }

    private GachaSyncOutcome? SyncCore(bool force, string currentUid, bool notify)
    {
        if (force) Monitor.Enter(_syncGate);
        else if (!Monitor.TryEnter(_syncGate))
        {
            ScheduleLocked(350);
            return null;
        }
        try
        {
            GachaSyncSettings settings;
            string last;
            lock (_stateGate)
            {
                if (_disposed) return null;
                settings = Clone(_settings);
                last = _lastSignature;
            }
            if (!settings.AutoSync || settings.ApUrlDataDir.Length == 0) return null;
            var dataDir = settings.ApUrlDataDir;
            if (!Directory.Exists(Path.Combine(dataDir, "user"))) return null;

            string signature;
            try { signature = GachaSync.ComputeSignature(dataDir); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
            if (signature.Length == 0) return null;
            if (!force && signature == last) return null;

            GachaMappings mappings;
            try { mappings = GachaMappings.Load(); }
            catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or UnauthorizedAccessException) { return null; }
            // 合并采集时从游戏观测界面自动读取到的卡池名（新一期卡池），让 AP-Url 同步来的新池名也能正确归类和纠错。
            foreach (var known in GachaBannerCatalog.Load(_store.PoolCatalogPath).Pools) mappings.RegisterPool(known.Name, known.Category);

            GachaSyncOutcome outcome;
            lock (SyncGate)
            {
                outcome = GachaSync.Sync(_store, mappings, dataDir, currentUid);
            }

            var hasChange = outcome.Added > 0 || outcome.BannersCopied;
            GachaSyncSettings snapshot;
            lock (_stateGate)
            {
                if (_disposed) return outcome;
                _lastSignature = signature;
                // 只有仍在同步这个目录、开关还开着时才写入时间，避免与刚关闭/切换目录的操作打架。
                if (hasChange || outcome.Errors.Count > 0 || _settings.AutoSync && _settings.ApUrlDataDir == dataDir)
                {
                    _settings.LastSyncAt = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                    SaveLocked();
                }
                snapshot = Clone(_settings);
            }
            if (notify && (hasChange || outcome.Errors.Count > 0)) BackgroundSynced?.Invoke(outcome, snapshot);
            return outcome;
        }
        finally
        {
            Monitor.Exit(_syncGate);
        }
    }

    private void ScheduleLocked(int delayMilliseconds)
    {
        lock (_stateGate)
        {
            if (_disposed || _debounce is null) return;
            try { _debounce.Change(delayMilliseconds, Timeout.Infinite); }
            catch (ObjectDisposedException) { }
        }
    }

    private void OnFileEvent(object sender, FileSystemEventArgs e)
    {
        if (!IsSyncTarget(e.FullPath)) return;
        ScheduleLocked(DebounceMilliseconds);
    }

    private void OnRenamed(object sender, RenamedEventArgs e)
    {
        if (!IsSyncTarget(e.FullPath) && !IsSyncTarget(e.OldFullPath)) return;
        ScheduleLocked(DebounceMilliseconds);
    }

    private void OnWatcherError(object sender, ErrorEventArgs e) => ScheduleLocked(DebounceMilliseconds);

    private static bool IsSyncTarget(string path)
    {
        var name = Path.GetFileName(path);
        return name.Equals("records.json", StringComparison.OrdinalIgnoreCase)
            || name.Equals("banners.json", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>调用方必须持有 _stateGate。根据当前设置与目录存在与否创建/保留/销毁监视器。</summary>
    private void ApplyWatcherLocked()
    {
        var dir = _settings.AutoSync ? _settings.ApUrlDataDir : "";
        var usable = dir.Length > 0 && Directory.Exists(dir);
        if (!usable)
        {
            StopWatcherLocked();
            return;
        }
        if (_watcher is not null && _watcherDir == dir) return;
        StopWatcherLocked();
        try
        {
            var watcher = new FileSystemWatcher(dir)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime,
                InternalBufferSize = 64 * 1024,
            };
            watcher.Changed += OnFileEvent;
            watcher.Created += OnFileEvent;
            watcher.Deleted += OnFileEvent;
            watcher.Renamed += OnRenamed;
            watcher.Error += OnWatcherError;
            watcher.EnableRaisingEvents = true;
            _watcher = watcher;
            _watcherDir = dir;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            _watcher = null;
            _watcherDir = "";
        }
    }

    private void StopWatcherLocked()
    {
        if (_watcher is null) return;
        try
        {
            _watcher.EnableRaisingEvents = false;
            _watcher.Changed -= OnFileEvent;
            _watcher.Created -= OnFileEvent;
            _watcher.Deleted -= OnFileEvent;
            _watcher.Renamed -= OnRenamed;
            _watcher.Error -= OnWatcherError;
            _watcher.Dispose();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException) { }
        _watcher = null;
        _watcherDir = "";
    }

    private void SaveLocked()
    {
        SaveError = null;
        try { GachaSync.SaveSettings(_store.SyncSettingsPath, _settings); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SaveError = ex.Message;
        }
    }

    private static GachaSyncSettings Clone(GachaSyncSettings source) => new()
    {
        ApUrlDataDir = source.ApUrlDataDir,
        AutoSync = source.AutoSync,
        LastSyncAt = source.LastSyncAt,
    };

    public void Dispose()
    {
        lock (_stateGate)
        {
            if (_disposed) return;
            _disposed = true;
            StopWatcherLocked();
            _debounce?.Dispose();
            _debounce = null;
            _poll?.Dispose();
            _poll = null;
        }
    }
}
