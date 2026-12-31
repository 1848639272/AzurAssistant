using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AzurAssistant.Runtime;

[JsonConverter(typeof(JsonStringEnumConverter<CombatAction>))]
public enum CombatAction { Slot1, Slot2, Slot3, Attack, E, Q, R, HeavyAttack }
public sealed record CombatMove(CombatAction Action, int DelayMs);
public sealed record CombatTemplate(string Name, CombatMove[] Steps, int Version = 1)
{
    [JsonIgnore] internal CombatStrategy? Strategy { get; init; }
}

public static class CombatTemplates
{
    private static string DirectoryPath => Path.Combine(AssistantPaths.Current.LibraryDirectory, "combat-templates");
    public const string BuiltInName = "默认战斗方案（1/2/3 轮换）";
    internal const int MaxSteps = 128;
    public static readonly CombatTemplate Default = new(BuiltInName, [], Version: 2);
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    internal static bool ValidName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name.Length <= 48 &&
        name == name.Trim() && !name.EndsWith('.') && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
        !System.Text.RegularExpressions.Regex.IsMatch(name, @"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\.|$)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    public static void Validate(CombatTemplate? value)
    {
        if (value is { Version: 2, Name: BuiltInName, Steps.Length: 0 }) return;
        if (value is null || value.Version != 1 || !ValidName(value.Name) ||
            value.Steps is not { Length: >= 1 and <= MaxSteps } || value.Steps.Any(x => x == null || !Enum.IsDefined(x.Action) || x.DelayMs is < 80 or > 10000))
            throw new InvalidDataException($"请填写有效名称，每个动作间隔须在 80–10000 毫秒之间，最多 {MaxSteps} 步。");
    }
    public static CombatTemplate Read(string path) =>
        CombatStrategyFiles.Read(path).Legacy ?? throw new InvalidDataException("条件策略不能作为顺序连招导入。");

    public static string[] Names() => CustomNames().Prepend(BuiltInName).Order().ToArray();

    internal static string[] CustomNames() =>
        (Directory.Exists(DirectoryPath) ? Directory.EnumerateFiles(DirectoryPath, "*.json") : [])
        .Select(path => Path.GetFileNameWithoutExtension(path))
        .Where(name => !string.Equals(name, BuiltInName, StringComparison.OrdinalIgnoreCase))
        .Distinct(StringComparer.OrdinalIgnoreCase).Order().ToArray();
    public static string ResolveName(string name)
    {
        if (name == "基础轮换" && !File.Exists(Path.Combine(DirectoryPath, "基础轮换.json"))) name = "默认模板";
        return name == "默认模板" && !File.Exists(Path.Combine(DirectoryPath, "默认模板.json")) ? BuiltInName : name;
    }
    public static CombatTemplate Load(string name)
    {
        name = ResolveName(name);
        if (name == BuiltInName) return Default;
        var value = Read(CustomPath(name));
        if (!string.Equals(value.Name,name,StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("模板名称与文件不一致。");
        return value;
    }

    internal static void DeleteCustom(string name)
    {
        if (string.Equals(name, BuiltInName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("内置默认战斗方案不可删除。");
        var path = CustomPath(name);
        if (!File.Exists(path)) throw new FileNotFoundException("这个自定义模板已经不存在。");
        File.Delete(path);
    }

    private static string CustomPath(string name)
    {
        Validate(new CombatTemplate(name, [new(CombatAction.Attack, 200)]));
        return Path.Combine(DirectoryPath, name + ".json");
    }
    public static void Save(CombatTemplate value,bool overwrite)
    {
        Validate(value);
        if (value.Version == 2) return;
        if (CombatStrategyFiles.Exists(value.Name)) throw new IOException("已有同名高级策略。");
        Directory.CreateDirectory(DirectoryPath);
        if (string.Equals(value.Name,Default.Name,StringComparison.OrdinalIgnoreCase)) throw new IOException("已有同名模板。");
        var dest=Path.Combine(DirectoryPath,value.Name+".json");
        var tmp=dest+"."+Guid.NewGuid().ToString("N")+".tmp";
        try { File.WriteAllText(tmp,JsonSerializer.Serialize(value,Json)); File.Move(tmp,dest,overwrite); }
        finally { File.Delete(tmp); }
    }
    public static void Export(string name,string destination) => File.WriteAllText(destination,JsonSerializer.Serialize(Load(name),Json));
}

