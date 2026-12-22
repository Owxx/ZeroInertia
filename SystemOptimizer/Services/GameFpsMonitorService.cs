using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SystemOptimizer.Services;

public enum FpsMonitorState
{
    Stopped,
    Idle,
    Active,
    Unavailable
}

public sealed record FpsSnapshot(
    FpsMonitorState State,
    double Fps,
    double OnePercentLowFps,
    double AvgFrametimeMs,
    double[] FrametimeHistoryMs,
    string ActiveProcessName,
    uint ActiveProcessId,
    string StatusDetail,
    string GraphicsApi = "FPS");

/// <summary>
/// Pure, deterministic frame rate and 1% low calculator.
/// Ingests real ETW DXGI/D3D9 Present timestamps (100-nanosecond ticks) per PID. The frame rate covers the last
/// 1.5 seconds; the 1% low is the 99th percentile frametime of the last 30 seconds, shown as FPS.
/// </summary>
public sealed class FrameRateTracker
{
    private const long WindowTicks = 1_500L * 10_000L; // 1.5s sliding window
    private const long RecentActiveTicks = 2_000L * 10_000L; // 2.0s stale cutoff
    private const long HistoryTicks = 30_000L * 10_000L; // 30s of frametimes for the 1% low
    private const int MaxFramesPerPid = 12_000;
    private const int MaxFpsFrames = 120;
    private const int MinPresentsForOnePercentLow = 100;
    private const int GraphHistoryLength = 60;

    private sealed class ProcessFrameBuffer
    {
        public readonly Queue<(long Timestamp100ns, double DeltaMs)> Frames = new();
        public long LastTimestamp;
        public string LastApi = "DXGI";
    }

    private readonly object _lock = new();
    private readonly Dictionary<uint, ProcessFrameBuffer> _buffers = new();
    private readonly uint _excludedPid;
    private uint _lastFocusedGamePid;

    public FrameRateTracker(uint excludedPid = 0)
    {
        _excludedPid = excludedPid;
    }

    public void RecordPresent(uint processId, long timestamp100ns, string graphicsApi = "DXGI")
    {
        if (processId == 0 || processId == _excludedPid) return;

        lock (_lock)
        {
            if (!_buffers.TryGetValue(processId, out var buffer))
            {
                if (_buffers.Count > 32) PruneStaleBuffers(timestamp100ns);
                buffer = new ProcessFrameBuffer();
                _buffers[processId] = buffer;
            }

            buffer.LastApi = string.IsNullOrWhiteSpace(graphicsApi) ? "DXGI" : graphicsApi;

            if (buffer.LastTimestamp > 0 && timestamp100ns > buffer.LastTimestamp)
            {
                double deltaMs = (timestamp100ns - buffer.LastTimestamp) / 10_000.0;
                if (deltaMs is > 0.1 and < 2000.0)
                {
                    buffer.Frames.Enqueue((timestamp100ns, deltaMs));
                }
            }

            // Never rewind LastTimestamp on out-of-order ETW buffer delivery.
            if (buffer.LastTimestamp == 0 || timestamp100ns > buffer.LastTimestamp)
                buffer.LastTimestamp = timestamp100ns;

            long cutoff = buffer.LastTimestamp - HistoryTicks;
            while (buffer.Frames.Count > 0 && buffer.Frames.Peek().Timestamp100ns < cutoff)
                buffer.Frames.Dequeue();
            while (buffer.Frames.Count > MaxFramesPerPid)
                buffer.Frames.Dequeue();
        }
    }

