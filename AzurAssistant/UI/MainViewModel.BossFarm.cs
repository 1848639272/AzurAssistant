using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows.Threading;
using AzurAssistant.Features.BossFarm;

namespace AzurAssistant.UI;

/// <summary>普通名单和高级设置共享同一份 Boss 点位。</summary>
public sealed class BossPointRow(string id, string label, string status, double takeOff) : INotifyPropertyChanged
{
    private string _status = status;
    private bool _selected;
    internal Action<BossPointRow, bool>? SelectionChanged { get; init; }
    public string Name { get; init; } = label;
    private string _takeOffText = takeOff.ToString("0.#");

    public string Id { get; } = id;
    public string Label { get; } = label;

    /// <summary>「起飞后长按空格几秒」的可编辑文本；回车或失去焦点时写进 points.local.json。</summary>
    public string TakeOffText
    {
        get => _takeOffText;
        set
        {
            if (_takeOffText == value) return;
            _takeOffText = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TakeOffText)));
        }
    }

    public string Status
    {
        get => _status;
        set
        {
            if (_status == value) return;
            _status = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Status)));
        }
    }

    public bool Selected
    {
        get => _selected;
        set
        {
            if (_selected != value) SelectionChanged?.Invoke(this, value);
        }
    }

    internal void SetSelected(bool value)
    {
        if (_selected == value) return;
        _selected = value;
        PropertyChanged?.Invoke(this, new(nameof(Selected)));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>
/// 每日 Boss 速刷的界面入口：逐只录地图点位、录战位、启动与停止。
/// 录到的坐标存在 <c>data/boss/points.local.json</c>（用户数据，跟包走升级不会覆盖），
/// 列表每 2 秒对照一次，但只在点位集合变化时重建，坐标变化一律原地刷新——
/// 重建会把滚动条弹回顶部，用户会点错行。
/// </summary>
public sealed partial class MainViewModel
{
    private readonly ObservableCollection<BossPointRow> _bossRows = [];
    private readonly Dictionary<string, (double X, double Y)> _bossValues = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<BossFarmPoint> _bossPoints = [];
    private string _bossIdSignature = "";
    private string _bossPointsError = "";
    private bool _bossRowsLoaded;
    private string _bossSelectionError = "";
    private DispatcherTimer? _bossTimer;

    /// <summary>点位清单（黄 → 红 → 蓝，就是运行顺序）；界面直接绑这一份。</summary>
    public ObservableCollection<BossPointRow> BossPointRows
    {
        get
        {
            if (!_bossRowsLoaded)
            {
                _bossRowsLoaded = true;
                RefreshBossRows();
                // 记录是后台任务，界面靠定时重读配置来反映"这只已录"。
                _bossTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
                _bossTimer.Tick += (_, _) => RefreshBossRows();
                _bossTimer.Start();
            }
            return _bossRows;
        }
    }

    /// <summary>正在录中转点的点位 Id（空白表示没在录）。</summary>
    public string BossRecordingPointId { get; private set; } = "";
    public string BossMessage { get; private set; } = "纯跑图只验证走位，取消勾选后才会自动战斗。";

    public bool CanRunBossFarm => automation is not null && CanConfigure && BossPointRows.Any(row => row.Selected);
    public bool BossRunning => automation?.IsBossRunning == true;
    public string BossPauseLabel => IsPaused ? "继续" : "暂停";
    public string BossTemplate
    {
        get => string.IsNullOrWhiteSpace(Settings.BossCombatTemplate) ? Runtime.CombatTemplates.BuiltInName : Settings.BossCombatTemplate;
        set { if (CanConfigure && value != BossTemplate) SaveSettings(Settings with { BossCombatTemplate = value }); }
    }

    /// <summary>点位录制进度，例如「已录 3/27」。</summary>
    public string BossRecordSummary => _bossPoints.Count == 0
        ? "点位配置读取失败"
        : $"已录 {_bossPoints.Count(p => p.HasCoordinates)}/{_bossPoints.Count}";

    public string BossSelectionSummary => _bossPointsError.Length > 0 ? _bossPointsError
        : _bossSelectionError.Length > 0 ? _bossSelectionError
        : $"已选 {_bossRows.Count(row => row.Selected)} / {_bossRows.Count}";

    private void RestoreBossSelection()
    {
        HashSet<string> selected = new(StringComparer.OrdinalIgnoreCase);
        _bossSelectionError = "";
        try
        {
            var filtered = BossFarmPoints.Filter(_bossPoints, Settings.BossPointIds);
            var resolved = Composition.FeatureCatalog.ApplyRunSpec(filtered, Settings.BossRunSpec);
            selected.UnionWith(resolved.Select(p => p.Id));
        }
        catch (InvalidDataException) { _bossSelectionError = "旧名单无效，请重新勾选"; }
        foreach (var row in _bossRows) row.SetSelected(selected.Contains(row.Id));
        Notify(nameof(BossSelectionSummary));
        Notify(nameof(CanRunBossFarm));
    }

    private bool SaveBossSelection(Func<BossPointRow, bool> include)
    {
        if (!CanConfigure || _bossRows.Count == 0) return false;
        var ids = _bossRows.Where(include).Select(row => row.Id).ToArray();
        var value = ids.Length == 0 ? BossFarmPoints.NoneSelected
            : ids.Length == _bossRows.Count ? "" : string.Join(",", ids);
        var saved = SaveSettings(Settings with { BossPointIds = value, BossRunSpec = "" });
        RestoreBossSelection();
        if (!saved) SetBossMessage("名单保存失败，请检查设置。");
        return saved;
    }

    private void SelectBoss(BossPointRow changed, bool selected) =>
        SaveBossSelection(row => row == changed ? selected : row.Selected);

    public void SelectAllBosses(bool selected) => SaveBossSelection(_ => selected);
    public void InvertBosses() => SaveBossSelection(row => !row.Selected);

    private void SetBossMessage(string message)
    {
        BossMessage = message;
        Notify(nameof(BossMessage));
    }

    /// <summary>重读点位；只有点位集合/顺序变了才重建行，坐标变化只原地改状态文字。</summary>
    private void RefreshBossRows()
    {
        IReadOnlyList<BossFarmPoint> points;
        try { points = BossFarmPoints.Load(); }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            if (_bossPointsError.Length > 0) return;
            _bossPointsError = "Boss 点位配置读取失败：" + ex.Message;
            _bossRows.Clear();
            _bossPoints = [];
            _bossIdSignature = "";
            Notify(nameof(BossSelectionSummary));
            Notify(nameof(CanRunBossFarm));
            Notify(nameof(BossRecordSummary));
            return;
        }
        _bossPointsError = "";
        var ordered = BossFarmPoints.Filter(points, null);
        _bossPoints = ordered;
        var signature = string.Join("|", ordered.Select(p => p.Id));
        if (signature != _bossIdSignature)
        {
            // 点位集合变了（首次、升级换了配置）：这时候才重建列表。
            _bossIdSignature = signature;
            _bossRows.Clear();
            for (var i = 0; i < ordered.Count; i++)
                _bossRows.Add(new BossPointRow(ordered[i].Id,
                    $"{i + 1}. {ColorLabel(ordered[i].Color)} {ordered[i].Name}", StatusOf(ordered[i]), ordered[i].TakeOff)
                { Name = ordered[i].Name, SelectionChanged = SelectBoss });
            RestoreBossSelection();
            _bossValues.Clear();
            foreach (var point in ordered.Where(p => p.HasCoordinates)) _bossValues[point.Id] = (point.X, point.Y);
            Notify(nameof(BossRecordSummary));
            return;
        }
        // 原地更新状态：绝不动集合，避免滚动位置跳动导致点错行。
        for (var i = 0; i < ordered.Count; i++) _bossRows[i].Status = StatusOf(ordered[i]);
        foreach (var point in ordered.Where(p => p.HasCoordinates))
        {
            if (_bossValues.TryGetValue(point.Id, out var known)
                && Math.Abs(known.X - point.X) < 0.5 && Math.Abs(known.Y - point.Y) < 0.5) continue;
            _bossValues[point.Id] = (point.X, point.Y);
            SetBossMessage($"✅ 已记录「{point.Name}」：地图 {point.MapId}  X={point.X:0}  Y={point.Y:0}");
        }
        Notify(nameof(BossRecordSummary));
    }
    private static string StatusOf(BossFarmPoint point)
    {
        var coords = point.HasCoordinates ? $"坐标 X={point.X:0} Y={point.Y:0}" : "坐标未录";
        var waypoints = point.Waypoints;
        var route = waypoints.Count == 0
            ? "中转点 0（直线）"
            : $"中转点 {waypoints.Count}（最近 {waypoints[^1].X:0}, {waypoints[^1].Y:0}）";
        return coords + " ｜ " + route;
    }


    private static string ColorLabel(string color) => color switch
    {
        "yellow" => "黄",
        "red" => "红",
        "blue" => "蓝",
        _ => "？",
    };

    /// <summary>改「起飞后长按空格几秒」：写进 points.local.json（跟包走，升级不丢）。</summary>
    public void SaveBossTakeOff(string pointId, string text)
    {
        var row = _bossRows.FirstOrDefault(r => r.Id == pointId);
        var point = _bossPoints.FirstOrDefault(p => p.Id == pointId);
        if (point is null) return;
        double? seconds = string.IsNullOrWhiteSpace(text) ? null
            : double.TryParse(text.Trim(), System.Globalization.NumberStyles.AllowDecimalPoint,
                System.Globalization.CultureInfo.CurrentCulture, out var parsed) ? parsed : double.NaN;
        try
        {
            var applied = BossFarmPoints.SaveTakeOffSeconds(pointId, seconds);
            if (row is not null) row.TakeOffText = applied.ToString("0.#");
            RefreshBossRows();
            SetBossMessage($"✅「{point.Name}」起飞爬升 {applied:0.#} 秒（默认 {BossFarmPoint.DefaultTakeOffSeconds:0.#} 秒）");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            if (row is not null) row.TakeOffText = point.TakeOff.ToString("0.#");
            SetBossMessage("保存起飞时长失败：" + ex.Message);
        }
    }

    /// <summary>逐只录地图点位：<paramref name="pointId"/> 就是那只 Boss 的 Id。</summary>
    public void RecordBossPoint(string pointId)
    {
        var name = _bossPoints.FirstOrDefault(p => p.Id == pointId)?.Name ?? pointId;
        if (automation is null)
        {
            SetBossMessage("还没有连接游戏画面，先连上再录。");
            return;
        }
        SetBossMessage($"正在等「{name}」：请按 M 打开地图，把鼠标停在它的图标上别动（可拖动画布，缩放别动）。");
        if (automation.StartBossRecorder(pointId)) return;
        // 上一条记录可能还在收尾：等一下再试一次，避免"点了没反应"。
        _ = RetryRecordAsync(pointId, name);
    }

    private async Task RetryRecordAsync(string pointId, string name)
    {
        await Task.Delay(900);
        SetBossMessage(automation?.StartBossRecorder(pointId) == true
            ? $"正在等「{name}」：请把鼠标停在它的地图图标上别动。"
            : $"「{name}」没启动成功：上一条记录还没结束或另有任务在跑，等几秒再点一次。");
    }

    /// <summary>录战位：站在要开打的位置启动，记下当前所在坐标。</summary>
    public void RecordBossSpot() => SetBossMessage(
        automation?.StartBossRecorder("spot") == true
            ? "已开始记录战位：站在要开打的位置不要移动，稍等日志出现「记录成功」。"
            : "无法启动记录，请先停止其它任务。");

    /// <summary>走位标定：站大世界里点一次，30~60 秒量出鼠标灵敏度、飞行速度等常量。</summary>
    private void RunBossCalibrationUnused()
    {
        SetBossMessage(automation?.StartBossRecorder("calibrate") == true
            ? "走位标定中：请不要动键盘鼠标，程序会自动按几次 W / 空格 / T。"
            : "无法启动走位标定，请先停止其它任务。");
    }

    /// <summary>配置传送点时先传送，再测单点直线走位，不进入战斗。</summary>
    public void TestBossWalk(string pointId)
    {
        var point = _bossPoints.FirstOrDefault(p => p.Id == pointId);
        var name = point?.Name ?? pointId;
        if (point is not { HasCoordinates: true })
        {
            SetBossMessage($"「{name}」还没录坐标，先录一次再测走位。");
            return;
        }
        SetBossMessage(automation?.StartBossRecorder("walk:" + pointId) == true
            ? $"走位测试中：目标是「{name}」，请站到大世界的开阔处，全程不要动键盘鼠标。"
            : "无法启动走位测试，请先停止其它任务。");
    }

    /// <summary>最近一次启动被拒绝的原因（界面据此弹提示）。</summary>
    public string BossStartRejected { get; private set; } = "";

    /// <summary>启动速刷；失败时把控制器的真实原因显示在卡片上并留给窗口弹框。</summary>
    private void StartFarmOrReport(string successMessage)
    {
        BossStartRejected = "";
        if (automation?.StartBossFarm() == true)
        {
            SetBossMessage(successMessage);
            return;
        }
        BossStartRejected = automation?.LastStartError is { Length: > 0 } reason ? reason : "无法启动速刷，请先停止其它任务。";
        SetBossMessage("❌ " + BossStartRejected);
    }

    public bool BossFarmCounterMobs
    {
        get => Settings.BossFarmCounterMobs;
        set
        {
            if (Settings.BossFarmCounterMobs == value || !CanConfigure) return;
            if (SaveSettings(Settings with { BossFarmCounterMobs = value }))
                Notify(nameof(BossFarmCounterMobs));
        }
    }

    public bool BossFarmCombatEnabled => !BossFarmWalkOnly;

    public bool BossFarmStopOnSpecialKibo
    {
        get => Settings.BossFarmStopOnSpecialKibo;
        set
        {
            if (Settings.BossFarmStopOnSpecialKibo == value || !CanConfigure) return;
            if (SaveSettings(Settings with { BossFarmStopOnSpecialKibo = value }))
                Notify(nameof(BossFarmStopOnSpecialKibo));
        }
    }

    public bool BossFarmWalkOnly
    {
        get => Settings.BossFarmWalkOnly;
        set
        {
            if (Settings.BossFarmWalkOnly == value) return;
            if (!CanConfigure || !SaveSettings(Settings with { BossFarmWalkOnly = value })) return;
            Notify(nameof(BossFarmWalkOnly));
            Notify(nameof(BossFarmCombatEnabled));
            SetBossMessage(value
                ? "已切到纯跑图模式：到达战位就换下一个点位，不开打。"
                : "已恢复战斗：到达战位后会正常开打。");
        }
    }

    /// <summary>从这只 Boss 开始跑：前面的点位都跳过（测试时不用每次从第一只开始）。</summary>
    public void RunBossFarmFrom(string pointId)
    {
        var name = _bossPoints.FirstOrDefault(p => p.Id == pointId)?.Name ?? pointId;
        var first = _bossRows.FirstOrDefault(row => row.Id == pointId);
        if (first is null) return;
        var start = _bossRows.IndexOf(first);
        if (!SaveBossSelection(row => _bossRows.IndexOf(row) >= start)) return;
        StartFarmOrReport($"从「{name}」开始跑。");
    }

    /// <summary>中转点模式：连续记录若干路线经过点，直到点「停止」。</summary>
    public void RecordBossWaypoints(string pointId)
    {
        var point = _bossPoints.FirstOrDefault(p => p.Id == pointId);
        var name = point?.Name ?? pointId;
        var started = automation?.StartBossRecorder("route:" + pointId) == true;
        BossRecordingPointId = started ? pointId : "";
        SetBossMessage(started
            ? $"🔴 正在录「{name}」的中转点（已有 {point?.Waypoints.Count ?? 0} 个）：按 M 打开地图，" +
              "把鼠标停在路线经过的位置别动，每停稳 1.2 秒加一站；加完点「停止」。"
            : "无法启动中转点录制，请先停止其它任务。");
        RefreshBossRows();
    }

    /// <summary>清空某只 Boss 的中转点。</summary>
    public void ClearBossRoute(string pointId)
    {
        var name = _bossPoints.FirstOrDefault(p => p.Id == pointId)?.Name ?? pointId;
        SetBossMessage(automation?.StartBossRecorder("clearrow:" + pointId) == true
            ? $"已请求清空「{name}」的中转点。"
            : "无法启动清空操作，请先停止其它任务。");
    }

    /// <summary>兜底入口：测第一只已录坐标的 Boss，避免行内按钮不便点。</summary>
    public void TestFirstBossWalk()
    {
        var point = _bossPoints.FirstOrDefault(p => p.HasCoordinates);
        if (point is null)
        {
            SetBossMessage("还没有任何已录坐标的 Boss，请先录一只（列表里的「录制」）。");
            return;
        }
        TestBossWalk(point.Id);
    }

    /// <summary>标定状态，显示在卡片上。</summary>
    public string BossCalibrationSummary
    {
        get
        {
            var profile = BossWalkProfile.Load();
            return profile.IsCalibrated
                ? $"已标定：鼠标 {profile.MouseDegreesPerPixel:F3}°/px、飞行 {profile.FlightSpeedPixelsPerSecond:F0}px/s"
                : "未标定，飞行中会根据实际位移调整转向。";
        }
    }

    /// <summary>启动速刷：先拦下"没勾选"和"坐标没录"两种必然失败的情况。</summary>
    public void RunBossFarm()
    {
        if (_bossPointsError.Length > 0)
        {
            SetBossMessage(_bossPointsError);
            return;
        }
        var picked = BossPointRows.Where(row => row.Selected).ToList();
        if (picked.Count == 0)
        {
            SetBossMessage("请先勾选至少一个 Boss。");
            return;
        }
        if (!picked.Any(row => _bossPoints.Any(p => p.Id == row.Id && p.HasCoordinates)))
        {
            SetBossMessage("所选点位还没有坐标，请在高级设置中录制。");
            return;
        }
        StartFarmOrReport(BossFarmWalkOnly ? "正在按名单测试走位。" : "正在按名单运行每日 Boss 速刷。");
    }

    public void StopBossFarm()
    {
        if (!BossRunning || automation?.StopAsync() is not { } stop) return;
        _ = stop;
        SetBossMessage("已请求停止。");
    }
}
