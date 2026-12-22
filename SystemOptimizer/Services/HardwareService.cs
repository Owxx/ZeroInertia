using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using SystemOptimizer.Core;

namespace SystemOptimizer.Services
{
    /// <param name="Failed">Files that are still there, usually because an open app is using them.</param>
    public sealed record ShaderCachePurgeResult(SafetyExecutionResult Execution, int Deleted, long BytesFreed, int Failed)
    {
        public string Message
        {
            get
            {
                if (!Execution.Success) return Execution.Error ?? "The shader caches were not cleared.";
                if (Deleted == 0) return "No shader cache files were found.";
                string freed = BytesFreed >= 1L << 30 ? $"{BytesFreed / (double)(1L << 30):F1} GB" : $"{BytesFreed / (double)(1L << 20):F0} MB";
                return $"Deleted {Deleted} shader cache file(s), {freed}." + (Failed > 0 ? $" {Failed} in use were skipped." : "");
            }
        }
    }

    public enum DriveHealthStatus { Healthy, Unknown, Warning, Unhealthy }

    /// <param name="WearPercent">Used-up endurance of an SSD, or null when the drive does not report it.</param>
    public sealed record DriveHealth(string DeviceId, string Name, DriveHealthStatus Status, int? WearPercent);

    public sealed record DriveHealthReport(IReadOnlyList<DriveHealth> Drives, string? Error = null)
    {
        /// <summary>The worst status of all drives. Unknown when no drive could be read.</summary>
        public DriveHealthStatus Overall => Drives.Count == 0 ? DriveHealthStatus.Unknown : Drives.Max(d => d.Status);

        public string Summary
        {
            get
            {
                if (Drives.Count == 0) return Error ?? "Windows reported no physical drives.";
                string count = Drives.Count == 1 ? "1 drive" : $"{Drives.Count} drives";
                int affected = Drives.Count(d => d.Status == Overall);
                return Overall switch
                {
                    DriveHealthStatus.Healthy => $"{count} healthy",
                    DriveHealthStatus.Unknown => $"Health unknown for {affected} of {count}",
                    DriveHealthStatus.Warning => $"Warning on {affected} of {count}",
                    _ => $"Failing: {affected} of {count}. Back up your files now."
                };
            }
        }

        public string Details => string.Join("\n\n", Drives
            .Select(d => $"Disk #{d.DeviceId}: {d.Name}\n  Health: {d.Status} | Wear: {(d.WearPercent is { } wear ? $"{wear}%" : "not reported")}")
            .Prepend(Summary));
    }

    public static class HardwareService
    {
        private static readonly object _wmiLock = new();
        private static dynamic? _wmiLocator;
        private static dynamic? _wmiServiceCimv2;
        private static dynamic? _wmiServiceStorage;

        private static void EnsureWmi(ref dynamic? service, string namespacePath)
        {
            if (_wmiLocator == null)
            {
                Type? t = Type.GetTypeFromProgID("WbemScripting.SWbemLocator");
                if (t != null) _wmiLocator = Activator.CreateInstance(t);
            }
            if (service == null && _wmiLocator != null)
            {
                service = _wmiLocator!.ConnectServer(".", namespacePath);
            }
        }

