using System.Diagnostics;
using System.Globalization;
using System.Management;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;
using XboxPcX.Core.Infrastructure;

namespace XboxPcX.Core.Hardware;

public static class HardwareProbe
{
    public static IHardwareProbe CreateForCurrentOs() =>
        OperatingSystem.IsWindows() ? new WindowsHardwareProbe() : new GenericHardwareProbe();

    internal static void FillCommon(HardwareReport r)
    {
        var f = new List<string>();
        if (Sse42.IsSupported) f.Add("SSE4.2");
        if (Avx.IsSupported) f.Add("AVX");
        if (Avx2.IsSupported) f.Add("AVX2");
        if (Fma.IsSupported) f.Add("FMA3");
        if (Bmi2.IsSupported) f.Add("BMI2");
        if (Avx512F.IsSupported) f.Add("AVX-512F");
        if (Popcnt.IsSupported) f.Add("POPCNT");
        if (Aes.IsSupported) f.Add("AES-NI");
        r.CpuFeatures = f;
        r.HasAvx2 = Avx2.IsSupported;
        r.CpuThreads = Environment.ProcessorCount;
        r.VisibleRamBytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (!d.IsReady || d.DriveType is not (DriveType.Fixed or DriveType.Removable)) continue;
                if (d.TotalSize < 1L << 30) continue; // skip tiny/system pseudo volumes
                r.Drives.Add(new DriveReport { Name = d.Name, Format = d.DriveFormat, TotalBytes = d.TotalSize, FreeBytes = d.AvailableFreeSpace });
            }
            catch { }
        }
    }
}

/// <summary>Used on non-Windows systems (tests, CI). GPU and DirectX details are reported as unknown.</summary>
public sealed class GenericHardwareProbe : IHardwareProbe
{
    public HardwareReport Collect()
    {
        var r = new HardwareReport { OsName = RuntimeInformation.OSDescription, IsWindows = false, DirectXSummary = "Not available (not Windows)" };
        HardwareProbe.FillCommon(r);
        try
        {
            if (File.Exists("/proc/cpuinfo"))
            {
                var lines = File.ReadAllLines("/proc/cpuinfo");
                r.CpuName = lines.FirstOrDefault(l => l.StartsWith("model name"))?.Split(':', 2)[1].Trim() ?? r.CpuName;
                var cores = lines.FirstOrDefault(l => l.StartsWith("cpu cores"))?.Split(':', 2)[1].Trim();
                if (int.TryParse(cores, out var c)) r.CpuCores = c;
            }
            if (File.Exists("/proc/meminfo"))
            {
                var m = Regex.Match(File.ReadAllText("/proc/meminfo"), @"MemTotal:\s+(\d+) kB");
                if (m.Success) r.InstalledRamBytes = long.Parse(m.Groups[1].Value) * 1024;
            }
        }
        catch (Exception ex) { r.ProbeErrors.Add("CPU/RAM: " + ex.Message); }
        r.ProbeErrors.Add("GPU and Direct3D 12 detection needs Windows.");
        return r;
    }
}

[SupportedOSPlatform("windows")]
public sealed class WindowsHardwareProbe : IHardwareProbe
{
    public HardwareReport Collect()
    {
        var r = new HardwareReport { IsWindows = true };
        HardwareProbe.FillCommon(r);
        Try(r, "System", () =>
        {
            foreach (var o in Query("SELECT Manufacturer, Model FROM Win32_ComputerSystem"))
            {
                r.Manufacturer = Str(o, "Manufacturer") ?? r.Manufacturer;
                r.Model = Str(o, "Model") ?? r.Model;
            }
        });
        Try(r, "CPU", () =>
        {
            foreach (var o in Query("SELECT Name, NumberOfCores, NumberOfLogicalProcessors, MaxClockSpeed FROM Win32_Processor"))
            {
                r.CpuName = Str(o, "Name")?.Trim() ?? r.CpuName;
                r.CpuCores = (r.CpuCores ?? 0) + Convert.ToInt32(o["NumberOfCores"] ?? 0);
                r.CpuMaxMhz = Convert.ToInt32(o["MaxClockSpeed"] ?? 0);
            }
        });
        Try(r, "RAM", () =>
        {
            long total = 0;
            foreach (var o in Query("SELECT Capacity FROM Win32_PhysicalMemory")) total += Convert.ToInt64(o["Capacity"] ?? 0L);
            r.InstalledRamBytes = total;
        });
        Try(r, "Windows", () =>
        {
            foreach (var o in Query("SELECT Caption, BuildNumber, OSArchitecture FROM Win32_OperatingSystem"))
            {
                r.OsName = Str(o, "Caption")?.Trim() ?? r.OsName;
                if (int.TryParse(Str(o, "BuildNumber"), out var b)) r.WindowsBuild = b;
                r.Is64BitOs = Str(o, "OSArchitecture")?.Contains("64") ?? r.Is64BitOs;
            }
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            r.WindowsDisplayVersion = key?.GetValue("DisplayVersion") as string;
            if (key?.GetValue("UBR") is int ubr) r.OsName += $" (build {r.WindowsBuild}.{ubr})";
        });

        var wmiDrivers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        Try(r, "GPU drivers", () =>
        {
            foreach (var o in Query("SELECT Name, DriverVersion FROM Win32_VideoController"))
                if (Str(o, "Name") is { } n && Str(o, "DriverVersion") is { } v) wmiDrivers[n.Trim()] = v;
        });
        Try(r, "Direct3D 12", () => ProbeD3D12(r, wmiDrivers));
        Try(r, "nvidia-smi", () => ProbeNvidiaSmi(r));

        var best = r.PrimaryGpu;
        r.DirectXSummary = best?.MaxFeatureLevel is { } fl
            ? $"DirectX 12 · feature level {fl} · Shader Model {best.ShaderModel ?? "?"}"
            : "Direct3D 12 could not be queried";
        return r;
    }

