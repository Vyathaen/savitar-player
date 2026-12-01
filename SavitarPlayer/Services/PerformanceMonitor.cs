using System.Globalization;
using System.Runtime.InteropServices;

namespace SavitarPlayer.Services;

/// <summary>Average usage of one GPU engine over the averaging window.</summary>
public readonly record struct GpuEngineUsage(string Name, double Percent);

/// <summary>
/// One sample of the readout, already averaged over the last few seconds.
/// </summary>
public readonly record struct PerformanceSample(
    double CpuPercent,
    IReadOnlyList<GpuEngineUsage> Engines,
    /// <summary>Share of physical memory in use, 0-100, or -1 when unknown.
    /// Machine-wide on purpose: memory is shared, unlike the GPU engines.</summary>
    double MemoryPercent = -1,
    /// <summary>CPU used by the whole machine, 0-100, or -1 when unknown.
    ///
    /// The player's own figure cannot answer "is another app taking the CPU?":
    /// with hardware decoding on, something else can pin every core while this
    /// process sits at two percent. The drop diagnosis needs that machine-wide
    /// number for its "close other apps" advice - and for the opposite case,
    /// where the player itself is the busy one, both figures read high anyway.</summary>
    double SystemCpuPercent = -1);


/// <summary>
/// Samples system-wide CPU usage with GetSystemTimes and GPU engine
/// utilization with the Windows PDH "GPU Engine" counters, then reports the
/// average of the last few seconds. A single second of these counters is far
/// too jumpy to read: a 4K decode-and-generate pipeline alternates between
/// bursty 3D work and quiet periods, so the raw figure flickered between
/// numbers that were both wrong. Passing a process-id set restricts the GPU
/// figure to those processes: the counter instances carry their pid, so the
/// player reports its own work instead of whatever else on the machine happens
/// to be busy.
///
/// Engines are kept separate rather than summed, because they mean different
/// things: 3D is the render/compute shader work (FSR, the generated frames),
/// Video Decode is hardware decoding, Compute is CUDA/compute queues and Copy
/// is memory transfer. Task Manager's single figure is the busiest engine, which
/// hides the one that is actually the bottleneck.
/// </summary>
public sealed class PerformanceMonitor : IDisposable
{
    private const uint PdhFmtDouble = 0x00000200;
    private const uint PdhMoreData = 0x800007D2;
    private const uint PdhStatusValidData = 0x00000000;
    private const uint PdhStatusNewData = 0x00000001;

    /// <summary>One sample per second, so this is a five-second average.</summary>
    private const int AveragingSamples = 5;

    private readonly object _gate = new();
    private readonly Queue<(double Cpu, Dictionary<string, double> Engines, double Memory, double SystemCpu)> _history = new();
    private readonly Dictionary<int, System.Diagnostics.Process> _processes = new();
    private readonly Dictionary<int, TimeSpan> _processCpu = new();
    private DateTime _processCpuAt = DateTime.MinValue;
    private IntPtr _query;
    private IntPtr _gpuCounter;
    private bool _disposed;
    private ulong _previousIdle;
    private ulong _previousKernel;
    private ulong _previousUser;
    private bool _cpuPrimed;

    public PerformanceMonitor()
    {
        // Prime both counters so the first one-second sample has a baseline.
        if (PdhOpenQuery(null, IntPtr.Zero, out _query) != 0)
        {
            _query = IntPtr.Zero;
            return;
        }

        if (PdhAddEnglishCounter(
                _query,
                @"\GPU Engine(*)\Utilization Percentage",
                IntPtr.Zero,
                out _gpuCounter) != 0)
        {
            PdhCloseQuery(_query);
            _query = IntPtr.Zero;
            _gpuCounter = IntPtr.Zero;
            return;
        }

        _ = PdhCollectQueryData(_query);

        if (GetSystemTimes(out var idle, out var kernel, out var user))
        {
            _previousIdle = ToUInt64(idle);
            _previousKernel = ToUInt64(kernel);
            _previousUser = ToUInt64(user);
            _cpuPrimed = true;
        }
    }

    /// <param name="processIds">
    /// When set, only GPU engine instances owned by these processes are
    /// counted. Leave null for a machine-wide figure.
    /// </param>
    public PerformanceSample Sample(IReadOnlyCollection<int>? processIds = null)
    {
        lock (_gate)
        {
            if (_disposed)
                return new PerformanceSample(-1, Array.Empty<GpuEngineUsage>());

            var ownProcesses = processIds is { Count: > 0 };
            var cpu = ownProcesses ? SampleProcessCpu(processIds!) : SampleCpu();
            var systemCpu = ownProcesses ? SampleCpu() : cpu;
            var engines = SampleGpuEngines(processIds);
            var memory = SampleMemoryPercent();

            if (cpu >= 0 || engines.Count > 0 || memory >= 0)
            {
                _history.Enqueue((cpu, engines, memory, systemCpu));
                while (_history.Count > AveragingSamples)
                    _history.Dequeue();
            }

            return Average();
        }
    }

