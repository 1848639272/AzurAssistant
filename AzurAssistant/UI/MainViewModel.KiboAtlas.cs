using System.IO;
using AzurAssistant.Features.KiboAtlas;
using AzurAssistant.Features.WorldMap;

namespace AzurAssistant.UI;

/// <summary>星临图志扫描、未完成名单与速刷历史同步。</summary>
public sealed partial class MainViewModel
{
    private bool _kiboAtlasLoaded;
    private KiboAtlasSnapshot? _kiboAtlasSnapshot;
    private string _kiboAtlasMessage = "支持从大世界、主菜单、图志总览或详情页开始，扫描记录保存为 data/kibo-atlas.json。";
    private DateTime _kiboAtlasFileStampUtc = DateTime.MinValue;
    private DateTime _kiboHistoryFileStampUtc = DateTime.MinValue;
    private DateTimeOffset _nextKiboAtlasSync;

    private static DateTime FileStampUtc(string? path)
    {
        try { return path is not null && File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return DateTime.MinValue; }
    }

    private void EnsureKiboAtlasLoaded()
    {
        if (_kiboAtlasLoaded) return;
        _kiboAtlasLoaded = true;
        _kiboAtlasSnapshot = automation?.KiboAtlasStore?.Load();
        _kiboAtlasFileStampUtc = FileStampUtc(automation?.KiboAtlasStore?.FilePath);
        _kiboHistoryFileStampUtc = FileStampUtc(automation?.KiboFarmHistoryStore?.FilePath);
    }

    internal void SyncKiboAtlasWithBattle(DateTimeOffset now)
    {
        if (now < _nextKiboAtlasSync) return;
        _nextKiboAtlasSync = now.AddSeconds(1);
        EnsureKiboAtlasLoaded();
        var atlasStamp = FileStampUtc(automation?.KiboAtlasStore?.FilePath);
        var historyStamp = FileStampUtc(automation?.KiboFarmHistoryStore?.FilePath);
        if (atlasStamp == _kiboAtlasFileStampUtc && historyStamp == _kiboHistoryFileStampUtc) return;
        if (atlasStamp != _kiboAtlasFileStampUtc)
        {
            _kiboAtlasSnapshot = automation?.KiboAtlasStore?.Load();
            _kiboAtlasFileStampUtc = atlasStamp;
        }
        _kiboHistoryFileStampUtc = historyStamp;
        NotifyKiboAtlasProgress();
    }

    public bool CanRunKiboAtlasScan => automation is not null;

    public string KiboAtlasMessage
    {
        get => _kiboAtlasMessage;
        private set
        {
            if (_kiboAtlasMessage == value) return;
            _kiboAtlasMessage = value;
            Notify(nameof(KiboAtlasMessage));
        }
    }

    public bool HasKiboAtlasResult
    {
        get
        {
            EnsureKiboAtlasLoaded();
            return _kiboAtlasSnapshot is not null
                || (automation?.KiboAtlasStore?.FilePath is { } path && File.Exists(path));
        }
    }

    public string? KiboAtlasFilePath => automation?.KiboAtlasStore?.FilePath;

    private KiboAtlasProgressSummary? AtlasProgress()
    {
        EnsureKiboAtlasLoaded();
        return _kiboAtlasSnapshot is { } snapshot && automation?.KiboFarmHistoryStore is { } history
            ? KiboAtlasProgress.Summarize(snapshot, history)
            : null;
    }

    public string KiboAtlasSummary
    {
        get
        {
            var progress = AtlasProgress();
            if (progress is null) return automation?.KiboAtlasStore?.Error ?? string.Empty;
            var syncText = progress.HistoryUpdatedAt is { } updated ? $" · 战斗进度同步至 {updated.LocalDateTime:HH:mm:ss}" : "";
            var remainingText = progress.UnknownSpecies > 0
                ? $"已知还差 {progress.RemainingCasts} 次，另有 {progress.UnknownSpecies} 种次数未知"
                : $"合计还差 {progress.RemainingCasts} 次";
            return $"最近扫描（{_kiboAtlasSnapshot!.ScannedAt.LocalDateTime:MM-dd HH:mm}）{syncText}：共 {progress.TotalCount} 只，" +
                   $"已解锁 {progress.UnlockedCount} 只，已完成 {progress.CompleteSpecies} 种，" +
                   $"未完成奇波 {progress.IncompleteSpecies} 种（{remainingText}）";
        }
    }

