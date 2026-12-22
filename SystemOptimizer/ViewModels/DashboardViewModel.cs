using System;
using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using SystemOptimizer.Services;

namespace SystemOptimizer.ViewModels
{
    /// <summary>
    /// ViewModel for the Dashboard view. Owns all monitoring state (CPU, RAM, disk, network, temperature)
    /// and exposes it via INotifyPropertyChanged so the view binds without logic in code-behind.
    /// </summary>
    public sealed class DashboardViewModel : ViewModelBase, IDisposable
    {
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetSystemTimes(out FILETIME lpIdleTime, out FILETIME lpKernelTime, out FILETIME lpUserTime);

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

        [StructLayout(LayoutKind.Sequential)]
        public struct FILETIME
        {
            public uint dwLowDateTime;
            public uint dwHighDateTime;
            public ulong ToULong() => ((ulong)dwHighDateTime << 32) | dwLowDateTime;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        private const int MaxGraphPoints = 60;

        private ulong _prevIdleTime;
        private ulong _prevTotalTime;
        private bool _hasCpuBaseline;
        private long _prevNetBytes;
        private long _prevNetTickMs;
        private PerformanceCounter? _diskCounter;
        private bool _diskCounterInitAttempted;
        private DateTimeOffset _diskRetryAfter;
        private readonly object _diskGate = new();
        private int _sampling;
        private int _disposed;

        public double[] CpuHistory { get; } = new double[MaxGraphPoints];
        public double[] MemHistory { get; } = new double[MaxGraphPoints];
        public double[] DiskHistory { get; } = new double[MaxGraphPoints];
        public double[] NetHistory { get; } = new double[MaxGraphPoints];
        private int _historyCount;
        public int HistoryCount
        {
            get => _historyCount;
            private set => SetField(ref _historyCount, value);
        }

        private double _cpuUsage = double.NaN;
        public double CpuUsage
        {
            get => _cpuUsage;
            private set => SetField(ref _cpuUsage, value);
        }

        private double _ramUsedGB = double.NaN;
        public double RamUsedGB
        {
            get => _ramUsedGB;
            private set => SetField(ref _ramUsedGB, value);
        }

        private double _ramTotalGB = double.NaN;
        public double RamTotalGB
        {
            get => _ramTotalGB;
            private set => SetField(ref _ramTotalGB, value);
        }

        private double _memUsagePct = double.NaN;
        public double MemUsagePct
        {
            get => _memUsagePct;
            private set => SetField(ref _memUsagePct, value);
        }

        private double _diskUsagePct = double.NaN;
        public double DiskUsagePct
        {
            get => _diskUsagePct;
            private set => SetField(ref _diskUsagePct, value);
        }

        private double _netThroughputMbps = double.NaN;
        public double NetThroughputMbps
        {
            get => _netThroughputMbps;
            private set => SetField(ref _netThroughputMbps, value);
        }

        private double _cpuTemp = double.NaN;
        public double CpuTemp
        {
            get => _cpuTemp;
            private set => SetField(ref _cpuTemp, value);
        }

        private string _statusText = string.Empty;
        public string StatusText
        {
            get => _statusText;
            set => SetField(ref _statusText, value);
        }

        private readonly Func<Task<TelemetrySample>>? _sampleOverride;
        private TelemetrySnapshot _current = TelemetrySnapshot.Loading;
        public TelemetrySnapshot Current
        {
            get => _current;
            private set => SetField(ref _current, value);
        }

        public DashboardViewModel(Func<Task<TelemetrySample>>? sampleOverride = null)
        {
            _sampleOverride = sampleOverride;
            if (sampleOverride == null && GetSystemTimes(out FILETIME idle, out FILETIME kernel, out FILETIME user))
            {
                _prevIdleTime = idle.ToULong();
                _prevTotalTime = kernel.ToULong() + user.ToULong();
                _hasCpuBaseline = true;
            }

            _prevNetBytes = sampleOverride == null ? ReadTotalNetworkBytes() : -1;
            _prevNetTickMs = Environment.TickCount64;

        }

