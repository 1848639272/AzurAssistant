using AzurAssistant.Features.Routes;
using AzurAssistant.Game.Navigation;

namespace AzurAssistant.UI;

public sealed partial class MainViewModel
{
    private CancellationTokenSource? _pointLocationCancellation;
    internal RouteMap? PreviewFallbackMap => _editing?.Route.Map ?? (!IsRecordingRoute ? SelectedRoute?.Route.Map : null);
    public bool CanLocateCurrentPoint => _pointLocationCancellation is not null ||
        automation is not null && CanChangeDraft && RecordedPoints.Count > 0;
    public string LocateCurrentPointLabel => _pointLocationCancellation is null ? "定位最近路线点" : "取消定位";

    public async Task LocateCurrentPointAsync()
    {
        if (_pointLocationCancellation is { } pending) { pending.Cancel(); return; }
        if (!CanLocateCurrentPoint || automation is null) return;
        var wasRecording = automation.IsRecording;
        if (!automation.StartRecording()) { SetRouteMessage("定位会话未启动，请检查助手与游戏连接。"); return; }
        using var cancellation = new CancellationTokenSource();
        _pointLocationCancellation = cancellation;
        var points = RecordedPoints.ToArray();
        var snapshot = points.Select(p => p.Point).ToArray();
        var fallback = PreviewFallbackMap;
        _capturingPoint = true;
        RefreshRouteState();
        try
        {
            SetRouteMessage("正在读取角色位置…");
            var result = await automation.RecordPointAsync(null, null, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (!IsRouteDraftOpen || !points.SequenceEqual(RecordedPoints) || !snapshot.SequenceEqual(RecordedPoints.Select(p => p.Point))
                || fallback != PreviewFallbackMap || IsPaused)
            { SetRouteMessage("路线状态已变化，请重新定位。"); return; }
            if (result.Point is not { TeleportId: null, Action: null, X: { } x, Y: { } y, Map: { } owner }
                || RoutePreviewGeometry.Resolve(owner, NavigationMaps) is not { } map || !RoutePreviewGeometry.Contains(map, x, y))
            { SetRouteMessage(string.IsNullOrWhiteSpace(result.Message) ? "本次没有取得有效位置。" : result.Message); return; }
            var geometry = RoutePreviewGeometry.Build(points.Select(p => p.Point).ToArray(), fallback, NavigationMaps);
            var position = new MapPosition(owner.Id, owner.Floor, owner.CoordinateVersion, x, y);
            if (geometry.Nearest(position) is not { } nearest)
            { SetRouteMessage($"当前位于{map.Name}，路线没有同地图、楼层及坐标版本的可定位点。"); return; }
            SelectedDraftPoint = points[nearest.Index];
            var distance = Math.Sqrt(RoutePreviewGeometry.DistanceSquared(x, y, nearest.X, nearest.Y));
            SetRouteMessage($"最近为第 {nearest.Index + 1} 点「{SelectedDraftPoint.Name}」，距离约 {distance:F1} px。");
        }
        catch (OperationCanceledException) { SetRouteMessage("已取消定位。"); }
        finally
        {
            // A one-shot observation must release its recording lease; an existing recording stays alive on success.
            try
            {
                if (!wasRecording) await automation.CancelRecordingAsync();
            }
            finally
            {
                _pointLocationCancellation = null;
                _capturingPoint = false;
                RefreshRouteState();
                Refresh();
            }
        }
    }
}
