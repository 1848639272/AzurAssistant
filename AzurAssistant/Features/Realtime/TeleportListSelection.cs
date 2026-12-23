using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;

namespace AzurAssistant.Features.Realtime;

// 仅跟踪本次地图列表。详情与所选节点不符时，等玩家退回地图再恢复常规传送。
internal sealed class TeleportListSelection
{
    private TeleportOverlap? _previous;
    private string? _expected;
    private TimeSpan _until;
    private int _clearFrames;
    private bool _blocked;
    private bool _sawDetail;

    internal void ResetCandidate() => _previous = null;

    internal void Interrupt()
    {
        _previous = null;
        _clearFrames = 0;
        if (_expected is not null) _blocked = true;
    }

    internal TeleportOverlap.Row? Observe(RealtimeObservation observation, TeleportOverlap? list, TimeSpan now,
        out bool suppressDetail)
    {
        suppressDetail = false;
        var previous = _previous;
        _previous = list;
        // 选行和详情之间会短暂露出底图，不能据此提前解除标题保护。
        _clearFrames = observation.Page == RealtimePage.Map && list is null && (_sawDetail || now >= _until)
            ? _clearFrames + 1 : 0;
        if (observation.Page == RealtimePage.World || _clearFrames >= 2)
        {
            _expected = null;
            _sawDetail = _blocked = false;
            _clearFrames = 0;
        }
        if (_expected is not null)
        {
            if (now >= _until) _blocked = true;
            if (observation.Page == RealtimePage.TeleportDetail)
            {
                _sawDetail = true;
                if (observation.TeleportTarget is { } target && target != _expected) _blocked = true;
                suppressDetail = _blocked || observation.TeleportTarget != _expected;
            }
            return null;
        }
        if (list?.Unambiguous is not { } row || previous?.Unambiguous is null ||
            previous.Rows.Count != list.Rows.Count) return null;
        for (var i = 0; i < list.Rows.Count; i++)
        {
            var a = previous.Rows[i];
            var b = list.Rows[i];
            if (a.Node?.Id != b.Node?.Id || a.Text != b.Text ||
                Math.Abs(a.Point.X - b.Point.X) > 3 || Math.Abs(a.Point.Y - b.Point.Y) > 3) return null;
        }
        return row;
    }

    internal void Selected(TeleportOverlap.Row row, TimeSpan now)
    {
        _expected = row.Node!.TitleTemplate;
        _until = now + TimeSpan.FromSeconds(5);
        _previous = null;
    }
}
