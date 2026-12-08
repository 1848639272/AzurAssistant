using System.IO;
using AzurAssistant.Composition;
using AzurAssistant.Features.Routes;
using AzurAssistant.Game.Navigation;

namespace AzurAssistant.Tests;

/// <summary>
/// 路线动作 <c>skill</c> 与 <c>wait</c> 的校验，走真实的 <see cref="RouteStore"/> 读取与
/// <see cref="RouteDefinition.RequireRunnable"/> 校验路径；同时回归既有动作没被破坏。
/// </summary>
public sealed class RouteActionTests : IDisposable
{
    private const string StartPoint =
        """{ "name": "起点", "map": { "id": "100000", "floor": 0, "coordinateVersion": "map-pixel-v1" }, "teleportId": "valley-wolf-plain", "landing": { "map": { "id": "100000", "floor": 0, "coordinateVersion": "map-pixel-v1" }, "x": 3193.28, "y": 6313.54 } }""";

    private readonly TempDirectory _dir = new();
    private readonly RouteStore _store;

    public RouteActionTests()
    {
        var maps = NavigationMapCatalog.Load(TestAssets.Navigation, verifyFiles: false).Maps;
        _store = new RouteStore(_dir.Path, maps);
    }

    public void Dispose() => _dir.Dispose();

    /// <summary>用起点传送 + 若干动作拼一条完整路线。</summary>
    private string Route(params string[] actions)
    {
        var points = new List<string> { StartPoint };
        foreach (var action in actions)
            points.Add($$"""{ "name": "步骤", "map": { "id": "100000", "floor": 0, "coordinateVersion": "map-pixel-v1" }, "action": {{action}} }""");
        return $$"""
        {
          "schemaVersion": 4,
          "name": "验证路线",
          "map": { "id": "100000", "floor": 0, "coordinateVersion": "map-pixel-v1" },
          "autoPickup": false,
          "autoCombat": false,
          "points": [ {{string.Join(", ", points)}} ]
        }
        """;
    }

    /// <summary>读取并校验；预期失败时断言错误信息包含指定片段。</summary>
    private void Verify(string actions, bool expectOk, string? expectMessagePart)
    {
        var path = _dir.File(Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, actions);

        if (expectOk)
        {
            var route = _store.Read(path);
            route.RequireRunnable();
            return;
        }

        var error = Record.Exception(() =>
        {
            var route = _store.Read(path);
            route.RequireRunnable();
        });

        Assert.NotNull(error);
        if (expectMessagePart is { } part) Assert.Contains(part, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{ "kind": "skill", "key": "Q" }""", true, null)]
    [InlineData("""{ "kind": "skill", "key": "E" }""", true, null)]
    [InlineData("""{ "kind": "skill", "key": "R" }""", true, null)]
    [InlineData("""{ "kind": "skill", "key": "q" }""", true, null)]
    [InlineData("""{ "kind": "skill", "key": "X" }""", false, "技能步骤需要按键")]
    [InlineData("""{ "kind": "skill" }""", false, "技能步骤需要按键")]
    [InlineData("""{ "kind": "skill", "key": "Q", "seconds": 5 }""", false, "技能步骤需要按键")]
    [InlineData("""{ "kind": "skill", "key": "Q", "slot": 1 }""", false, "技能步骤需要按键")]
    public void 技能动作按键校验(string action, bool expectOk, string? messagePart) =>
        Verify(Route(action), expectOk, messagePart);

    [Theory]
    [InlineData("""{ "kind": "wait", "seconds": 60 }""", true, null)]
    [InlineData("""{ "kind": "wait", "seconds": 0.5 }""", true, null)]
    [InlineData("""{ "kind": "wait", "seconds": 600 }""", true, null)]
    [InlineData("""{ "kind": "wait", "seconds": 0 }""", false, "等待步骤需要")]
    [InlineData("""{ "kind": "wait", "seconds": 601 }""", false, "等待步骤需要")]
    [InlineData("""{ "kind": "wait" }""", false, "等待步骤需要")]
    [InlineData("""{ "kind": "wait", "seconds": 30, "key": "Q" }""", false, "等待步骤需要")]
    public void 等待动作时长校验(string action, bool expectOk, string? messagePart) =>
        Verify(Route(action), expectOk, messagePart);

    [Fact]
    public void 新动作与既有动作可混排()
    {
        Verify(Route(
            """{ "kind": "skill", "key": "Q" }""",
            """{ "kind": "wait", "seconds": 90 }""",
            """{ "kind": "attack" }"""), expectOk: true, expectMessagePart: null);
    }

    [Fact]
    public void 回归_单独普攻仍可用()
    {
        Verify(Route("""{ "kind": "attack" }"""), expectOk: true, expectMessagePart: null);
    }

    [Fact]
    public void 回归_骑乘状态直接普攻应被拒绝()
    {
        Verify(Route("""{ "kind": "mount", "mountType": "ground", "slot": 1 }""", """{ "kind": "attack" }"""),
            expectOk: false, expectMessagePart: "请在普攻前添加下坐骑步骤");
    }

    [Fact]
    public void 回归_切换3号位仍可用()
    {
        Verify(Route("""{ "kind": "switch", "slot": 3 }"""), expectOk: true, expectMessagePart: null);
    }

    [Fact]
    public void 回归_未知动作仍被拒绝()
    {
        Verify(Route("""{ "kind": "dance" }"""), expectOk: false, expectMessagePart: "无法识别的路线动作");
    }

    [Fact]
    public void 保存时不应写出内部计算属性()
    {
        using var dir = new TempDirectory();
        var maps = NavigationMapCatalog.Load(TestAssets.Navigation, verifyFiles: false).Maps;
        var store = new RouteStore(dir.Path, maps);
        var source = dir.File("roundtrip-source.json");
        File.WriteAllText(source, Route(
            """{ "kind": "skill", "key": "Q" }""",
            """{ "kind": "wait", "seconds": 30 }"""));
        var route = store.Read(source);
        // 路线名在同一目录内必须唯一，先把源文件删掉。
        File.Delete(source);

        var saved = File.ReadAllText(store.Save(route));

        Assert.DoesNotContain("skillKey", saved, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"key\": \"Q\"", saved, StringComparison.Ordinal);
        Assert.Contains("\"seconds\": 30", saved, StringComparison.Ordinal);
    }

    [Fact]
    public void 等待时长应计入运行预算()
    {
        var path = _dir.File("budget.json");
        File.WriteAllText(path, Route(
            """{ "kind": "skill", "key": "R" }""",
            """{ "kind": "wait", "seconds": 90 }""",
            """{ "kind": "attack" }"""));

        var minutes = AutomationController.RouteBudgetMinutes(_store.Read(path));

        // 起点传送 5 + skill 3 + wait(基准 3 + 90 秒 1.5) + attack 3 = 15.5 分钟
        Assert.Equal(15.5, minutes, 2);
    }
}
