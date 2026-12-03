namespace XboxPcX.Core.Hardware;

public enum ProfileTier { Unknown, BelowMinimum, Minimum, Recommended }

/// <summary>One setting the app chooses for this PC, with the reason. <see cref="Automatic"/> settings are applied by the app.</summary>
public sealed record ProfileAdjustment(string Name, string Value, string Reason, bool Automatic);

/// <summary>
/// Adapts PROJECT XBOX PC X to the PC it runs on. It decides the hardware tier, refuses game launches below the
/// 16 GB RAM minimum, picks the graphics card XSEmu should use, and tunes the app itself. It cannot lower what
/// a game needs; it only sets up the parts this app controls and says plainly what the hardware limits.
/// </summary>
public sealed class HardwareProfile
{
    /// <summary>Hard minimum to launch games. Matches the XSEmu Core's 16 GB reference PC.</summary>
    public const double MinimumRamGb = 16;
    /// <summary>Some XSEmu memory models need 32 GB (XSEmu v0.4.0 notes).</summary>
    public const double FullRamGb = 32;
    public const double RecommendedVramGb = 8;

    public ProfileTier Tier { get; init; }
    public bool MeetsMinimum { get; init; }
    public double RamGb { get; init; }
    public string Summary { get; init; } = "";
    public string MinimumReason { get; init; } = "";
    /// <summary>The adapter XSEmu should run on (most dedicated VRAM, hardware only).</summary>
    public GpuInfo? TargetGpu { get; init; }
    /// <summary>True when there is more than one hardware GPU, so Windows must be told which one to use.</summary>
    public bool HybridGraphics { get; init; }
    /// <summary>Whether the app's own animations should be on for this PC.</summary>
    public bool AppAnimations { get; init; }
    public List<ProfileAdjustment> Adjustments { get; init; } = new();
    public List<string> Limits { get; init; } = new();

    /// <summary>
    /// RAM counted against the minimum. Windows hides a little of the installed RAM (firmware, integrated graphics),
    /// so a 16 GB PC can show 15.3 GB: we use the installed amount when known and allow 1 GB of reserve otherwise.
    /// </summary>
    public static bool RamMeetsMinimum(HardwareReport r, out double ramGb)
    {
        const double gib = 1024d * 1024 * 1024;
        if (r.InstalledRamBytes > 0) { ramGb = r.InstalledRamBytes / gib; return ramGb >= MinimumRamGb - 0.05; }
        ramGb = r.VisibleRamBytes / gib;
        return ramGb >= MinimumRamGb - 1;
    }

