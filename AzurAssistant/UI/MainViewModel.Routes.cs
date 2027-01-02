using System.Collections.ObjectModel;
using System.Collections.Immutable;
using System.IO;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using AzurAssistant.Features.Routes;
using AzurAssistant.Runtime;
using AzurAssistant.Game.Navigation;

namespace AzurAssistant.UI;

public sealed record SavedRoute(string Path, RouteDefinition Route, bool SavesTrace = false)
{
    public string Name => Route.Name;
    public string? Description => Route.Description;
    public bool IsBuiltIn => BuiltInRoutes.IsBuiltIn(Path);
    public bool MarksEggs => Route.MarkEggs == true;
    public bool MarksKibo => Route.MarkKibo == true;
    public bool Invalid => Route.ActionErrors().Count > 0;
    public bool DefaultsToPickup => Route.AutoPickup == true;
    public bool UsesAutoCombat => Route.AutoCombat == true;
    public bool UsesTimedCharacterSwitch => Route.CharacterSwitchEnabled == true;
}
public sealed record QueuedRoute(DailyRouteChoice Reference, SavedRoute? Item)
{
    public static implicit operator QueuedRoute(SavedRoute item) =>
        new(new(Path.GetFileName(item.Path), item.Name), item);
    public string Name => Item?.Name ?? $"{Reference.Name}（不可用）";
    public string? Description => Item is null ? $"请恢复或移除路线文件 {Reference.File}" : Item.Description;
    public bool Invalid => Item?.Invalid ?? true;
    public bool DefaultsToPickup => Item?.DefaultsToPickup == true;
    public bool MarksEggs => Item?.MarksEggs == true;
    public bool MarksKibo => Item?.MarksKibo == true;
    public bool SavesTrace => Item?.SavesTrace == true;
    public bool UsesAutoCombat => Item?.UsesAutoCombat == true;
    public bool UsesTimedCharacterSwitch => Item?.UsesTimedCharacterSwitch == true;
}

public sealed class RoutePointDraft(RoutePoint point, string mapName, string? destinationName, int number) : INotifyPropertyChanged
{
    public RoutePoint Point { get; private set; } = point;
    public bool HasCoordinates => Point is { TeleportId: null, Action: null, X: not null, Y: not null };
    public bool HasFacing => HasCoordinates && Point.FacingDegrees.HasValue;
    public string CoordinateX { get; set; } = point.X?.ToString(CultureInfo.CurrentCulture) ?? "";
    public string CoordinateY { get; set; } = point.Y?.ToString(CultureInfo.CurrentCulture) ?? "";
    public string Facing { get; set; } = point.FacingDegrees?.ToString(CultureInfo.CurrentCulture) ?? "";

    public void ApplyCoordinates(NavigationMap map)
    {
        if (!HasCoordinates) return;
        if (!ReadNumber(CoordinateX, out var x) || !ReadNumber(CoordinateY, out var y)
            || x < 0 || x >= map.Width || y < 0 || y >= map.Height)
            throw new InvalidDataException($"第 {Number} 个点位的坐标超出 {map.Name} 范围。");
        var facing = Point.FacingDegrees;
        if (HasFacing)
        {
            if (!ReadNumber(Facing, out var degrees) || degrees is < 0 or >= 360)
                throw new InvalidDataException($"第 {Number} 个点位的朝向须大于等于 0°、小于 360°。");
            facing = degrees;
        }
        if (Point.X == x && Point.Y == y && Point.FacingDegrees == facing) return;
        Point = Point with { X = x, Y = y, FacingDegrees = facing };
        PropertyChanged?.Invoke(this, new(nameof(Location)));
    }

    private static bool ReadNumber(string text, out double value)
        => (double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value)
            || double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value)) && double.IsFinite(value);
    private bool _enabledForRun = true;
    public bool EnabledForRun
    {
        get => _enabledForRun;
        set
        {
            if (_enabledForRun == value) return;
            _enabledForRun = value;
            PropertyChanged?.Invoke(this, new(nameof(EnabledForRun)));
        }
    }
    public string Name { get; set; } = point.Name;
    public int Number { get; private set; } = number;
    public event PropertyChangedEventHandler? PropertyChanged;
    public void SetNumber(int value)
    {
        if (Number == value) return;
        Number = value;
        PropertyChanged?.Invoke(this, new(nameof(Number)));
    }
    public string? Error { get; private set; }
    public bool Invalid => Error is not null;
    public void SetError(string? error)
    {
        if (Error == error) return;
        Error = error;
        PropertyChanged?.Invoke(this, new(nameof(Invalid)));
        PropertyChanged?.Invoke(this, new(nameof(Location)));
    }
    public string Location => Point.Action is { } action ? Error ?? (action.Kind switch
    {
        "attack" => "原地普攻一次", RouteDefinition.HeavyAttackAction => "原地重击一次（长按左键 1 秒）",
        "switch" => $"切换到队伍位置 {action.Slot}",
        "skill" => $"按下技能键 {action.SkillKey ?? action.Key}",
        "wait" => $"原地等待 {action.Seconds:g} 秒",
        RouteDefinition.SweepAction => "原地用中键索敌并自动战斗",
        "mount" => $"{(action.MountType == "flying" ? "飞行" : "路行")} · 栏位 {action.Slot}",
        "dismount" => "返回步行", "ascend" => $"上升 {action.Seconds:g} 秒", "descend" => $"下降 {action.Seconds:g} 秒", _ => "未知动作"
    }) : Point.TeleportId is not null
        ? Point.Landing is { } landing ? $"{destinationName}落点 ({landing.X:F1}, {landing.Y:F1})" : $"{mapName} · 传送"
        : $"{mapName} · X {Point.X:F1}   Y {Point.Y:F1}" + (Point.FacingDegrees is { } angle ? $"   {angle:F1}°" : "");
}

public sealed record DailyRouteRow(int Index, string Name, bool DefaultsToPickup, bool MarksEggs, bool MarksKibo,
    bool Invalid, string? Description, bool SavesTrace, bool UsesAutoCombat, bool UsesTimedCharacterSwitch);

