namespace AzurAssistant.Features.HomeCenter;

internal sealed record BackgroundMillOptions(IReadOnlyList<string> Recipes, int PollIntervalSeconds);
