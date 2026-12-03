using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace XboxPcX.Core.Hardware;

/// <summary>One sample. Every value is measured; anything the PC doesn't expose stays null and is shown as "not available".</summary>
public sealed record PerfSample(
    DateTimeOffset Time,
    double? CpuPercent,
    double? RamUsedPercent,
    long? RamAvailableBytes,
    long? CommitBytes,
    double? GpuPercent,
    double? GpuTempC,
    long? VramUsedBytes,
    long? VramTotalBytes,
    long? SystemDriveFreeBytes,
    long AppWorkingSetBytes,
    double? AppCpuPercent,
    double? CoreFps,
    double? CoreFrameMs);

public interface IGpuSampler { (double? Util, double? TempC, long? VramUsed, long? VramTotal) Sample(); }

/// <summary>
/// GPU load, temperature and VRAM from nvidia-smi, the tool the NVIDIA driver installs (only from System32 or the
/// NVSMI folder, never from PATH). Other vendors: nothing, so the monitor shows "not available".
/// </summary>
public sealed class NvidiaSmiSampler : IGpuSampler
{
    private readonly string? _exe;
    public NvidiaSmiSampler()
    {
        if (!OperatingSystem.IsWindows()) return;
        _exe = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "nvidia-smi.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NVIDIA Corporation", "NVSMI", "nvidia-smi.exe"),
        }.FirstOrDefault(File.Exists);
    }
    public bool Available => _exe is not null;

    public (double?, double?, long?, long?) Sample()
    {
        if (_exe is null) return (null, null, null, null);
        try
        {
            var psi = new ProcessStartInfo(_exe, "--query-gpu=utilization.gpu,temperature.gpu,memory.used,memory.total --format=csv,noheader,nounits")
            { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
            using var p = Process.Start(psi)!;
            var text = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(3000)) { try { p.Kill(); } catch { } return (null, null, null, null); }
            return Parse(text);
        }
        catch { return (null, null, null, null); }
    }

    /// <summary>Parses the first GPU line of "util, temp, used MiB, total MiB". "[N/A]" fields become null.</summary>
    public static (double?, double?, long?, long?) Parse(string csv)
    {
        var line = csv.Split('\n').FirstOrDefault(l => l.Trim().Length > 0);
        if (line is null) return (null, null, null, null);
        var f = line.Split(',').Select(s => s.Trim()).ToArray();
        double? D(int i) => i < f.Length && double.TryParse(f[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;
        return (D(0), D(1), D(2) is { } u ? (long)(u * 1024 * 1024) : null, D(3) is { } t ? (long)(t * 1024 * 1024) : null);
    }
}

/// <summary>Whole-PC CPU usage from two readings of idle vs total time (GetSystemTimes on Windows, /proc/stat on Linux).</summary>
public sealed class CpuSampler
{
    private (ulong Idle, ulong Total)? _last;

    [DllImport("kernel32.dll")] private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

    public static (ulong Idle, ulong Total)? ReadTimes()
    {
        try
        {
            if (OperatingSystem.IsWindows())
                return GetSystemTimes(out var idle, out var kernel, out var user) ? ((ulong)idle, (ulong)(kernel + user)) : null; // kernel time includes idle
            if (File.Exists("/proc/stat")) return ParseProcStat(File.ReadLines("/proc/stat").First());
        }
        catch { }
        return null;
    }

    public static (ulong Idle, ulong Total)? ParseProcStat(string cpuLine)
    {
        var parts = cpuLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 5 || parts[0] != "cpu") return null;
        var vals = parts.Skip(1).Take(8).Select(ulong.Parse).ToArray();
        var idle = vals[3] + (vals.Length > 4 ? vals[4] : 0);
        return (idle, (ulong)vals.Aggregate(0UL, (a, b) => a + b));
    }

    public static double? Percent((ulong Idle, ulong Total) a, (ulong Idle, ulong Total) b)
    {
        var total = b.Total - a.Total;
        if (b.Total <= a.Total || total == 0) return null;
        return Math.Clamp(100.0 * (total - (b.Idle - a.Idle)) / total, 0, 100);
    }

    public double? Sample()
    {
        var now = ReadTimes();
        if (now is null) return null;
        var r = _last is { } l ? Percent(l, now.Value) : null;
        _last = now;
        return r;
    }
}

