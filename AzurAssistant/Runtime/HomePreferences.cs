using System.Collections.ObjectModel;

namespace AzurAssistant.Runtime;

// These options belong to an immutable settings snapshot. Re-reading the same JSON
// must compare equal so saving or rolling back an unrelated option is idempotent.
internal static class HomePreferences
{
    public static IReadOnlyList<string> Names(IReadOnlyList<string>? values) =>
        values is NamesSnapshot snapshot ? snapshot : new NamesSnapshot(values ?? Array.Empty<string>());

    public static IReadOnlyDictionary<string, int> Limits(IReadOnlyDictionary<string, int>? values) =>
        values is LimitsSnapshot snapshot ? snapshot : new LimitsSnapshot(values);

    private sealed class NamesSnapshot(IEnumerable<string> values)
        : ReadOnlyCollection<string>(values.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray())
    {
        public override bool Equals(object? obj) => obj is NamesSnapshot other && this.SequenceEqual(other);
        public override int GetHashCode()
        {
            var hash = new HashCode();
            foreach (var name in this) hash.Add(name, StringComparer.Ordinal);
            return hash.ToHashCode();
        }
    }

    private sealed class LimitsSnapshot(IReadOnlyDictionary<string, int>? values)
        : ReadOnlyDictionary<string, int>(new SortedDictionary<string, int>(
            values?.ToDictionary(pair => pair.Key, pair => pair.Value) ?? new Dictionary<string, int>(), StringComparer.Ordinal))
    {
        public override bool Equals(object? obj) => obj is LimitsSnapshot other && this.SequenceEqual(other);
        public override int GetHashCode()
        {
            var hash = new HashCode();
            foreach (var pair in this) hash.Add(pair);
            return hash.ToHashCode();
        }
    }
}

