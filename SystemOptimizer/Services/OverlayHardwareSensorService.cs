using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace SystemOptimizer.Services;

public sealed record OverlayHardwareSnapshot(
    double? GpuTempC,
    double? GpuLoadPct,
    double? GpuClockMhz,
    double? GpuPowerW,
    double? VramUsedMb,
    double? VramTotalMb,
    double? CpuClockMhz,
    double? CpuPowerW,
    string SourceSummary,
    DateTimeOffset ObservedAt)
{
    public static OverlayHardwareSnapshot Empty { get; } =
        new(null, null, null, null, null, null, null, null, "Hardware sensors initializing…", DateTimeOffset.MinValue);
}

/// <summary>
/// Zero-dependency native hardware telemetry sampler for the overlay HUD.
/// Reads the average CPU clock and, where Windows exposes it, CPU package power from performance counters,
/// NVIDIA GPU telemetry via direct native nvml.dll P/Invoke (falling back to bounded nvidia-smi), and WDDM
/// GPU Engine / Adapter Memory counters on non-NVIDIA adapters. A missing reading is null, never a substitute.
/// </summary>
public sealed class OverlayHardwareSensorService : IDisposable
{
    private const int ProcessorInformationLevel = 11;
    private const uint StatusSuccess = 0;
    private const long FailureBackoffMs = 60_000;
    private const int NvidiaTimeoutMs = 2_500;

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlUtilization
    {
        public uint Gpu;
        public uint Memory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlMemory
    {
        public ulong Total;
        public ulong Free;
        public ulong Used;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvmlInitV2Delegate();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvmlShutdownDelegate();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvmlDeviceGetHandleByIndexDelegate(uint index, out IntPtr device);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvmlDeviceGetTemperatureDelegate(IntPtr device, uint sensorType, out uint temp);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvmlDeviceGetUtilizationRatesDelegate(IntPtr device, out NvmlUtilization utilization);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvmlDeviceGetClockInfoDelegate(IntPtr device, uint clockType, out uint clockMhz);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvmlDeviceGetPowerUsageDelegate(IntPtr device, out uint powerMw);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvmlDeviceGetMemoryInfoDelegate(IntPtr device, out NvmlMemory memory);

    private sealed class NvmlSession : IDisposable
    {
        private readonly IntPtr _lib;
        private readonly IntPtr _device;
        private readonly NvmlShutdownDelegate? _shutdown;
        private readonly NvmlDeviceGetTemperatureDelegate? _getTemp;
        private readonly NvmlDeviceGetUtilizationRatesDelegate? _getUtil;
        private readonly NvmlDeviceGetClockInfoDelegate? _getClock;
        private readonly NvmlDeviceGetPowerUsageDelegate? _getPower;
        private readonly NvmlDeviceGetMemoryInfoDelegate? _getMemory;
        private bool _disposed;

        private NvmlSession(
            IntPtr lib,
            IntPtr device,
            NvmlShutdownDelegate? shutdown,
            NvmlDeviceGetTemperatureDelegate? getTemp,
            NvmlDeviceGetUtilizationRatesDelegate? getUtil,
            NvmlDeviceGetClockInfoDelegate? getClock,
            NvmlDeviceGetPowerUsageDelegate? getPower,
            NvmlDeviceGetMemoryInfoDelegate? getMemory)
        {
            _lib = lib;
            _device = device;
            _shutdown = shutdown;
            _getTemp = getTemp;
            _getUtil = getUtil;
            _getClock = getClock;
            _getPower = getPower;
            _getMemory = getMemory;
        }

        public static NvmlSession? TryCreate()
        {
            string[] candidates =
            [
                "nvml.dll",
                System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NVIDIA Corporation", "NVSMI", "nvml.dll")
            ];

            IntPtr lib = IntPtr.Zero;
            foreach (string candidate in candidates)
            {
                if (NativeLibrary.TryLoad(candidate, out lib))
                    break;
            }
            if (lib == IntPtr.Zero) return null;

            bool initialized = false;
            NvmlShutdownDelegate? shutdown = null;
            try
            {
                var init = Resolve<NvmlInitV2Delegate>(lib, "nvmlInit_v2") ?? Resolve<NvmlInitV2Delegate>(lib, "nvmlInit");
                shutdown = Resolve<NvmlShutdownDelegate>(lib, "nvmlShutdown");
                var getHandle = Resolve<NvmlDeviceGetHandleByIndexDelegate>(lib, "nvmlDeviceGetHandleByIndex_v2")
                                ?? Resolve<NvmlDeviceGetHandleByIndexDelegate>(lib, "nvmlDeviceGetHandleByIndex");

                if (init == null || getHandle == null || init() != 0)
                {
                    NativeLibrary.Free(lib);
                    return null;
                }
                initialized = true;

                if (getHandle(0, out IntPtr device) != 0 || device == IntPtr.Zero)
                {
                    try { shutdown?.Invoke(); } catch (Exception ex) { Debug.WriteLine($"NVML shutdown notice: {ex.Message}"); }
                    NativeLibrary.Free(lib);
                    return null;
                }

                return new NvmlSession(
                    lib,
                    device,
                    shutdown,
                    Resolve<NvmlDeviceGetTemperatureDelegate>(lib, "nvmlDeviceGetTemperature"),
                    Resolve<NvmlDeviceGetUtilizationRatesDelegate>(lib, "nvmlDeviceGetUtilizationRates"),
                    Resolve<NvmlDeviceGetClockInfoDelegate>(lib, "nvmlDeviceGetClockInfo"),
                    Resolve<NvmlDeviceGetPowerUsageDelegate>(lib, "nvmlDeviceGetPowerUsage"),
                    Resolve<NvmlDeviceGetMemoryInfoDelegate>(lib, "nvmlDeviceGetMemoryInfo"));
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"NVML init unavailable: {ex.Message}");
                if (initialized)
                {
                    try { shutdown?.Invoke(); } catch (Exception sEx) { Debug.WriteLine($"NVML shutdown error: {sEx.Message}"); }
                }
                NativeLibrary.Free(lib);
                return null;
            }
        }

        private static T? Resolve<T>(IntPtr lib, string export) where T : Delegate
            => NativeLibrary.TryGetExport(lib, export, out IntPtr addr)
                ? Marshal.GetDelegateForFunctionPointer<T>(addr)
                : null;

        public OverlayHardwareSnapshot? ReadSnapshot(DateTimeOffset now)
        {
            if (_disposed) return null;
            try
            {
                double? tempC = _getTemp != null && _getTemp(_device, 0, out uint t) == 0 ? t : null;
                double? loadPct = _getUtil != null && _getUtil(_device, out NvmlUtilization u) == 0 ? Math.Clamp((double)u.Gpu, 0.0, 100.0) : null;
                double? clockMhz = _getClock != null && _getClock(_device, 0, out uint c) == 0 ? c : null;
                double? powerW = _getPower != null && _getPower(_device, out uint mw) == 0 ? mw / 1000.0 : null;
                double? vramUsedMb = null;
                double? vramTotalMb = null;
                if (_getMemory != null && _getMemory(_device, out NvmlMemory m) == 0 && m.Total > 0)
                {
                    vramUsedMb = m.Used / (1024.0 * 1024.0);
                    vramTotalMb = m.Total / (1024.0 * 1024.0);
                }

                if (!tempC.HasValue && !loadPct.HasValue && !clockMhz.HasValue && !powerW.HasValue && !vramUsedMb.HasValue)
                    return null;

                return new OverlayHardwareSnapshot(
                    GpuTempC: tempC,
                    GpuLoadPct: loadPct,
                    GpuClockMhz: clockMhz,
                    GpuPowerW: powerW,
                    VramUsedMb: vramUsedMb,
                    VramTotalMb: vramTotalMb,
                    CpuClockMhz: null,
                    CpuPowerW: null,
                    SourceSummary: "NVIDIA NVML",
                    ObservedAt: now);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"NVML read failed: {ex.Message}");
                return null;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _shutdown?.Invoke(); } catch (Exception ex) { Debug.WriteLine($"NVML dispose shutdown notice: {ex.Message}"); }
            try { NativeLibrary.Free(_lib); } catch (Exception ex) { Debug.WriteLine($"NVML library free notice: {ex.Message}"); }
        }
    }

