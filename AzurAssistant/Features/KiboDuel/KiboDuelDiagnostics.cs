using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using AzurAssistant.Contracts;
using AzurAssistant.Runtime;
using OpenCvSharp;

namespace AzurAssistant.Features.KiboDuel;

/// <summary>
/// 奇波对决运行期诊断记录器：写入 duel-trace.jsonl 并仅在页面切换、结算页、动作失败或周期采样时落盘截图，
/// 方便一次性收集实机缺失场景（例如战败结算页）并回离线回放台分析。
/// </summary>
public sealed class KiboDuelDiagnostics : IKiboDuelDiagnostics
{
    public const int MaxSnapshots = 80;

    private readonly string _directory;
    private StreamWriter? _writer;
    private DuelPage _lastPage = DuelPage.Unknown;
    private int _snapshots;
    private long _lastSnapshotFrame = -100;
    private bool _flushed;

    public string DirectoryPath => _directory;

    public KiboDuelDiagnostics(string? rootDirectory = null)
    {
        var baseDir = rootDirectory ?? Path.Combine(AssistantPaths.Current.UserDirectory, "logs");
        _directory = Path.Combine(baseDir, "kibo-duel-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture));
    }

    public void Record(FrameSnapshot frame, RawDuelObservation raw, DuelState state, string decisionSummary, ActionReceipt? receipt = null)
    {
        if (_flushed) return;
        if (_writer is null)
        {
            Directory.CreateDirectory(_directory);
            _writer = new StreamWriter(Path.Combine(_directory, "duel-trace.jsonl"), append: false, System.Text.Encoding.UTF8);
        }
        var entry = new
        {
            frame = raw.FrameId,
            tsMs = (long)raw.Timestamp.TotalMilliseconds,
            rawPage = raw.Page.ToString(),
            page = state.Page.ToString(),
            hp = Math.Round(state.PlayerHpRatio, 3),
            enemyHp = Math.Round(state.EnemyHpRatio, 3),
            energy = state.Energy,
            active = state.ActiveAllies.Count,
            hand = state.HandCards.Count,
            waiting = state.PlayerWaitingCount,
            dead = state.PlayerDeadCount,
            enemyActive = state.EnemyActiveCount,
            enemyWaiting = state.EnemyWaitingCount,
            enemyDead = state.EnemyDeadCount,
            enemyRosterCount = state.EnemyRoster?.Count ?? 0,
            activeAllies = state.ActiveAllies.Select(u => new
            {
                slot = u.SlotIndex,
                hp = Math.Round(u.HpRatio, 3),
                name = u.Card?.Name,
                elements = u.Card?.Elements?.Select(e => e.ToString()).ToArray()
            }).ToArray(),
            activeEnemies = state.ActiveEnemies?.Select(u => new
            {
                slot = u.SlotIndex,
                hp = Math.Round(u.HpRatio, 3),
                name = u.Card?.Name,
                elements = u.Card?.Elements?.Select(e => e.ToString()).ToArray()
            }).ToArray(),
            occluded = state.LeftHudOccluded,
            tooltipOccluded = state.EnergyTooltipOccluded,
            resultVictory = state.Result?.IsVictory,
            resultTitle = state.Result?.TitleText,
            decision = decisionSummary,
            receipt = receipt?.ActionTag,
            receiptOk = receipt?.Succeeded,
            editorOccupied = state.Editor?.RightSlots.Count(s => s.Occupied),
            editorFocusedSlot = state.Editor?.RightSlots.FirstOrDefault(s => s.IsFocused)?.SlotIndex,
            editorToast = state.Editor?.CannotModifyToastVisible,
            editorCost = state.Editor is { UsedCost: { } u, MaxCost: { } m } ? $"{u}/{m}" : null,
            editorOverCost = state.Editor?.IsCostOverLimit,
            editorLeftCards = state.Editor?.VisibleLeftCards.Count,
            diag = raw.Diagnostic
        };
        _writer.WriteLine(JsonSerializer.Serialize(entry));

        var important = state.Page != _lastPage
            || state.Page is DuelPage.Result or DuelPage.ResultLevelUp
            || (receipt is { Succeeded: false })
            || (raw.Page == DuelPage.Unknown && raw.FrameId - _lastSnapshotFrame >= 15);
        _lastPage = state.Page;

        if (important && _snapshots < MaxSnapshots)
        {
            _lastSnapshotFrame = raw.FrameId;
            SaveFrame(frame, $"{++_snapshots:00}-{state.Page}-{raw.FrameId}.png");
        }
    }

    public void Flush()
    {
        if (_flushed) return;
        _flushed = true;
        _writer?.Dispose();
    }

    private void SaveFrame(FrameSnapshot frame, string fileName)
    {
        try
        {
            using var mat = new Mat(frame.Height, frame.Width, MatType.CV_8UC4);
            Marshal.Copy(frame.Pixels.ToArray(), 0, mat.Data, frame.Width * frame.Height * 4);
            Cv2.ImWrite(Path.Combine(_directory, fileName), mat);
        }
        catch (Exception) { /* best-effort snapshot */ }
    }
}