    public string KiboAtlasMissingText
    {
        get
        {
            var progress = AtlasProgress();
            return progress is { IncompleteSpecies: > 0 }
                ? $"未完成奇波（{progress.IncompleteSpecies} 种）：{string.Join("、", progress.IncompleteNames)}"
                : string.Empty;
        }
    }

    public bool HasKiboAtlasMissing => AtlasProgress() is { IncompleteSpecies: > 0 };

    public bool CanTrackMissingKibo => HasKiboAtlasMissing;

    private string _kiboAtlasTrackMessage = string.Empty;
    public string KiboAtlasTrackMessage
    {
        get => _kiboAtlasTrackMessage;
        private set
        {
            if (_kiboAtlasTrackMessage == value) return;
            _kiboAtlasTrackMessage = value;
            Notify(nameof(KiboAtlasTrackMessage));
        }
    }

    public void TrackMissingKibo()
    {
        var progress = AtlasProgress();
        if (progress is null || progress.IncompleteSpecies == 0)
        {
            KiboAtlasTrackMessage = progress is null ? "请先扫描星临图志。" : "没有未完成的奇波了。";
            return;
        }

        var store = new WorldMapStateStore();
        var result = WorldMapMissing.TrackAll(store, progress.IncompleteNames);
        if (result.TotalPoints == 0)
        {
            store.SetTrackOnly(false);
            store.SetTrackSingle(false);
        }
        if (store.Error is { } error)
        {
            KiboAtlasTrackMessage = "写入地图追踪失败：" + error;
            return;
        }
        var message = $"已追踪 {result.TotalPoints} 个点位，覆盖 {result.SpeciesMatched}/{progress.IncompleteSpecies} 种未完成奇波。";
        if (result.TotalPoints > 0) message += "已打开「只看追踪」和「追踪单个」。";
        if (result.SharedPointSpecies.Count > 0)
            message += $"使用共用点位：{string.Join("、", result.SharedPointSpecies)}。";
        if (result.MissingSpecies.Count > 0)
            message += $"未找到可捕捉点位：{string.Join("、", result.MissingSpecies)}。";
        KiboAtlasTrackMessage = message;
    }

    private void NotifyKiboAtlasProgress()
    {
        Notify(nameof(HasKiboAtlasResult));
        Notify(nameof(KiboAtlasSummary));
        Notify(nameof(KiboAtlasMissingText));
        Notify(nameof(HasKiboAtlasMissing));
        Notify(nameof(CanTrackMissingKibo));

        if (AtlasProgress() is not { } progress) return;
        var store = new WorldMapStateStore();
        var pruned = WorldMapMissing.PruneCompleted(store, progress.CompleteNames);
        if (pruned == 0) return;
        var cleared = WorldMapRegion.All.All(region => store.Tracked(region.Key).Count == 0);
        if (cleared)
        {
            store.SetTrackOnly(false);
            store.SetTrackSingle(false);
        }
        KiboAtlasTrackMessage = store.Error is { } error
            ? "同步地图追踪失败：" + error
            : $"已移除 {pruned} 个已完成的追踪点，还剩 {progress.IncompleteSpecies} 种未完成。"
              + (cleared ? "追踪队列已清空，地图已恢复正常显示。" : string.Empty);
    }

    internal void ApplyKiboAtlasSnapshot(KiboAtlasSnapshot snapshot, string? statusMessage = null) => RunOnUi(() =>
    {
        _kiboAtlasLoaded = true;
        _kiboAtlasSnapshot = snapshot;
        _kiboAtlasFileStampUtc = FileStampUtc(automation?.KiboAtlasStore?.FilePath);
        _kiboHistoryFileStampUtc = FileStampUtc(automation?.KiboFarmHistoryStore?.FilePath);
        if (statusMessage is not null) KiboAtlasMessage = statusMessage;
        NotifyKiboAtlasProgress();
    });

    public void RunKiboAtlasScan()
    {
        if (automation is null) return;
        var started = automation.StartKiboAtlasScan(
            onCompleted: snapshot => ApplyKiboAtlasSnapshot(snapshot, "星临图志扫描完成。"),
            reportProgress: message => RunOnUi(() => KiboAtlasMessage = message));
        if (!started)
            KiboAtlasMessage = automation.LastStartError ?? "无法启动图志扫描，请先停止其它任务或检查运行模式。";
    }

    public void StopKiboAtlasScan()
    {
        if (automation?.StopAsync() is { } stop)
        {
            _ = stop;
            KiboAtlasMessage = "已请求停止图志扫描。";
        }
    }

    private static void RunOnUi(Action action)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
            action();
        else
            dispatcher.BeginInvoke(action);
    }
}
