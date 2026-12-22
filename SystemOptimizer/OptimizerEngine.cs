using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SystemOptimizer
{
    public static class OptimizerEngine
    {
        // Native Win32 API to empty working sets
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetProcessWorkingSetSize(SafeHandle process, nuint minimumWorkingSetSize, nuint maximumWorkingSetSize);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        private static readonly HashSet<string> NeverTrimmed = new(StringComparer.OrdinalIgnoreCase)
        {
            "system", "idle", "explorer", "dwm", "csrss", "lsass", "smss", "zeroinertia"
        };

        /// <param name="MemoryFreedBytes">
        /// How much the working sets of the trimmed apps shrank. Windows keeps those pages in its standby cache, so
        /// describe this as "trimmed", not "freed".
        /// </param>
        public record BoostReport(int ProcessesTrimmed, long MemoryFreedBytes);

        /// <summary>The app in use is skipped by name, so all processes of a browser or game stay in memory.</summary>
        internal static bool ShouldTrim(int processId, string processName, string? foregroundName) =>
            processId > 4 && !NeverTrimmed.Contains(processName) &&
            !processName.Equals(foregroundName, StringComparison.OrdinalIgnoreCase);

        public static async Task<BoostReport> RunOneClickBoostAsync()
        {
            Core.MutationAvailability.RequireMigrated();
            return await Task.Run(async () =>
            {
                string? foregroundName = GetForegroundProcessName();
                var trimmed = new List<(Process Process, long Before)>();
                var processes = Process.GetProcesses();
                try
                {
                    foreach (var proc in processes)
                    {
                        try
                        {
                            if (!ShouldTrim(proc.Id, proc.ProcessName, foregroundName)) continue;
                            long before = proc.WorkingSet64;
                            if (SetProcessWorkingSetSize(proc.SafeHandle, nuint.MaxValue, nuint.MaxValue))
                                trimmed.Add((proc, before));
                        }
                        catch (Exception ex) { Debug.WriteLine(ex.Message); } // protected or already closed
                    }

                    await Task.Delay(200); // apps in use read some pages straight back

                    long trimmedBytes = 0;
                    foreach (var (proc, before) in trimmed)
                    {
                        try
                        {
                            proc.Refresh();
                            trimmedBytes += Math.Max(0, before - proc.WorkingSet64);
                        }
                        catch (Exception ex) { Debug.WriteLine(ex.Message); } // closed meanwhile: not our doing
                    }

                    Core.SafetyCore.AuditLogger.LogAction(
                        "One-Click Memory Boost",
                        Core.RiskTier.Safe,
                        $"Trimmed {trimmedBytes / (1024.0 * 1024.0):F1} MB from the working sets of {trimmed.Count} background processes. Windows keeps this memory in its standby cache.",
                        "Working sets as used",
                        "Working sets trimmed");
                    return new BoostReport(trimmed.Count, trimmedBytes);
                }
                finally { foreach (var proc in processes) proc.Dispose(); }
            });
        }

        private static string? GetForegroundProcessName()
        {
            _ = GetWindowThreadProcessId(GetForegroundWindow(), out uint processId);
            if (processId == 0) return null;
            try
            {
                using var process = Process.GetProcessById((int)processId);
                return process.ProcessName;
            }
            catch (ArgumentException) { return null; }
        }
    }
}
