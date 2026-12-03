using System.Diagnostics;
using System.Runtime.InteropServices;

namespace XboxPcX.Core.Hardware;

/// <summary>Memory as the OS reports it right now. Fields are null when the OS doesn't expose them.</summary>
public sealed record MemorySnapshot(
    long? TotalPhysical,
    long? AvailablePhysical,
    long? CommitLimit,
    long? CommitTotal,
    long? TotalVirtual,
    long? AvailableVirtual,
    int? LoadPercent,
    string Source)
{
    public double? UsedPercent => TotalPhysical is > 0 && AvailablePhysical is { } a ? 100.0 * (TotalPhysical.Value - a) / TotalPhysical.Value : null;
    public long? CommitHeadroom => CommitLimit is { } l && CommitTotal is { } t ? l - t : null;
}

/// <summary>Reads memory from Windows (GlobalMemoryStatusEx + GetPerformanceInfo) or Linux (/proc/meminfo).</summary>
public static class MemoryProbe
{
    public static MemorySnapshot Read()
    {
        try
        {
            if (OperatingSystem.IsWindows()) return ReadWindows();
            if (File.Exists("/proc/meminfo")) return ParseProcMeminfo(File.ReadAllText("/proc/meminfo"));
        }
        catch (Exception ex) { Infrastructure.Log.Warn("Memory", "Memory probe failed: " + ex.Message); }
        return new(null, null, null, null, null, null, null, "unavailable");
    }

    public static MemorySnapshot ParseProcMeminfo(string text)
    {
        var kv = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var line in text.Split('\n'))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var parts = line[(colon + 1)..].Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length > 0 && long.TryParse(parts[0], out var v)) kv[line[..colon]] = parts.Length > 1 && parts[1] == "kB" ? v * 1024 : v;
        }
        long? Get(string k) => kv.TryGetValue(k, out var v) ? v : null;
        var total = Get("MemTotal");
        var avail = Get("MemAvailable");
        return new(total, avail, Get("CommitLimit"), Get("Committed_AS"), null, null,
            total is > 0 && avail is { } a ? (int)Math.Round(100.0 * (total.Value - a) / total.Value) : null, "/proc/meminfo");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength, dwMemoryLoad;
        public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PERFORMANCE_INFORMATION
    {
        public uint cb;
        public nuint CommitTotal, CommitLimit, CommitPeak, PhysicalTotal, PhysicalAvailable, SystemCache, KernelTotal, KernelPaged, KernelNonpaged, PageSize;
        public uint HandleCount, ProcessCount, ThreadCount;
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX m);
    [DllImport("psapi.dll", SetLastError = true)] private static extern bool GetPerformanceInfo(out PERFORMANCE_INFORMATION p, uint cb);

    private static MemorySnapshot ReadWindows()
    {
        var m = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (!GlobalMemoryStatusEx(ref m)) throw new InvalidOperationException("GlobalMemoryStatusEx failed: " + Marshal.GetLastWin32Error());
        long? commitLimit = (long)m.ullTotalPageFile, commitTotal = (long)(m.ullTotalPageFile - m.ullAvailPageFile);
        if (GetPerformanceInfo(out var p, (uint)Marshal.SizeOf<PERFORMANCE_INFORMATION>()))
        {
            var page = (long)p.PageSize;
            commitLimit = (long)p.CommitLimit * page;
            commitTotal = (long)p.CommitTotal * page;
        }
        return new((long)m.ullTotalPhys, (long)m.ullAvailPhys, commitLimit, commitTotal, (long)m.ullTotalVirtual, (long)m.ullAvailVirtual,
            (int)m.dwMemoryLoad, "GlobalMemoryStatusEx + GetPerformanceInfo");
    }
}

public sealed record AllocationTestResult(long RequestedBytes, long AllocatedBytes, bool Succeeded, double Milliseconds, string Detail);

/// <summary>
/// Commits and touches a block of memory, then frees it: shows whether the PC can actually hand out that much right
/// now (title memory is committed up front by the Core). Bounded so it can't push the PC into paging.
/// </summary>
public static class AllocationTest
{
    public const long ChunkBytes = 64L << 20;

    public static long SafeSize(MemorySnapshot m, long requested)
    {
        if (m.AvailablePhysical is not { } avail) return Math.Min(requested, 512L << 20);
        var cap = Math.Max(0, avail - (2L << 30)); // always leave 2 GB of physical memory
        if (m.CommitHeadroom is { } h) cap = Math.Min(cap, Math.Max(0, h - (2L << 30)));
        return Math.Min(requested, cap) / ChunkBytes * ChunkBytes;
    }

    public static AllocationTestResult Run(long requested, CancellationToken ct = default)
    {
        var size = SafeSize(MemoryProbe.Read(), requested);
        if (size < ChunkBytes) return new(requested, 0, false, 0, "Not enough free memory to test safely (2 GB is always left free).");
        var chunks = new List<IntPtr>();
        var sw = Stopwatch.StartNew();
        long done = 0;
        try
        {
            while (done < size && !ct.IsCancellationRequested)
            {
                var p = Marshal.AllocHGlobal((nint)ChunkBytes);
                chunks.Add(p);
                unsafe
                {
                    var b = (byte*)p;
                    for (long i = 0; i < ChunkBytes; i += 4096) b[i] = 1; // touch every page so it is really backed
                }
                done += ChunkBytes;
            }
            sw.Stop();
            var gbps = done / 1024d / 1024 / 1024 / Math.Max(sw.Elapsed.TotalSeconds, 1e-6);
            return new(requested, done, done >= size, sw.Elapsed.TotalMilliseconds,
                $"Committed and touched {done / 1024d / 1024 / 1024:0.00} GB in {sw.Elapsed.TotalMilliseconds:0} ms ({gbps:0.0} GB/s), then freed it.");
        }
        catch (OutOfMemoryException)
        {
            return new(requested, done, false, sw.Elapsed.TotalMilliseconds, $"Allocation failed after {done / 1024d / 1024 / 1024:0.00} GB: out of memory.");
        }
        finally
        {
            foreach (var p in chunks) Marshal.FreeHGlobal(p);
        }
    }
}

public sealed record CpuArchitectureInfo(string OsArchitecture, string ProcessArchitecture, bool IsEmulated, bool Is64BitProcess, int LogicalProcessors, string Detail);

public static class CpuArchitecture
{
    public static CpuArchitectureInfo Read()
    {
        var os = RuntimeInformation.OSArchitecture;
        var proc = RuntimeInformation.ProcessArchitecture;
        // An x64 process on an Arm64 OS runs under emulation; the Core would too.
        var emulated = os == Architecture.Arm64 && proc == Architecture.X64;
        return new(os.ToString(), proc.ToString(), emulated, Environment.Is64BitProcess, Environment.ProcessorCount,
            emulated ? "x64 code runs under Arm64 emulation here; the XSEmu Core needs a native x64 CPU."
            : os == Architecture.X64 ? "Native x64: matches the Xbox Series X|S CPU architecture." : $"{os}: the XSEmu Core is x64-only.");
    }
}
