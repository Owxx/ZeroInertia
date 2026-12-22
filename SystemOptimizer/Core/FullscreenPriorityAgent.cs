using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using SystemOptimizer.Core.Tweaks;
using SystemOptimizer.Services;

namespace SystemOptimizer.Core
{
    public class FullscreenPriorityAgent : IDisposable
    {
        /// <summary>Raised on a background thread.</summary>
        public static event Action<bool>? FullscreenStateChanged;
        private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
        private const uint WINEVENT_OUTOFCONTEXT = 0x0000;

        private const uint PROCESS_SET_INFORMATION = 0x0200;
        private const uint PROCESS_QUERY_INFORMATION = 0x0400;

        private const uint HIGH_PRIORITY_CLASS = 0x00000080;

        // Going fullscreen after getting focus raises no focus event, so the foreground window is also polled.
        private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);
        private static readonly TimeSpan AntiCheatCacheTime = TimeSpan.FromSeconds(3);
        private static readonly TimeSpan StopWait = TimeSpan.FromSeconds(5);

        private delegate void WinEventDelegate(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);

        private sealed class Worker
        {
            public readonly AutoResetEvent Wake = new(false);
            public volatile bool Stopping;
            public Thread? Thread;
        }

        private readonly WinEventDelegate _winEventDelegate;
        private readonly GameBoostProfile _gameBoostProfile = new();
        private IntPtr _hWinEventHook = IntPtr.Zero;
        private Worker? _worker;

        private static readonly string[] DefaultAntiCheatProcesses = ["vgc", "vgtray", "BEService", "EasyAntiCheat"];

        public bool IsActive => _hWinEventHook != IntPtr.Zero;
        public string? LastStartFailureReason { get; private set; }

        public FullscreenPriorityAgent()
        {
            _winEventDelegate = (_, _, _, _, _, _, _) => _worker?.Wake.Set();
        }

        public void Start(IntPtr windowHandle)
        {
            SystemOptimizer.Core.MutationAvailability.RequireMigrated();
            LastStartFailureReason = null;
            try
            {
                Dispose();

                if (FindRunningAntiCheat() is { } detectedAntiCheat)
                {
                    LastStartFailureReason = $"Anti-cheat process '{detectedAntiCheat}' is running; priority switching was aborted to stay anti-cheat safe.";
                    Debug.WriteLine(LastStartFailureReason);
                    return;
                }

                var worker = new Worker();
                _worker = worker;
                _hWinEventHook = SetWinEventHook(
                    EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND,
                    IntPtr.Zero, _winEventDelegate, 0, 0, WINEVENT_OUTOFCONTEXT);
                if (_hWinEventHook == IntPtr.Zero)
                {
                    _worker = null;
                    LastStartFailureReason = $"Windows SetWinEventHook failed (Win32 error {Marshal.GetLastWin32Error()}).";
                    Debug.WriteLine(LastStartFailureReason);
                    return;
                }

                worker.Thread = new Thread(() => Run(worker)) { IsBackground = true, Name = "Fullscreen priority agent" };
                // The caller's SafetyCore scope must not flow into this long-lived thread.
                worker.Thread.UnsafeStart();
            }
            catch (Exception ex)
            {
                LastStartFailureReason = $"Failed to start FullscreenPriorityAgent: {ex.Message}";
                Debug.WriteLine(LastStartFailureReason);
            }
        }

        private void Run(Worker worker)
        {
            string? antiCheat = null;
            long antiCheatCheckedAt = 0;
            string? CachedAntiCheat()
            {
                if (antiCheatCheckedAt == 0 || Stopwatch.GetElapsedTime(antiCheatCheckedAt) > AntiCheatCacheTime)
                {
                    antiCheat = FindRunningAntiCheat();
                    antiCheatCheckedAt = Stopwatch.GetTimestamp();
                }
                return antiCheat;
            }

            var tracker = new FullscreenBoostTracker(
                ForegroundFullscreen.GetProcessId,
                CachedAntiCheat,
                RaisePriority,
                (processId, priority) => SetProcessPriority(processId, priority, out _),
                () => RunProfile(_gameBoostProfile, "GameBoostProfile Apply", "Applying Game Boost Mode", _gameBoostProfile.Apply),
                () => RunProfile(_gameBoostProfile, "GameBoostProfile Revert", "Reverting Game Boost Mode", _gameBoostProfile.Revert),
                active => FullscreenStateChanged?.Invoke(active),
                message => ErrorRouter.TryExecute("FullscreenPriorityAgent", "Audit", () =>
                    SafetyCore.AuditLogger.LogAction("Fullscreen Priority Agent", RiskTier.Safe, message, "Fullscreen app", "Skipped")));

            while (!worker.Stopping)
            {
                Guard(tracker.Evaluate);
                worker.Wake.WaitOne(PollInterval);
            }
            Guard(tracker.Release);
        }

