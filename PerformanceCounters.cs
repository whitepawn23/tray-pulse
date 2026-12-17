using System.Runtime.InteropServices;

namespace TrayPulse;

internal sealed class PerformanceCounters : IDisposable
{
    private const uint FormatDouble = 0x200;
    private const uint MoreData = 0x800007D2;
    private readonly IntPtr query, processor, diskIdle, diskRead, diskWrite, gpu;
    private IntPtr buffer;
    private uint bufferSize;
    private bool collected;

    public PerformanceCounters()
    {
        if (PdhOpenQuery(null, IntPtr.Zero, out query) != 0)
        {
            query = IntPtr.Zero;
            return;
        }

        processor = Add(@"\Processor Information(_Total)\% Processor Time");
        diskIdle = Add(@"\PhysicalDisk(*)\% Idle Time");
        diskRead = Add(@"\PhysicalDisk(_Total)\Disk Read Bytes/sec");
        diskWrite = Add(@"\PhysicalDisk(_Total)\Disk Write Bytes/sec");
        gpu = Add(@"\GPU Engine(*)\Utilization Percentage");
    }

    public bool HasDisk => diskIdle != IntPtr.Zero;
    public bool HasGpu => gpu != IntPtr.Zero;
    public double? Cpu => collected ? Value(processor) : null;
    public double? DiskRead => collected ? Value(diskRead) : null;
    public double? DiskWrite => collected ? Value(diskWrite) : null;

    public void Collect()
    {
        collected = query != IntPtr.Zero && PdhCollectQueryData(query) == 0;
    }

    public double? DiskActivity()
    {
        double? busiest = null;
        double? total = null;
        foreach (var (name, value) in Values(diskIdle))
        {
            var activity = Math.Clamp(100 - value, 0, 100);
            if (name.Equals("_Total", StringComparison.OrdinalIgnoreCase))
                total = activity;
            else
                busiest = Math.Max(busiest ?? 0, activity);
        }
        return busiest ?? total;
    }

    public double? GpuActivity()
    {
        // PDH emits one instance per process and engine. Sum per physical engine,
        // then use the busiest engine so parallel engines don't add up to over 100%.
        var engines = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in Values(gpu))
        {
            var start = name.IndexOf("luid_", StringComparison.OrdinalIgnoreCase);
            if (start < 0) continue;

            var duplicate = name.LastIndexOf('#');
            var engine = duplicate > start ? name[start..duplicate] : name[start..];
            engines[engine] = engines.GetValueOrDefault(engine) + Math.Max(0, value);
        }
        return engines.Count > 0 ? Math.Min(100, engines.Values.Max()) : null;
    }

    private IntPtr Add(string path) =>
        PdhAddEnglishCounter(query, path, IntPtr.Zero, out var counter) == 0 ? counter : IntPtr.Zero;

    private static double? Value(IntPtr counter)
    {
        if (counter != IntPtr.Zero &&
            PdhGetFormattedCounterValue(counter, FormatDouble, IntPtr.Zero, out var value) == 0 &&
            value.Status <= 1 && double.IsFinite(value.Number))
            return Math.Max(0, value.Number);
        return null;
    }

    private IEnumerable<(string Name, double Value)> Values(IntPtr counter)
    {
        if (!collected || counter == IntPtr.Zero) yield break;

        var size = bufferSize;
        var result = PdhGetFormattedCounterArray(counter, FormatDouble, ref size, out var count, buffer);
        if (result == MoreData && size > bufferSize)
        {
            buffer = buffer == IntPtr.Zero
                ? Marshal.AllocHGlobal(checked((int)size))
                : Marshal.ReAllocHGlobal(buffer, checked((IntPtr)size));
            bufferSize = size;
            result = PdhGetFormattedCounterArray(counter, FormatDouble, ref size, out count, buffer);
        }

        if (result != 0) yield break;
        var itemSize = Marshal.SizeOf<CounterItem>();
        for (var index = 0; index < count; index++)
        {
            var item = Marshal.PtrToStructure<CounterItem>(buffer + index * itemSize);
            if (item.Value.Status <= 1 && double.IsFinite(item.Value.Number) &&
                Marshal.PtrToStringUni(item.Name) is { } name)
                yield return (name, item.Value.Number);
        }
    }

    public void Dispose()
    {
        if (query != IntPtr.Zero) PdhCloseQuery(query);
        if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
    }

    [StructLayout(LayoutKind.Explicit, Size = 16)]
    private struct CounterValue
    {
        [FieldOffset(0)] public uint Status;
        [FieldOffset(8)] public double Number;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CounterItem
    {
        public IntPtr Name;
        public CounterValue Value;
    }

    [DllImport("pdh.dll", EntryPoint = "PdhOpenQueryW", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQuery(string? source, IntPtr userData, out IntPtr query);

    [DllImport("pdh.dll", EntryPoint = "PdhAddEnglishCounterW", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounter(IntPtr query, string path, IntPtr userData, out IntPtr counter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(IntPtr query);

    [DllImport("pdh.dll")]
    private static extern uint PdhGetFormattedCounterValue(IntPtr counter, uint format, IntPtr type, out CounterValue value);

    [DllImport("pdh.dll", EntryPoint = "PdhGetFormattedCounterArrayW")]
    private static extern uint PdhGetFormattedCounterArray(IntPtr counter, uint format, ref uint size, out uint count, IntPtr buffer);

    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(IntPtr query);
}