public sealed partial class MainViewModel
{
    private RouteStore? _routeStore;
    private RouteStore Routes => _routeStore ??= new(routesDirectory ?? Path.Combine(AssistantPaths.Current.LibraryDirectory, "routes"), NavigationMaps);
    private bool _capturingPoint;
    private CancellationTokenSource? _importCancellation;
    private SavedRoute? _editing;
    private RoutePointDraft? _selectedDraftPoint;
    public RoutePointDraft? SelectedDraftPoint
    {
        get => _selectedDraftPoint;
        set
        {
            if (_selectedDraftPoint == value) return;
            _selectedDraftPoint = value;
            Notify();
            SetPointCoordinateMessage("");
        }
    }
    public string PointCoordinateMessage { get; private set; } = "";

    public void ApplyDraftPointCoordinates()
    {
        if (!CanChangeDraft || SelectedDraftPoint is not { HasCoordinates: true } point) return;
        try
        {
            ApplyCoordinates(point);
            SetPointCoordinateMessage("已更新草稿，保存路线后生效。");
        }
        catch (InvalidDataException error) { SetPointCoordinateMessage(error.Message); }
    }

    private void ApplyCoordinates(RoutePointDraft point)
    {
        if (!point.HasCoordinates) return;
        var owner = point.Point.Map ?? _editing?.Route.Map;
        var map = RoutePreviewGeometry.Resolve(owner, NavigationMaps)
            ?? throw new InvalidDataException("点位所属地图、楼层或坐标版本已失效。");
        point.ApplyCoordinates(map);
    }

    private void SetPointCoordinateMessage(string text)
    {
        PointCoordinateMessage = text;
        Notify(nameof(PointCoordinateMessage));
    }
    public bool DraftEggs { get; set; }
    public string? DraftCombatTemplateName { get; set; }
    private bool _draftCombat;
    public bool DraftCombat
    {
        get => _draftCombat;
        set
        {
            if (_draftCombat == value) return;
            _draftCombat = value;
            Notify();
            RefreshRouteState();
        }
    }
    public bool DraftKibo { get; set; }
    public bool DraftSaveTrace { get; set; }
    private bool _draftSwitchEnabled;
    public bool DraftSwitchEnabled
    {
        get => _draftSwitchEnabled;
        set
        {
            if (_draftSwitchEnabled == value) return;
            _draftSwitchEnabled = value;
            Notify();
        }
    }
    public string DraftSwitchSeconds { get; set; } = "";
    public bool CanEnableDraftSwitch => CanChangeDraft && _editing?.Route.SchemaVersion != 1;
    private ObservableCollection<QueuedRoute>? _queue;
    private bool _restoringQueue;
    public ObservableCollection<QueuedRoute> RouteQueue
    {
        get
        {
            if (_queue is not null) return _queue;
            _queue = [];
            _queue.CollectionChanged += (_, _) =>
            {
                if (_restoringQueue) return;
                var entries = new DailyRouteList(_queue.Select(row => row.Reference));
                if (!SaveSettings(Settings with { RouteQueue = entries }))
                    SetRouteMessage("路线队列未能保存，请检查助手设置。");
            };
            return _queue;
        }
    }

    private void RestoreQueue()
    {
        var routes = SavedRoutes.ToDictionary(route => Path.GetFileName(route.Path), StringComparer.OrdinalIgnoreCase);
        _restoringQueue = true;
        try
        {
            RouteQueue.Clear();
            foreach (var entry in Settings.RouteQueue)
            {
                var file = BuiltInRoutes.ResolveLibraryFile(Routes.DirectoryPath, entry.File);
                RouteQueue.Add(routes.TryGetValue(file, out var item) ? (QueuedRoute)item : new QueuedRoute(entry, null));
            }
        }
        finally { _restoringQueue = false; }
    }

    public bool SaveWholeQueueTrace
    {
        get => Settings.SaveWholeQueueTrace;
        set => SaveSettings(Settings with { SaveWholeQueueTrace = value });
    }
    public string RouteTraceStatus => automation?.RouteTraceStatus ?? "";
    public bool HasRouteTraceStatus => !string.IsNullOrEmpty(RouteTraceStatus);
    internal bool ScreenshotOnSpecialKibo => Settings.ScreenshotOnSpecialKibo;
    internal SpecialKiboAction SpecialKiboMode => RouteTask.ResolveAction(true, Settings.StopOnSpecialKibo,
        Settings.PauseOnSpecialKibo, Settings.AutoCatchSpecialKibo);
    internal bool AllowCaptureNearBoss => Settings.AllowCaptureNearBoss;
    internal bool RecordRouteEggs => Settings.RecordRouteEggs;
    internal bool SaveSpecialKiboOptions(bool screenshot, SpecialKiboAction mode, bool nearBoss)
        => CanConfigure && SaveSettings(Settings with
        {
            ScreenshotOnSpecialKibo = screenshot, StopOnSpecialKibo = mode == SpecialKiboAction.Stop,
            PauseOnSpecialKibo = mode == SpecialKiboAction.Pause, AutoCatchSpecialKibo = mode == SpecialKiboAction.Capture,
            AllowCaptureNearBoss = nearBoss
        });
    internal bool SaveRouteEggOptions(bool record) => CanConfigure && SaveSettings(Settings with { RecordRouteEggs = record });
    public bool RetryStandaloneRoute
    {
        get => Settings.RetryStandaloneRoute;
        set => SaveSettings(Settings with { RetryStandaloneRoute = value });
    }
    private string? _invalidRetryCount;
    public string StandaloneRouteRetryText
    {
        get => _invalidRetryCount ?? Settings.StandaloneRouteRetries.ToString();
        set
        {
            if (!int.TryParse(value, out var count) || count is < 1 or > 99) { _invalidRetryCount = value ?? ""; return; }
            _invalidRetryCount = null;
            SaveSettings(Settings with { StandaloneRouteRetries = count });
        }
    }
    private int RouteRetryCount => RetryStandaloneRoute ? Settings.StandaloneRouteRetries : 0;
    private bool ValidRetryCount()
    {
        if (!RetryStandaloneRoute || _invalidRetryCount is null) return true;
        SetRouteMessage("失败重试次数应为 1–99。");
        return false;
    }
    public bool LoopQueue
    {
        get => Settings.LoopQueue;
        set => SaveSettings(Settings with { LoopQueue = value });
    }
    private int? _invalidQueueRounds;
    public int QueueRounds
    {
        get => _invalidQueueRounds ?? Settings.QueueRounds;
        set
        {
            if (value is < 2 or > 99) { _invalidQueueRounds = value; return; }
            _invalidQueueRounds = null;
            SaveSettings(Settings with { QueueRounds = value });
        }
    }
    private RouteResumeState? _savedResume;
    private bool _resumeLoaded;
    public bool HasRouteResume => _savedResume is not null;
    public string RouteResumeText => _savedResume is { } state
        ? $"继续“{state.Route}”第 {state.PointIndex + 1} 步，断点坐标 X {state.X:F1}、Y {state.Y:F1}，保存于 {state.SavedAt.LocalDateTime:MM-dd HH:mm}"
        : "单独运行已保存的路线时，中断后可从上次确认的位置继续。队列和编辑试跑不记录断点。";

