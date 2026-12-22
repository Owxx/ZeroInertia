using System;
using System.Diagnostics;
using System.Security.Claims;
using System.Security.Principal;

namespace SystemOptimizer.Core
{
    public static class ElevationManager
    {
        /// <summary>Tells the new copy to wait for the old one to close instead of treating it as a second launch.</summary>
        internal const string RestartedArgument = "--restarted";

        public static bool IsElevated()
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }

        /// <summary>
        /// True when the app window should start as Administrator without being asked. Not after a restart, so a refused
        /// or impossible elevation cannot loop. Not for a standard account: Windows would then run the app as another
        /// user, and per-user tweaks would change that user's settings.
        /// </summary>
        internal static bool ShouldElevateAtStart(bool restarted, bool elevated, bool administratorAccount) =>
            !restarted && !elevated && administratorAccount;

        /// <summary>True when the signed-in account is an administrator that Windows currently runs with standard rights.</summary>
        internal static bool IsUnelevatedAdministrator()
        {
            using var identity = WindowsIdentity.GetCurrent();
            string administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null).Value;
            return identity.Claims.Any(c => c.Type == ClaimTypes.DenyOnlySid && c.Value == administrators);
        }

        /// <summary>
        /// Starts an elevated copy and closes this one. Returns false, with this copy still running, when the user
        /// declined the Windows prompt or the new copy could not start.
        /// </summary>
        public static bool RestartElevated()
        {
            if (IsElevated()) return false;

            string? moduleName = Environment.ProcessPath;
            if (string.IsNullOrEmpty(moduleName) || moduleName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            {
                using var current = Process.GetCurrentProcess();
                moduleName = current.MainModule?.FileName;
            }
            if (string.IsNullOrEmpty(moduleName)) return false;

            var processInfo = new ProcessStartInfo(moduleName, RestartedArgument)
            {
                UseShellExecute = true,
                Verb = "runas"
            };

            try
            {
                using var started = Process.Start(processInfo);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Restart as administrator failed: {ex.Message}");
                return false;
            }

            var app = System.Windows.Application.Current;
            app?.Dispatcher.BeginInvoke(() => app.Shutdown());
            return true;
        }
    }
}
