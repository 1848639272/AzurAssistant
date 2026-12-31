using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AzurAssistant.Runtime;

/// <summary>统一判断文件版本。条件策略与顺序连招分库存放，读取与转换不写盘。</summary>
internal static class CombatStrategyFiles
{
    private const int Limit = 256 * 1024;
    private static string DirectoryPath => Path.Combine(AssistantPaths.Current.LibraryDirectory, "combat-strategies");
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, RespectRequiredConstructorParameters = true,
        Encoder = JavaScriptEncoder.Create(System.Text.Unicode.UnicodeRanges.All),
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    internal static (CombatTemplate? Legacy, CombatStrategy? Strategy) Read(string path)
    {
        using var file = File.OpenRead(path);
        if (file.Length > Limit) throw new InvalidDataException("策略文件不能超过 256 KiB。");
        using var reader = new StreamReader(file);
        using var document = JsonDocument.Parse(reader.ReadToEnd(), new() { MaxDepth = 40 });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("策略必须是 JSON 对象。");
        int version = 1;
        if (root.TryGetProperty("Version", out var field) &&
            (field.ValueKind != JsonValueKind.Number || !field.TryGetInt32(out version)))
            throw new InvalidDataException("战斗策略文件的格式标识无效。");
        CheckFields(root, version == 3);
        if (version == 3)
        {
            var strategy = root.Deserialize<CombatStrategy>(Json)!;
            CombatStrategyValidator.Validate(strategy);
            return (null, strategy);
        }
        if (version is not (1 or 2) || root.TryGetProperty("Rules", out _))
            throw new InvalidDataException("不支持此战斗模板格式或规则字段。");
        if (file.Length > 65536) throw new InvalidDataException("模板文件过大。");
        var legacy = root.Deserialize<CombatTemplate>();
        CombatTemplates.Validate(legacy);
        return (legacy, null);
    }

    private static void CheckFields(JsonElement element, bool strategy)
    {
        if (element.ValueKind == JsonValueKind.Array)
            foreach (var child in element.EnumerateArray()) CheckFields(child, strategy);
        if (element.ValueKind != JsonValueKind.Object) return;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in element.EnumerateObject())
        {
            if (!names.Add(property.Name)) throw new InvalidDataException($"重复的字段 {property.Name}。");
            // JsonStringEnumConverter 也接受用逗号连接多个枚举值，动作与条件只允许一个值。
            if (strategy && property.Name is "Kind" or "Target" or "Failure" or "Interruption" or "Skill" &&
                property.Value.ValueKind == JsonValueKind.String && property.Value.GetString()!.Contains(','))
                throw new InvalidDataException($"{property.Name} 只能指定一个值。");
            CheckFields(property.Value, strategy);
        }
    }

    internal static CombatStrategy FromLegacy(CombatTemplate value, string newName)
    {
        CombatTemplates.Validate(value);
        if (value.Version == 2) throw new InvalidDataException("内置默认轮换根据画面动态执行，请保留默认方案。");
        if (string.Equals(value.Name, newName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请为转换后的副本指定新名称。");
        var actions = value.Steps.Select(ConvertMove).ToArray();
        CombatStrategy strategy = new(newName, [new("sequence", value.Name, new(ConditionKind.Always), actions)]);
        CombatStrategyValidator.Validate(strategy);
        return strategy;

        static CombatInstruction ConvertMove(CombatMove step) => step.Action switch
        {
            CombatAction.Attack => new(InstructionKind.Attack, DurationMs: step.DelayMs),
            CombatAction.HeavyAttack => new(InstructionKind.HeavyAttack, DurationMs: 1000, AfterMs: step.DelayMs),
            CombatAction.Slot1 or CombatAction.Slot2 or CombatAction.Slot3 =>
                new(InstructionKind.Switch, Slot: step.Action - CombatAction.Slot1 + 1, AfterMs: step.DelayMs),
            CombatAction.E => new(InstructionKind.E, OnlyIfReady: false, AfterMs: step.DelayMs),
            CombatAction.Q => new(InstructionKind.Q, OnlyIfReady: false, AfterMs: step.DelayMs),
            CombatAction.R => new(InstructionKind.R, OnlyIfReady: false, AfterMs: step.DelayMs),
            _ => throw new InvalidDataException("不支持此顺序动作。")
        };
    }

    internal static IEnumerable<string> Names() =>
        (Directory.Exists(DirectoryPath) ? Directory.EnumerateFiles(DirectoryPath, "*.json") : [])
        .Select(f => Path.GetFileNameWithoutExtension(f)).Where(Allowed);

    private static bool Allowed(string name) => CombatTemplates.ValidName(name) &&
        name is not ("基础轮换" or "默认模板") && name != CombatTemplates.BuiltInName;

    internal static bool Exists(string name) => Allowed(name) && File.Exists(Path.Combine(DirectoryPath, name + ".json"));

    internal static void Delete(string name)
    {
        if (!Exists(name)) throw new FileNotFoundException("高级策略已不存在。");
        File.Delete(Path.Combine(DirectoryPath, name + ".json"));
    }

    internal static CombatStrategy Load(string name)
    {
        if (!CombatTemplates.ValidName(name)) throw new InvalidDataException("无效的策略名称。");
        var value = Read(Path.Combine(DirectoryPath, name + ".json")).Strategy;
        if (value == null || !string.Equals(value.Name, name, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("战斗策略与文件名或文件格式不一致。");
        return value;
    }

    internal static void Save(CombatStrategy value, bool overwrite = false)
    {
        CombatStrategyValidator.Validate(value);
        if (!Allowed(value.Name)) throw new InvalidDataException("请勿使用内置方案的名称或旧别名。");
        if (CombatTemplates.Names().Contains(value.Name, StringComparer.OrdinalIgnoreCase))
            throw new IOException("已有同名顺序模板。");
        Directory.CreateDirectory(DirectoryPath);
        Write(value, Path.Combine(DirectoryPath, value.Name + ".json"), overwrite);
    }

    internal static void Export(string name, string destination, bool overwrite = false) =>
        Write(Load(name), destination, overwrite);

    private static void Write(CombatStrategy value, string path, bool overwrite)
    {
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(value, Json);
        if (data.Length > Limit) throw new InvalidDataException("策略文件不能超过 256 KiB。");
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, data);
            File.Move(temporary, path, overwrite);
        }
        finally { File.Delete(temporary); }
    }
}