    // Only read the file when the route library opens or a run ends, not on every preview tick.
    private void RefreshResume()
    {
        if (!CanBeginRoute) { _resumeLoaded = false; return; }
        if (_resumeLoaded) return;
        _resumeLoaded = true;
        _savedResume = RouteResumeStore.ForCurrentUser().Read();
        Notify(nameof(HasRouteResume));
        Notify(nameof(RouteResumeText));
    }

    public void RunResume(Func<SavedRoute, bool>? confirmBuiltIn = null)
    {
        if (automation is null || !CanBeginRoute || !ValidRetryCount()) return;
        var previous = _savedResume;
        _resumeLoaded = false;
        RefreshResume();
        if (_savedResume is not { } state) { SetRouteMessage("没有可继续的断点。"); return; }
        if (previous is not null && previous != state) { SetRouteMessage("断点已变化，请检查后再继续。"); return; }
        try
        {
            foreach (var item in SavedRoutes.Where(row => row.Name == state.Route))
            {
                // A route with the same display name may have been edited or imported again.
                var route = Routes.ForSaving(Routes.Read(item.Path));
                if (!state.Matches(route, NavigationMaps)) continue;
                if (!CanRunRouteDefinition(route)) return;
                if (item.IsBuiltIn && (confirmBuiltIn?.Invoke(item with { Route = route }) != true || !CanBeginRoute)) return;
                if (automation.StartRouteResume(route, state, item.SavesTrace, RouteRetryCount))
                {
                    SelectedRoute = item;
                    SetRouteMessage($"正在继续“{route.Name}”第 {state.PointIndex + 1} 步。");
                }
                Refresh();
                return;
            }
            SetRouteMessage("未找到与断点一致的路线。请检查路线是否已修改或删除。");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException or ArgumentException)
        { SetRouteMessage(ex.Message); }
    }

    public void RunQueue()
    {
        if (!CanBeginRoute || RouteQueue.Count == 0 || !ValidRetryCount()) return;
        if (LoopQueue && QueueRounds is < 2 or > 99) { SetRouteMessage("循环次数应为 2–99。"); return; }
        try
        {
            if (RouteQueue.FirstOrDefault(row => row.Item is null) is { } missing)
            { SetRouteMessage(missing.Description!); return; }
            var routes = RouteQueue.Select(row => Routes.Read(row.Item!.Path)).ToArray();
            foreach (var route in routes) route.RequireRunnable();
            var traceRoutes = RouteQueue.Select((item, index) => (item.SavesTrace, Number: index + 1))
                .Where(item => item.SavesTrace).Select(item => item.Number).ToHashSet();
            if (automation?.StartRouteQueue(routes, LoopQueue ? QueueRounds : 1, SaveWholeQueueTrace, traceRoutes, RouteRetryCount) == true)
                SetRouteMessage("正在按顺序执行路线。");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException) { SetRouteMessage(ex.Message); }
    }
    public void AddAction(RouteAction action)
    {
        if (!CanChangeDraft) return;
        if (action.Kind == RouteDefinition.SweepAction && !DraftCombat) return;
        var anchor = SelectedDraftPoint;
        var previous = anchor?.Point ?? RecordedPoints.LastOrDefault()?.Point;
        var map = previous?.Landing?.Map ?? previous?.Map ?? _editing?.Route.Map;
        if (previous is { TeleportId: { } id, Landing: null, Map: { } source })
        {
            var arrivalMapId = NavigationMaps.Single(m => m.Id == source.Id).Teleports.Single(t => t.Id == id).ArrivalMapId;
            var arrival = NavigationMaps.Single(m => m.Id == arrivalMapId);
            map = new(arrival.Id, arrival.Floor, arrival.CoordinateVersion);
        }
        if (map is null && SelectedTeleportMap is { } selection) map = new(selection.Id, selection.Floor, selection.CoordinateVersion);
        if (map is null) { SetRouteMessage("请先记录一个位置或选择起始地图。"); return; }
        var name = action.Kind switch
        {
            "attack" => "普攻", RouteDefinition.HeavyAttackAction => "重击",
            "switch" => $"切换角色 {action.Slot}", "skill" => $"技能 {action.SkillKey ?? action.Key}",
            "wait" => $"等待 {action.Seconds:g} 秒", RouteDefinition.SweepAction => "索敌清怪",
            "mount" => "骑乘奇波", "dismount" => "结束骑乘", "ascend" => "飞行上升", _ => "飞行下降"
        };
        AddDraftPoint(new(name, null, null, _editing?.Route.SchemaVersion == 1 ? null : map, Action: action), map, anchor);
        SetRouteMessage($"已添加“{name}”。");
        RefreshRouteState();
    }