    public static HardwareProfile Build(HardwareReport? r)
    {
        if (r is null || (r.InstalledRamBytes <= 0 && r.VisibleRamBytes <= 0))
            return new HardwareProfile
            {
                Tier = ProfileTier.Unknown, MeetsMinimum = false, AppAnimations = true,
                Summary = "Hardware not scanned yet.",
                MinimumReason = "Scan the hardware first: game launches need at least 16 GB of RAM.",
            };

        var meets = RamMeetsMinimum(r, out var ram);
        var hw = r.Gpus.Where(g => !g.IsSoftware).ToList();
        var target = hw.OrderByDescending(g => g.DedicatedVideoMemory)
                       .ThenByDescending(g => g.ShaderModelNumber ?? 0)
                       .FirstOrDefault();
        var hybrid = hw.Count(g => g.DedicatedVideoMemory > 0 || g.D3D12Queried) > 1;
        var adjustments = new List<ProfileAdjustment>();
        var limits = new List<string>();

        // 1. Graphics card
        if (target is not null)
        {
            adjustments.Add(new("Graphics card for XSEmu", target.Name,
                hybrid
                    ? $"This PC has {hw.Count} graphics adapters. XSEmu gets Windows' \"High performance\" graphics setting (applied when it's installed and before each launch) so it runs on the one with the most video memory ({target.VramGb:0.#} GB), not the built-in graphics."
                    : "Only one graphics card, so Windows needs no extra setting.",
                Automatic: hybrid));
            if (target.VramGb > 0 && target.VramGb < RecommendedVramGb - 0.5)
                limits.Add($"{target.VramGb:0.#} GB of video memory is below the 8 GB the XSEmu Core is designed for. Expect missing or slow graphics.");
            if (target.D3D12Queried && ((target.ShaderModelNumber ?? 0) < 6.6 - 1e-9 || (target.MeshShaderTier ?? 0) < 1))
                limits.Add("This graphics card lacks Shader Model 6.6 or mesh shaders, which XSEmu requires. Update the driver; if that doesn't help, games can't run on it.");
        }
        else limits.Add("No hardware graphics card was detected. XSEmu needs a Direct3D 12 GPU.");

        // 2. Memory
        if (!meets)
            limits.Insert(0, $"{ram:0.#} GB of RAM is below the 16 GB minimum. Game launches are blocked on this PC.");
        else if (ram < FullRamGb - 1)
        {
            adjustments.Add(new("Memory mode", "16 GB mode",
                $"{ram:0.#} GB of RAM meets the minimum. XSEmu memory models that need 32 GB won't be available, and other programs should be closed while a game runs.",
                Automatic: false));
        }
        else adjustments.Add(new("Memory mode", "Full (32 GB)", $"{ram:0.#} GB of RAM: every XSEmu memory model fits.", Automatic: false));

        // 3. CPU
        if (r.CpuCores > 0 && r.CpuCores < 8)
            limits.Add($"{r.CpuCores} CPU cores: Xbox Series X games expect 7 cores of their own, so they may stutter.");
        if (!r.HasAvx2) limits.Add("This CPU lacks AVX2. Xbox game code is built for CPUs that have it and will crash without it.");

        // 4. Resizable BAR
        if (target?.ResizableBar == false)
            limits.Add("Resizable BAR is off. Turn it on in the BIOS; XSEmu's GPU upload heaps depend on it.");

        // 5. The app itself
        var lowEnd = r.CpuThreads is > 0 and < 8 || target is null || target.DedicatedVideoMemory < 2L * 1024 * 1024 * 1024 || !meets;
        adjustments.Add(new("App animations", lowEnd ? "Off" : "On",
            lowEnd ? "Turned off to keep this PC's CPU and GPU free for XSEmu." : "This PC has headroom for the interface's animations.",
            Automatic: true));

        // 6. Disk
        var systemRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? "";
        var sys = r.Drives.FirstOrDefault(d => systemRoot.Length > 0 && d.Name.StartsWith(systemRoot, StringComparison.OrdinalIgnoreCase))
                  ?? r.Drives.OrderByDescending(d => d.FreeBytes).FirstOrDefault();
        if (sys is not null && sys.FreeBytes < 200L * 1024 * 1024 * 1024)
            limits.Add($"{sys.Name} has {sys.FreeBytes / 1024d / 1024 / 1024:0} GB free. A large game plus shader caches can need 200 GB.");

        var tier = !meets ? ProfileTier.BelowMinimum
            : ram >= FullRamGb - 1 && target is not null && target.VramGb >= RecommendedVramGb - 0.5 && r.CpuCores >= 8 ? ProfileTier.Recommended
            : ProfileTier.Minimum;

        return new HardwareProfile
        {
            Tier = tier, MeetsMinimum = meets, RamGb = ram, TargetGpu = target, HybridGraphics = hybrid,
            AppAnimations = !lowEnd, Adjustments = adjustments, Limits = limits,
            MinimumReason = meets ? $"{ram:0.#} GB of RAM meets the 16 GB minimum." : $"{ram:0.#} GB of RAM is below the 16 GB minimum, so games can't be launched on this PC.",
            Summary = tier switch
            {
                ProfileTier.Recommended => "Recommended: this PC meets the XSEmu Core's full design target.",
                ProfileTier.Minimum => "Minimum: this PC can launch games, with the limits listed.",
                _ => "Below minimum: at least 16 GB of RAM is needed to launch games.",
            },
        };
    }
}