    /// <summary>
    /// The mean of every sample still in the window. An engine that was idle in
    /// one sample counts as zero for it, which is what makes the figure settle
    /// instead of following each second's spike.
    /// </summary>
    private PerformanceSample Average()
    {
        if (_history.Count == 0)
            return new PerformanceSample(-1, Array.Empty<GpuEngineUsage>());

        var totals = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var cpuSum = 0.0;
        var cpuCount = 0;
        var memorySum = 0.0;
        var memoryCount = 0;
        var systemSum = 0.0;
        var systemCount = 0;

        foreach (var (cpu, engines, memory, systemCpu) in _history)
        {
            if (cpu >= 0)
            {
                cpuSum += cpu;
                cpuCount++;
            }

            if (memory >= 0)
            {
                memorySum += memory;
                memoryCount++;
            }

            if (systemCpu >= 0)
            {
                systemSum += systemCpu;
                systemCount++;
            }

            foreach (var pair in engines)
            {
                totals.TryGetValue(pair.Key, out var current);
                totals[pair.Key] = current + pair.Value;
            }
        }

        var averaged = totals
            .Select(pair => new GpuEngineUsage(pair.Key, pair.Value / _history.Count))
            .OrderByDescending(engine => engine.Percent)
            .ToArray();

        return new PerformanceSample(
            cpuCount == 0 ? -1 : cpuSum / cpuCount,
            averaged,
            memoryCount == 0 ? -1 : memorySum / memoryCount,
            systemCount == 0 ? -1 : systemSum / systemCount);
    }

    /// <summary>
    /// CPU used by the sampled processes, as a share of the whole machine - the
    /// same convention Task Manager shows for an app. The system-wide figure this
    /// used to report moved with everything else running on the computer, which
    /// is why it never looked like the player's own usage.
    /// </summary>
    private double SampleProcessCpu(IReadOnlyCollection<int> processIds)
    {
        var now = DateTime.UtcNow;
        var total = 0.0;
        var measured = 0;
        var seen = new HashSet<int>();

        foreach (var processId in processIds)
        {
            seen.Add(processId);
            try
            {
                if (!_processes.TryGetValue(processId, out var process))
                {
                    process = System.Diagnostics.Process.GetProcessById(processId);
                    _processes[processId] = process;
                }

                var cpu = process.TotalProcessorTime;
                if (_processCpu.TryGetValue(processId, out var previous) &&
                    now > _processCpuAt)
                {
                    var elapsed = (now - _processCpuAt).TotalSeconds;
                    total += (cpu - previous).TotalSeconds / elapsed;
                }

                _processCpu[processId] = cpu;
                measured++;
            }
            catch
            {
                _processes.Remove(processId);
                _processCpu.Remove(processId);
            }
        }

        foreach (var stale in _processes.Keys.Where(id => !seen.Contains(id)).ToArray())
        {
            _processes[stale].Dispose();
            _processes.Remove(stale);
            _processCpu.Remove(stale);
        }

        var first = _processCpuAt == DateTime.MinValue;
        _processCpuAt = now;
        if (first || measured == 0)
            return 0;

        // Sum of per-core seconds over wall-clock seconds is cores busy; dividing
        // by the processor count turns that into the machine's percentage.
        var cores = Math.Max(1, Environment.ProcessorCount);
        return Math.Clamp(total * 100.0 / cores, 0, 100);
    }

    /// <summary>
    /// Physical memory in use, as a percentage. Used by the dropped-frame box:
    /// a machine at 96 % has no room for mpv's cache, and the drops that follow
    /// look exactly like a slow decoder from the counters alone.
    /// </summary>
    private static double SampleMemoryPercent()
    {
        var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        return GlobalMemoryStatusEx(ref status)
            ? Math.Clamp(status.MemoryLoad, 0, 100)
            : -1;
    }

    private double SampleCpu()
    {
        if (!GetSystemTimes(out var idle, out var kernel, out var user))
            return -1;

        var idleNow = ToUInt64(idle);
        var kernelNow = ToUInt64(kernel);
        var userNow = ToUInt64(user);

        if (!_cpuPrimed)
        {
            _previousIdle = idleNow;
            _previousKernel = kernelNow;
            _previousUser = userNow;
            _cpuPrimed = true;
            return 0;
        }

        var idleDelta = idleNow - _previousIdle;
        var kernelDelta = kernelNow - _previousKernel;
        var userDelta = userNow - _previousUser;
        _previousIdle = idleNow;
        _previousKernel = kernelNow;
        _previousUser = userNow;

        // Kernel time includes idle time, so total busy time is
        // kernel + user - idle.
        var total = kernelDelta + userDelta;
        if (total == 0)
            return 0;

        var busy = total > idleDelta ? total - idleDelta : 0;
        return Math.Clamp(busy * 100.0 / total, 0, 100);
    }

