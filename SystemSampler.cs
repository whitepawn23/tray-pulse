using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace TrayPulse;

internal readonly record struct Reading(
    string Value, string Unit, string Detail, double? Trend, double? Level,
    double? SecondaryTrend = null)
{
    public bool HasTrafficRates => SecondaryTrend.HasValue;
    public string DownloadRate => SystemSampler.Rate(Trend.GetValueOrDefault());
    public string UploadRate => SystemSampler.Rate(SecondaryTrend.GetValueOrDefault());

    public static Reading Waiting(string detail = "Collecting data…") => new("—", "", detail, null, null);

    public static Reading Percent(double value, string detail)
    {
        value = Math.Clamp(value, 0, 100);
        var number = value.ToString("0");
        return new(number, "%", detail, value, value);
    }
}

internal sealed class SystemSampler : IDisposable
{
    private readonly PerformanceCounters counters = new();
    private readonly DriveInfo systemDrive = new(Path.GetPathRoot(Environment.SystemDirectory)!);
    private Dictionary<string, (long Received, long Sent)> previousInterfaces = [];
    private long previousNetworkTime;
    private (ulong Idle, ulong Total)? previousCpu;

    public Reading[] Sample()
    {
        counters.Collect();
        return [Cpu(), Memory(), Disk(), Network(), Gpu(), Space()];
    }

    private Reading Cpu()
    {
        var processorCount = Environment.ProcessorCount;
        var description = processorCount == 1 ? "1 logical processor" : $"{processorCount} logical processors";
        if (counters.Cpu is { } processorTime)
            return Reading.Percent(processorTime, description);

        if (!GetSystemTimes(out var idle, out var kernel, out var user))
            return Reading.Waiting("Counter unavailable");

        var total = kernel.Value + user.Value;
        var previous = previousCpu;
        previousCpu = (idle.Value, total);
        if (previous is not { } last || total <= last.Total || idle.Value < last.Idle)
            return Reading.Waiting();

        return Reading.Percent(100 * (1 - (idle.Value - last.Idle) / (double)(total - last.Total)), description);
    }

    private static Reading Memory()
    {
        var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        if (!GlobalMemoryStatusEx(ref memory) || memory.TotalPhysical == 0)
            return Reading.Waiting("Counter unavailable");

        var used = memory.TotalPhysical - memory.AvailablePhysical;
        return Reading.Percent(100.0 * used / memory.TotalPhysical,
            $"{Capacity(used)} of {Capacity(memory.TotalPhysical)} in use");
    }

    private Reading Disk()
    {
        if (counters.DiskActivity() is not { } activity)
            return Reading.Waiting(counters.HasDisk ? "Disk activity not yet available" : "Counter unavailable");

        var read = counters.DiskRead;
        var write = counters.DiskWrite;
        var detail = read.HasValue && write.HasValue
            ? $"Read {Rate(read.Value)}  ·  Write {Rate(write.Value)}"
            : "Busiest disk activity";
        return Reading.Percent(activity, detail);
    }

    private Reading Network()
    {
        var current = new Dictionary<string, (long Received, long Sent)>();
        var now = Stopwatch.GetTimestamp();
        double received = 0;
        double sent = 0;
        int comparable = 0;

        try
        {
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.OperationalStatus != OperationalStatus.Up ||
                    adapter.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    continue;

                try
                {
                    var stats = adapter.GetIPStatistics();
                    current[adapter.Id] = (stats.BytesReceived, stats.BytesSent);
                    if (!previousInterfaces.TryGetValue(adapter.Id, out var previous)) continue;
                    received += Math.Max(0, stats.BytesReceived - previous.Received);
                    sent += Math.Max(0, stats.BytesSent - previous.Sent);
                    comparable++;
                }
                catch (NetworkInformationException)
                {
                    // The adapter can disappear between enumeration and the statistics call.
                }
            }
        }
        catch (NetworkInformationException)
        {
            return Reading.Waiting("Network adapters unavailable");
        }

        var elapsed = Stopwatch.GetElapsedTime(previousNetworkTime, now).TotalSeconds;
        previousInterfaces = current;
        previousNetworkTime = now;
        if (current.Count == 0)
            return new("0", "B/s", "No connected adapters", 0, null, 0);
        if (comparable == 0 || elapsed <= 0) return Reading.Waiting();

        received /= elapsed;
        sent /= elapsed;
        var total = received + sent;
        var (value, unit) = RateParts(total);
        return new(value, unit, $"Download {Rate(received)}  ·  Upload {Rate(sent)}", received, null, sent);
    }

    private Reading Gpu()
    {
        return counters.GpuActivity() is { } activity
            ? Reading.Percent(activity, "Busiest graphics engine")
            : Reading.Waiting(counters.HasGpu ? "Graphics engines not yet available" : "Counter unavailable");
    }

    private Reading Space()
    {
        try
        {
            var total = systemDrive.TotalSize;
            var free = systemDrive.TotalFreeSpace;
            return total > 0
                ? Reading.Percent(100.0 * (total - free) / total,
                    $"{Capacity(free)} free on {systemDrive.Name.TrimEnd('\\')}")
                : Reading.Waiting("Drive unavailable");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return Reading.Waiting("Drive unavailable");
        }
    }

    private static string Capacity(double bytes) => $"{bytes / (1L << 30):0.#} GiB";

    internal static string Rate(double bytes)
    {
        var (value, unit) = RateParts(bytes);
        return $"{value} {unit}";
    }

    private static (string Value, string Unit) RateParts(double bytes) => bytes switch
    {
        >= 1L << 30 => ($"{bytes / (1L << 30):0.#}", "GiB/s"),
        >= 1L << 20 => ($"{bytes / (1L << 20):0.#}", "MiB/s"),
        >= 1L << 10 => ($"{bytes / (1L << 10):0.#}", "KiB/s"),
        _ => ($"{bytes:0}", "B/s")
    };

    public void Dispose() => counters.Dispose();

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint Low, High;
        public readonly ulong Value => ((ulong)High << 32) | Low;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, Load;
        public ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile,
            TotalVirtual, AvailableVirtual, AvailableExtendedVirtual;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemTimes(out FileTime idle, out FileTime kernel, out FileTime user);

    [DllImport("kernel32.dll")]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus state);
}
