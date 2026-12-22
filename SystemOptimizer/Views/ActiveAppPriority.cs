using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace SystemOptimizer.Views;

/// <summary>Finds the app the user was last using and raises its process priority.</summary>
internal static class ActiveAppPriority
{
    internal sealed record AppWindow(int ProcessId, string ProcessName, string Title);

    private static readonly HashSet<string> ShellProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "dwm", "csrss", "ShellExperienceHost", "StartMenuExperienceHost", "SearchHost", "SearchApp",
        "TextInputHost", "LockApp", "ApplicationFrameHost", "SystemSettings"
    };

    /// <summary>Picks the first window in z-order that is a real app and not Zero Inertia itself.</summary>
    internal static AppWindow? PickTarget(IEnumerable<AppWindow> windowsInZOrder, int ownProcessId)
        => windowsInZOrder.FirstOrDefault(w =>
            w.ProcessId != ownProcessId && w.ProcessId > 4 &&
            !string.IsNullOrWhiteSpace(w.Title) && !ShellProcesses.Contains(w.ProcessName));

    public static AppWindow? FindTarget() => PickTarget(ReadWindows(), Environment.ProcessId);

    /// <summary>Raises the priority and reads it back. Throws when Windows refuses the change.</summary>
    public static void Raise(AppWindow target)
    {
        using var process = Process.GetProcessById(target.ProcessId);
        if (!string.Equals(process.ProcessName, target.ProcessName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"{target.ProcessName} has closed.");
        if (process.PriorityClass is ProcessPriorityClass.AboveNormal or ProcessPriorityClass.High or ProcessPriorityClass.RealTime)
            return;

        process.PriorityClass = ProcessPriorityClass.AboveNormal;
        process.Refresh();
        if (process.PriorityClass != ProcessPriorityClass.AboveNormal)
            throw new InvalidOperationException($"Windows kept {target.ProcessName} at {process.PriorityClass} priority.");
    }

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    /// <summary>
    /// True for windows that are not made to be used directly, such as FPS and chat overlays. "Always on top" alone
    /// is no sign of an overlay, because fullscreen games set it too.
    /// </summary>
    internal static bool IsOverlay(int extendedStyle) =>
        (extendedStyle & (WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE)) != 0;

    private static List<AppWindow> ReadWindows()
    {
        var windows = new List<AppWindow>();
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd) || GetWindowTextLength(hwnd) == 0 || IsOverlay(GetWindowLong(hwnd, GWL_EXSTYLE))) return true;
            GetWindowThreadProcessId(hwnd, out uint pid);
            try
            {
                using var process = Process.GetProcessById((int)pid);
                var title = new StringBuilder(256);
                GetWindowText(hwnd, title, title.Capacity);
                windows.Add(new((int)pid, process.ProcessName, title.ToString()));
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                Debug.WriteLine($"Window skipped, its process has closed: {ex.Message}");
            }
            return true;
        }, IntPtr.Zero);
        return windows;
    }

    private delegate bool EnumWindowsCallback(IntPtr hwnd, IntPtr parameter);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsCallback callback, IntPtr parameter);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLength(IntPtr hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int maxCount);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
}