    public FpsSnapshot ComputeSnapshot(
        uint foregroundPid,
        long now100ns,
        Func<uint, string>? processNameResolver = null)
    {
        uint targetPid = 0;
        (long Timestamp100ns, double DeltaMs)[] history = [];
        string targetApi = "DXGI";

        lock (_lock)
        {
            // Only the focused app counts as the game. While Zero Inertia itself or no window has focus, keep
            // following the game that was focused last. Any other focused app without presents has no reading.
            bool ownOrNoWindow = foregroundPid == 0 || foregroundPid == _excludedPid;
            uint candidate = ownOrNoWindow ? _lastFocusedGamePid : foregroundPid;
            if (candidate != 0 && _buffers.TryGetValue(candidate, out var buffer) &&
                now100ns - buffer.LastTimestamp <= RecentActiveTicks)
            {
                targetPid = candidate;
                targetApi = buffer.LastApi;
                history = buffer.Frames.ToArray();
                _lastFocusedGamePid = candidate;
            }
        }

        long cutoff = now100ns - WindowTicks;
        int firstRecent = history.Length;
        while (firstRecent > 0 && history[firstRecent - 1].Timestamp100ns >= cutoff) firstRecent--;
        int recentCount = history.Length - firstRecent;

        if (targetPid == 0 || recentCount == 0)
        {
            return new(
                FpsMonitorState.Idle,
                double.NaN,
                double.NaN,
                double.NaN,
                [],
                "Waiting for 3D game",
                0,
                "ETW DXGI/D3D9 active — focus a DirectX game");
        }

        string procName = ResolveName(targetPid, processNameResolver);
        if (recentCount < 2)
        {
            return new(
                FpsMonitorState.Idle,
                double.NaN,
                double.NaN,
                double.NaN,
                [],
                procName,
                targetPid,
                "Sampling initial frames…");
        }

        int windowCount = Math.Min(recentCount, MaxFpsFrames);
        double sumMs = 0;
        for (int i = history.Length - windowCount; i < history.Length; i++)
            sumMs += history[i].DeltaMs;

        double avgFt = sumMs / windowCount;
        double fps = avgFt > 0.01 ? 1000.0 / avgFt : 0;

        double onePercentLow = double.NaN;
        if (history.Length + 1 >= MinPresentsForOnePercentLow)
        {
            var sorted = Array.ConvertAll(history, f => f.DeltaMs);
            Array.Sort(sorted);
            onePercentLow = 1000.0 / sorted[(int)Math.Ceiling(sorted.Length * 0.99) - 1];
        }

        int graphCount = Math.Min(recentCount, GraphHistoryLength);
        var graph = new double[graphCount];
        for (int i = 0; i < graphCount; i++)
            graph[i] = history[history.Length - graphCount + i].DeltaMs;

        return new(
            FpsMonitorState.Active,
            Math.Round(fps, 1),
            Math.Round(onePercentLow, 1),
            Math.Round(avgFt, 2),
            graph,
            procName,
            targetPid,
            $"ETW {targetApi} · {procName} (PID {targetPid})",
            targetApi);
    }

    private void PruneStaleBuffers(long now100ns)
    {
        var stale = _buffers.Where(kv => now100ns - kv.Value.LastTimestamp > RecentActiveTicks * 3)
            .Select(kv => kv.Key)
            .ToArray();
        foreach (uint pid in stale) _buffers.Remove(pid);
    }

    private static string ResolveName(uint pid, Func<uint, string>? resolver)
    {
        if (resolver != null) return resolver(pid);
        try
        {
            using var p = Process.GetProcessById(checked((int)pid));
            return p.ProcessName;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"FrameRateTracker process lookup failed for PID {pid}: {ex.Message}");
            return $"PID {pid}";
        }
    }
}

/// <summary>
/// State of one tracing session, owned by its processing thread. A session that ends late can only change its own
/// state, never that of a session started after it.
/// </summary>
internal sealed class EtwSessionState
{
    private volatile bool _ended;
    private volatile bool _stopRequested;
    private volatile string? _endReason;

    public bool IsRunning => !_ended && !_stopRequested;

    /// <summary>Set when the session ended without <see cref="RequestStop"/>.</summary>
    public string? EndReason => _endReason;

    public void RequestStop() => _stopRequested = true;

    public void OnEnded(uint status)
    {
        if (!_stopRequested)
            _endReason = status == 0
                ? "Another program stopped frame tracing. Turn the HUD off and on to start it again."
                : $"Frame tracing stopped unexpectedly (Win32 error {status}). Turn the HUD off and on to start it again.";
        _ended = true;
    }
}

