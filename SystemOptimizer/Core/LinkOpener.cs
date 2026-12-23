using System.Diagnostics;

namespace SystemOptimizer.Core;

/// <summary>
/// Opens web pages in the user's browser. The app usually runs as Administrator, and a browser started directly from
/// it would get the same rights, so the Windows desktop is asked to open the page instead.
/// </summary>
public static class LinkOpener
{
    private static readonly Guid ShellWindowsClass = new("9BA05972-F6A8-11CF-A442-00A0C90A8F39");
    private const int DesktopWindowClass = 8; // SWC_DESKTOP
    private const int NeedDispatch = 1;       // SWFO_NEEDDISPATCH

    /// <summary>Must be called on the UI thread. Throws when the page could not be opened without Administrator rights.</summary>
    public static void Open(Uri page)
    {
        if (page.Scheme != Uri.UriSchemeHttps) throw new ArgumentException("Only https pages can be opened.", nameof(page));

        if (ElevationManager.IsElevated()) OpenFromDesktop(page.AbsoluteUri);
        else using (Process.Start(new ProcessStartInfo(page.AbsoluteUri) { UseShellExecute = true })) { }
    }

    internal static void OpenFromDesktop(string address)
    {
        dynamic windows = Activator.CreateInstance(Type.GetTypeFromCLSID(ShellWindowsClass, throwOnError: true)!)!;
        object location = 0, root = Type.Missing;
        int handle = 0;
        dynamic desktop = windows.FindWindowSW(ref location, ref root, DesktopWindowClass, ref handle, NeedDispatch)
            ?? throw new InvalidOperationException("The Windows desktop is not running.");
        desktop.Document.Application.ShellExecute(address);
    }
}
