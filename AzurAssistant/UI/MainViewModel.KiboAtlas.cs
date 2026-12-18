using System.IO;
using AzurAssistant.Features.KiboAtlas;

namespace AzurAssistant.UI;

/// <summary>星临图志扫描（测试）的界面入口：启动扫描、停止与查看最近扫描结果摘要。</summary>
public sealed partial class MainViewModel
{
    private bool _kiboAtlasLoaded;
    private KiboAtlasSnapshot? _kiboAtlasSnapshot;
    private string _kiboAtlasMessage = "支持从大世界、主菜单、图志总览或详情页开始，扫描记录保存为 data/kibo-atlas.json。";

    private void EnsureKiboAtlasLoaded()
    {
        if (_kiboAtlasLoaded) return;
        _kiboAtlasLoaded = true;
        _kiboAtlasSnapshot = automation?.KiboAtlasStore?.Load();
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

    public string KiboAtlasSummary
    {
        get
        {
            EnsureKiboAtlasLoaded();
            if (_kiboAtlasSnapshot is not { } snap)
                return automation?.KiboAtlasStore?.Error ?? string.Empty;
            return $"最近扫描（{snap.ScannedAt.LocalDateTime:MM-dd HH:mm}）：共 {snap.TotalCount} 只，" +
                   $"已解锁 {snap.UnlockedCount} 只，待刷技能 {snap.PendingSkillKiboCount} 只（合计 {snap.TotalRemainingSkillCasts} 次）";
        }
    }

    internal void ApplyKiboAtlasSnapshot(KiboAtlasSnapshot snapshot, string? statusMessage = null) => RunOnUi(() =>
    {
        _kiboAtlasLoaded = true;
        _kiboAtlasSnapshot = snapshot;
        if (statusMessage is not null) KiboAtlasMessage = statusMessage;
        Notify(nameof(HasKiboAtlasResult));
        Notify(nameof(KiboAtlasSummary));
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