        /// <summary>
        /// Called once per timer tick from the view. Samples CPU, RAM, Disk, Network, and thermal data off the UI thread.
        /// </summary>
        public async Task SampleAsync()
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            if (Interlocked.CompareExchange(ref _sampling, 1, 0) != 0) return;
            try
            {
                TelemetrySample sample;
                try
                {
                    sample = _sampleOverride != null ? await _sampleOverride() : await ReadNativeSampleAsync();
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"DashboardViewModel.SampleAsync error: {ex}");
                    sample = new(double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN);
                }

                if (Volatile.Read(ref _disposed) != 0) return;

                DateTimeOffset observedAt = DateTimeOffset.UtcNow;
                Current = TelemetrySnapshot.FromSample(sample, observedAt);
                CpuUsage = Current.Cpu.Value ?? double.NaN;
                RamUsedGB = Current.RamUsedGb;
                RamTotalGB = Current.RamTotalGb;
                MemUsagePct = Current.Memory.Value ?? double.NaN;
                DiskUsagePct = Current.Disk.Value ?? double.NaN;
                NetThroughputMbps = Current.Network.Value ?? double.NaN;
                CpuTemp = Current.Temperature.Value ?? double.NaN;

                if (HistoryCount < MaxGraphPoints)
                {
                    int idx = HistoryCount;
                    CpuHistory[idx] = CpuUsage;
                    MemHistory[idx] = MemUsagePct;
                    DiskHistory[idx] = DiskUsagePct;
                    NetHistory[idx] = NetThroughputMbps;
                    HistoryCount = idx + 1;
                }
                else
                {
                    Array.Copy(CpuHistory, 1, CpuHistory, 0, MaxGraphPoints - 1);
                    CpuHistory[MaxGraphPoints - 1] = CpuUsage;

                    Array.Copy(MemHistory, 1, MemHistory, 0, MaxGraphPoints - 1);
                    MemHistory[MaxGraphPoints - 1] = MemUsagePct;

                    Array.Copy(DiskHistory, 1, DiskHistory, 0, MaxGraphPoints - 1);
                    DiskHistory[MaxGraphPoints - 1] = DiskUsagePct;

                    Array.Copy(NetHistory, 1, NetHistory, 0, MaxGraphPoints - 1);
                    NetHistory[MaxGraphPoints - 1] = NetThroughputMbps;


                    OnPropertyChanged(nameof(HistoryCount));
                }
            }
            finally
            {
                Volatile.Write(ref _sampling, 0);
            }
        }

        private async Task<TelemetrySample> ReadNativeSampleAsync()
        {
            var values = await Task.Run(() =>
            {
                double cpu = SampleCpu();
                var memory = SampleRam();
                return (cpu, memory.usedGb, memory.totalGb, disk: SampleDisk(), network: SampleNetwork());
            });
            return new(values.cpu, values.usedGb, values.totalGb, values.disk, values.network,
                await HardwareService.GetCpuTemperatureAsync());
        }

        private double SampleCpu()
        {
            double cpuUsage = double.NaN;
            if (GetSystemTimes(out FILETIME idle, out FILETIME kernel, out FILETIME user))
            {
                ulong currentIdle = idle.ToULong();
                ulong currentTotal = kernel.ToULong() + user.ToULong();

                if (!_hasCpuBaseline || currentTotal < _prevTotalTime || currentIdle < _prevIdleTime)
                {
                    _prevIdleTime = currentIdle;
                    _prevTotalTime = currentTotal;
                    _hasCpuBaseline = true;
                    return double.NaN;
                }

                ulong idleDiff = currentIdle - _prevIdleTime;
                ulong totalDiff = currentTotal - _prevTotalTime;

                if (totalDiff > 0)
                {
                    cpuUsage = (1.0 - ((double)idleDiff / totalDiff)) * 100.0;
                }

                _prevIdleTime = currentIdle;
                _prevTotalTime = currentTotal;
                cpuUsage = Math.Clamp(cpuUsage, 0, 100);
            }
            else { _hasCpuBaseline = false; }
            return cpuUsage;
        }

