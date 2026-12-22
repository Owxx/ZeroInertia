using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using SystemOptimizer.Services;

namespace SystemOptimizer.Core.Tweaks
{
    public class HostsBlockTweak : ITweakAction
    {
        private readonly string _hostsPath;

        public HostsBlockTweak() : this(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"drivers\etc\hosts")) { }
        internal HostsBlockTweak(string hostsPath) => _hostsPath = hostsPath;

        public string Name => "Hosts-File Telemetry Block";
        public string Description => "Block telemetry.microsoft.com by pointing it to this PC in the hosts file. Other telemetry addresses are not affected.";
        public bool IsSecuritySensitive => true;
        public RiskTier RiskLevel => RiskTier.Safe;

        public bool IsApplied => ErrorRouter.TryExecute("HostsBlockTweak", "IsApplied",
            () => File.Exists(_hostsPath) && HostsFileEdit.HasEntry(HostsFileEdit.Read(_hostsPath)), false);

        public bool HasRecordedState => ErrorRouter.TryExecute("HostsBlockTweak", "HasRecordedState",
            () => File.Exists(_hostsPath) && HostsFileEdit.HasOwnBlock(HostsFileEdit.Read(_hostsPath)), false);

        public IEnumerable<string> GetModifiedRegistryKeys() => Array.Empty<string>();
        public IEnumerable<string> GetModifiedServices() => Array.Empty<string>();
        public IEnumerable<string> GetModifiedFiles() => new[] { _hostsPath };
        public IEnumerable<string> GetExecutedCommands() => Array.Empty<string>();

        public void Apply()
        {
            MutationAvailability.RequireMigrated();
            if (!File.Exists(_hostsPath))
                throw new FileNotFoundException("The Windows hosts file was not found.", _hostsPath);
            string original = HostsFileEdit.Read(_hostsPath);
            HostsFileEdit.Write(_hostsPath, original, HostsFileEdit.Add(original));
        }

        public void Revert()
        {
            MutationAvailability.RequireMigrated();
            if (!File.Exists(_hostsPath)) return;
            string original = HostsFileEdit.Read(_hostsPath);
            HostsFileEdit.Write(_hostsPath, original, HostsFileEdit.Remove(original));
        }
    }

    public class AppThrottlerTweak : ITweakAction
    {
        private const int ProcessPowerThrottling = 4;
        private const uint ProcessPowerThrottlingCurrentVersion = 1;
        private const uint ProcessPowerThrottlingExecutionSpeed = 0x1;
        private const uint ProcessSetInformation = 0x0200;

        internal static readonly HashSet<string> SafeBackgroundTargets = new(StringComparer.OrdinalIgnoreCase)
        {
            "OneDrive",
            "SearchIndexer",
            "Teams",
            "ms-teams",
            "Spotify",
            "Discord",
            "WhatsApp",
            "PhoneExperienceHost",
            "Widgets",
            "WidgetService",
            "msedgewebview2",
            "CCXProcess",
            "EpicWebHelper",
            "SteamWebHelper",
            "Slack",
            "Dropbox"
        };

        private static readonly ConcurrentDictionary<int, DateTime> ThrottledProcesses = new();
        private static volatile bool _ecoModeApplied;

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessPowerThrottlingState
        {
            public uint Version;
            public uint ControlMask;
            public uint StateMask;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetProcessInformation(
            IntPtr hProcess,
            int processInformationClass,
            ref ProcessPowerThrottlingState processInformation,
            int processInformationSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        public string Name => "Background App Throttler";
        public string Description => "Turn on Windows Efficiency Mode for background apps that are running now, such as OneDrive, Teams, Discord and Spotify. It lasts until those apps restart.";
        public bool IsSecuritySensitive => true;
        public RiskTier RiskLevel => RiskTier.Safe;
        public bool IsApplied => _ecoModeApplied;
        public bool HasRecordedState => _ecoModeApplied;

        public IEnumerable<string> GetModifiedRegistryKeys() => Array.Empty<string>();
        public IEnumerable<string> GetModifiedServices() => Array.Empty<string>();
        public IEnumerable<string> GetModifiedFiles() => Array.Empty<string>();
        public IEnumerable<string> GetExecutedCommands() => new[] { "Win32 SetProcessInformation(ProcessPowerThrottling)" };

        public void Apply()
        {
            MutationAvailability.RequireMigrated();

            int selfPid = Environment.ProcessId;
            int foregroundPid = GetForegroundProcessId();
            int appliedCount = 0;

            foreach (var proc in Process.GetProcesses())
            {
                using (proc)
                {
                    try
                    {
                        if (proc.Id <= 4 || proc.Id == selfPid || proc.Id == foregroundPid)
                            continue;
                        if (!SafeBackgroundTargets.Contains(proc.ProcessName))
                            continue;

                        DateTime startTimeUtc = proc.StartTime.ToUniversalTime();
                        if (TrySetEcoQoS(proc.Id, enableEcoQoS: true))
                        {
                            ThrottledProcesses[proc.Id] = startTimeUtc;
                            appliedCount++;
                        }
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"AppThrottlerTweak.Apply skipped process: {ex.Message}");
                    }
                }
            }

            _ecoModeApplied = true;
            Debug.WriteLine($"AppThrottlerTweak.Apply: EcoQoS applied to {appliedCount} background process(es).");
        }

        public void Revert()
        {
            MutationAvailability.RequireMigrated();

            int revertedCount = 0;
            foreach (var entry in ThrottledProcesses.ToArray())
            {
                try
                {
                    using var proc = Process.GetProcessById(entry.Key);
                    if (proc.StartTime.ToUniversalTime() == entry.Value)
                    {
                        if (TrySetEcoQoS(entry.Key, enableEcoQoS: false))
                            revertedCount++;
                    }
                }
                catch (ArgumentException)
                {
                    // Process already exited.
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"AppThrottlerTweak.Revert skipped PID {entry.Key}: {ex.Message}");
                }
                finally
                {
                    ThrottledProcesses.TryRemove(entry.Key, out _);
                }
            }

            _ecoModeApplied = false;
            Debug.WriteLine($"AppThrottlerTweak.Revert: Restored OS-managed QoS for {revertedCount} background process(es).");
        }

        private static int GetForegroundProcessId()
        {
            IntPtr hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return -1;
            _ = GetWindowThreadProcessId(hwnd, out uint pid);
            return (int)pid;
        }

        private static bool TrySetEcoQoS(int pid, bool enableEcoQoS)
        {
            IntPtr handle = OpenProcess(ProcessSetInformation, false, pid);
            if (handle == IntPtr.Zero)
                return false;

            try
            {
                var state = new ProcessPowerThrottlingState
                {
                    Version = ProcessPowerThrottlingCurrentVersion,
                    ControlMask = enableEcoQoS ? ProcessPowerThrottlingExecutionSpeed : 0u,
                    StateMask = enableEcoQoS ? ProcessPowerThrottlingExecutionSpeed : 0u
                };

                return SetProcessInformation(
                    handle,
                    ProcessPowerThrottling,
                    ref state,
                    Marshal.SizeOf<ProcessPowerThrottlingState>());
            }
            finally
            {
                CloseHandle(handle);
            }
        }
    }
}