        private static void Guard(Action step)
        {
            try { step(); }
            catch (Exception ex) { Debug.WriteLine($"Fullscreen priority agent: {ex.Message}"); }
        }

        /// <summary>
        /// Puts the power plan back when the app ended in the middle of a boost. Call it before the agent starts.
        /// Returns true when a plan was restored.
        /// </summary>
        internal static bool RestoreInterruptedBoost()
        {
            var profile = new Tweaks.GameBoostProfile();
            return profile.IsApplied && RunProfile(profile, "GameBoostProfile Revert", "Restoring the power plan after an interrupted game boost", profile.Revert);
        }

        // The profile only switches the power plan and restores the previous one itself, so no restore point is made here.
        private static bool RunProfile(Tweaks.GameBoostProfile profile, string name, string details, Action action)
        {
            var result = SafetyCore.ExecuteWithSafetyResultAsync(name, RiskTier.Safe, details,
                () => { action(); return System.Threading.Tasks.Task.CompletedTask; },
                profile, requiresElevation: false, createBackup: false).GetAwaiter().GetResult();
            if (!result.Success) Debug.WriteLine($"{name} failed: {result.Error}");
            return result.Success;
        }

        internal static bool IsAntiCheatProcess(string processName, string antiCheatName) =>
            processName.Equals(antiCheatName, StringComparison.OrdinalIgnoreCase) ||
            processName.StartsWith(antiCheatName + "_", StringComparison.OrdinalIgnoreCase) ||
            processName.StartsWith(antiCheatName + ".", StringComparison.OrdinalIgnoreCase);

        internal static string? FindAntiCheat(System.Collections.Generic.IEnumerable<string> processNames, string[]? antiCheatNames = null) =>
            processNames.FirstOrDefault(p => (antiCheatNames ?? DefaultAntiCheatProcesses).Any(a => IsAntiCheatProcess(p, a)));

        private static string? FindRunningAntiCheat()
        {
            try
            {
                string[]? configured = null;
                string jsonPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "anticheat.json");
                if (File.Exists(jsonPath))
                {
                    try
                    {
                        var loaded = JsonSerializer.Deserialize<string[]>(File.ReadAllText(jsonPath));
                        if (loaded is { Length: > 0 }) configured = loaded;
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"Failed to load anticheat.json: {ex.Message}");
                    }
                }

                var processes = Process.GetProcesses();
                try { return FindAntiCheat(processes.Select(p => p.ProcessName), configured); }
                finally
                {
                    foreach (var p in processes) p.Dispose();
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error checking anti-cheat processes: {ex.Message}");
                return null;
            }
        }

        private static uint? RaisePriority(int processId) =>
            SetProcessPriority(processId, HIGH_PRIORITY_CLASS, out uint previous) ? previous : null;

        private static bool SetProcessPriority(int processId, uint priorityClass, out uint previous)
        {
            previous = 0;
            SystemOptimizer.Core.MutationAvailability.RequireMigrated();
            IntPtr hProcess = OpenProcess(PROCESS_SET_INFORMATION | PROCESS_QUERY_INFORMATION, false, (uint)processId);
            if (hProcess == IntPtr.Zero) return false;
            try
            {
                previous = GetPriorityClass(hProcess);
                return previous != 0 && SetPriorityClass(hProcess, priorityClass);
            }
            finally
            {
                CloseHandle(hProcess);
            }
        }

        public void Dispose()
        {
            if (_hWinEventHook != IntPtr.Zero)
            {
                UnhookWinEvent(_hWinEventHook);
                _hWinEventHook = IntPtr.Zero;
            }

            var worker = _worker;
            _worker = null;
            if (worker == null) return;
            worker.Stopping = true;
            worker.Wake.Set();
            if (worker.Thread?.Join(StopWait) == false)
                Debug.WriteLine("Fullscreen priority agent is still restoring the previous state.");
        }

        #region P/Invoke Signatures

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmodWinEventProc, WinEventDelegate lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint GetPriorityClass(IntPtr hProcess);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetPriorityClass(IntPtr hProcess, uint dwPriorityClass);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        #endregion
    }
}
