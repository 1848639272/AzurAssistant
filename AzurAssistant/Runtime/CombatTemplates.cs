using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AzurAssistant.Runtime;

[JsonConverter(typeof(JsonStringEnumConverter<CombatAction>))]
public enum CombatAction { Slot1, Slot2, Slot3, Attack, E, Q, R, HeavyAttack }
public sealed record CombatMove(CombatAction Action, int DelayMs);
public sealed record CombatTemplate(string Name, CombatMove[] Steps, int Version = 1);

public static class CombatTemplates
{
    private static string DirectoryPath => Path.Combine(AppContext.BaseDirectory, "combat-templates");
    public const string BuiltInName = "默认战斗方案（1/2/3 轮换）";
    public static readonly CombatTemplate Default = new(BuiltInName, [], Version: 2);
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static void Validate(CombatTemplate? value)
    {
        if (value is { Version: 2, Name: BuiltInName, Steps.Length: 0 }) return;
        if (value is null || value.Version != 1 || string.IsNullOrWhiteSpace(value.Name) || value.Name.Length > 48 ||
            value.Name != value.Name.Trim() || value.Name.EndsWith('.') || value.Name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            System.Text.RegularExpressions.Regex.IsMatch(value.Name, @"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\.|$)",System.Text.RegularExpressions.RegexOptions.IgnoreCase) ||
            value.Steps is not { Length: >=1 and <=128 } || value.Steps.Any(x => x == null || !Enum.IsDefined(x.Action) || x.DelayMs is < 80 or > 10000))
            throw new InvalidDataException("请填写有效名称，每个动作间隔须在 80–10000 毫秒之间，最多 128 步。");
    }
    public static CombatTemplate Read(string path)
    {
        if (new FileInfo(path).Length > 65536) throw new InvalidDataException("模板文件过大。");
        var value = JsonSerializer.Deserialize<CombatTemplate>(File.ReadAllText(path), Json);
        Validate(value); return value!;
    }
    public static string[] Names() => (Directory.Exists(DirectoryPath) ? Directory.EnumerateFiles(DirectoryPath,"*.json").Select(p=>Path.GetFileNameWithoutExtension(p)) : [])
        .Prepend(Default.Name).Distinct(StringComparer.OrdinalIgnoreCase).Order().ToArray();
    public static string ResolveName(string name)
    {
        if (name == "基础轮换" && !File.Exists(Path.Combine(DirectoryPath, "基础轮换.json"))) name = "默认模板";
        return name == "默认模板" && !File.Exists(Path.Combine(DirectoryPath, "默认模板.json")) ? BuiltInName : name;
    }
    public static CombatTemplate Load(string name)
    {
        name = ResolveName(name);
        if (name == BuiltInName) return Default;
        Validate(new CombatTemplate(name, [new(CombatAction.Attack, 200)]));
        var path=Path.Combine(DirectoryPath,name+".json");
        var value=Read(path);
        if (!string.Equals(value.Name,name,StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("模板名称与文件不一致。");
        return value;
    }
    public static void Save(CombatTemplate value,bool overwrite)
    {
        Validate(value);
        if (value.Version == 2) return;
        Directory.CreateDirectory(DirectoryPath);
        if (!overwrite && string.Equals(value.Name,Default.Name,StringComparison.OrdinalIgnoreCase)) throw new IOException("已有同名模板。");
        var dest=Path.Combine(DirectoryPath,value.Name+".json");
        var tmp=dest+"."+Guid.NewGuid().ToString("N")+".tmp";
        try { File.WriteAllText(tmp,JsonSerializer.Serialize(value,Json)); File.Move(tmp,dest,overwrite); }
        finally { File.Delete(tmp); }
    }
    public static void Export(string name,string destination) => File.WriteAllText(destination,JsonSerializer.Serialize(Load(name),Json));
}

