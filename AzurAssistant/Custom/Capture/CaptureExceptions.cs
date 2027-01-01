using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;

namespace AzurAssistant.Features.Routes;

internal sealed class CardExitException(bool missing) : Exception
{
    internal bool Missing => missing;
}
internal sealed class CaptureResourceException(string reason) : NavigationException(reason);
