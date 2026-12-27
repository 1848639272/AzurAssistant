using AzurAssistant.Game.Navigation;

namespace FlightSteering;

internal static class CruiseTests
{
    private static int Main()
    {
        int passed = 0, failed = 0;
        Run((name, test) =>
        {
            try
            {
                test();
                Console.WriteLine($"PASS {name}");
                passed++;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"FAIL {name}: {ex}");
                failed++;
            }
        });
        Console.WriteLine($"{passed} passed, {failed} failed");
        return failed == 0 ? 0 : 1;
    }

    private static MapPosition P(double x, double y = 100) => new("test", 0, "v1", x, y);

    private static void Assert(bool ok, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(ok))] string? expr = null)
    {
        if (!ok) throw new Exception(expr);
    }

    internal static void Run(Action<string, Action> check)
    {
        MapPosition[] line = [P(100), P(200), P(300), P(400)];
        MapPosition[] back = [P(100), P(200), P(300), P(200, 110), P(100, 110)];
        check("nearest rejoin uses segment projection and forward endpoint", () =>
        {
            var hit = CruiseRejoin.Nearest(line, 0, P(215, 120));
            Assert(hit.Index == 2 && hit.Projection == P(215) && hit.Distance == 20);
            Assert(CruiseRejoin.PassedIndex(line, 0, P(215, 130)) == 2);
            Assert(CruiseRejoin.PassedIndex(line, 0, P(215, 131)) == 0);
            Assert(CruiseRejoin.PassedIndex(line, 1, P(180)) == 1);
        });
        check("dense straight rejoin respects the 650px path budget", () =>
        {
            var dense = Enumerable.Range(0, 81).Select(i => P(100 + i * 10)).ToArray();
            Assert(CruiseRejoin.Nearest(dense, 0, P(750)).Index == 65);
            Assert(CruiseRejoin.Nearest(dense, 0, P(800)).Index == 65);
            Assert(CruiseRejoin.Nearest(line, 1, P(300) with { Floor = 1 }).Index == 1);
        });
        check("closer return leg never skips a hairpin", () =>
        {
            var hit = CruiseRejoin.Nearest(back, 0, P(180, 110));
            Assert(hit.Index == 1 && hit.Projection == P(180) && hit.Distance == 10);
            Assert(CruiseRejoin.PassedIndex(back, 2, P(180, 110)) == 2);
            Assert(!CruiseSteering.PassedStraight(back, 2, P(320)));
            Assert(CruiseSteering.Aim(back, 2, P(250), 40) == back[2]);
        });
        check("straight pass requires an exit, corridor and forward motion", () =>
        {
            Assert(CruiseSteering.PassedStraight(line, 0, P(135, 145)));
            Assert(!CruiseSteering.PassedStraight(line, 0, P(135, 146)));
            Assert(!CruiseSteering.PassedStraight(line, 1, P(199)));
            Assert(CruiseSteering.PassedStraight(line, 1, P(240)));
            Assert(!CruiseSteering.PassedStraight(line, 3, P(440)));
            Assert(!CruiseSteering.PassedStraight([P(100), P(200)], 0, P(160)));
        });
        check("lookahead follows straight legs and respects arrival", () =>
        {
            Assert(CruiseSteering.Aim(line, 1, P(150), 30) == P(330));
            Assert(CruiseSteering.Aim(line, 1, P(170), 30) == P(200));
            Assert(CruiseSteering.Aim(line, 0, P(100, 140), 30) == P(240));
        });
        check("steering respects packet limit, cooldown, feedback and reset", () =>
        {
            var steering = new CruiseSteering();
            int Plan(int ms, double arrow, out double error) => steering.Plan(line, 1, P(150),
                TimeSpan.FromMilliseconds(ms), arrow, 30, .05, out error, out _);
            Assert(Plan(0, -80, out var first) == 192 && Math.Abs(steering.CommandDegrees - 9.6) < 1e-6);
            steering.Sent(TimeSpan.Zero, first);
            Assert(Plan(100, -80, out var pending) == 0 && Math.Abs(pending - 70.4) < 1e-6);
            Assert(Plan(300, -70, out var observed) == 192 && observed == 70);
            steering.Reset();
            Assert(Plan(100, 80, out _) == -192);
            Assert(Plan(200, 2, out _) == 0);
        });
        check("orbit survives repeated 90px crossings in either direction", () =>
        {
            foreach (var direction in new[] { 1, -1 })
            {
                var guard = new CruiseTurnGuard();
                var center = P(300, 300);
                // Improving minima reset course and command budgets, but not the cumulative arc.
                double[] radii = [105, 88, 101, 78, 96];
                for (int i = 0; i < radii.Length; i++)
                {
                    var angle = direction * i * 55 * Math.PI / 180;
                    var fix = P(center.X + radii[i] * Math.Cos(angle), center.Y + radii[i] * Math.Sin(angle));
                    Assert(guard.Observe(1, center, fix) == (i == 4));
                }
                Assert(!guard.Observe(2, center, P(395, 300)));
            }
        });
        check("turn guard limits absolute commands and packet count independently", () =>
        {
            var guard = new CruiseTurnGuard();
            Assert(!guard.Observe(0, P(300), P(100)));
            guard.Sent(90);
            Assert(!guard.Observe(0, P(300), P(100)));
            guard.Sent(-90);
            Assert(guard.Observe(0, P(300), P(100)));
            Assert(!guard.Observe(0, P(300), P(120)));
            for (int i = 1; i <= 16; i++)
            {
                guard.Sent(1);
                Assert(guard.Observe(0, P(300), P(120)) == (i == 16));
            }
        });
    }
}
