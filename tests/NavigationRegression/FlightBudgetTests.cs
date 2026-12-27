using AzurAssistant.Game.Navigation;

namespace NavigationRegression;

internal static class FlightBudgetTests
{
    internal static NavigationObservation Frame(int ms, MapPosition position) => new(
        new(ms, TimeSpan.FromMilliseconds(ms), DateTimeOffset.UnixEpoch, 1, 1, 1, 1, ReadOnlyMemory<byte>.Empty),
        NavigationPage.World, position, DisplayedMapId: position.MapId);

    internal static void Run(Action<string, Action> check, NavigationMap map, double metersPerPixel)
    {
        MapPosition At(double meters, double side = 0) => map.Position(100 + meters / metersPerPixel, 100 + side / metersPerPixel);
        var goal = At(140);
        FlightHeightBudget Start()
        {
            var budget = new FlightHeightBudget();
            budget.BeginObstacle(Frame(0, At(0)), goal);
            budget.CompletedLift();
            return budget;
        }
        static void Assert(bool ok, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(ok))] string? expr = null)
        {
            if (!ok) throw new Exception(expr);
        }

        check("only new forward progress reaches 60 meters", () =>
        {
            var budget = Start();
            Assert(budget.PendingReset && budget.ShouldReset);
            Assert(!budget.Observe(Frame(1000, At(20)), goal));
            Assert(!budget.Observe(Frame(2000, At(0)), goal));
            Assert(!budget.Observe(Frame(3000, At(20)), goal));
            Assert(!budget.Observe(Frame(4000, At(20, 20)), goal));
            Assert(Math.Abs(budget.AdvanceMeters - 20) < 1e-6);
            Assert(!budget.Observe(Frame(5000, At(40, 20)), goal));
            Assert(!budget.Observe(Frame(6000, At(59.9, 20)), goal));
            Assert(budget.Observe(Frame(7000, At(60, 20)), goal));
            Assert(Math.Abs(budget.AdvanceMeters - 60) < 1e-6);
            budget.Reset();
            Assert(!budget.PendingReset && !budget.ShouldReset && budget.AdvanceMeters == 0);
            Assert(!budget.Observe(Frame(8000, At(80)), goal));
        });
        check("lost fixes and stale frames grant no progress", () =>
        {
            var budget = Start();
            Assert(!budget.Observe(Frame(1000, At(10)), goal));
            Assert(!budget.Observe(Frame(1000, At(30)), goal));
            Assert(!budget.Observe(Frame(2000, At(30)) with { IsAnchorRelative = true }, goal));
            Assert(!budget.Observe(Frame(3000, At(40)), goal));
            Assert(!budget.Observe(Frame(4000, At(50)) with { HasPendingPosition = true }, goal));
            Assert(!budget.Observe(Frame(5000, At(60)), goal));
            Assert(!budget.Observe(Frame(6500, At(80)), goal));
            Assert(!budget.Observe(Frame(6510, At(100)), goal));
            Assert(!budget.Observe(Frame(7500, At(110)), goal));
            Assert(Math.Abs(budget.AdvanceMeters - 10) < 1e-6);
            Assert(!budget.Observe(Frame(8500, At(120)), goal));
            Assert(Math.Abs(budget.AdvanceMeters - 20) < 1e-6);
        });
        check("new leg keeps mileage and uses its own heading", () =>
        {
            var budget = Start();
            var turn = At(20, 100);
            Assert(!budget.Observe(Frame(1000, At(20)), goal));
            Assert(!budget.Observe(Frame(2000, At(20, 20)), turn));
            Assert(budget.Observe(Frame(3000, At(20, 40)), turn));
            budget.BeginObstacle(Frame(4000, At(20, 40)), turn);
            Assert(budget.PendingReset && budget.AdvanceMeters == 0);
        });
    }
}