/// <summary>Collects samples into a bounded history and exports CSV.</summary>
public sealed class SystemMonitor
{
    public const int MaxSamples = 1800; // one hour at 2 s
    private readonly CpuSampler _cpu = new();
    private readonly IGpuSampler? _gpu;
    private readonly Process _self = Process.GetCurrentProcess();
    private TimeSpan _lastAppCpu;
    private DateTime _lastAppTime;
    private readonly List<PerfSample> _history = new();
    private readonly object _lock = new();

    /// <summary>The Core's latest measured frame stats, set while a Core session runs. Null otherwise: no FPS is ever estimated.</summary>
    public Func<(double? Fps, double? FrameMs)>? CoreStats { get; set; }

    public SystemMonitor(IGpuSampler? gpu = null)
    {
        _gpu = gpu;
        _lastAppCpu = _self.TotalProcessorTime;
        _lastAppTime = DateTime.UtcNow;
    }

    public IReadOnlyList<PerfSample> History { get { lock (_lock) return _history.ToList(); } }

    public PerfSample Sample()
    {
        var mem = MemoryProbe.Read();
        var (gu, gt, vu, vt) = _gpu?.Sample() ?? (null, null, null, null);
        _self.Refresh();
        var now = DateTime.UtcNow;
        var appCpu = _self.TotalProcessorTime;
        var elapsed = (now - _lastAppTime).TotalMilliseconds;
        double? appPct = elapsed > 0 ? Math.Clamp(100.0 * (appCpu - _lastAppCpu).TotalMilliseconds / elapsed / Environment.ProcessorCount, 0, 100) : null;
        _lastAppCpu = appCpu; _lastAppTime = now;
        long? free = null;
        try { free = new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory) is { Length: > 0 } root ? root : "/").AvailableFreeSpace; } catch { }
        var core = CoreStats?.Invoke();
        var s = new PerfSample(DateTimeOffset.Now, _cpu.Sample(), mem.UsedPercent, mem.AvailablePhysical, mem.CommitTotal, gu, gt, vu, vt, free,
            _self.WorkingSet64, appPct, core?.Fps, core?.FrameMs);
        lock (_lock)
        {
            _history.Add(s);
            if (_history.Count > MaxSamples) _history.RemoveRange(0, _history.Count - MaxSamples);
        }
        return s;
    }

    public static string ToCsv(IEnumerable<PerfSample> samples)
    {
        var sb = new StringBuilder("time,cpu_percent,ram_used_percent,ram_available_mb,commit_mb,gpu_percent,gpu_temp_c,vram_used_mb,vram_total_mb,system_drive_free_gb,app_working_set_mb,app_cpu_percent,core_fps,core_frame_ms\n");
        static string N(double? v, string fmt = "0.0") => v?.ToString(fmt, CultureInfo.InvariantCulture) ?? "";
        static string Mb(long? v) => v is { } x ? (x / 1048576.0).ToString("0", CultureInfo.InvariantCulture) : "";
        foreach (var s in samples)
            sb.Append(s.Time.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture)).Append(',')
              .Append(N(s.CpuPercent)).Append(',').Append(N(s.RamUsedPercent)).Append(',').Append(Mb(s.RamAvailableBytes)).Append(',').Append(Mb(s.CommitBytes)).Append(',')
              .Append(N(s.GpuPercent)).Append(',').Append(N(s.GpuTempC)).Append(',').Append(Mb(s.VramUsedBytes)).Append(',').Append(Mb(s.VramTotalBytes)).Append(',')
              .Append(s.SystemDriveFreeBytes is { } f ? (f / 1073741824.0).ToString("0.0", CultureInfo.InvariantCulture) : "").Append(',')
              .Append(Mb(s.AppWorkingSetBytes)).Append(',').Append(N(s.AppCpuPercent)).Append(',').Append(N(s.CoreFps)).Append(',').Append(N(s.CoreFrameMs, "0.00")).Append('\n');
        return sb.ToString();
    }
}