    [DllImport("powrprof.dll", SetLastError = false)]
    private static extern uint CallNtPowerInformation(
        int InformationLevel,
        IntPtr InputBuffer,
        uint InputBufferLength,
        IntPtr OutputBuffer,
        uint OutputBufferLength);

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESSOR_POWER_INFORMATION
    {
        public uint Number;
        public uint MaxMhz;
        public uint CurrentMhz;
        public uint MhzLimit;
        public uint MaxIdleState;
        public uint CurrentIdleState;
    }

    private readonly object _counterLock = new();
    private PdhQuery? _cpuQuery;
    private IntPtr _cpuActualFrequency;
    private IntPtr _cpuPerformance;
    private IntPtr _energyMeterPower;
    private PdhQuery? _gpuQuery;
    private IntPtr _gpuEngineLoad;
    private IntPtr _gpuDedicatedMemory;
    private NvmlSession? _nvmlSession;
    private bool _nvmlProbed;

    private long _nvidiaBackoffUntilTick;
    private int _sampling;
    private int _disposed;
    private OverlayHardwareSnapshot _lastSnapshot = OverlayHardwareSnapshot.Empty;

    public OverlayHardwareSnapshot LastSnapshot => Volatile.Read(ref _lastSnapshot);

    public async Task<OverlayHardwareSnapshot> SampleAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return LastSnapshot;