    private Dictionary<string, double> SampleGpuEngines(IReadOnlyCollection<int>? processIds)
    {
        if (_query == IntPtr.Zero || _gpuCounter == IntPtr.Zero)
            return new Dictionary<string, double>();

        if (PdhCollectQueryData(_query) != 0)
            return new Dictionary<string, double>();

        uint size = 0;
        uint count = 0;
        var status = PdhGetFormattedCounterArray(
            _gpuCounter, PdhFmtDouble, ref size, ref count, IntPtr.Zero);

        if (status != PdhMoreData || size == 0)
            return new Dictionary<string, double>();

        IntPtr buffer = IntPtr.Zero;
        try
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                buffer = Marshal.AllocHGlobal((int)size);
                var readStatus = PdhGetFormattedCounterArray(
                    _gpuCounter, PdhFmtDouble, ref size, ref count, buffer);
                if (readStatus == 0)
                    return ReadEngines(buffer, count, processIds);

                Marshal.FreeHGlobal(buffer);
                buffer = IntPtr.Zero;

                if (readStatus != PdhMoreData)
                    break;
            }
        }
        finally
        {
            if (buffer != IntPtr.Zero)
                Marshal.FreeHGlobal(buffer);
        }

        return new Dictionary<string, double>();
    }

    private static Dictionary<string, double> ReadEngines(
        IntPtr buffer,
        uint count,
        IReadOnlyCollection<int>? processIds)
    {
        var itemSize = Marshal.SizeOf<PdhFmtCounterValueItem>();
        var engines = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < count; i++)
        {
            var item = Marshal.PtrToStructure<PdhFmtCounterValueItem>(
                IntPtr.Add(buffer, i * itemSize));

            if (item.Value.CStatus != PdhStatusValidData &&
                item.Value.CStatus != PdhStatusNewData)
            {
                continue;
            }

            var instance = Marshal.PtrToStringUni(item.Name) ?? string.Empty;
            if (processIds is not null && !MatchesProcess(instance, processIds))
                continue;

            var marker = instance.LastIndexOf("engtype_", StringComparison.OrdinalIgnoreCase);
            var engine = marker >= 0
                ? NormalizeEngine(instance[(marker + 8)..])
                : "Other";

            engines.TryGetValue(engine, out var current);
            engines[engine] = current + item.Value.DoubleValue;
        }

        return engines;
    }

    /// <summary>
    /// GPU Engine instances are named
    /// <c>pid_1234_luid_0x…_phys_0_eng_0_engtype_3D</c>, so the owning process
    /// can be read straight out of the instance name.
    /// </summary>
    private static bool MatchesProcess(string instance, IReadOnlyCollection<int> processIds)
    {
        if (!instance.StartsWith("pid_", StringComparison.OrdinalIgnoreCase))
            return false;

        var end = instance.IndexOf('_', 4);
        if (end < 0)
            return false;

        return int.TryParse(
            instance.AsSpan(4, end - 4),
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out var processId) && processIds.Contains(processId);
    }

    private static string NormalizeEngine(string engine)
    {
        engine = engine.Trim();
        if (engine.StartsWith("3D", StringComparison.OrdinalIgnoreCase))
            return "3D";
        if (engine.StartsWith("Copy", StringComparison.OrdinalIgnoreCase))
            return "Copy";
        if (engine.StartsWith("Compute", StringComparison.OrdinalIgnoreCase))
            return "Compute";
        if (engine.StartsWith("Video Decode", StringComparison.OrdinalIgnoreCase))
            return "Video Decode";
        if (engine.StartsWith("Video Encode", StringComparison.OrdinalIgnoreCase))
            return "Video Encode";
        if (engine.StartsWith("Video Processing", StringComparison.OrdinalIgnoreCase))
            return "Video Processing";
        // Current Windows publishes the media block as one instance, named
        // `engtype_video codec engine`, which matches this prefix.
        if (engine.StartsWith("Video Codec", StringComparison.OrdinalIgnoreCase))
            return "Video Codec";
        return engine;
    }

    private static ulong ToUInt64(FileTime value)
        => ((ulong)value.High << 32) | value.Low;

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;

            foreach (var process in _processes.Values)
                process.Dispose();
            _processes.Clear();
            _processCpu.Clear();

            if (_query != IntPtr.Zero)
            {
                PdhCloseQuery(_query);
                _query = IntPtr.Zero;
                _gpuCounter = IntPtr.Zero;
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint Low;
        public uint High;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PdhFmtCounterValue
    {
        public uint CStatus;
        public double DoubleValue;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PdhFmtCounterValueItem
    {
        public IntPtr Name;
        public PdhFmtCounterValue Value;
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQuery(
        string? dataSource, IntPtr userData, out IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounter(
        IntPtr query, string fullCounterPath, IntPtr userData, out IntPtr counter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhGetFormattedCounterArray(
        IntPtr counter, uint format, ref uint bufferSize, ref uint itemCount, IntPtr buffer);

    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(IntPtr query);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(
        out FileTime idleTime, out FileTime kernelTime, out FileTime userTime);
}
