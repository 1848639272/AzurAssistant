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
        check("return skips travelled section and rejects unreachable legs", () =>
        {
            var hit = CruiseRejoin.RejoinRemaining(line, P(175), P(130), null);
            Assert(hit is { Index: 1 } && hit.Value.Projection == P(175));
            var later = CruiseRejoin.RejoinRemaining(line, P(175), P(210), p => p.X >= 250);
            Assert(later is { Index: 3 } && later.Value.Projection == P(300));
            Assert(CruiseRejoin.RejoinRemaining(line, P(175), P(210), _ => false) is null);
            Assert(CruiseRejoin.RejoinRemaining(line, P(175), P(210) with {MapId="other"}, null) is null);
            Assert(CruiseRejoin.MergeAim(line, P(120,140), 30, _ => false) == line[0]);
        });
        check("distinguish turn exits and straight intercept limits", () =>
        {
            Assert(CruiseRejoin.OnTurnExit(back, 3, P(310)));
            Assert(!CruiseRejoin.OnTurnExit(line, 3, P(310)));
            Assert(CruiseRejoin.NeedsIntercept(650, 200, 12));
            Assert(!CruiseRejoin.NeedsIntercept(651, 200, 12));
            Assert(!CruiseRejoin.NeedsIntercept(100, CruiseSteering.ArrivalRadius, 0));
        });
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
        check("rejoin aims 25 degrees ahead of the projection beyond normal lookahead", () =>
        {
            MapPosition[] route = [P(100), P(200), P(300), P(400), P(900)];
            foreach (var y in new[] { 0, 200 })
            {
                var aim = CruiseSteering.Aim(route, 1, P(500, y), 30);
                Assert(aim.Y == 100 && aim.X > 500);
                Assert(Math.Abs(Math.Atan2(100, aim.X - 500) * 180 / Math.PI - 25) < 1e-6);
            }
        });
        check("resumed straight respects projection bounds and speed clamps", () =>
        {
            MapPosition[] route = [P(100), P(200), P(1400)];
            Assert(CruiseSteering.Aim(route, 0, P(750), 10) == P(840));
            Assert(CruiseSteering.Aim(route, 0, P(750), 60) == P(940));
            Assert(CruiseSteering.Aim(route, 0, P(750, 300), 30).X > 750);
            Assert(CruiseSteering.Aim(route, 0, P(751), 30) == route[0]);
            Assert(CruiseSteering.Aim(route, 0, P(750, 301), 30) == route[0]);
            Assert(CruiseSteering.Aim(route, 0, P(130), 30) == route[0]);
        });
        check("projected aim stops at bends and map boundaries", () =>
        {
            MapPosition[] route = [P(100), P(200), P(500), P(500, 400)];
            Assert(CruiseSteering.Aim(route, 1, P(450, 180), 30) == route[2]);
            Assert(CruiseSteering.Aim(route, 2, P(500, 320), 30) == route[2]);
            route[3] = P(900) with { Floor = 1 };
            Assert(CruiseSteering.Aim(route, 1, P(450, 180), 30) == route[2]);
        });
        check("corner lead respects direction, arrival, speed and leg length", () =>
        {
            foreach (var sign in new[] { -1, 1 })
            {
                MapPosition[] corner = [P(100), P(200), P(200, 100 + sign * 100)];
                Assert(CruiseSteering.Aim(corner, 1, P(150), 40) == P(200, 100 + sign * 18.7));
                Assert(CruiseSteering.Aim(corner, 1, P(150), 20) == corner[1]);
                Assert(CruiseSteering.Aim(corner, 1, P(170), 40) == corner[1]);
                corner[2] = P(200, 100 + sign * 40);
                Assert(CruiseSteering.Aim(corner, 1, P(165), 60) == P(200, 100 + sign * 20));
                corner[2] = corner[2] with { Floor = 1 };
                Assert(CruiseSteering.Aim(corner, 1, P(165), 60) == corner[1]);
            }
        });
        check("leg recovery requires new forward progress and over four pixels of convergence", () =>
        {
            var guard = new CruiseTurnGuard();
            Assert(!guard.ObserveLeg(line, 1, P(300, 160)));
            guard.Sent(180);
            Assert(guard.ObserveLeg(line, 1, P(300, 155)));
            Assert(guard.ObserveLeg(line, 1, P(320, 156)));
            Assert(!guard.ObserveLeg(line, 1, P(340, 155)));
            Assert(!guard.ObserveLeg(line, 1, P(340, 155)));
            Assert(!guard.ObserveLeg(line, 2, P(350, 180)));
            guard.Sent(180);
            Assert(!guard.ObserveLeg(line, 2, P(380, 170)));
        });
        check("leg recovery preserves orbit exhaustion", () =>
        {
            var guard = new CruiseTurnGuard();
            foreach (var fix in new[] { P(200, 200), P(100), P(200, 0) })
                Assert(!guard.ObserveLeg(line, 1, fix));
            Assert(guard.ObserveLeg(line, 1, P(300)));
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
