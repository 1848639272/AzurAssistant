using System.Text.Json;

namespace AzurAssistant.CloudGame;

/// <summary>
/// Remaining play time as the cloud page received it from its server (<c>freeMinutesBalance</c>, <c>paidMinutesBalance</c>,
/// <c>unlimitedCardEffective</c>, <c>unlimitedCardRemainingMillis</c>); the assistant never asks the server itself.
/// Official order of use: pass card → free minutes → paid minutes.
/// </summary>
public sealed record CloudTimeBalance(double FreeMinutes, double PaidMinutes, bool CardActive, double CardRemainingMinutes,
    DateTimeOffset ReceivedAt, string Source)
{
    public string Describe() =>
        $"免费 {FreeMinutes:0} 分钟，付费 {PaidMinutes:0} 分钟，畅玩卡{(CardActive ? $"有效（剩余约 {CardRemainingMinutes:0} 分钟）" : "未生效")}" +
        $"（{ReceivedAt:HH:mm:ss} 从{Source}读取）";

    /// <summary>Finds the balance object anywhere in a JSON response; null when the response does not carry it.</summary>
    internal static CloudTimeBalance? TryParse(JsonElement root, string source)
    {
        var found = Find(root, 0);
        if (found is not { } o) return null;
        static double Num(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) ? v.ValueKind switch
            {
                JsonValueKind.Number => v.GetDouble(),
                JsonValueKind.String when double.TryParse(v.GetString(), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var d) => d,
                _ => 0
            } : 0;
        var card = o.TryGetProperty("unlimitedCardEffective", out var c) && c.ValueKind == JsonValueKind.True;
        return new CloudTimeBalance(Num(o, "freeMinutesBalance"), Num(o, "paidMinutesBalance"), card,
            Num(o, "unlimitedCardRemainingMillis") / 60000, DateTimeOffset.Now, source);
    }

    private static JsonElement? Find(JsonElement e, int depth)
    {
        if (depth > 8) return null;
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                if (e.TryGetProperty("freeMinutesBalance", out _)) return e;
                foreach (var property in e.EnumerateObject())
                    if (Find(property.Value, depth + 1) is { } inner) return inner;
                return null;
            case JsonValueKind.Array:
                foreach (var item in e.EnumerateArray())
                    if (Find(item, depth + 1) is { } inner) return inner;
                return null;
            default: return null;
        }
    }
}
