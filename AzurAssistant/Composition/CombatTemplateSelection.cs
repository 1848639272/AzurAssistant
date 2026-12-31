using AzurAssistant.Runtime;

namespace AzurAssistant.Composition;

/// <summary>任务创建时解析一次。未启用的入口不访问模板库，显式指定的模板损坏时保留原错误。</summary>
internal static class CombatTemplateSelection
{
    internal static CombatTemplate? Realtime(bool enabled, string name) =>
        enabled ? CombatLibrary.Resolve(name) : null;

    // 一条龙和单条路线遵循相同的继承次序。实时辅助的开关不决定路线是否战斗。
    internal static CombatTemplate? Route(bool? enabled, string? routeName, string? realtimeName) =>
        enabled == true ? CombatLibrary.Resolve(routeName ?? realtimeName ?? CombatTemplates.BuiltInName) : null;

    internal static CombatTemplate? Boss(bool walkOnly, string? name) =>
        walkOnly ? null : string.IsNullOrWhiteSpace(name) ? CombatTemplates.Default : CombatLibrary.Resolve(name);
}
