namespace XboxPcX.Core.Hardware;

public enum CheckState { Pass, Partial, Fail, Unknown }

public sealed record ScoreCriterion(string Name, string Requirement, string Source, int MaxPoints, int Points, CheckState State, string Detail);

public sealed record CompatibilityScore(int Score, int Max, int UnknownPoints, IReadOnlyList<ScoreCriterion> Criteria)
{
    public string Grade => Score >= 90 ? "Meets every published requirement"
        : Score >= 70 ? "Meets most requirements"
        : Score >= 50 ? "Meets some requirements"
        : "Below requirements";

    public const string Explanation =
        "The score adds up points for each published requirement your PC meets: XSEmu's stated requirements (Windows 10/11 x64, " +
        "Direct3D 12 with Shader Model 6.6 and mesh shaders) and the new XSEmu Core's design target (16 GB RAM, 8 GB VRAM, " +
        "NVIDIA first, 7 title cores). A requirement that couldn't be detected scores 0 and is marked Unknown. " +
        "The score is a checklist, NOT a performance estimate: it does not predict frame rates, and a high score does not mean GTA VI runs.";
}

/// <summary>Transparent requirement checklist. Weights add up to 100.</summary>
public static class CompatibilityScorer
{
    public static CompatibilityScore Score(HardwareReport hw)
    {
        var list = new List<ScoreCriterion>();
        var gpu = hw.PrimaryGpu;

        // 10: 64-bit Windows 10/11
        list.Add(!hw.IsWindows
            ? C("Windows 10/11 x64", "64-bit Windows 10 (19041+) or 11", "XSEmu README", 10, 0, CheckState.Fail, "Not running on Windows")
            : hw.WindowsBuild is null
                ? C("Windows 10/11 x64", "64-bit Windows 10 (19041+) or 11", "XSEmu README", 10, 0, CheckState.Unknown, "Build not detected")
                : hw.Is64BitOs && hw.WindowsBuild >= 19041
                    ? C("Windows 10/11 x64", "64-bit Windows 10 (19041+) or 11", "XSEmu README", 10, 10, CheckState.Pass, $"Build {hw.WindowsBuild}")
                    : C("Windows 10/11 x64", "64-bit Windows 10 (19041+) or 11", "XSEmu README", 10, 0, CheckState.Fail, $"Build {hw.WindowsBuild}, 64-bit: {hw.Is64BitOs}"));

        // 5: Windows 11 24H2 for GPU upload heaps
        list.Add(hw.WindowsBuild is null
            ? C("Windows 11 24H2+", "Build 26100 or newer (D3D12 GPU upload heaps)", "XSEmu v0.4.0 notes", 5, 0, CheckState.Unknown, "Build not detected")
            : hw.WindowsBuild >= 26100
                ? C("Windows 11 24H2+", "Build 26100 or newer (D3D12 GPU upload heaps)", "XSEmu v0.4.0 notes", 5, 5, CheckState.Pass, $"Build {hw.WindowsBuild} {hw.WindowsDisplayVersion}")
                : C("Windows 11 24H2+", "Build 26100 or newer (D3D12 GPU upload heaps)", "XSEmu v0.4.0 notes", 5, 0, CheckState.Fail, $"Build {hw.WindowsBuild}"));

        // 10: D3D12 feature level 12_1+
        var fl = gpu?.MaxFeatureLevel;
        list.Add(fl is null
            ? C("Direct3D 12 feature level", "12_1 or higher", "XSEmu requirements", 10, 0, CheckState.Unknown, "Not queried")
            : string.CompareOrdinal(fl, "12_1") >= 0
                ? C("Direct3D 12 feature level", "12_1 or higher", "XSEmu requirements", 10, 10, CheckState.Pass, fl)
                : C("Direct3D 12 feature level", "12_1 or higher", "XSEmu requirements", 10, 0, CheckState.Fail, fl));

        // 15: Shader Model 6.6
        var sm = gpu?.ShaderModelNumber;
        list.Add(sm is null
            ? C("Shader Model", "6.6 or higher", "xsemu.org requirements", 15, 0, CheckState.Unknown, "Not queried")
            : sm >= 6.6
                ? C("Shader Model", "6.6 or higher", "xsemu.org requirements", 15, 15, CheckState.Pass, gpu!.ShaderModel!)
                : C("Shader Model", "6.6 or higher", "xsemu.org requirements", 15, 0, CheckState.Fail, gpu!.ShaderModel!));

        // 15: Mesh shaders
        list.Add(gpu?.MeshShaderTier is null
            ? C("Mesh shaders", "Tier 1", "xsemu.org requirements", 15, 0, CheckState.Unknown, "Not queried")
            : gpu.MeshShaderTier >= 1
                ? C("Mesh shaders", "Tier 1", "xsemu.org requirements", 15, 15, CheckState.Pass, $"Tier {gpu.MeshShaderTier}")
                : C("Mesh shaders", "Tier 1", "xsemu.org requirements", 15, 0, CheckState.Fail, "Not supported"));

        // 15: VRAM
        if (gpu is null || gpu.DedicatedVideoMemory <= 0)
            list.Add(C("Dedicated VRAM", "8 GB (new Core's reference card)", "XSEmu Core ARCHITECTURE.md", 15, 0, CheckState.Unknown, "Not detected"));
        else if (gpu.VramGb >= 7.5)
            list.Add(C("Dedicated VRAM", "8 GB (new Core's reference card)", "XSEmu Core ARCHITECTURE.md", 15, 15, CheckState.Pass, $"{gpu.VramGb:0.0} GB on {gpu.Name}"));
        else if (gpu.VramGb >= 5.5)
            list.Add(C("Dedicated VRAM", "8 GB (new Core's reference card)", "XSEmu Core ARCHITECTURE.md", 15, 7, CheckState.Partial, $"{gpu.VramGb:0.0} GB: below the 8 GB target"));
        else
            list.Add(C("Dedicated VRAM", "8 GB (new Core's reference card)", "XSEmu Core ARCHITECTURE.md", 15, 0, CheckState.Fail, $"{gpu.VramGb:0.0} GB"));

        // 15 + 5: RAM
        var ram = hw.InstalledRamGb;
        if (ram <= 0)
        {
            list.Add(C("RAM", "16 GB (new Core's reference PC)", "XSEmu Core ARCHITECTURE.md", 15, 0, CheckState.Unknown, "Not detected"));
            list.Add(C("RAM headroom", "32 GB (some memory models require it)", "XSEmu v0.4.0 notes", 5, 0, CheckState.Unknown, "Not detected"));
        }
        else
        {
            list.Add(ram >= 15
                ? C("RAM", "16 GB (new Core's reference PC)", "XSEmu Core ARCHITECTURE.md", 15, 15, CheckState.Pass, $"{ram:0} GB")
                : C("RAM", "16 GB (new Core's reference PC)", "XSEmu Core ARCHITECTURE.md", 15, ram >= 11 ? 7 : 0, ram >= 11 ? CheckState.Partial : CheckState.Fail, $"{ram:0} GB"));
            list.Add(ram >= 30
                ? C("RAM headroom", "32 GB (some memory models require it)", "XSEmu v0.4.0 notes", 5, 5, CheckState.Pass, $"{ram:0} GB")
                : C("RAM headroom", "32 GB (some memory models require it)", "XSEmu v0.4.0 notes", 5, 0, CheckState.Fail, $"{ram:0} GB"));
        }

        // 5: CPU cores (title sees 7 cores; Core threads need more)
        list.Add(hw.CpuCores is null
            ? C("CPU cores", "8+ physical cores (title uses 7, plus Core threads)", "XSEmu Core ARCHITECTURE.md §3.1", 5, 0, CheckState.Unknown, "Not detected")
            : hw.CpuCores >= 8
                ? C("CPU cores", "8+ physical cores (title uses 7, plus Core threads)", "XSEmu Core ARCHITECTURE.md §3.1", 5, 5, CheckState.Pass, $"{hw.CpuCores} cores / {hw.CpuThreads} threads")
                : C("CPU cores", "8+ physical cores (title uses 7, plus Core threads)", "XSEmu Core ARCHITECTURE.md §3.1", 5, hw.CpuCores >= 6 ? 2 : 0, hw.CpuCores >= 6 ? CheckState.Partial : CheckState.Fail, $"{hw.CpuCores} cores"));

        // 5: AVX2 (console titles are compiled for Zen 2, which has AVX2; the title's code runs natively)
        list.Add(hw.HasAvx2
            ? C("AVX2 instructions", "Supported (title code runs natively, built for Zen 2)", "Xbox Series X CPU (Zen 2)", 5, 5, CheckState.Pass, "Supported")
            : C("AVX2 instructions", "Supported (title code runs natively, built for Zen 2)", "Xbox Series X CPU (Zen 2)", 5, 0, CheckState.Fail, "Not supported"));

        var score = list.Sum(c => c.Points);
        var max = list.Sum(c => c.MaxPoints);
        var unknown = list.Where(c => c.State == CheckState.Unknown).Sum(c => c.MaxPoints);
        return new CompatibilityScore(score, max, unknown, list);
    }

    private static ScoreCriterion C(string n, string req, string src, int max, int pts, CheckState s, string detail) => new(n, req, src, max, pts, s, detail);
}