        if (Interlocked.CompareExchange(ref _sampling, 1, 0) != 0)
            return LastSnapshot;

        try
        {
            var snapshot = await SampleCoreAsync(cancellationToken).ConfigureAwait(false);
            if (Volatile.Read(ref _disposed) == 0)
            {
                Volatile.Write(ref _lastSnapshot, snapshot);
            }
            return snapshot;
        }
        catch (OperationCanceledException)
        {
            return LastSnapshot;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"OverlayHardwareSensorService sample failed: {ex.Message}");
            return LastSnapshot;
        }
        finally
        {
            Volatile.Write(ref _sampling, 0);
        }
    }

    private async Task<OverlayHardwareSnapshot> SampleCoreAsync(CancellationToken cancellationToken)
    {
        var (cpuClockMhz, cpuPowerW) = await Task.Run(ReadCpuCounters, cancellationToken).ConfigureAwait(false);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var gpu = await SampleGpuAsync(now, cancellationToken).ConfigureAwait(false);
        return gpu with
        {
            CpuClockMhz = cpuClockMhz,
            CpuPowerW = cpuPowerW,
            SourceSummary = $"{gpu.SourceSummary} · Windows performance counters"
        };
    }

    private async Task<OverlayHardwareSnapshot> SampleGpuAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        // 1. Prefer direct native NVML P/Invoke (zero subprocess overhead on NVIDIA GPUs)
        var nvmlSnap = await Task.Run(() => ReadNvmlSnapshot(now), cancellationToken).ConfigureAwait(false);
        if (nvmlSnap != null)
            return nvmlSnap;

        // 2. Fallback to bounded nvidia-smi CLI if NVML export was unavailable
        if (Environment.TickCount64 >= Volatile.Read(ref _nvidiaBackoffUntilTick))
        {
            string? csv = await QueryNvidiaSmiAsync(cancellationToken).ConfigureAwait(false);
            if (csv != null)
            {
                var parsed = ParseNvidiaSmiCsv(csv, null, now);
                if (parsed != null) return parsed;
            }
            Volatile.Write(ref _nvidiaBackoffUntilTick, Environment.TickCount64 + FailureBackoffMs);
        }

        // 3. Fallback to native WDDM GPU Engine / Adapter Memory counters (AMD/Intel/Virtual)
        var (gpuLoadPct, vramUsedMb) = await Task.Run(ReadWddmGpuMetrics, cancellationToken).ConfigureAwait(false);
        return new OverlayHardwareSnapshot(
            GpuTempC: null,
            GpuLoadPct: gpuLoadPct,
            GpuClockMhz: null,
            GpuPowerW: null,
            VramUsedMb: vramUsedMb,
            VramTotalMb: null,
            CpuClockMhz: null,
            CpuPowerW: null,
            SourceSummary: gpuLoadPct.HasValue || vramUsedMb.HasValue
                ? "WDDM GPU load and memory (no GPU temperature or clock)"
                : "No GPU sensors",
            ObservedAt: now);
    }

    private (double? ClockMhz, double? PowerW) ReadCpuCounters()
    {
        lock (_counterLock)
        {
            if (Volatile.Read(ref _disposed) != 0) return (null, null);
            if (_cpuQuery == null)
            {
                _cpuQuery = new PdhQuery();
                _cpuActualFrequency = _cpuQuery.Add(@"\Processor Information(_Total)\Actual Frequency");
                _cpuPerformance = _cpuQuery.Add(@"\Processor Information(_Total)\% Processor Performance");
                _energyMeterPower = _cpuQuery.Add(@"\Energy Meter(*)\Power");
            }
            if (!_cpuQuery.Collect()) return (null, null);
            return (
                ComputeCpuClockMhz(PdhQuery.Read(_cpuActualFrequency), PdhQuery.Read(_cpuPerformance), ReadNominalCpuMhz),
                ComputeCpuPackageWatts(PdhQuery.ReadAll(_energyMeterPower)));
        }
    }

    /// <summary>
    /// "Actual Frequency" is missing on older Windows builds. There, performance is a percentage of the nominal clock
    /// and goes above 100 while boosting. The nominal clock on its own is never reported as a live reading.
    /// </summary>
    internal static double? ComputeCpuClockMhz(double? actualMhz, double? performancePct, Func<double?> readNominalMhz)
    {
        if (actualMhz > 0) return actualMhz;
        return performancePct > 0 && readNominalMhz() is > 0 and var nominal ? nominal * performancePct / 100.0 : null;
    }

    /// <summary>Energy Meter reports milliwatts. Only the CPU package meters count; other meters overlap with them.</summary>
    internal static double? ComputeCpuPackageWatts(IEnumerable<(string Instance, double Value)> meters)
    {
        double milliwatts = meters
            .Where(m => m.Instance.StartsWith("RAPL_Package", StringComparison.OrdinalIgnoreCase) &&
                        m.Instance.EndsWith("_PKG", StringComparison.OrdinalIgnoreCase))
            .Sum(m => m.Value);
        return milliwatts > 0 ? milliwatts / 1000.0 : null;
    }

    private static double? ReadNominalCpuMhz()
    {
        int cpuCount = Math.Clamp(Environment.ProcessorCount, 1, 256);
        int elemSize = Marshal.SizeOf<PROCESSOR_POWER_INFORMATION>();
        int bytes = elemSize * cpuCount;
        IntPtr buffer = Marshal.AllocHGlobal(bytes);
        try
        {
            uint status = CallNtPowerInformation(ProcessorInformationLevel, IntPtr.Zero, 0, buffer, (uint)bytes);
            if (status != StatusSuccess) return null;

            uint nominal = 0;
            for (int i = 0; i < cpuCount; i++)
                nominal = Math.Max(nominal, Marshal.PtrToStructure<PROCESSOR_POWER_INFORMATION>(buffer + (i * elemSize)).MaxMhz);
            return nominal > 0 ? nominal : null;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"CallNtPowerInformation failed: {ex.Message}");
            return null;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static async Task<string?> QueryNvidiaSmiAsync(CancellationToken cancellationToken)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "nvidia-smi.exe",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("--query-gpu=temperature.gpu,utilization.gpu,clocks.current.graphics,power.draw,memory.used,memory.total");
            psi.ArgumentList.Add("--format=csv,noheader,nounits");

            using var proc = Process.Start(psi);
            if (proc == null) return null;

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(NvidiaTimeoutMs);

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);

            try
            {
                await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try
                {
                    if (!proc.HasExited)
                        proc.Kill(entireProcessTree: true);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"nvidia-smi kill error: {ex.Message}");
                }
                await ObserveDrainAsync(stdoutTask, stderrTask).ConfigureAwait(false);
                Debug.WriteLine(cancellationToken.IsCancellationRequested
                    ? "nvidia-smi query cancelled."
                    : $"nvidia-smi query timed out after {NvidiaTimeoutMs}ms.");
                return null;
            }

            using var drainCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            drainCts.CancelAfter(TimeSpan.FromSeconds(1));
            try
            {
                string stdout = await stdoutTask.WaitAsync(drainCts.Token).ConfigureAwait(false);
                string stderr = await stderrTask.WaitAsync(drainCts.Token).ConfigureAwait(false);
                if (proc.ExitCode != 0)
                {
                    Debug.WriteLine($"nvidia-smi exited with code {proc.ExitCode}: {stderr.Trim()}");
                    return null;
                }
                return stdout;
            }
            catch (OperationCanceledException)
            {
                await ObserveDrainAsync(stdoutTask, stderrTask).ConfigureAwait(false);
                Debug.WriteLine("nvidia-smi pipe drain timed out.");
                return null;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"nvidia-smi query unavailable: {ex.Message}");
            return null;
        }
    }

    private static async Task ObserveDrainAsync(Task<string> stdoutTask, Task<string> stderrTask)
    {
        try { await Task.WhenAny(Task.WhenAll(stdoutTask, stderrTask), Task.Delay(250)).ConfigureAwait(false); }
        catch (Exception ex) { Debug.WriteLine($"nvidia-smi drain notice: {ex.Message}"); }
    }

    internal static OverlayHardwareSnapshot? ParseNvidiaSmiCsv(string? output, double? cpuClockMhz, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(output)) return null;

        foreach (string rawLine in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string[] cols = rawLine.Split(',');
            if (cols.Length < 6) continue;

            double? tempC = ParseNullableDouble(cols[0]);
            double? loadPct = ParseNullableDouble(cols[1]);
            if (loadPct.HasValue) loadPct = Math.Clamp(loadPct.Value, 0.0, 100.0);
            double? clockMhz = ParseNullableDouble(cols[2]);
            double? powerW = ParseNullableDouble(cols[3]);
            double? vramUsedMb = ParseNullableDouble(cols[4]);
            double? vramTotalMb = ParseNullableDouble(cols[5]);

            if (!tempC.HasValue && !loadPct.HasValue && !clockMhz.HasValue && !powerW.HasValue && !vramUsedMb.HasValue)
                continue;

            return new OverlayHardwareSnapshot(
                GpuTempC: tempC,
                GpuLoadPct: loadPct,
                GpuClockMhz: clockMhz,
                GpuPowerW: powerW,
                VramUsedMb: vramUsedMb,
                VramTotalMb: vramTotalMb,
                CpuClockMhz: cpuClockMhz,
                CpuPowerW: null,
                SourceSummary: "nvidia-smi",
                ObservedAt: now);
        }

        return null;
    }

    private static double? ParseNullableDouble(string token)
    {
        string trimmed = token.Trim();
        if (string.IsNullOrEmpty(trimmed) ||
            trimmed.Contains("N/A", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("Not Supported", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out double val) && double.IsFinite(val)
            ? val
            : null;
    }

    private (double? gpuLoadPct, double? vramUsedMb) ReadWddmGpuMetrics()
    {
        lock (_counterLock)
        {
            if (Volatile.Read(ref _disposed) != 0) return (null, null);
            if (_gpuQuery == null)
            {
                _gpuQuery = new PdhQuery();
                _gpuEngineLoad = _gpuQuery.Add(@"\GPU Engine(*)\Utilization Percentage");
                _gpuDedicatedMemory = _gpuQuery.Add(@"\GPU Adapter Memory(*)\Dedicated Usage");
            }
            if (!_gpuQuery.Collect()) return (null, null);

            var memory = PdhQuery.ReadAll(_gpuDedicatedMemory);
            return (
                ComputeGpuLoadPct(PdhQuery.ReadAll(_gpuEngineLoad)),
                memory.Count > 0 ? memory.Max(m => m.Value) / (1024.0 * 1024.0) : null);
        }
    }

    /// <summary>
    /// Load of the busiest engine on any adapter, as Task Manager shows it. Instances are per process, for example
    /// "pid_1234_luid_0x00000000_0x0000D1A5_phys_0_eng_0_engtype_3D", so processes on one engine are added together.
    /// </summary>
    internal static double? ComputeGpuLoadPct(IEnumerable<(string Instance, double Value)> engines)
    {
        var perEngine = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var (instance, value) in engines)
        {
            int luid = instance.IndexOf("luid_", StringComparison.OrdinalIgnoreCase);
            if (luid < 0) continue;
            string engine = instance[luid..];
            perEngine[engine] = perEngine.GetValueOrDefault(engine) + Math.Max(0, value);
        }
        return perEngine.Count > 0 ? Math.Min(100.0, perEngine.Values.Max()) : null;
    }

    private OverlayHardwareSnapshot? ReadNvmlSnapshot(DateTimeOffset now)
    {
        lock (_counterLock)
        {
            if (Volatile.Read(ref _disposed) != 0) return null;
            if (!_nvmlProbed)
            {
                _nvmlProbed = true;
                _nvmlSession = NvmlSession.TryCreate();
            }
            return _nvmlSession?.ReadSnapshot(now);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        lock (_counterLock)
        {
            _nvmlSession?.Dispose();
            _nvmlSession = null;
            _cpuQuery?.Dispose();
            _gpuQuery?.Dispose();
        }
    }
}
