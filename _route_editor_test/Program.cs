using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AzurAssistant.Composition;
using AzurAssistant.Contracts;
using AzurAssistant.Features.Routes;
using AzurAssistant.Game.Navigation;
using AzurAssistant.Runtime;
using AzurAssistant.UI;

internal static class Program
{
    private static int _assertions;
    private static readonly string Root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "artifacts", "route-editor-tests"));
    private static readonly NavigationMap Valley = Map("100000");
    private static readonly NavigationMap City = Map("101000");
    private static readonly NavigationMap Upper = Valley with { Floor = 1 };
    private static readonly NavigationMap Version = Valley with { CoordinateVersion = "test-v2" };
    private static readonly NavigationMap[] Maps = [Valley, City, Upper, Version];
    private static NavigationMap Map(string id) => new(id, id, 0, "map-pixel-v1", 8192, 8192, "", "", 1, 1, "", []);
    private static RouteMap Owner(NavigationMap map) => new(map.Id, map.Floor, map.CoordinateVersion);
    private static RoutePoint Point(NavigationMap map, double x, double y) => new("point", x, y, Owner(map), 90);
    private static void Check(bool condition, string name)
    { if (!condition) throw new InvalidOperationException(name); _assertions++; }
    private static void Near(double actual, double expected, string name) => Check(Math.Abs(actual - expected) < .00001, name);

    [STAThread]
    private static void Main()
    {
        Directory.CreateDirectory(Root);
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/AzurAssistant;component/UI/Theme.xaml", UriKind.Relative) });
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var dispatcher = Dispatcher.CurrentDispatcher;
        var tests = RunAsync();
        _ = tests.ContinueWith(_ => dispatcher.BeginInvokeShutdown(DispatcherPriority.Background), TaskScheduler.Default);
        Dispatcher.Run();
        tests.GetAwaiter().GetResult();
        Console.WriteLine($"PASS: {_assertions} assertions");
    }
    private static async Task RunAsync()
    {
        Geometry();
        await QueueCancellationAsync();
        await LocationAsync();
        Wpf();
    }
    private static void Geometry()
    {
        var points = new RoutePoint[]
        {
            Point(Valley, 100, 100), new("wait", null, null, Owner(Valley), Action: new("wait", Seconds: 1)),
            Point(Valley, 200, 200), Point(Upper, 210, 210), Point(Version, 220, 220),
            new("teleport", null, null, Owner(Valley), TeleportId: "test", Landing: new(Owner(City), 300, 300)),
            Point(City, 400, 400), new("unknown landing", 450, 450, Owner(City), TeleportId: "legacy"),
            Point(City, 500, 500), Point(City, double.NaN, 600), Point(City, 700, 700),
            Point(City, 8192, 0), Point(City, 800, 800)
        };
        var geometry = RoutePreviewGeometry.Build(points, Owner(Valley), Maps);
        Check(geometry.Vertices.Count == 9, "invalid coordinate points excluded");
        Check(geometry.Strokes.Count == 2, "teleport, map and invalid points split strokes");
        Check(geometry.Strokes[0].Select(v => v.Index).SequenceEqual(new[] { 0, 2 }), "action skipped without breaking same map");
        Check(geometry.Strokes[1].Select(v => v.Index).SequenceEqual(new[] { 5, 6 }), "landing starts destination stroke");
        Check(geometry.Vertices.Single(v => v.Index == 5).IsLanding, "landing marker belongs to teleport step");
        Check(geometry.Vertices.All(v => v.Index != 7), "legacy teleport source not treated as destination");
        Check(geometry.Nearest(Upper.Position(211, 211))?.Index == 3, "nearest separates floor");
        Check(geometry.Nearest(Version.Position(221, 221))?.Index == 4, "nearest separates coordinate version");
        Check(geometry.Nearest(City.Position(301, 301))?.Index == 5, "nearest may select known landing");
        Check(geometry.Nearest(new("missing", 0, "map-pixel-v1", 0, 0)) is null, "no same map yields no nearest");
        Check(geometry.Nearest(new(Valley.Id, 0, Valley.CoordinateVersion, double.NaN, 0)) is null, "nonfinite observation rejected");
        var legacy = RoutePreviewGeometry.Build([new("legacy", 10, 20), new("legacy2", 30, 40)], Owner(Upper), Maps);
        Check(legacy.Strokes.Count == 1 && legacy.Vertices.All(v => v.Map == Owner(Upper)), "legacy uses complete owner identity");
        Check(RoutePreviewGeometry.Build([Point(Valley with { Floor = 9 }, 10, 10)], null, Maps).Vertices.Count == 0, "unsupported identity skipped");
        Check(RoutePreviewGeometry.Resolve(Owner(Upper), Maps) == Upper, "resolve complete identity");
        Check(RoutePreviewGeometry.BackgroundName(Valley) == "valley", "existing valley background");
        Check(RoutePreviewGeometry.BackgroundName(City) == "city", "existing city background");
        Check(RoutePreviewGeometry.BackgroundName(Upper) is null, "no background for another floor");
        Check(RoutePreviewGeometry.BackgroundName(Version) is null, "no background for another version");
        Check(RoutePreviewGeometry.BackgroundName(Valley with { Width = 4096 }) is null, "no incompatible image scale");
        Check(!RoutePreviewGeometry.Contains(Valley, -1, 0), "negative coordinate rejected");
        Check(!RoutePreviewGeometry.Contains(Valley, 8192, 0), "upper bound excluded");
        Check(RoutePreviewGeometry.Contains(Valley, 8191.9, 0), "finite coordinate accepted");
        var actionSwitch = RoutePreviewGeometry.Build([Point(Valley, 10, 10), new("wait", null, null, Owner(Upper), Action: new("wait", Seconds: 1)), Point(Valley, 20, 20)], null, Maps);
        Check(actionSwitch.Strokes.Count == 0, "cross-floor action cannot bridge a line");
        var viewport = new RoutePreviewViewport();
        viewport.Fit(1000, 2000, 3000, 4000, 600, 300);
        var center = viewport.Project(2000, 3000);
        Near(center.X, 300, "fit centers x"); Near(center.Y, 150, "fit centers y");
        var anchor = viewport.Project(1234, 2345);
        viewport.Zoom(anchor.X, anchor.Y, 2);
        Near(viewport.Project(1234, 2345).X, anchor.X, "zoom anchored x");
        Near(viewport.Project(1234, 2345).Y, anchor.Y, "zoom anchored y");
        viewport.Pan(10, -20);
        Near(viewport.Project(1234, 2345).X, anchor.X + 10, "pan x");
        Near(viewport.Project(1234, 2345).Y, anchor.Y - 20, "pan y");
        viewport.Zoom(0, 0, 1e20); Check(viewport.Scale == 8, "zoom upper cap");
        viewport.Zoom(0, 0, 1e-30); Check(viewport.Scale == .005, "zoom lower cap");
    }

    private static async Task QueueCancellationAsync()
    {
        var recorder = new RouteRecordingTask(null!, _ => { });
        for (var index = 0; index < 100; index++)
        {
            using var cancellation = new CancellationTokenSource();
            var request = recorder.RequestPointAsync(null, null, cancellation.Token);
            Check(!request.IsCompleted, "fresh request accepted after prior cancellation");
            cancellation.Cancel();
            try { await request; throw new InvalidOperationException("Expected cancellation"); }
            catch (OperationCanceledException) { Check(true, "queued request cancelled"); }
        }
        var legacy = recorder.RequestPointAsync();
        Check(!legacy.IsCompleted, "legacy entry remains usable after request cancellation");
        var busy = await recorder.RequestPointAsync();
        Check(busy.Point is null && busy.Message.Contains("忙"), "bounded queue still rejects concurrent capture");
        recorder.Finish();
    }

    private static async Task LocationAsync()
    {
        var fixture = new Fixture("temporary");
        var model = fixture.Model;
        model.SelectedRoute = new(Path.Combine(Root, "route.json"), new(4, "test", Owner(Valley), null,
            [Point(Valley, 100, 100), Point(Upper, 101, 101), Point(Version, 102, 102), Point(Valley, 500, 500)]));
        model.EditSelectedRoute();
        var before = model.RecordedPoints.Select(p => p.Point).ToArray();
        var locate = model.LocateCurrentPointAsync();
        await fixture.Recorder.Requested.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Check(model.LocateCurrentPointLabel == "取消定位" && model.CanLocateCurrentPoint, "locate exposes cancellation");
        Check(!model.CanChangeDraft && !model.CanCaptureRoutePoint, "locate locks mutating controls");
        fixture.Recorder.Reply.SetResult(new(Point(Valley, 110, 110), "ok"));
        await locate.WaitAsync(TimeSpan.FromSeconds(3));
        Check(model.SelectedDraftPoint == model.RecordedPoints[0], "locate ignores closer floor and version");
        Check(before.SequenceEqual(model.RecordedPoints.Select(p => p.Point)), "locate never appends or changes route points");
        Check(!fixture.Controller.IsRecording && !fixture.Runner.IsRunning, "temporary recording session released");
        using (fixture.Input.Acquire()) Check(true, "temporary input lease released");
        Check(model.CanChangeDraft && model.LocateCurrentPointLabel == "定位最近路线点", "controls restored");
        await fixture.Preview.StopAsync();

        var active = new Fixture("recording");
        active.Model.BeginRouteRecording();
        active.Model.RecordedPoints.Add(new(Point(Valley, 100, 100), "valley", null, 1));
        var activeLocate = active.Model.LocateCurrentPointAsync();
        await active.Recorder.Requested.Task.WaitAsync(TimeSpan.FromSeconds(3));
        active.Recorder.Reply.SetResult(new(Point(Valley, 105, 105), "ok"));
        await activeLocate.WaitAsync(TimeSpan.FromSeconds(3));
        Check(active.Controller.IsRecording && active.Runner.IsRunning, "existing recording survives successful locate");
        Check(active.Model.RecordedPoints.Count == 1, "existing recording locate never captures another point");
        active.Recorder.Requested = new(TaskCreationOptions.RunContinuationsAsynchronously);
        active.Recorder.Reply = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var failedLocate = active.Model.LocateCurrentPointAsync();
        await active.Recorder.Requested.Task.WaitAsync(TimeSpan.FromSeconds(3));
        active.Recorder.Reply.SetResult(new(null, "fixture failure"));
        await failedLocate.WaitAsync(TimeSpan.FromSeconds(3));
        Check(active.Controller.IsRecording, "existing recording survives failed locate");
        active.Recorder.Requested = new(TaskCreationOptions.RunContinuationsAsynchronously);
        active.Recorder.Reply = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelledActiveLocate = active.Model.LocateCurrentPointAsync();
        await active.Recorder.Requested.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await active.Model.LocateCurrentPointAsync();
        await cancelledActiveLocate.WaitAsync(TimeSpan.FromSeconds(3));
        Check(active.Controller.IsRecording && active.Model.CanChangeDraft, "existing recording survives cancelled locate");
        await active.Controller.CancelRecordingAsync(); await active.Preview.StopAsync();

        var cancelled = new Fixture("cancel");
        cancelled.Edit();
        var cancelledLocate = cancelled.Model.LocateCurrentPointAsync();
        await cancelled.Recorder.Requested.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await cancelled.Model.LocateCurrentPointAsync();
        await cancelledLocate.WaitAsync(TimeSpan.FromSeconds(3));
        cancelled.Recorder.Reply.TrySetResult(new(Point(Valley, 10, 10), "late"));
        Check(cancelled.Model.SelectedDraftPoint is null, "late cancelled result cannot select");
        Check(cancelled.Model.RouteMessage == "已取消定位。", "cancel message preserved");
        Check(!cancelled.Controller.IsRecording, "cancel releases recording");
        using (cancelled.Input.Acquire()) Check(true, "cancel releases input");
        await cancelled.Preview.StopAsync();

        var stale = new Fixture("stale"); stale.Edit();
        var staleLocate = stale.Model.LocateCurrentPointAsync();
        await stale.Recorder.Requested.Task.WaitAsync(TimeSpan.FromSeconds(3));
        stale.Model.RecordedPoints.Clear();
        stale.Recorder.Reply.SetResult(new(Point(Valley, 10, 10), "late"));
        await staleLocate.WaitAsync(TimeSpan.FromSeconds(3));
        Check(stale.Model.SelectedDraftPoint is null, "changed draft invalidates pending result");
        Check(!stale.Controller.IsRecording && stale.Model.CanCancelDraft, "stale cleanup restores editor");
        await stale.Preview.StopAsync();

        var stopped = new Fixture("stop"); stopped.Edit();
        var stoppedLocate = stopped.Model.LocateCurrentPointAsync();
        await stopped.Recorder.Requested.Task.WaitAsync(TimeSpan.FromSeconds(3));
        stopped.Recorder.Reply.TrySetResult(new(Point(Valley, 10, 10), "ready before stop"));
        await stopped.Model.StopTaskAsync();
        await stoppedLocate.WaitAsync(TimeSpan.FromSeconds(3));
        stopped.Recorder.Reply.TrySetResult(new(Point(Valley, 10, 10), "late"));
        Check(stopped.Model.SelectedDraftPoint is null, "stopped result cannot select");
        Check(!stopped.Controller.IsRecording && stopped.Model.CanChangeDraft, "stop releases owner and editor mutex");
        await stopped.Preview.StopAsync();

        var page = new Fixture("page-change"); page.Edit(); page.Model.SelectedPage = "route-editor";
        var pageLocate = page.Model.LocateCurrentPointAsync();
        await page.Recorder.Requested.Task.WaitAsync(TimeSpan.FromSeconds(3));
        page.Model.SelectedPage = "home";
        page.Recorder.Reply.SetResult(new(Point(Valley, 10, 10), "late page result"));
        await pageLocate.WaitAsync(TimeSpan.FromSeconds(3));
        Check(page.Model.SelectedDraftPoint is null && !page.Controller.IsRecording, "leaving page invalidates locate and releases temporary session");
        await page.Preview.StopAsync();

        var mutated = new Fixture("coordinate-mutation"); mutated.Edit();
        var mutatedLocate = mutated.Model.LocateCurrentPointAsync();
        await mutated.Recorder.Requested.Task.WaitAsync(TimeSpan.FromSeconds(3));
        mutated.Model.RecordedPoints[0].CoordinateX = "110";
        mutated.Model.RecordedPoints[0].ApplyCoordinates(Valley);
        mutated.Recorder.Reply.SetResult(new(Point(Valley, 10, 10), "late coordinate result"));
        await mutatedLocate.WaitAsync(TimeSpan.FromSeconds(3));
        Check(mutated.Model.SelectedDraftPoint is null && !mutated.Controller.IsRecording, "coordinate mutation invalidates locate without replacing draft objects");
        await mutated.Preview.StopAsync();

        var noMatch = new Fixture("no-match"); noMatch.Edit();
        var noMatchLocate = noMatch.Model.LocateCurrentPointAsync();
        await noMatch.Recorder.Requested.Task.WaitAsync(TimeSpan.FromSeconds(3));
        noMatch.Recorder.Reply.SetResult(new(Point(City, 10, 10), "ok"));
        await noMatchLocate.WaitAsync(TimeSpan.FromSeconds(3));
        Check(noMatch.Model.SelectedDraftPoint is null && noMatch.Model.RouteMessage.Contains("没有同地图"), "no-match reports without selection");
        Check(!noMatch.Controller.IsRecording, "no-match still releases temporary recorder");
        await noMatch.Preview.StopAsync();
    }

    private static void Wpf()
    {
        var fixture = new Fixture("wpf"); fixture.Edit();
        fixture.Model.SelectedPage = "route-editor";
        var window = new MainWindow(fixture.Model) { ShowActivated = false, Left = -1800, Top = 0, Width = 1340 };
        typeof(MainWindow).GetField("_routePointWindowDismissed", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(window, true);
        var list = new RoutePointList { DataContext = fixture.Model };
        list.EnableDraftSelection();
        var rows = (ListBox)list.FindName("RouteRows");
        var loaded = typeof(MainWindow).GetMethod("OnLoaded", BindingFlags.NonPublic | BindingFlags.Instance, null, [typeof(object), typeof(RoutedEventArgs)], null)!;
        window.Loaded -= (RoutedEventHandler)Delegate.CreateDelegate(typeof(RoutedEventHandler), window, loaded);
        window.Show();
        Pump(); window.UpdateLayout(); Pump();
        var canvas = (RoutePreviewCanvas)window.FindName("RouteDraftPreview");
        var card = (FrameworkElement)window.FindName("RouteDraftPreviewCard");
        var scroll = (ScrollViewer)window.FindName("RouteBottomSection");
        var tabs = (TabControl)window.FindName("RouteEditTabs");
        var location = (TabItem)window.FindName("RouteLocationTab");
        Check(tabs.Items.Count == 3, "original editing tabs plus location tab");
        Check(tabs.SelectedItem == window.FindName("RouteOptionsTab"), "draft opens on options");
        foreach (var name in new[] { "RouteSaveButton", "RouteCancelDraftButton", "RouteTestDraftButton", "RouteCaptureButton", "RouteAddTeleportButton", "RouteMountStepPicker", "RouteCharacterStepPicker" })
            Check(window.FindName(name) is not null, "existing edit control retained: " + name);
        Check(canvas.HasBackground, "official background loaded");
        Check(card.ActualWidth > 600 && canvas.ActualHeight > 250, "normal window gives a large full-width map");
        Near(card.ActualWidth, ((FrameworkElement)window.FindName("RouteEditorLeftPanel")).ActualWidth, "map occupies full left column");
        var firstCorner = canvas.Viewport.Project(0, 0);
        var lastCorner = canvas.Viewport.Project(8192, 8192);
        Check(firstCorner.X >= 0 && firstCorner.Y >= 0 && lastCorner.X <= canvas.ActualWidth && lastCorner.Y <= canvas.ActualHeight,
            "entering editor fits entire map instead of route bounds");
        SaveRender(window, "route-editor-normal.png", 96);
        tabs.SelectedItem = location; Pump(); window.UpdateLayout();
        Check(!HasAncestor(card, scroll), "preview outside coordinate scroll subtree");
        Check(HasAncestor(scroll, (DependencyObject)window.FindName("RouteEditorRightPanel")), "coordinate tools in right panel");
        var before = card.TranslatePoint(new Point(), window);
        scroll.ScrollToEnd(); Pump(); window.UpdateLayout();
        Check(before == card.TranslatePoint(new Point(), window), "scroll keeps preview fixed");
        rows.SelectedItem = fixture.Model.RecordedPoints[1]; Pump();
        Check(fixture.Model.SelectedDraftPoint == fixture.Model.RecordedPoints[1], "real list selection updates draft");
        Check(canvas.SelectedIndex == 1, "list selection updates preview");
        var point = fixture.Model.RecordedPoints[1].Point;
        var screen = canvas.Viewport.Project(point.X!.Value, point.Y!.Value);
        Check(canvas.HitTestPoint(new(screen.X, screen.Y)) == 1, "focused marker hit test");
        Check(canvas.HitTestPoint(new(-1000, -1000)) is null, "empty click has no point");
        var callback = typeof(RoutePreviewCanvas).GetField("PointSelected", BindingFlags.NonPublic | BindingFlags.Instance)!;
        ((Action<int>)callback.GetValue(canvas)!).Invoke(0); Pump();
        Check(fixture.Model.SelectedDraftPoint == fixture.Model.RecordedPoints[0], "preview selects draft/list point");
        Check(rows.SelectedItem == fixture.Model.RecordedPoints[0], "preview selection updates real list binding");
        fixture.Model.RecordedPoints[0].CoordinateX = "400"; fixture.Model.RecordedPoints[0].CoordinateY = "450";
        fixture.Model.ApplyDraftPointCoordinates(); Pump();
        Check(fixture.Model.RecordedPoints[0].Point.X == 400, "coordinate edits retained");
        var p = canvas.Viewport.Project(400, 450);
        Check(canvas.HitTestPoint(new(p.X, p.Y)) == 0, "coordinate edit refreshes marker");
        fixture.Model.MovePoint(0, 1); Pump();
        Check(canvas.SelectedIndex == 1, "reorder follows selected object");
        fixture.Model.RemoveRecordedPoint(fixture.Model.RecordedPoints[1]); Pump();
        Check(canvas.SelectedIndex is null, "removal clears marker selection");
        fixture.Model.RecordedPoints.Add(new(Point(City, 1000, 1200), "city", null, 2)); Pump();
        fixture.Model.SelectedDraftPoint = fixture.Model.RecordedPoints[1]; Pump();
        var selector = (ComboBox)window.FindName("RoutePreviewMapSelector");
        Check(selector.Items.Count == 2 && selector.SelectedIndex == 1, "selection switches destination map");
        Check(canvas.HasBackground && canvas.SelectedIndex == 1, "destination marker and official background shown");
        window.Width = 980; window.Height = 780; window.UpdateLayout(); Pump();
        canvas.FitMap(); Pump();
        Check(scroll.ActualHeight >= 120 && canvas.ActualHeight >= 200, "minimum window preserves map and coordinate tools");
        Near(card.ActualWidth, ((FrameworkElement)window.FindName("RouteEditorLeftPanel")).ActualWidth, "minimum window keeps full-width map");
        Check(card.ActualWidth >= 400, "minimum window preview remains useful");
        Console.WriteLine($"Minimum window: {window.ActualWidth:F0}x{window.ActualHeight:F0}; map card: {card.ActualWidth:F1}x{card.ActualHeight:F1}; canvas: {canvas.ActualWidth:F1}x{canvas.ActualHeight:F1}; right panel: {((FrameworkElement)window.FindName("RouteEditorRightPanel")).ActualWidth:F1}; coordinate scroll: {scroll.ActualWidth:F1}x{scroll.ActualHeight:F1}");
        Check(card.TranslatePoint(new Point(card.ActualWidth, 0), window).X < scroll.TranslatePoint(new Point(), window).X,
            "preview does not cover coordinate controls");
        SaveRender(window, "route-editor.png", 96);
        SaveRender(window, "route-editor-150.png", 144);
        fixture.Model.CancelRouteRecordingAsync().GetAwaiter().GetResult(); Pump();
        Check(tabs.SelectedItem == location, "closing draft selects location");
        Check(((TabItem)window.FindName("RouteOptionsTab")).Visibility == Visibility.Collapsed, "non-draft hides editing options only");
        Check(location.Visibility == Visibility.Visible && ((FrameworkElement)window.FindName("RouteFeaturesPanel")).IsVisible, "location remains usable without draft");
        fixture.Edit(); Pump();
        Check(tabs.SelectedItem == window.FindName("RouteOptionsTab"), "new edit restores options");
        window.Close(); Pump();
    }
    private static void SaveRender(Window window, string name, double dpi)
    {
        var screenshot = new RenderTargetBitmap((int)Math.Ceiling(window.ActualWidth * dpi / 96),
            (int)Math.Ceiling(window.ActualHeight * dpi / 96), dpi, dpi, PixelFormats.Pbgra32);
        screenshot.Render(window);
        Near(screenshot.DpiX, dpi, "render uses requested DPI");
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(screenshot));
        using var stream = File.Create(Path.Combine(Root, name)); encoder.Save(stream);
    }

    private static bool HasAncestor(DependencyObject child, DependencyObject expected)
    { for (var parent = VisualTreeHelper.GetParent(child); parent is not null; parent = VisualTreeHelper.GetParent(parent)) if (parent == expected) return true; return false; }
    private static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private sealed class Fixture
    {
        internal readonly CapturePreviewService Preview = new(() => new FakeSource());
        internal readonly FakeRecorder Recorder = new();
        internal readonly InputCoordinator Input = new(new FakeInput());
        internal readonly TaskRunner Runner;
        internal readonly AutomationController Controller;
        internal readonly MainViewModel Model;
        internal Fixture(string name)
        {
            var path = Path.Combine(Root, name); Directory.CreateDirectory(path);
            var log = new DailyLogStore(Path.Combine(path, "logs"));
            Runner = new(Preview, Input, log);
            Controller = new(Preview, Runner, new SettingsStore(Path.Combine(path, "settings.json")), log,
                _ => Recorder, _ => Recorder, enableStartupActions: false, createRouteRecording: _ => Recorder, navigationMaps: Maps);
            Model = new(Preview, log, automation: Controller, routesDirectory: Path.Combine(path, "routes"));
        }
        internal void Edit()
        {
            Model.SelectedRoute = new(Path.Combine(Root, "route.json"), new(4, "test route", Owner(Valley), null,
                [Point(Valley, 100, 100), Point(Valley, 800, 800)]));
            Model.EditSelectedRoute();
        }
    }
    private sealed class FakeSource : IFrameSource
    {
        public async Task<FrameSnapshot> ReadAsync(CancellationToken token)
        { await Task.Delay(Timeout.Infinite, token); throw new InvalidOperationException(); }
        public void Dispose() { }
    }
    private sealed class FakeInput : IGameInput
    {
        public Task ActivateAsync(CancellationToken token) => Task.CompletedTask;
        public Task ClickAsync(FrameSnapshot frame, ClientPoint point, CancellationToken token) => throw new InvalidOperationException("Unexpected input");
        public void ReleaseAll() { }
    }
    private sealed class FakeRecorder : IRouteRecordingTask
    {
        internal TaskCompletionSource Requested = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<RouteRecordingResult> Reply = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Id => "fixture-recording";
        public string Name => "fixture-recording";
        public void Finish() { }
        public Task<RouteRecordingResult> RequestPointAsync(string? map = null, string? teleport = null)
        { Check(map is null && teleport is null, "locate observation never requests teleport"); Requested.TrySetResult(); return Reply.Task; }
        public async Task<TaskResult> ExecuteAsync(TaskContext context, CancellationToken token)
        { await Task.Delay(Timeout.Infinite, token); return new(true, "done"); }
    }
}
