namespace SystemOptimizer.ViewModels;

/// <summary>
/// Lets one system-changing operation run at a time across every page, the command palette and the tray.
/// </summary>
public static class OperationGate
{
    private static readonly object Sync = new();
    private static string? _current;

    /// <summary>Raised on the thread that entered or left the gate.</summary>
    public static event Action? Changed;

    public static string? CurrentName
    {
        get { lock (Sync) return _current; }
    }

    public static bool IsBusy => CurrentName != null;

    public static string BusyMessage => CurrentName is { } name
        ? $"{name} is still running. Wait for it to finish, then try again."
        : "Another operation is still running. Wait for it to finish, then try again.";

    /// <summary>Returns null when another operation is running. Dispose the result to leave the gate.</summary>
    public static IDisposable? TryEnter(string name)
    {
        lock (Sync)
        {
            if (_current != null) return null;
            _current = name;
        }
        Changed?.Invoke();
        return new Lease();
    }

    private static void Leave()
    {
        lock (Sync) _current = null;
        Changed?.Invoke();
    }

    private sealed class Lease : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) Leave();
        }
    }
}