using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Cliply.Core.Diagnostics;

public readonly record struct PerfSample(double ProcessCpu, double SystemCpu, double ProcessMemoryMb, double ProcessGpu, double SystemGpu, double ProcessVideoEncode);

/// <summary>
/// CPU, memory and GPU utilization (GPU via the "GPU Engine" performance counters, the same
/// source Task Manager uses). Call <see cref="Sample"/> about once per second.
/// </summary>
public sealed class PerfMonitor : IDisposable
{
    private readonly Process _process = Process.GetCurrentProcess();
    private readonly string _pidPrefix = $"pid_{Environment.ProcessId}_";
    private TimeSpan _lastCpu;
    private long _lastTicks;
    private long _lastIdle, _lastKernel, _lastUser;
    private IntPtr _query, _gpuCounter;
    private bool _gpuAvailable;

    public PerfMonitor()
    {
        _lastCpu = _process.TotalProcessorTime;
        _lastTicks = Stopwatch.GetTimestamp();
        Interop.Native.GetSystemTimes(out _lastIdle, out _lastKernel, out _lastUser);
        try
        {
            if (PdhOpenQueryW(null, IntPtr.Zero, out _query) == 0 &&
                PdhAddEnglishCounterW(_query, @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out _gpuCounter) == 0)
            {
                PdhCollectQueryData(_query);
                _gpuAvailable = true;
            }
        }
        catch (Exception ex) { Log.Debug("Perf", $"GPU counters unavailable: {ex.Message}"); }
    }

    public PerfSample Sample()
    {
        _process.Refresh();
        long now = Stopwatch.GetTimestamp();
        double elapsedMs = (now - _lastTicks) * 1000.0 / Stopwatch.Frequency;
        var cpu = _process.TotalProcessorTime;
        double processCpu = elapsedMs > 0 ? (cpu - _lastCpu).TotalMilliseconds / elapsedMs / Environment.ProcessorCount * 100 : 0;
        _lastCpu = cpu;
        _lastTicks = now;

        double systemCpu = 0;
        if (Interop.Native.GetSystemTimes(out long idle, out long kernel, out long user))
        {
            long dIdle = idle - _lastIdle, dTotal = kernel - _lastKernel + user - _lastUser;
            systemCpu = dTotal > 0 ? (1.0 - dIdle / (double)dTotal) * 100 : 0;
            _lastIdle = idle; _lastKernel = kernel; _lastUser = user;
        }

        double procGpu = 0, sysGpu = 0, procEncode = 0;
        if (_gpuAvailable) (procGpu, sysGpu, procEncode) = ReadGpu();
        return new PerfSample(Math.Clamp(processCpu, 0, 100), Math.Clamp(systemCpu, 0, 100),
            PrivateWorkingSet() / (1024.0 * 1024.0), procGpu, sysGpu, procEncode);
    }

    private unsafe (double Process, double System, double Encode) ReadGpu()
    {
        if (PdhCollectQueryData(_query) != 0) return (0, 0, 0);
        uint size = 0, count = 0;
        int status = PdhGetFormattedCounterArrayW(_gpuCounter, PDH_FMT_DOUBLE, ref size, ref count, IntPtr.Zero);
        if (status != PDH_MORE_DATA || size == 0) return (0, 0, 0);
        IntPtr buffer = Marshal.AllocHGlobal((int)size);
        try
        {
            if (PdhGetFormattedCounterArrayW(_gpuCounter, PDH_FMT_DOUBLE, ref size, ref count, buffer) != 0) return (0, 0, 0);
            var perEngine = new Dictionary<string, double>();
            var ownPerEngine = new Dictionary<string, double>();
            double encode = 0;
            for (int i = 0; i < count; i++)
            {
                var item = (PdhItem*)(buffer + i * sizeof(PdhItem));
                if (item->Status != 0) continue;
                string? name = Marshal.PtrToStringUni(item->Name);
                if (name == null) continue;
                // name: pid_1234_luid_0x..._phys_0_eng_3_engtype_VideoEncode
                int engIdx = name.IndexOf("_luid_", StringComparison.Ordinal);
                string engine = engIdx >= 0 ? name[(engIdx + 1)..] : name;
                perEngine[engine] = perEngine.GetValueOrDefault(engine) + item->Value;
                if (name.StartsWith(_pidPrefix, StringComparison.Ordinal))
                {
                    ownPerEngine[engine] = ownPerEngine.GetValueOrDefault(engine) + item->Value;
                    if (name.EndsWith("VideoEncode", StringComparison.OrdinalIgnoreCase) || name.Contains("Codec", StringComparison.OrdinalIgnoreCase))
                        encode = Math.Max(encode, item->Value);
                }
            }
            double sys = perEngine.Count > 0 ? perEngine.Values.Max() : 0;
            double own = ownPerEngine.Count > 0 ? ownPerEngine.Values.Max() : 0;
            return (Math.Clamp(own, 0, 100), Math.Clamp(sys, 0, 100), Math.Clamp(encode, 0, 100));
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    /// <summary>Private working set = the "Memory" column in Task Manager (physically used, not just reserved).</summary>
    private long PrivateWorkingSet()
    {
        var c = new ProcessMemoryCountersEx2 { cb = (uint)Marshal.SizeOf<ProcessMemoryCountersEx2>() };
        if (GetProcessMemoryInfo(_process.Handle, ref c, c.cb) && c.PrivateWorkingSetSize > 0) return (long)c.PrivateWorkingSetSize;
        return _process.WorkingSet64;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessMemoryCountersEx2
    {
        public uint cb; public uint PageFaultCount; public nuint PeakWorkingSetSize; public nuint WorkingSetSize;
        public nuint QuotaPeakPagedPoolUsage; public nuint QuotaPagedPoolUsage; public nuint QuotaPeakNonPagedPoolUsage;
        public nuint QuotaNonPagedPoolUsage; public nuint PagefileUsage; public nuint PeakPagefileUsage; public nuint PrivateUsage;
        public nuint PrivateWorkingSetSize; public ulong SharedCommitUsage;
    }

    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool GetProcessMemoryInfo(IntPtr process, ref ProcessMemoryCountersEx2 counters, uint size);

    public void Dispose()
    {
        if (_query != IntPtr.Zero) PdhCloseQuery(_query);
        _query = IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PdhItem { public IntPtr Name; public uint Status; private uint _pad; public double Value; }

    private const uint PDH_FMT_DOUBLE = 0x00000200;
    private const int PDH_MORE_DATA = unchecked((int)0x800007D2);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern int PdhOpenQueryW(string? source, IntPtr user, out IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern int PdhAddEnglishCounterW(IntPtr query, string path, IntPtr user, out IntPtr counter);
    [DllImport("pdh.dll")] private static extern int PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern int PdhGetFormattedCounterArrayW(IntPtr counter, uint format, ref uint bufferSize, ref uint itemCount, IntPtr buffer);
    [DllImport("pdh.dll")] private static extern int PdhCloseQuery(IntPtr query);
}