/// <summary>
/// Zero-dependency real-time Windows ETW consumer for Microsoft-Windows-DXGI and Microsoft-Windows-D3D9
/// Present events. Measures genuine in-game FPS and 1% low frametimes without DLL injection or anti-cheat hooks.
/// </summary>
public sealed class GameFpsMonitorService : IDisposable
{
    private const string SessionName = "ZeroInertia-DXGI-FPS";

    // Microsoft-Windows-DXGI {CA11C036-0102-4A2D-A6AD-F03CFED5D3C9}
    private static readonly Guid DxgiProviderGuid = new("CA11C036-0102-4A2D-A6AD-F03CFED5D3C9");
    // Microsoft-Windows-D3D9 {783ACA0A-790E-4D7F-8451-AA850511C6B9}
    private static readonly Guid D3d9ProviderGuid = new("783ACA0A-790E-4D7F-8451-AA850511C6B9");

    private const ushort DxgiPresentStart = 42;
    private const ushort DxgiPresentMpoStart = 55;
    private const ushort D3d9PresentStart = 1;
    private const ulong PresentKeywordMask = 0x2UL;
    private const uint PropertiesPaddingBytes = 1024;
    private const long ProcessNameCacheTtlMs = 10_000;

    private const uint EVENT_TRACE_REAL_TIME_MODE = 0x00000100;
    private const uint EVENT_TRACE_CONTROL_STOP = 1;
    private const uint WNODE_FLAG_TRACED_GUID = 0x00020000;
    private const uint PROCESS_TRACE_MODE_REAL_TIME = 0x00000100;
    private const uint PROCESS_TRACE_MODE_EVENT_RECORD = 0x10000000;
    private const uint EVENT_CONTROL_CODE_ENABLE_PROVIDER = 1;
    private const byte TRACE_LEVEL_INFORMATION = 4;
    private const ulong INVALID_PROCESSTRACE_HANDLE = ulong.MaxValue;
    private const uint ERROR_ALREADY_EXISTS = 183;

    private readonly FrameRateTracker _tracker = new((uint)Environment.ProcessId);
    private readonly Dictionary<uint, (string Name, long CachedTickMs)> _processNameCache = new();
    private readonly object _lifecycleLock = new();

    private ulong _sessionHandle;
    private ulong _traceHandle = INVALID_PROCESSTRACE_HANDLE;
    private volatile EtwSessionState? _session;
    private volatile string? _startError;

    public bool IsRunning => _session?.IsRunning == true;