        public static Task<SafetyExecutionResult> TrimSsdWithResultAsync(CancellationToken cancellationToken = default)
        {
            SystemOptimizer.Core.MutationAvailability.RequireMigrated();
            return SafetyCore.ExecuteWithSafetyResultAsync("Trim SSD", RiskTier.Safe, "Send TRIM to the Windows drive (defrag /L)", async () =>
            {
                string sysDrive = Path.GetPathRoot(Environment.SystemDirectory)?.TrimEnd('\\') ?? "C:";
                var processInfo = new ProcessStartInfo("defrag.exe")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false
                };
                foreach (string argument in BuildTrimArguments(sysDrive)) processInfo.ArgumentList.Add(argument);
                using var process = Process.Start(processInfo);
                if (process == null)
                    throw new InvalidOperationException("Failed to start defrag.exe.");

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(TimeSpan.FromMinutes(10));
                try
                {
                    await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    try
                    {
                        if (!process.HasExited)
                            process.Kill(entireProcessTree: true);
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"defrag.exe kill error: {ex.Message}");
                    }
                    if (cancellationToken.IsCancellationRequested)
                        throw;
                    throw new TimeoutException("TRIM did not finish within 10 minutes and was stopped.");
                }

                if (process.ExitCode != 0)
                    throw new InvalidOperationException($"Windows could not TRIM {sysDrive} (defrag exit code {process.ExitCode}). The drive may not support TRIM, for example if it is a hard disk.");
            });
        }

        // Retrim only. /O would pick "the proper optimization" and start a full defrag on a hard disk.
        internal static string[] BuildTrimArguments(string drive) => [drive, "/L"];

        public static async Task<ShaderCachePurgeResult> PurgeShaderCachesAsync()
        {
            SystemOptimizer.Core.MutationAvailability.RequireMigrated();
            var counts = (Deleted: 0, BytesFreed: 0L, Failed: 0);
            var execution = await SafetyCore.ExecuteWithSafetyResultAsync("Clean GPU Shader Cache", RiskTier.Advanced,
                "Delete the DirectX, NVIDIA, AMD and Intel shader caches. Games build them again, so the first launch can stutter or take longer.",
                async () =>
                {
                    counts = await Task.Run(() => DeleteCacheFiles(GetShaderCacheFolders())).ConfigureAwait(false);
                    if (counts.Deleted == 0 && counts.Failed > 0)
                        throw new IOException($"All {counts.Failed} shader cache files are in use. Close games and browsers, then try again.");
                }).ConfigureAwait(false);
            return new(execution, counts.Deleted, counts.BytesFreed, counts.Failed);
        }

        private static IEnumerable<string> GetShaderCacheFolders()
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string localLow = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "LocalLow");
            string[] relative =
            [
                @"D3DSCache",
                @"NVIDIA\DXCache", @"NVIDIA\GLCache", @"NVIDIA\PerDriverVersion\DXCache",
                @"AMD\DxCache", @"AMD\DxcCache", @"AMD\Dx9Cache", @"AMD\VkCache", @"AMD\GLCache", @"AMD\OglCache",
                @"Intel\ShaderCache"
            ];
            foreach (string folder in relative)
            {
                yield return Path.Combine(local, folder);
                yield return Path.Combine(localLow, folder);
            }
        }

        /// <summary>Deletes the files below each folder but keeps the folders. Links are never followed.</summary>
        internal static (int Deleted, long BytesFreed, int Failed) DeleteCacheFiles(IEnumerable<string> folders)
        {
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            };
            int deleted = 0, failed = 0;
            long bytes = 0;
            foreach (string folder in folders)
            {
                var root = new DirectoryInfo(folder);
                if (!root.Exists || (root.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                foreach (var file in root.EnumerateFiles("*", options))
                {
                    try
                    {
                        long size = file.Length;
                        file.Delete();
                        deleted++;
                        bytes += size;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        failed++;
                        Debug.WriteLine($"Shader cache file skipped ({file.FullName}): {ex.Message}");
                    }
                }
            }
            return (deleted, bytes, failed);
        }

        public static Task<int?> GetDisplayRefreshRateAsync(Func<int?>? readCurrentRate = null)
        {
            return Task.Run(() =>
            {
                try
                {
                    int? rate = (readCurrentRate ?? DisplayRefreshReader.ReadCurrentPrimaryRate)();
                    return rate > 1 ? rate : null;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Display refresh rate unavailable: {ex.Message}");
                    return null;
                }
            });
        }

        private static readonly object _thermalLock = new();
        private static readonly ThermalZoneSelector _thermalZones = new();
        private static PdhQuery? _thermalQuery;
        private static IntPtr _thermalCounter;

        /// <summary>
        /// Temperature of the hottest working ACPI thermal zone, in °C, or NaN. This is a motherboard zone near the CPU,
        /// not the CPU package sensor. The counter also works without administrator rights.
        /// </summary>
        public static Task<double> GetCpuTemperatureAsync() => Task.Run(() =>
        {
            lock (_thermalLock)
            {
                if (_thermalQuery == null)
                {
                    _thermalQuery = new PdhQuery();
                    _thermalCounter = _thermalQuery.Add(@"\Thermal Zone Information(*)\High Precision Temperature");
                }
                return _thermalQuery.Collect() ? _thermalZones.Select(PdhQuery.ReadAll(_thermalCounter)) : double.NaN;
            }
        });

        public static async Task<(bool isEnabled, string message)> CheckXmpStatusAsync()
        {
            return await Task.Run(() =>
            {
                lock (_wmiLock)
                {
                    try
                    {
                        EnsureWmi(ref _wmiServiceCimv2, @"root\cimv2");
                        if (_wmiServiceCimv2 != null)
                        {
                            dynamic result = _wmiServiceCimv2.ExecQuery("SELECT ConfiguredClockSpeed, Speed FROM Win32_PhysicalMemory");
                            uint maxConfigured = 0;
                            uint maxRated = 0;
                            foreach (dynamic obj in result)
                            {
                                try { maxConfigured = Math.Max(maxConfigured, Convert.ToUInt32(obj.ConfiguredClockSpeed)); }
                                catch (Exception ex) { Debug.WriteLine($"ConfiguredClockSpeed read skipped: {ex.Message}"); }
                                try { maxRated = Math.Max(maxRated, Convert.ToUInt32(obj.Speed)); }
                                catch (Exception ex) { Debug.WriteLine($"Memory Speed read skipped: {ex.Message}"); }
                            }

                            uint effectiveSpeed = maxConfigured > 0 ? maxConfigured : maxRated;
                            if (effectiveSpeed > 0)
                            {
                                return (false, $"Configured memory speed: {effectiveSpeed} MT/s. Active XMP/EXPO mode is not verified by this reading.");
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"Failed to check XMP status: {ex.Message}");
                    }
                    return (false, "Unable to query DIMM clock speed via WMI.");
                }
            });
        }

        public static async Task<DriveHealthReport> GetDriveHealthAsync()
        {
            return await Task.Run(() =>
            {
                lock (_wmiLock)
                {
                    try
                    {
                        EnsureWmi(ref _wmiServiceStorage, @"root\Microsoft\Windows\Storage");
                        if (_wmiServiceStorage != null)
                        {
                            var wearById = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                            try
                            {
                                dynamic reliability = _wmiServiceStorage.ExecQuery("SELECT DeviceId, Wear FROM MSFT_StorageReliabilityCounter");
                                foreach (dynamic rel in reliability)
                                {
                                    string? rId = rel.DeviceId?.ToString();
                                    object? rWear = rel.Wear;
                                    if (!string.IsNullOrEmpty(rId) && rWear != null)
                                        wearById[rId] = Convert.ToInt32(rWear);
                                }
                            }
                            catch (Exception ex)
                            {
                                Debug.WriteLine($"MSFT_StorageReliabilityCounter query skipped: {ex.Message}");
                            }

                            var drives = new List<DriveHealth>();
                            dynamic result = _wmiServiceStorage.ExecQuery("SELECT DeviceId, FriendlyName, HealthStatus FROM MSFT_PhysicalDisk");
                            foreach (dynamic obj in result)
                            {
                                string deviceId = obj.DeviceId?.ToString() ?? "0";
                                string name = "";
                                try { name = obj.FriendlyName?.ToString() ?? ""; }
                                catch (Exception ex) { Debug.WriteLine($"PhysicalDisk name skipped: {ex.Message}"); }
                                string? healthCode = obj.HealthStatus?.ToString();
                                drives.Add(new(deviceId, name, ParseHealthStatus(healthCode),
                                    wearById.TryGetValue(deviceId, out int wear) ? wear : null));
                            }
                            return new DriveHealthReport(drives);
                        }
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"Failed to get drive health: {ex.Message}");
                    }
                    return new DriveHealthReport([], "Windows did not return drive health information.");
                }
            });
        }

        internal static DriveHealthStatus ParseHealthStatus(string? msftPhysicalDiskCode) => msftPhysicalDiskCode switch
        {
            "0" => DriveHealthStatus.Healthy,
            "1" => DriveHealthStatus.Warning,
            "2" => DriveHealthStatus.Unhealthy,
            _ => DriveHealthStatus.Unknown
        };
    }

    /// <summary>
    /// Picks a believable temperature from ACPI thermal zones. Many boards expose placeholder zones with a fixed value,
    /// so a zone counts only after its reading has changed at least once.
    /// </summary>
    internal sealed class ThermalZoneSelector
    {
        private readonly Dictionary<string, (double First, bool Changed)> _zones = new(StringComparer.OrdinalIgnoreCase);

        /// <param name="zones">Zone names with temperatures in tenths of a kelvin.</param>
        /// <returns>The hottest working zone in °C, or NaN.</returns>
        public double Select(IEnumerable<(string Zone, double DeciKelvin)> zones)
        {
            double hottest = double.NaN;
            foreach (var (zone, deciKelvin) in zones)
            {
                double celsius = (deciKelvin / 10.0) - 273.15;
                if (celsius is <= 0 or >= 125) continue;
                if (!_zones.TryGetValue(zone, out var seen)) seen = (deciKelvin, false);
                _zones[zone] = seen = (seen.First, seen.Changed || seen.First != deciKelvin);
                if (seen.Changed && !(celsius <= hottest)) hottest = celsius;
            }
            return hottest;
        }
    }
}