    private static void Try(HardwareReport r, string what, Action a)
    {
        try { a(); }
        catch (Exception ex)
        {
            r.ProbeErrors.Add($"{what}: {ex.Message}");
            Log.Warn("Hardware", $"{what} probe failed", ex);
        }
    }

    private static IEnumerable<ManagementBaseObject> Query(string wql)
    {
        using var searcher = new ManagementObjectSearcher(wql);
        foreach (var o in searcher.Get()) yield return o;
    }

    private static string? Str(ManagementBaseObject o, string p) => o[p]?.ToString();

    /// <summary>"32.0.15.6094" (Windows driver version) → "560.94" (NVIDIA's version number).</summary>
    public static string? NvidiaVersionFromWindows(string? windowsVersion)
    {
        if (windowsVersion is null) return null;
        var parts = windowsVersion.Split('.');
        if (parts.Length < 4) return null;
        var digits = parts[2] + parts[3].PadLeft(4, '0');
        if (digits.Length < 5) return null;
        var last5 = digits[^5..];
        return $"{int.Parse(last5[..3], CultureInfo.InvariantCulture)}.{last5[3..]}";
    }

    private static void ProbeD3D12(HardwareReport r, Dictionary<string, string> wmiDrivers)
    {
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        for (uint i = 0; factory.EnumAdapters1(i, out var adapter).Success; i++)
        {
            using (adapter)
            {
                var d = adapter.Description1;
                var gpu = new GpuInfo
                {
                    Name = d.Description.Trim(),
                    VendorId = d.VendorId,
                    DedicatedVideoMemory = (long)(ulong)d.DedicatedVideoMemory,
                    IsSoftware = (d.Flags & AdapterFlags.Software) != 0,
                };
                // Windows' software rasterizer ("Microsoft Basic Render Driver") is not a graphics card; leave it out of the list.
                if (gpu.IsSoftware) continue;
                if (wmiDrivers.TryGetValue(gpu.Name, out var drv))
                    gpu.DriverVersion = gpu.VendorId == 0x10DE ? $"{NvidiaVersionFromWindows(drv)} ({drv})" : drv;
                if (D3D12.D3D12CreateDevice(adapter, FeatureLevel.Level_11_0, out ID3D12Device? device).Success && device is not null)
                {
                    using (device)
                    {
                        try { gpu.MaxFeatureLevel = GraphicsDiagnostics.MaxFeatureLevel(device); } catch { }
                        foreach (var sm in new[] { ShaderModel.Model6_9, ShaderModel.Model6_8, ShaderModel.Model6_7, ShaderModel.Model6_6, ShaderModel.Model6_5, ShaderModel.Model6_4, ShaderModel.Model6_3, ShaderModel.Model6_2, ShaderModel.Model6_1, ShaderModel.Model6_0 })
                        {
                            try
                            {
                                var got = device.CheckHighestShaderModel(sm);
                                var raw = (int)got; // 0x66 = 6.6
                                if (raw > 0) { gpu.ShaderModel = $"{raw >> 4}.{raw & 0xF}"; break; }
                            }
                            catch { /* runtime doesn't know this model; try a lower one */ }
                        }
                        try { gpu.MeshShaderTier = (int)device.Options7.MeshShaderTier >= 10 ? (int)device.Options7.MeshShaderTier / 10 : (int)device.Options7.MeshShaderTier; } catch { }
                        try { gpu.RaytracingTier = GpuInfo.RaytracingTierName((int)device.Options5.RaytracingTier); } catch { }
                        try { gpu.GpuUploadHeaps = device.Options16.GPUUploadHeapSupported; } catch { }
                    }
                }
                r.Gpus.Add(gpu);
            }
        }
    }

    private static void ProbeNvidiaSmi(HardwareReport r)
    {
        if (!r.Gpus.Any(g => g.VendorId == 0x10DE)) return;
        // Only the copies the NVIDIA driver installs; never a program from PATH or the current folder.
        var candidates = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "nvidia-smi.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NVIDIA Corporation", "NVSMI", "nvidia-smi.exe"),
        };
        var exe = candidates.FirstOrDefault(File.Exists);
        if (exe is null) return;
        var psi = new ProcessStartInfo(exe, "-q -d MEMORY") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEndAsync();
        if (!p.WaitForExit(8000)) { try { p.Kill(); } catch { } return; }
        var text = output.Result;
        var nv = r.Gpus.Where(g => g.VendorId == 0x10DE).OrderByDescending(g => g.DedicatedVideoMemory).First();
        var bar = Regex.Match(text, @"BAR1 Memory Usage[\s\S]*?Total\s*:\s*(\d+)\s*MiB");
        if (bar.Success) nv.Bar1Bytes = long.Parse(bar.Groups[1].Value) * 1024 * 1024;
        var fb = Regex.Match(text, @"FB Memory Usage[\s\S]*?Total\s*:\s*(\d+)\s*MiB");
        if (fb.Success) nv.BoardMemoryBytes = long.Parse(fb.Groups[1].Value) * 1024 * 1024;
    }
}