    public void MovePoint(int index, int destination)
    {
        if (!CanChangeDraft || index == destination || (uint)index >= RecordedPoints.Count
            || (uint)destination >= RecordedPoints.Count) return;
        if (_visibleDraft is { } rows)
        {
            if ((uint)index >= rows.Count || (uint)destination >= rows.Count) return;
            index = rows[index].Number - 1;
            destination = rows[destination].Number - 1;
        }
        RecordedPoints.Move(index, destination);
        for (var i = Math.Min(index, destination); i <= Math.Max(index, destination); i++)
            RecordedPoints[i].SetNumber(i + 1);
        RefreshRouteState();
    }
    public bool IsEditingSavedRoute => _editing is not null;
    public bool EditingBuiltIn => _editing?.IsBuiltIn == true;
    public string DraftName => string.IsNullOrWhiteSpace(RouteName) ? "未命名路线" : RouteName;
    public string? DraftDescription => _editing?.Description;
    public bool IsRouteDraftOpen => IsRecordingRoute || IsEditingSavedRoute;
    public bool CanCancelDraft => IsRouteDraftOpen && !_capturingPoint;
    public bool CanChangeDraft => IsRouteDraftOpen && !_capturingPoint && !IsPaused && (CanConfigure || automation?.IsRecording == true);
    public bool CanSelectDraftPoints => IsEditingSavedRoute && CanChangeDraft;
    public bool CanTestDraft => CanSelectDraftPoints && RecordedPoints.Any(point => point.EnabledForRun);
    public bool CanRemovePoint => IsRouteDraftOpen ? CanChangeDraft : CanRunRoute;
    private string _routeName = "";
    private bool _draftPickup;
    private SavedRoute? _selectedRoute;
    public ObservableCollection<SavedRoute> SavedRoutes { get; } = [];
    public ObservableCollection<RoutePointDraft> RecordedPoints { get; } = [];
    public bool IsRecordingRoute { get; private set; }
    public string RouteMessage { get; private set; } = "选择路线运行，或开始录制。";
    public string RouteName { get => _routeName; set { _routeName = value; Notify(); Notify(nameof(DraftName)); } }
    public bool DraftPickup { get => _draftPickup; set { _draftPickup = value; Notify(); } }
    public SavedRoute? SelectedRoute
    {
        get => _selectedRoute;
        set
        {
            if (_selectedRoute == value) return;
            _selectedRoute = value;
            SelectedRoutePoints = value is null ? [] : Routes.ForSaving(value.Route).Points
                .Select((point, i) => MakeDraft(point, value.Route.Map, i + 1)).ToArray();
            if (value is not null)
                foreach (var pair in value.Route.ActionErrors()) SelectedRoutePoints[pair.Key].SetError(pair.Value);
            Notify(); Notify(nameof(VisibleRoutePoints)); Notify(nameof(CanRemovePoint));
            Notify(nameof(SelectedRoutePoints)); Notify(nameof(CanRunRoute));
        }
    }
    public IReadOnlyList<RoutePointDraft> SelectedRoutePoints { get; private set; } = [];
    private bool _updatingPointSelection;
    public bool? AllRoutePointsEnabled
    {
        get
        {
            if (RecordedPoints.Count == 0) return false;
            var first = RecordedPoints[0].EnabledForRun;
            return RecordedPoints.All(point => point.EnabledForRun == first) ? first : null;
        }
        set
        {
            if (value is not bool enabled || !CanSelectDraftPoints) return;
            _updatingPointSelection = true;
            try
            {
                foreach (var point in RecordedPoints) point.EnabledForRun = enabled;
            }
            finally
            {
                _updatingPointSelection = false;
                Notify(nameof(AllRoutePointsEnabled));
                Notify(nameof(CanTestDraft));
            }
        }
    }
    private void OnPointSelectionChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (!_updatingPointSelection && args.PropertyName == nameof(RoutePointDraft.EnabledForRun))
        {
            SyncSampleSelection();
            Notify(nameof(AllRoutePointsEnabled));
            Notify(nameof(CanTestDraft));
        }
    }
    // Keep the complete collection for saving, validation and runtime indices.
    private IReadOnlyList<RoutePointDraft>? _visibleDraft;
    internal static IReadOnlyList<RoutePointDraft> DisplayRows(IReadOnlyList<RoutePointDraft> rows)
    {
        if (!rows.Any(row => row.Point.Terrain is not null)) return rows;
        return rows.Where((row, i) => i + 1 == rows.Count ||
            !RoutePreviewGeometry.IsHeightSample(row.Point, rows[i + 1].Point)).ToArray();
    }
    public IEnumerable<RoutePointDraft> VisibleRoutePoints => IsRouteDraftOpen
        ? _visibleDraft ?? RecordedPoints : DisplayRows(SelectedRoutePoints);

    private void RefreshTerrainRows()
    {
        if (_editing?.Route.SchemaVersion != RouteDefinition.TerrainFlightSchema)
        {
            _visibleDraft = null;
            return;
        }
        var rows = DisplayRows(RecordedPoints);
        if (_visibleDraft is null || !_visibleDraft.SequenceEqual(rows))
        {
            _visibleDraft = rows;
            Notify(nameof(VisibleRoutePoints));
        }
        SyncSampleSelection();
    }

    private void SyncSampleSelection()
    {
        if (_visibleDraft is null) return;
        _updatingPointSelection = true;
        try { SyncSampleSelection(RecordedPoints); }
        finally { _updatingPointSelection = false; }
    }

    internal static void SyncSampleSelection(IReadOnlyList<RoutePointDraft> rows)
    {
        // Hidden samples belong to the incoming leg of the next visible destination.
        for (var i = rows.Count - 2; i >= 0; i--)
            if (RoutePreviewGeometry.IsHeightSample(rows[i].Point, rows[i + 1].Point))
                rows[i].EnabledForRun = rows[i + 1].EnabledForRun;
    }
    private RoutePointDraft MakeDraft(RoutePoint point, RouteMap owner, int number) =>
        new(point, MapName((point.Map ?? owner).Id), point.Landing is { } l ? MapName(l.Map.Id) : null, number);
    private void AddDraftPoint(RoutePoint point, RouteMap owner, RoutePointDraft? anchor = null)
    {
        var anchorIndex = anchor is null ? -1 : RecordedPoints.IndexOf(anchor);
        var index = anchorIndex >= 0 ? anchorIndex + 1 : RecordedPoints.Count;
        var draft = MakeDraft(point, owner, index + 1);
        draft.PropertyChanged += OnPointSelectionChanged;
        RecordedPoints.Insert(index, draft);
        for (var i = index + 1; i < RecordedPoints.Count; i++) RecordedPoints[i].SetNumber(i + 1);
        if (anchorIndex >= 0) SelectedDraftPoint = draft;
    }
    public bool CanBeginRoute => CanConfigure && !IsRouteDraftOpen && !_capturingPoint && _importCancellation is null;
    public bool CanImportRoute => _importCancellation is not null || CanBeginRoute;
    public string RouteImportLabel => _importCancellation is null ? "路线导入" : "取消导入";
    public bool CanCaptureRoutePoint => CanChangeDraft;
    public bool CanRecordTeleport => CanCaptureRoutePoint && _editing?.Route.SchemaVersion != 1;
    public bool CanAddEnemySweep => CanChangeDraft && DraftCombat;
    private bool SweepMissingCombat => !DraftCombat && RecordedPoints.Any(p => p.Point.Action?.Kind == RouteDefinition.SweepAction);
    public bool CanSaveRoute => CanChangeDraft && RecordedPoints.Count > 0 && !SweepMissingCombat;
    public string? SaveRouteHint => SweepMissingCombat ? RouteDefinition.SweepNeedsCombat : null;
    public bool CanRunRoute => CanBeginRoute && SelectedRoute is not null;

    public bool RetryDailyRoute { get => Settings.RetryDailyRoute; set => SaveSettings(Settings with { RetryDailyRoute = value }); }
    public int DailyRouteRetries { get => Settings.DailyRouteRetries; set { if (value is >= 1 and <= 99) SaveSettings(Settings with { DailyRouteRetries = value }); } }
    public bool EmptyDailyRouteQueue => CustomRoutes && Settings.DailyRoutes.Count == 0;
    public bool CanClickDaily => CanStartDaily || (CanConfigure && EmptyDailyRouteQueue);
    public double DailyStartOpacity => CanStartDaily ? 1 : 0.55;
    public bool CustomRoutes { get => Settings.CustomRoutes; set => SaveSettings(Settings with { CustomRoutes = value }); }
    public string DailyRouteHint => SavedRoutes.Count == 0 ? "先在路线运行录制或导入路线。" : Settings.DailyRoutes.Count == 0
        ? "选择已保存的路线后点击添加，可重复添加同一路线。" : "按列表顺序执行。悬停路线名旁的图标可查看说明。";
    public IReadOnlyList<DailyRouteRow> DailyRouteRows => Settings.DailyRoutes.Select((entry, i) =>
    {
        var saved = SavedRoutes.FirstOrDefault(r => string.Equals(Path.GetFileName(r.Path), BuiltInRoutes.ResolveLibraryFile(Routes.DirectoryPath, entry.File), StringComparison.OrdinalIgnoreCase));
        return new DailyRouteRow(i, $"{i + 1}. {saved?.Name ?? entry.Name}", saved?.DefaultsToPickup == true, saved?.MarksEggs == true,
            saved?.MarksKibo == true, saved?.Invalid ?? true, saved?.Description, saved?.SavesTrace == true,
            saved?.UsesAutoCombat == true, saved?.UsesTimedCharacterSwitch == true);
    }).ToArray();
    public void AddDailyRoute()
    {
        if (!CanConfigure || SelectedRoute is not { } selected) return;
        SaveSettings(Settings with { DailyRoutes = new([.. Settings.DailyRoutes, new DailyRouteChoice(Path.GetFileName(selected.Path), selected.Name)]) });
    }
    public void RemoveDailyRoute(int index)
    {
        if (CanConfigure) SaveSettings(Settings with { DailyRoutes = new(Settings.DailyRoutes.Where((_, i) => i != index)) });
    }
    public void MoveDailyRoute(int index, int offset)
    {
        var choices = Settings.DailyRoutes.ToList();
        var to = index + offset;
        if (!CanConfigure || index < 0 || index >= choices.Count || to < 0 || to >= choices.Count) return;
        (choices[index], choices[to]) = (choices[to], choices[index]);
        SaveSettings(Settings with { DailyRoutes = new(choices) });
    }

    public void LoadRoutes()
    {
        if (IsRouteDraftOpen || _capturingPoint) return;
        _resumeLoaded = false;
        RefreshResume();
        var previous = SelectedRoute;
        SavedRoutes.Clear();
        Notify(nameof(DailyRouteHint));
        Notify(nameof(DailyRouteRows));
        if (!Directory.Exists(Routes.DirectoryPath)) { SelectedRoute = null; RestoreQueue(); return; }
        string[] paths;
        try { paths = Directory.GetFiles(Routes.DirectoryPath, "*.json"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { SelectedRoute = null; RestoreQueue(); SetRouteMessage("无法读取路线目录：" + ex.Message); return; }
        var invalid = 0;
        foreach (var path in paths.OrderBy(p => p))
        {
            try { SavedRoutes.Add(new(path, Routes.Read(path), Settings.RouteTraceFiles?.Contains(Path.GetFileName(path)) == true)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException or ArgumentException) { invalid++; Report("路线读取失败：" + Path.GetFileName(path) + "；" + ex.Message); }
        }
        SelectedRoute = SavedRoutes.FirstOrDefault(r => r.Path == previous?.Path) ?? SavedRoutes.FirstOrDefault();
        RestoreQueue();
        Notify(nameof(DailyRouteHint)); Notify(nameof(DailyRouteRows));
        if (invalid > 0) SetRouteMessage($"有 {invalid} 个无效路线文件，已跳过并保留原文件，详见日志。");
    }
    public void BeginRouteRecording()
    {
        if (!CanBeginRoute) return;
        if (automation?.StartRecording() != true) { SetRouteMessage("无法开始定位，请检查助手与游戏连接。"); return; }
        SelectedDraftPoint = null;
        RecordedPoints.Clear(); RouteName = ""; DraftPickup = false; DraftEggs = false; DraftKibo = false; DraftCombatTemplateName = null; DraftCombat = false; Notify(nameof(DraftCombat)); Notify(nameof(DraftEggs)); Notify(nameof(DraftKibo));
        DraftSwitchEnabled = false; DraftSwitchSeconds = ""; Notify(nameof(DraftSwitchSeconds));
        DraftSaveTrace = false;
        IsRecordingRoute = true; DraftChanged();
        SetRouteMessage("移动角色到点位后点击“添加当前点”，再编辑该点名称；完成后命名并保存整条路线。"); RefreshRouteState();
    }
    public void EditSelectedRoute()
    {
        if (!CanRunRoute || SelectedRoute is not { } selected) return;
        _editing = selected;
        SelectedDraftPoint = null;
        RecordedPoints.Clear();
        foreach (var point in selected.Route.Points)
            AddDraftPoint(point, selected.Route.Map);
        RouteName = selected.Name;
        DraftPickup = selected.DefaultsToPickup; DraftEggs = selected.MarksEggs; DraftKibo = selected.MarksKibo; DraftCombatTemplateName = selected.Route.CombatTemplateName; DraftCombat = selected.Route.AutoCombat == true; Notify(nameof(DraftCombat)); Notify(nameof(DraftEggs)); Notify(nameof(DraftKibo));
        DraftSwitchEnabled = selected.Route.CharacterSwitchEnabled == true;
        DraftSwitchSeconds = selected.Route.CharacterSwitchSeconds?.ToString() ?? ""; Notify(nameof(DraftSwitchSeconds));
        DraftSaveTrace = selected.SavesTrace;
        DraftChanged();
        SetRouteMessage(selected.Route.SchemaVersion == 1 ? "旧版单地图路线支持追加同图步行点，保存时保留原格式。" : "编辑完成后保存，取消可还原此次修改。");
    }
    public void OpenRouteDirectory()
    {
        try
        {
            Directory.CreateDirectory(Routes.DirectoryPath);
            Process.Start(new ProcessStartInfo(Routes.DirectoryPath) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        { SetRouteMessage("无法打开路线文件夹：" + ex.Message); }
    }
    public async Task CaptureRoutePointAsync(bool teleport = false)
    {
        if (!CanCaptureRoutePoint || (teleport && !CanRecordTeleport)) return;
        if (automation?.StartRecording() != true) { SetRouteMessage("无法开始定位，请检查助手与游戏连接。"); return; }
        var anchor = SelectedDraftPoint;
        _capturingPoint = true; RefreshRouteState();
        try
        {
            SetRouteMessage(teleport ? "正在前往所选传送点…" : "正在确认地图、坐标与朝向…");
            var result = await automation.RecordPointAsync(teleport ? SelectedTeleportMap?.Id : null, teleport ? SelectedTeleport?.Id : null);
            if (result.Point is { Map: { } map } point)
            {
                if (point.TeleportId is null) point = point with { Name = "点位 " + (RecordedPoints.Count + 1) };
                if (_editing?.Route is { SchemaVersion: 1 } legacy)
                {
                    if (map != legacy.Map) { SetRouteMessage("旧版单地图路线只能追加起始地图中的点位。"); return; }
                    point = point with { Map = null, FacingDegrees = null };
                }
                if (_editing?.Route.SchemaVersion == 2 && point.TeleportId is { } id)
                {
                    var node = NavigationMaps.Single(m => m.Id == map.Id).Teleports.Single(t => t.Id == id);
                    point = point with { X = node.X, Y = node.Y };
                }
                AddDraftPoint(point, map, anchor);
            }
            SetRouteMessage(result.Message);
        }
        finally { _capturingPoint = false; RefreshRouteState(); Refresh(); }
    }
    public void RemoveRecordedPoint(RoutePointDraft point)
    {
        if (!IsRouteDraftOpen && CanRunRoute && SelectedRoutePoints.Contains(point))
        {
            var index = point.Number - 1;
            EditSelectedRoute();
            point = RecordedPoints[index];
        }
        if (!CanChangeDraft || !RecordedPoints.Remove(point)) return;
        if (SelectedDraftPoint == point) SelectedDraftPoint = null;
        point.PropertyChanged -= OnPointSelectionChanged;
        for (var i = point.Number - 1; i < RecordedPoints.Count; i++) RecordedPoints[i].SetNumber(i + 1);
        RefreshRouteState();
    }
    public void SaveRecordedRoute(Func<string, string?, (string Name, string? Description, bool Overwrite)?>? editDetails = null)
    {
        if (!CanSaveRoute) return;
        try
        {
            var route = BuildDraftRoute();
            string path;
            var overwrite = _editing is not null && string.Equals(_editing.Name.Trim(), route.Name, StringComparison.OrdinalIgnoreCase);
            if (editDetails is not null)
            {
                if (editDetails(route.Name, route.Description) is not { } chosen) return;
                route = route with { Name = chosen.Name.Trim(), Description = chosen.Description };
                overwrite = chosen.Overwrite;
            }
            if (overwrite)
            {
                if (EditingBuiltIn) { SetRouteMessage("内置路线只能另存为新路线。"); return; }
                var matches = SavedRoutes.Where(r => string.Equals(r.Name.Trim(), route.Name, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (matches.Length != 1) { SetRouteMessage("找不到唯一的同名路线，请检查名称。"); return; }
                path = matches[0].Path;
                Routes.Update(path, matches[0].Route, route);
            }
            else path = Routes.Save(route);
            var traceSaved = SaveRouteTracePreference(path, DraftSaveTrace);
            EndDraft();
            SelectWrittenRoute(path, traceSaved ? "路线已保存，可导出分享或直接运行。" : "路线已保存，轨迹报告设置保存失败，请检查助手设置后重试。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or System.Text.Json.JsonException) { SetRouteMessage("保存失败：" + ex.Message); }
    }
    private bool SaveRouteTracePreference(string path, bool enabled)
    {
        var file = Path.GetFileName(path);
        var files = Settings.RouteTraceFiles ?? ImmutableHashSet.Create<string>(StringComparer.OrdinalIgnoreCase);
        if (files.Contains(file) == enabled) return true;
        return SaveSettings(Settings with { RouteTraceFiles = enabled ? files.Add(file) : files.Remove(file) });
    }

    private RouteDefinition BuildDraftRoute()
    {
        var original = _editing?.Route;
        var schema = original?.SchemaVersion ?? RouteDefinition.CurrentSchema;
        foreach (var point in RecordedPoints) ApplyCoordinates(point);
        var points = RecordedPoints.Select(p => p.Point with { Name = p.Name.Trim() }).ToArray();
        var route = new RouteDefinition(schema, RouteName.Trim(), points[0].Map ?? original!.Map,
            schema == 1 ? DraftPickup : schema >= 4 ? DraftPickup ? true : original?.AutoPickup.HasValue == true ? false : null : null,
            points, DraftEggs ? true : null, DraftKibo ? true : null, DraftCombat ? true : null, DraftCombatTemplateName)
            { Description = original?.Description };
        if (DraftSwitchEnabled)
        {
            if (schema == 1) throw new InvalidDataException("第 1 版路线不支持定时切换角色。");
            if (!int.TryParse(DraftSwitchSeconds, out var seconds) || seconds is < 1 or > RouteDefinition.MaxCharacterSwitchSeconds)
                throw new InvalidDataException("定时切换角色的间隔必须为 1 至 3600 秒的整数。");
            return Routes.ForSaving(route) with
            {
                SchemaVersion = RouteDefinition.CharacterSwitchSchema, CharacterSwitchEnabled = true,
                CharacterSwitchSeconds = seconds, AutoPickup = DraftPickup ? true : route.AutoPickup
            };
        }
        return schema is 2 or 3 && DraftPickup
            ? Routes.ForSaving(route) with { SchemaVersion = RouteDefinition.CurrentSchema, AutoPickup = true }
            : route;
    }
    public async Task CancelRouteRecordingAsync()
    {
        if (!CanCancelDraft) return;
        _capturingPoint = true;
        RefreshRouteState();
        try
        {
            if (automation is not null) await automation.CancelRecordingAsync();
            EndDraft();
        }
        finally { _capturingPoint = false; RefreshRouteState(); }
        LoadRoutes(); SetRouteMessage("已取消本次修改。");
    }
    private void EndDraft()
    {
        if (automation?.IsRecording == true) automation.FinishRecording();
        SelectedDraftPoint = null;
        foreach (var point in RecordedPoints) point.PropertyChanged -= OnPointSelectionChanged;
        IsRecordingRoute = false; _editing = null; RecordedPoints.Clear(); DraftChanged();
    }
    private void DraftChanged()
    {
        RefreshTerrainRows();
        Notify(nameof(DraftDescription)); Notify(nameof(DraftSaveTrace)); Notify(nameof(IsRecordingRoute));
        Notify(nameof(IsEditingSavedRoute)); Notify(nameof(IsRouteDraftOpen)); Notify(nameof(VisibleRoutePoints)); RefreshRouteState();
    }
    public bool CancelRouteImport()
    {
        if (_importCancellation is null) return false;
        _importCancellation.Cancel();
        return true;
    }
    public Task ImportRouteFolderAsync(string directory)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
        IEnumerable<string> Files()
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*.json", options)) yield return file;
        }
        return ImportRoutesAsync(Files());
    }
    public async Task ImportRoutesAsync(IEnumerable<string> paths)
    {
        if (!CanBeginRoute) return;
        var store = Routes;
        using var cancellation = new CancellationTokenSource();
        _importCancellation = cancellation;
        Notify(nameof(RouteImportLabel));
        RefreshRouteState();
        SetRouteMessage("正在导入路线…");
        try
        {
            var result = await Task.Run(() => ImportBatch(store, paths, cancellation.Token));
            if (result.FirstPath is null) SetRouteMessage(result.Message);
            else SelectWrittenRoute(result.FirstPath, result.Message);
        }
        finally
        {
            _importCancellation = null;
            Notify(nameof(RouteImportLabel));
            RefreshRouteState();
        }
    }
    private static (string? FirstPath, string Message) ImportBatch(RouteStore store, IEnumerable<string> paths, CancellationToken token)
    {
        string? firstPath = null;
        var imported = 0;
        var alreadyOwned = 0;
        var failures = new List<string>();
        try
        {
            // Snapshot the inputs before writing, even when the chosen folder contains the route library.
            var files = new List<string>();
            foreach (var file in paths)
            {
                token.ThrowIfCancellationRequested();
                files.Add(file);
            }
            if (files.Count == 0) return (null, "文件夹中没有路线 JSON 文件。");
            files.Sort(StringComparer.OrdinalIgnoreCase);
            foreach (var path in files)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if (string.Equals(Path.GetDirectoryName(Path.GetFullPath(path)), Path.TrimEndingDirectorySeparator(store.DirectoryPath), StringComparison.OrdinalIgnoreCase))
                    { alreadyOwned++; continue; }
                    var saved = store.Save(store.Read(path));
                    firstPath ??= saved;
                    imported++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException or ArgumentException)
                {
                    failures.Add(Path.GetFileName(path) + "（" + ex.Message + "）");
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        { return (firstPath, "无法读取路线文件夹：" + ex.Message); }
        var message = (token.IsCancellationRequested ? "已取消。" : "") + $"已导入 {imported} 条路线。";
        if (alreadyOwned > 0) message += $"有 {alreadyOwned} 个文件已在路线目录内。";
        if (failures.Count > 0) message += $"有 {failures.Count} 个文件导入失败：" + string.Join("、", failures.Take(3));
        return (firstPath, message);
    }
    internal RouteStore LibraryForImport => Routes;

    internal void ImportOnlineRoute(RouteDefinition route)
    {
        if (!CanBeginRoute) throw new InvalidOperationException("当前正在执行任务或编辑路线，请稍后再试。");
        route.RequireRunnable();
        var path = Routes.Save(route);
        SelectWrittenRoute(path, $"已导入路线「{route.Name}」。");
    }

    private void SelectWrittenRoute(string path, string message)
    {
        LoadRoutes();
        SelectedRoute = SavedRoutes.FirstOrDefault(r => string.Equals(r.Path, path, StringComparison.OrdinalIgnoreCase));
        SetRouteMessage(SelectedRoute is null ? "文件已写入，但暂未能重新载入，请检查路线目录。" : message);
    }
    public void ExportSelectedRoute(string path)
    {
        if (SelectedRoute is not { } selected) return;
        try { Routes.Export(selected.Route, path); SetRouteMessage("路线已导出：" + path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException) { SetRouteMessage("导出失败：" + ex.Message); }
    }
    public void DeleteSelectedRoute(Func<SavedRoute, bool> confirm)
    {
        if (!CanRunRoute || SelectedRoute is not { } selected || !confirm(selected)) return;
        if (!CanRunRoute || SelectedRoute != selected) return;

        var original = Settings;
        var fileName = Path.GetFileName(selected.Path);
        bool Keep(DailyRouteChoice entry) =>
            !string.Equals(BuiltInRoutes.ResolveLibraryFile(Routes.DirectoryPath, entry.File), fileName, StringComparison.OrdinalIgnoreCase);
        var remaining = new DailyRouteList(original.DailyRoutes.Where(Keep));
        var queue = new DailyRouteList(original.RouteQueue.Where(Keep));
        var hasReferences = remaining.Count != original.DailyRoutes.Count;
        var updateSettings = hasReferences || queue.Count != original.RouteQueue.Count || original.RouteTraceFiles?.Contains(fileName) == true;
        if (updateSettings && !SaveSettings(original with
        {
            DailyRoutes = remaining,
            RouteQueue = queue,
            CustomRoutes = original.CustomRoutes && (!hasReferences || remaining.Count > 0),
            RouteTraceFiles = original.RouteTraceFiles?.Remove(fileName)
        }))
        {
            SetRouteMessage("无法更新助手设置，已保留路线文件。");
            return;
        }
        try { Routes.Delete(selected.Path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            var restored = !updateSettings || SaveSettings(original);
            SetRouteMessage($"删除路线失败：{ex.Message}" + (restored ? "" : " 请检查助手设置，原配置未能恢复。"));
            return;
        }
        LoadRoutes();
        SetRouteMessage($"已删除路线“{selected.Name}”。");
    }
    public void RunSelectedRoute(Func<SavedRoute, bool>? confirmBuiltIn = null)
    {
        if (!CanRunRoute || SelectedRoute is not { } selected) return;
        var run = Routes.ForSaving(selected.Route);
        if (!CanRunRouteDefinition(run)) return;
        if (!ValidRetryCount()) return;
        if (selected.IsBuiltIn && (confirmBuiltIn?.Invoke(selected) != true || !CanRunRoute || SelectedRoute != selected)) return;
        if (automation?.StartRoute(run, selected.SavesTrace, RouteRetryCount) == true) SetRouteMessage("正在运行“" + selected.Name + "”，可随时暂停或停止。");
        Refresh();
    }
    public async Task TestDraftAsync(Func<SavedRoute, bool>? confirmBuiltIn = null)
    {
        if (!CanTestDraft || _editing is not { } selected || automation is null) return;
        RouteDefinition full;
        try { full = Routes.ForSaving(BuildDraftRoute()); }
        catch (InvalidDataException error) { SetRouteMessage(error.Message); return; }
        var points = full.Points.Where((_, index) => RecordedPoints[index].EnabledForRun).ToArray();
        var run = full with { Map = points[0].Map ?? full.Map, Points = points };
        if (!CanRunRouteDefinition(run)) return;
        if (selected.IsBuiltIn && (confirmBuiltIn?.Invoke(selected) != true || !CanTestDraft || _editing != selected)) return;
        _capturingPoint = true;
        RefreshRouteState();
        try
        {
            if (automation.IsRecording) await automation.CancelRecordingAsync();
            if (CanConfigure && automation.StartRoute(run, DraftSaveTrace, checkpoint: false))
                SetRouteMessage($"正在试跑 {points.Length} 个点位。");
        }
        finally { _capturingPoint = false; Refresh(); }
    }
    private bool CanRunRouteDefinition(RouteDefinition route)
    {
        try { route.Validate(NavigationMaps); route.RequireRunnable(); return true; }
        catch (InvalidDataException error) { SetRouteMessage(error.Message); return false; }
    }
    private void SetRouteMessage(string value) { RouteMessage = value; Notify(nameof(RouteMessage)); }
    private void RefreshRouteState()
    {
        RefreshResume();
        RefreshTerrainRows();
        if (IsRouteDraftOpen && RecordedPoints.Count > 0 && (RecordedPoints[0].Point.Map ?? _editing?.Route.Map) is { } map)
        {
            var errors = new RouteDefinition(4, RouteName, map, null, RecordedPoints.Select(p => p.Point).ToArray(),
                AutoCombat: DraftCombat).ActionErrors();
            for (var i = 0; i < RecordedPoints.Count; i++) RecordedPoints[i].SetError(errors.GetValueOrDefault(i));
        }
        Notify(nameof(CanBeginRoute)); Notify(nameof(CanImportRoute)); Notify(nameof(CanRemovePoint)); Notify(nameof(CanChangeDraft)); Notify(nameof(CanCancelDraft)); Notify(nameof(CanCaptureRoutePoint)); Notify(nameof(CanRecordTeleport)); Notify(nameof(CanSaveRoute)); Notify(nameof(CanRunRoute));
        Notify(nameof(CanEnableDraftSwitch));
        Notify(nameof(CanAddEnemySweep)); Notify(nameof(SaveRouteHint));
        Notify(nameof(RouteTraceStatus)); Notify(nameof(HasRouteTraceStatus));
        Notify(nameof(AllRoutePointsEnabled)); Notify(nameof(CanSelectDraftPoints)); Notify(nameof(CanTestDraft));
        Notify(nameof(CanLocateCurrentPoint)); Notify(nameof(LocateCurrentPointLabel));
    }
}
