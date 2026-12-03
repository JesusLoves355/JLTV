namespace XboxPcX.Core.Hardware;

public sealed class GpuInfo
{
    public string Name { get; set; } = "Unknown GPU";
    public uint VendorId { get; set; }
    public string Vendor => VendorId switch { 0x10DE => "NVIDIA", 0x1002 => "AMD", 0x8086 => "Intel", 0x1414 => "Microsoft", _ => VendorId == 0 ? "Unknown" : $"0x{VendorId:X4}" };
    public long DedicatedVideoMemory { get; set; }
    public string? DriverVersion { get; set; }
    public bool IsSoftware { get; set; }
    public string? MaxFeatureLevel { get; set; }
    /// <summary>e.g. "6.8"; null when D3D12 could not be queried.</summary>
    public string? ShaderModel { get; set; }
    public int? MeshShaderTier { get; set; }
    public string? RaytracingTier { get; set; }
    public bool? GpuUploadHeaps { get; set; }
    public long? Bar1Bytes { get; set; }
    public bool? ResizableBar => Bar1Bytes is null || DedicatedVideoMemory <= 0 ? null : Bar1Bytes >= DedicatedVideoMemory * 9 / 10;

    public double VramGb => DedicatedVideoMemory / 1024d / 1024 / 1024;
    public bool D3D12Queried => ShaderModel is not null;

    public double? ShaderModelNumber =>
        double.TryParse(ShaderModel, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : null;
}

public sealed class DriveReport
{
    public string Name { get; set; } = "";
    public string Format { get; set; } = "";
    public long TotalBytes { get; set; }
    public long FreeBytes { get; set; }
    public double FreeGb => FreeBytes / 1024d / 1024 / 1024;
    public double TotalGb => TotalBytes / 1024d / 1024 / 1024;
}

public sealed class HardwareReport
{
    public string Manufacturer { get; set; } = "Unknown";
    public string Model { get; set; } = "Unknown";
    public string CpuName { get; set; } = "Unknown CPU";
    public int? CpuCores { get; set; }
    public int CpuThreads { get; set; } = Environment.ProcessorCount;
    public int? CpuMaxMhz { get; set; }
    public List<string> CpuFeatures { get; set; } = new();
    public bool HasAvx2 { get; set; }
    public long InstalledRamBytes { get; set; }
    public long VisibleRamBytes { get; set; }
    public List<GpuInfo> Gpus { get; set; } = new();
    public List<DriveReport> Drives { get; set; } = new();
    public string OsName { get; set; } = "Unknown OS";
    public int? WindowsBuild { get; set; }
    public string? WindowsDisplayVersion { get; set; }
    public bool Is64BitOs { get; set; } = Environment.Is64BitOperatingSystem;
    public bool IsWindows { get; set; }
    public string DirectXSummary { get; set; } = "Unknown";
    public List<string> ProbeErrors { get; set; } = new();
    public DateTimeOffset CollectedAt { get; set; } = DateTimeOffset.Now;

    public double InstalledRamGb => (InstalledRamBytes > 0 ? InstalledRamBytes : VisibleRamBytes) / 1024d / 1024 / 1024;

    /// <summary>The GPU XSEmu would use: the hardware adapter with the most dedicated VRAM.</summary>
    public GpuInfo? PrimaryGpu => Gpus.Where(g => !g.IsSoftware).OrderByDescending(g => g.DedicatedVideoMemory).FirstOrDefault();
}

public interface IHardwareProbe
{
    HardwareReport Collect();
}
