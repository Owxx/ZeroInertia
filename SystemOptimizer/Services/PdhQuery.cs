using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SystemOptimizer.Services;

/// <summary>
/// Minimal PDH wrapper. Counters are added by their English names, so readings work on every Windows display
/// language, and wildcard counters pick up new instances on each collection. Not thread-safe: callers lock.
/// </summary>
internal sealed class PdhQuery : IDisposable
{
    private const uint FormatDouble = 0x00000200;
    private const uint FormatNoCap100 = 0x00008000;
    private const uint MoreData = 0x800007D2;
    private const uint MaxValidDataStatus = 1; // PDH_CSTATUS_VALID_DATA (0) or PDH_CSTATUS_NEW_DATA (1)

    private IntPtr _query;

    public PdhQuery()
    {
        uint status = PdhOpenQueryW(null, IntPtr.Zero, out _query);
        if (status != 0)
        {
            Debug.WriteLine($"PDH query unavailable (0x{status:X8}).");
            _query = IntPtr.Zero;
        }
    }

    /// <summary>Returns a counter handle, or <see cref="IntPtr.Zero"/> when this PC does not have the counter.</summary>
    public IntPtr Add(string englishPath)
    {
        if (_query == IntPtr.Zero) return IntPtr.Zero;
        uint status = PdhAddEnglishCounterW(_query, englishPath, IntPtr.Zero, out IntPtr counter);
        if (status == 0) return counter;
        Debug.WriteLine($"PDH counter '{englishPath}' unavailable (0x{status:X8}).");
        return IntPtr.Zero;
    }

    public bool Collect() => _query != IntPtr.Zero && PdhCollectQueryData(_query) == 0;

    /// <summary>Null until enough collections exist for a rate counter, or when the counter has no valid data.</summary>
    public static double? Read(IntPtr counter)
    {
        if (counter == IntPtr.Zero) return null;
        uint status = PdhGetFormattedCounterValue(counter, FormatDouble | FormatNoCap100, IntPtr.Zero, out CounterValue value);
        return status == 0 && value.Status <= MaxValidDataStatus && double.IsFinite(value.Value) ? value.Value : null;
    }

    public static List<(string Instance, double Value)> ReadAll(IntPtr wildcardCounter)
    {
        var result = new List<(string, double)>();
        if (wildcardCounter == IntPtr.Zero) return result;

        uint size = 0;
        uint status = PdhGetFormattedCounterArrayW(wildcardCounter, FormatDouble | FormatNoCap100, ref size, out _, IntPtr.Zero);
        if (status != MoreData || size == 0) return result;

        IntPtr buffer = Marshal.AllocHGlobal((int)size);
        try
        {
            status = PdhGetFormattedCounterArrayW(wildcardCounter, FormatDouble | FormatNoCap100, ref size, out uint count, buffer);
            if (status != 0) return result;
            int itemSize = Marshal.SizeOf<CounterValueItem>();
            for (int i = 0; i < count; i++)
            {
                var item = Marshal.PtrToStructure<CounterValueItem>(buffer + (i * itemSize));
                if (item.Value.Status <= MaxValidDataStatus && double.IsFinite(item.Value.Value) &&
                    Marshal.PtrToStringUni(item.Name) is { Length: > 0 } name)
                    result.Add((name, item.Value.Value));
            }
            return result;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    public void Dispose()
    {
        if (_query == IntPtr.Zero) return;
        _ = PdhCloseQuery(_query);
        _query = IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CounterValue
    {
        public uint Status;
        public double Value;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CounterValueItem
    {
        public IntPtr Name;
        public CounterValue Value;
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQueryW(string? dataSource, IntPtr userData, out IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounterW(IntPtr query, string path, IntPtr userData, out IntPtr counter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(IntPtr query);

    [DllImport("pdh.dll")]
    private static extern uint PdhGetFormattedCounterValue(IntPtr counter, uint format, IntPtr type, out CounterValue value);

    [DllImport("pdh.dll")]
    private static extern uint PdhGetFormattedCounterArrayW(IntPtr counter, uint format, ref uint bufferSize, out uint itemCount, IntPtr buffer);

    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(IntPtr query);
}