        private static (double usedGb, double totalGb, double memPct) SampleRam()
        {
            var memStatus = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (GlobalMemoryStatusEx(ref memStatus) && memStatus.ullTotalPhys > 0 && memStatus.ullAvailPhys <= memStatus.ullTotalPhys)
            {
                double totalGb = memStatus.ullTotalPhys / (1024.0 * 1024.0 * 1024.0);
                double availGb = memStatus.ullAvailPhys / (1024.0 * 1024.0 * 1024.0);
                double usedGb = Math.Max(0, totalGb - availGb);
                double pct = Math.Clamp((usedGb / totalGb) * 100.0, 0, 100);
                return (usedGb, totalGb, pct);
            }

            return (double.NaN, double.NaN, double.NaN);
        }

        private double SampleDisk()
        {
            lock (_diskGate)
            {
                if (Volatile.Read(ref _disposed) != 0) return double.NaN;
                return SampleDiskCore();
            }
        }

        private double SampleDiskCore()
        {
            if (_diskCounter == null && DateTimeOffset.UtcNow >= _diskRetryAfter) _diskCounterInitAttempted = false;
            if (!_diskCounterInitAttempted)
            {
                _diskCounterInitAttempted = true;
                try
                {
                    // "% Disk Time" counts queued requests, so it passes 100 long before the disk is saturated.
                    _diskCounter = new PerformanceCounter("PhysicalDisk", "% Idle Time", "_Total", true);
                    _ = _diskCounter.NextValue();
                    return double.NaN; // The first counter read establishes a baseline.
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Disk PerformanceCounter init failed: {ex.Message}");
                    _diskCounter?.Dispose();
                    _diskCounter = null;
                    _diskRetryAfter = DateTimeOffset.UtcNow.AddSeconds(15);
                }
            }

            if (_diskCounter != null)
            {
                try
                {
                    return Math.Clamp(100.0 - _diskCounter.NextValue(), 0.0, 100.0);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Disk PerformanceCounter read failed: {ex.Message}");
                    _diskCounter.Dispose();
                    _diskCounter = null;
                    _diskRetryAfter = DateTimeOffset.UtcNow.AddSeconds(15);
                    return double.NaN;
                }
            }
            return double.NaN;
        }

        private double SampleNetwork()
        {
            long nowMs = Environment.TickCount64;
            long currentBytes = ReadTotalNetworkBytes();
            long elapsedMs = nowMs - _prevNetTickMs;
            double mbps = double.NaN;

            if (elapsedMs > 0 && currentBytes >= 0 && _prevNetBytes >= 0 && currentBytes >= _prevNetBytes)
            {
                long deltaBytes = currentBytes - _prevNetBytes;
                mbps = (deltaBytes * 8.0) / ((elapsedMs / 1000.0) * 1_000_000.0);
            }

            _prevNetBytes = currentBytes;
            _prevNetTickMs = nowMs;
            return Math.Max(0.0, mbps);
        }

        private static long ReadTotalNetworkBytes()
        {
            long physicalTotal = 0, allTotal = 0;
            bool foundPhysical = false, foundAny = false;
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up ||
                        ni.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                        ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
                    {
                        continue;
                    }
                    try
                    {
                        var stats = ni.GetIPStatistics();
                        long bytes = stats.BytesReceived + stats.BytesSent;
                        foundAny = true;
                        allTotal += bytes;
                        if (IsVirtualAdapter(ni.Description)) continue;
                        foundPhysical = true;
                        physicalTotal += bytes;
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"Network adapter stats skipped ({ni.Name}): {ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"NetworkInterface enumeration failed: {ex.Message}");
                return -1;
            }
            return foundPhysical ? physicalTotal : foundAny ? allTotal : -1;
        }

        // VPN and virtual switch traffic also crosses a physical adapter, so counting both would double it.
        internal static bool IsVirtualAdapter(string? description)
        {
            string text = description ?? "";
            foreach (string marker in VirtualAdapterMarkers)
                if (text.Contains(marker, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static readonly string[] VirtualAdapterMarkers =
            ["Virtual", "TAP-", "Wintun", "WireGuard", "Tunnel", "VPN", "Miniport", "Tailscale", "ZeroTier"];

        public void Dispose()
        {
            Volatile.Write(ref _disposed, 1);
            lock (_diskGate)
            {
                _diskCounter?.Dispose();
                _diskCounter = null;
            }
        }
    }
}
