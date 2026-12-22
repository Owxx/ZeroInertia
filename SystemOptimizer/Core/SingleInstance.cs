using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;

namespace SystemOptimizer.Core;

/// <summary>
/// Keeps one window per user session. The first copy holds a named mutex and listens on a named event; a later copy
/// signals that event so the first one can bring its own window back, even from the tray.
/// </summary>
internal sealed class SingleInstance : IDisposable
{
    internal const string DefaultName = @"Local\ZeroInertia_SingleInstance_v1";
    private const int AnyProcess = -1;

    private readonly Mutex _mutex;
    private readonly EventWaitHandle _showEvent;
    private RegisteredWaitHandle? _registration;

    private SingleInstance(Mutex mutex, EventWaitHandle showEvent)
    {
        _mutex = mutex;
        _showEvent = showEvent;
    }

    private static string ShowEventName(string name) => name + "_Show";

    /// <summary>Returns null when another copy still runs after <paramref name="wait"/>.</summary>
    internal static SingleInstance? TryAcquire(string name, TimeSpan wait)
    {
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            if (TryCreateMutex(name) is { } mutex)
            {
                try { return new(mutex, CreateShowEvent(name)); }
                catch { mutex.Dispose(); throw; }
            }
            if (elapsed.Elapsed >= wait) return null;
            Thread.Sleep(100);
        }
    }

    // An elevated copy must stay reachable for a normal one, so both objects grant access to the signed-in user explicitly.
    private static SecurityIdentifier CurrentUser()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User ?? throw new InvalidOperationException("The current user could not be identified.");
    }

    private static Mutex? TryCreateMutex(string name)
    {
        var security = new MutexSecurity();
        security.AddAccessRule(new MutexAccessRule(CurrentUser(), MutexRights.FullControl, AccessControlType.Allow));
        try
        {
            var mutex = MutexAcl.Create(initiallyOwned: false, name, out bool createdNew, security);
            if (createdNew) return mutex;
            mutex.Dispose();
        }
        catch (UnauthorizedAccessException) { } // It exists and belongs to a copy started by another account.
        return null;
    }

    private static EventWaitHandle CreateShowEvent(string name)
    {
        var security = new EventWaitHandleSecurity();
        security.AddAccessRule(new EventWaitHandleAccessRule(CurrentUser(), EventWaitHandleRights.FullControl, AccessControlType.Allow));
        return EventWaitHandleAcl.Create(false, EventResetMode.AutoReset, ShowEventName(name), out _, security);
    }

    /// <summary>Asks the running copy to show its window. Returns false when it cannot be reached.</summary>
    internal static bool SignalExisting(string name)
    {
        try
        {
            if (!EventWaitHandle.TryOpenExisting(ShowEventName(name), out var showEvent)) return false;
            using (showEvent)
            {
                _ = AllowSetForegroundWindow(AnyProcess);
                return showEvent.Set();
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.IO.IOException)
        {
            System.Diagnostics.Debug.WriteLine($"Could not reach the running copy: {ex.Message}");
            return false;
        }
    }

    /// <summary>Calls <paramref name="onShow"/> on a thread-pool thread for each request.</summary>
    internal void ListenForShowRequests(Action onShow)
    {
        _registration?.Unregister(null);
        _registration = ThreadPool.RegisterWaitForSingleObject(_showEvent, (_, _) => onShow(), null, Timeout.Infinite, executeOnlyOnce: false);
    }

    public void Dispose()
    {
        _registration?.Unregister(null);
        _registration = null;
        _showEvent.Dispose();
        _mutex.Dispose();
    }

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int dwProcessId);
}
