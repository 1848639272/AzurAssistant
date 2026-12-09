using System.Threading;

namespace AzurAssistant.Features.Routes;

internal sealed class RouteSwitchGate
{
    private int _suspended;
    public bool CanSwitch => Volatile.Read(ref _suspended) == 0;

    public IDisposable Suspend()
    {
        Interlocked.Increment(ref _suspended);
        return new Scope(this);
    }

    private sealed class Scope(RouteSwitchGate owner) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                Interlocked.Decrement(ref owner._suspended);
        }
    }
}
