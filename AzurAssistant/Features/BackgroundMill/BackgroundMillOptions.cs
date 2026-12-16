namespace AzurAssistant.Features.BackgroundMill;

public sealed record BackgroundMillOptions(IReadOnlyList<string> Recipes, int PollIntervalSeconds);
