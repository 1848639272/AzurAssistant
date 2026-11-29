using System.Collections.Frozen;
using System.Text.Json.Serialization;

namespace AzurAssistant.Runtime;

public sealed class PickupPreferences : IEquatable<PickupPreferences>
{
    public static PickupPreferences AllEnabled { get; } = new();
    public IReadOnlyList<string> CustomNames { get; }
    public IReadOnlyList<string> DisabledNames { get; }
    private readonly FrozenSet<string> _disabled;
    private readonly FrozenSet<string> _custom;

    [JsonConstructor]
    public PickupPreferences(IReadOnlyList<string>? customNames = null, IReadOnlyList<string>? disabledNames = null)
    {
        CustomNames = UniqueNames(customNames);
        DisabledNames = UniqueNames(disabledNames);
        _custom = CustomNames.ToFrozenSet(StringComparer.Ordinal);
        _disabled = DisabledNames.ToFrozenSet(StringComparer.Ordinal);
    }

    public static string CleanName(string? name)
        => string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl) ? "" : name.Trim();

    public bool IsEnabled(string name) => !_disabled.Contains(name);
    public bool IsCustom(string name) => _custom.Contains(name);

    public PickupPreferences SetEnabled(string name, bool enabled)
    {
        name = CleanName(name);
        if (name.Length == 0 || enabled == IsEnabled(name)) return this;
        return new(CustomNames, enabled ? DisabledNames.Where(n => n != name).ToArray() : [.. DisabledNames, name]);
    }

    public PickupPreferences AddCustom(string name)
    {
        name = CleanName(name);
        if (name.Length == 0 || IsCustom(name)) return this;
        return new([.. CustomNames, name], DisabledNames);
    }

    public PickupPreferences RemoveCustom(string name)
    {
        name = CleanName(name);
        if (!IsCustom(name)) return this;
        return new(CustomNames.Where(n => n != name).ToArray(), DisabledNames.Where(n => n != name).ToArray());
    }

    private static IReadOnlyList<string> UniqueNames(IReadOnlyList<string>? names)
        => Array.AsReadOnly((names ?? []).Select(CleanName).Where(n => n.Length > 0)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray());

    public bool Equals(PickupPreferences? other) => ReferenceEquals(this, other) || other is not null
        && CustomNames.SequenceEqual(other.CustomNames) && DisabledNames.SequenceEqual(other.DisabledNames);
    public override bool Equals(object? obj) => obj is PickupPreferences other && Equals(other);
    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var name in CustomNames) hash.Add(name);
        hash.Add(CustomNames.Count);
        foreach (var name in DisabledNames) hash.Add(name);
        return hash.ToHashCode();
    }
}