    public void Start()
    {
        lock (_lifecycleLock)
        {
            if (IsRunning) return;
            StopInternal();
            _startError = null;

            try
            {
                StopExistingSessionByName();

                int propsStructSize = Marshal.SizeOf<EVENT_TRACE_PROPERTIES>();
                int bufferSize = propsStructSize + ((SessionName.Length + 1) * 2) + (int)PropertiesPaddingBytes;
                IntPtr propsPtr = Marshal.AllocHGlobal(bufferSize);
                try
                {
                    ZeroMemory(propsPtr, bufferSize);
                    var props = new EVENT_TRACE_PROPERTIES
                    {
                        Wnode = new WNODE_HEADER
                        {
                            BufferSize = (uint)bufferSize,
                            Flags = WNODE_FLAG_TRACED_GUID,
                            ClientContext = 1 // QPC clock resolution; ProcessTrace converts non-raw timestamps to 100ns UTC FILETIME
                        },
                        BufferSize = 64,
                        MinimumBuffers = 2,
                        MaximumBuffers = 16,
                        LogFileMode = EVENT_TRACE_REAL_TIME_MODE,
                        FlushTimer = 1,
                        LoggerNameOffset = (uint)propsStructSize
                    };
                    Marshal.StructureToPtr(props, propsPtr, false);

                    uint status = StartTraceW(out ulong sessionHandle, SessionName, propsPtr);
                    if (status == ERROR_ALREADY_EXISTS)
                    {
                        // A session with this name is still there, for example one that was just asked to stop.
                        StopExistingSessionByName();
                        Marshal.StructureToPtr(props, propsPtr, false);
                        status = StartTraceW(out sessionHandle, SessionName, propsPtr);
                    }
                    if (status != 0)
                    {
                        _startError = status == 5
                            ? "Run Zero Inertia as Administrator to enable ETW DXGI/D3D9 in-game FPS tracing."
                            : $"ETW session could not start (Win32 error {status}).";
                        return;
                    }
                    _sessionHandle = sessionHandle;
                }
                finally
                {
                    Marshal.FreeHGlobal(propsPtr);
                }

                Guid dxgi = DxgiProviderGuid;
                uint dxgiStatus = EnableTraceEx2(_sessionHandle, ref dxgi, EVENT_CONTROL_CODE_ENABLE_PROVIDER,
                    TRACE_LEVEL_INFORMATION, PresentKeywordMask, 0, 0, IntPtr.Zero);
                Guid d3d9 = D3d9ProviderGuid;
                uint d3d9Status = EnableTraceEx2(_sessionHandle, ref d3d9, EVENT_CONTROL_CODE_ENABLE_PROVIDER,
                    TRACE_LEVEL_INFORMATION, PresentKeywordMask, 0, 0, IntPtr.Zero);
                if (dxgiStatus != 0 && d3d9Status != 0)
                {
                    _startError = $"Could not enable DXGI/D3D9 ETW providers (errors {dxgiStatus}/{d3d9Status}).";
                    StopInternal();
                    return;
                }

                var session = new EtwSessionState();
                EventRecordCallback recordCallback = record => OnEventRecord(session, record);
                EventTraceBufferCallback bufferCallback = _ => session.IsRunning ? 1u : 0u;

                var logfile = new EVENT_TRACE_LOGFILEW
                {
                    LoggerName = SessionName,
                    ProcessTraceMode = PROCESS_TRACE_MODE_REAL_TIME | PROCESS_TRACE_MODE_EVENT_RECORD,
                    BufferCallback = Marshal.GetFunctionPointerForDelegate(bufferCallback),
                    EventRecordCallback = Marshal.GetFunctionPointerForDelegate(recordCallback)
                };

                _traceHandle = OpenTraceW(ref logfile);
                if (_traceHandle == INVALID_PROCESSTRACE_HANDLE)
                {
                    int err = Marshal.GetLastWin32Error();
                    _startError = $"Could not open ETW consumer handle (Win32 error {err}).";
                    StopInternal();
                    return;
                }

                ulong handleCopy = _traceHandle;
                var thread = new Thread(() =>
                {
                    uint ptStatus = 0;
                    try
                    {
                        ulong[] handles = [handleCopy];
                        ptStatus = ProcessTrace(handles, 1, IntPtr.Zero, IntPtr.Zero);
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"ETW ProcessTrace exit: {ex.Message}");
                    }
                    finally
                    {
                        session.OnEnded(ptStatus);
                        // Windows calls these until ProcessTrace returns, so this thread keeps them alive.
                        GC.KeepAlive(recordCallback);
                        GC.KeepAlive(bufferCallback);
                    }
                })
                {
                    IsBackground = true,
                    Name = "ZeroInertia-ETW-FPS",
                    Priority = ThreadPriority.BelowNormal
                };
                _session = session;
                thread.Start();
            }
            catch (Exception ex)
            {
                _startError = $"ETW FPS monitor failed: {ex.Message}";
                StopInternal();
            }
        }
    }

    public FpsSnapshot GetSnapshot()
    {
        var session = _session;
        string? reason = _startError ?? session?.EndReason;
        if (reason != null)
        {
            return new(FpsMonitorState.Unavailable, double.NaN, double.NaN, double.NaN, [], "Unavailable", 0, reason);
        }

        if (session?.IsRunning != true)
        {
            return new(FpsMonitorState.Stopped, double.NaN, double.NaN, double.NaN, [], "Paused", 0, "HUD is hidden — ETW frame tracing paused");
        }

        uint fgPid = 0;
        IntPtr hwnd = GetForegroundWindow();
        if (hwnd != IntPtr.Zero)
        {
            _ = GetWindowThreadProcessId(hwnd, out fgPid);
        }

        long now100ns = DateTime.UtcNow.ToFileTimeUtc();
        return _tracker.ComputeSnapshot(fgPid, now100ns, ResolveCachedProcessName);
    }

    private string ResolveCachedProcessName(uint pid)
    {
        long nowMs = Environment.TickCount64;
        lock (_processNameCache)
        {
            if (_processNameCache.TryGetValue(pid, out var cached) &&
                nowMs - cached.CachedTickMs < ProcessNameCacheTtlMs)
            {
                return cached.Name;
            }
        }

        string? resolved = null;
        try
        {
            using var proc = Process.GetProcessById(checked((int)pid));
            resolved = proc.ProcessName;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"GameFpsMonitorService process lookup failed for PID {pid}: {ex.Message}");
        }

        if (string.IsNullOrWhiteSpace(resolved))
        {
            return $"PID {pid}";
        }

        lock (_processNameCache)
        {
            if (_processNameCache.Count > 64) _processNameCache.Clear();
            _processNameCache[pid] = (resolved, nowMs);
        }
        return resolved;
    }

    private void OnEventRecord(EtwSessionState session, IntPtr eventRecordPtr)
    {
        if (!session.IsRunning || eventRecordPtr == IntPtr.Zero) return;
        try
        {
            var header = Marshal.PtrToStructure<EVENT_HEADER>(eventRecordPtr);
            ushort id = header.EventDescriptor.Id;
            Guid provider = header.ProviderId;

            bool isPresent = (provider == DxgiProviderGuid && (id == DxgiPresentStart || id == DxgiPresentMpoStart)) ||
                             (provider == D3d9ProviderGuid && id == D3d9PresentStart);
            if (!isPresent) return;

            string api = provider == DxgiProviderGuid ? "DXGI" : "D3D9";
            _tracker.RecordPresent(header.ProcessId, header.TimeStamp, api);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"ETW OnEventRecord error: {ex.Message}");
        }
    }

    public void Stop()
    {
        lock (_lifecycleLock)
        {
            StopInternal();
        }
    }

    /// <summary>Asks the session to end without waiting for its thread, so the UI thread never blocks on it.</summary>
    private void StopInternal()
    {
        _session?.RequestStop();
        _session = null;
        if (_sessionHandle != 0)
        {
            StopExistingSessionByName();
            _sessionHandle = 0;
        }
        if (_traceHandle != INVALID_PROCESSTRACE_HANDLE)
        {
            _ = CloseTrace(_traceHandle);
            _traceHandle = INVALID_PROCESSTRACE_HANDLE;
        }

        lock (_processNameCache)
        {
            _processNameCache.Clear();
        }
    }

    private static void StopExistingSessionByName()
    {
        int propsStructSize = Marshal.SizeOf<EVENT_TRACE_PROPERTIES>();
        int bufferSize = propsStructSize + ((SessionName.Length + 1) * 2) + (int)PropertiesPaddingBytes;
        IntPtr propsPtr = Marshal.AllocHGlobal(bufferSize);
        try
        {
            ZeroMemory(propsPtr, bufferSize);
            var props = new EVENT_TRACE_PROPERTIES
            {
                Wnode = new WNODE_HEADER { BufferSize = (uint)bufferSize },
                LoggerNameOffset = (uint)propsStructSize
            };
            Marshal.StructureToPtr(props, propsPtr, false);
            _ = ControlTraceW(0, SessionName, propsPtr, EVENT_TRACE_CONTROL_STOP);
        }
        finally
        {
            Marshal.FreeHGlobal(propsPtr);
        }
    }

    private static void ZeroMemory(IntPtr ptr, int length)
    {
        for (int i = 0; i < length; i++) Marshal.WriteByte(ptr, i, 0);
    }

    public void Dispose() => Stop();

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void EventRecordCallback(IntPtr eventRecord);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint EventTraceBufferCallback(IntPtr logfile);

    [StructLayout(LayoutKind.Sequential)]
    private struct WNODE_HEADER
    {
        public uint BufferSize;
        public uint ProviderId;
        public ulong HistoricalContext;
        public long TimeStamp;
        public Guid Guid;
        public uint ClientContext;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_TRACE_PROPERTIES
    {
        public WNODE_HEADER Wnode;
        public uint BufferSize;
        public uint MinimumBuffers;
        public uint MaximumBuffers;
        public uint MaximumFileSize;
        public uint LogFileMode;
        public uint FlushTimer;
        public uint EnableFlags;
        public int AgeLimit;
        public uint NumberOfBuffers;
        public uint FreeBuffers;
        public uint EventsLost;
        public uint BuffersWritten;
        public uint LogBuffersLost;
        public uint RealTimeBuffersLost;
        public IntPtr LoggerThreadId;
        public uint LogFileNameOffset;
        public uint LoggerNameOffset;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_DESCRIPTOR
    {
        public ushort Id;
        public byte Version;
        public byte Channel;
        public byte Level;
        public byte Opcode;
        public ushort Task;
        public ulong Keyword;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_HEADER
    {
        public ushort Size;
        public ushort HeaderType;
        public ushort Flags;
        public ushort EventProperty;
        public uint ThreadId;
        public uint ProcessId;
        public long TimeStamp;
        public Guid ProviderId;
        public EVENT_DESCRIPTOR EventDescriptor;
        public ulong KernelAndUserTime;
        public Guid ActivityId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TRACE_LOGFILE_HEADER
    {
        public uint BufferSize;
        public uint Version;
        public uint ProviderVersion;
        public uint NumberOfProcessors;
        public long EndTime;
        public uint TimerResolution;
        public uint MaximumFileSize;
        public uint LogFileMode;
        public uint BuffersWritten;
        public Guid LogInstanceGuid;
        public IntPtr LoggerName;
        public IntPtr LogFileName;
        public TIME_ZONE_INFORMATION TimeZone;
        public long BootTime;
        public long PerfFreq;
        public long StartTime;
        public uint ReservedFlags;
        public uint BuffersLost;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct TIME_ZONE_INFORMATION
    {
        public int Bias;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string StandardName;
        public SYSTEMTIME StandardDate;
        public int StandardBias;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DaylightName;
        public SYSTEMTIME DaylightDate;
        public int DaylightBias;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEMTIME
    {
        public ushort Year, Month, DayOfWeek, Day, Hour, Minute, Second, Milliseconds;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_TRACE
    {
        public EVENT_TRACE_HEADER Header;
        public uint InstanceId;
        public uint ParentInstanceId;
        public Guid ParentGuid;
        public IntPtr MofData;
        public uint MofLength;
        public uint ClientContext;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_TRACE_HEADER
    {
        public ushort Size;
        public ushort FieldTypeFlags;
        public uint Version;
        public uint ThreadId;
        public uint ProcessId;
        public long TimeStamp;
        public Guid Guid;
        public ulong KernelAndUserTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct EVENT_TRACE_LOGFILEW
    {
        [MarshalAs(UnmanagedType.LPWStr)] public string? LogFileName;
        [MarshalAs(UnmanagedType.LPWStr)] public string? LoggerName;
        public long CurrentTime;
        public uint BuffersRead;
        public uint ProcessTraceMode;
        public EVENT_TRACE CurrentEvent;
        public TRACE_LOGFILE_HEADER LogfileHeader;
        public IntPtr BufferCallback;
        public uint BufferSize;
        public uint Filled;
        public uint EventsLost;
        public IntPtr EventRecordCallback;
        public uint IsKernelTrace;
        public IntPtr Context;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern uint StartTraceW(out ulong sessionHandle, string sessionName, IntPtr properties);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ControlTraceW(ulong sessionHandle, string sessionName, IntPtr properties, uint controlCode);

    [DllImport("advapi32.dll")]
    private static extern uint EnableTraceEx2(ulong traceHandle, ref Guid providerId, uint controlCode, byte level,
        ulong matchAnyKeyword, ulong matchAllKeyword, uint timeout, IntPtr enableParameters);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ulong OpenTraceW(ref EVENT_TRACE_LOGFILEW logfile);

    [DllImport("advapi32.dll")]
    private static extern uint ProcessTrace([In] ulong[] handleArray, uint handleCount, IntPtr startTime, IntPtr endTime);

    [DllImport("advapi32.dll")]
    private static extern uint CloseTrace(ulong traceHandle);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
}
