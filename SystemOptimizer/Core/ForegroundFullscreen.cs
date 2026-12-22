using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SystemOptimizer.Core;

/// <summary>Read-only check for whether another app covers a whole monitor right now.</summary>
internal static class ForegroundFullscreen
{
    private const uint MonitorDefaultToNearest = 2;

    /// <summary>Returns the process id of the foreground fullscreen app, or 0 when there is none.</summary>
    internal static int GetProcessId()
    {
        try
        {
            IntPtr hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return 0;

            var className = new System.Text.StringBuilder(64);
            if (GetClassName(hwnd, className, className.Capacity) > 0 &&
                className.ToString() is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd")
                return 0;

            _ = GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0 || pid == (uint)Environment.ProcessId) return 0;

            if (!GetWindowRect(hwnd, out RECT rect)) return 0;
            IntPtr monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
            var info = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
            if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info)) return 0;
            if (rect.left != info.rcMonitor.left || rect.top != info.rcMonitor.top ||
                rect.right != info.rcMonitor.right || rect.bottom != info.rcMonitor.bottom)
                return 0;

            using var process = Process.GetProcessById(checked((int)pid));
            return process.ProcessName.Equals("explorer", StringComparison.OrdinalIgnoreCase) ? 0 : (int)pid;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Fullscreen check failed: {ex.Message}");
            return 0;
        }
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowRect(IntPtr hwnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int left;
        public int top;
        public int right;
        public int bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }
}
