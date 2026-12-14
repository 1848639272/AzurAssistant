using AzurAssistant.Contracts;

namespace AzurAssistant.Features.Routes;

internal sealed class RouteSwitchGate(TaskExecution execution)
{
    private readonly SemaphoreSlim _tap = new(1, 1);
    private readonly object _clock = new();
    private int _suspended;
    private TimeSpan _suspendedAt;
    private TimeSpan _excluded;

    public bool CanSwitch => Volatile.Read(ref _suspended) == 0;

    public TimeSpan ActiveElapsed
    {
        get
        {
            lock (_clock) return (_suspended == 0 ? execution.Elapsed : _suspendedAt) - _excluded;
        }
    }

    public async ValueTask<IDisposable> SuspendAsync(CancellationToken token)
    {
        lock (_clock)
        {
            if (_suspended++ == 0) _suspendedAt = execution.Elapsed;
        }
        try
        {
            // A switch already in progress must release its slot before a protected action begins.
            await _tap.WaitAsync(token);
            _tap.Release();
            return new Scope(this);
        }
        catch
        {
            EndSuspension();
            throw;
        }
    }

    public async Task<bool> TrySwitchAsync(Func<Task> tap, CancellationToken token)
    {
        await _tap.WaitAsync(token);
        try
        {
            if (!CanSwitch) return false;
            await tap();
            return true;
        }
        finally { _tap.Release(); }
    }

    private void EndSuspension()
    {
        lock (_clock)
        {
            if (--_suspended == 0) _excluded += execution.Elapsed - _suspendedAt;
        }
    }

    private sealed class Scope(RouteSwitchGate owner) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) owner.EndSuspension();
        }
    }
}
