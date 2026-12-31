using System.IO;

namespace AzurAssistant.Runtime;

/// <summary>用户按名称选择，持久化仍按原版本分库。条件策略只在创建任务时附加到运行时快照。</summary>
internal static class CombatLibrary
{
    internal static string[] CustomNames() => CombatTemplates.CustomNames().Concat(CombatStrategyFiles.Names())
        .Distinct(StringComparer.OrdinalIgnoreCase).Order().ToArray();
    internal static string[] Names() => [CombatTemplates.BuiltInName, ..CustomNames()];

    internal static CombatTemplate Resolve(string name)
    {
        if (!CombatStrategyFiles.Exists(name)) return CombatTemplates.Load(name);
        if (CombatTemplates.Names().Contains(name, StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException($"顺序模板和高级策略都使用了“{name}”，请先处理重名文件。");
        return new(name, [], 3) { Strategy = CombatStrategyFiles.Load(name) };
    }

    internal static string Import(string path)
    {
        var (legacy, strategy) = CombatStrategyFiles.Read(path);
        if (strategy != null)
        {
            CombatStrategyFiles.Save(strategy);
            return strategy.Name;
        }
        CombatTemplates.Save(legacy!, false);
        return legacy!.Name;
    }

    internal static void Export(string name, string path)
    {
        if (Resolve(name).Strategy is not null) CombatStrategyFiles.Export(name, path, true);
        else CombatTemplates.Export(name, path);
    }

    internal static void Delete(string name)
    {
        if (CombatStrategyFiles.Exists(name))
        {
            if (CombatTemplates.Names().Contains(name, StringComparer.OrdinalIgnoreCase))
                throw new IOException("同名策略不止一个，请先核对文件。");
            CombatStrategyFiles.Delete(name);
        }
        else CombatTemplates.DeleteCustom(name);
    }
}
