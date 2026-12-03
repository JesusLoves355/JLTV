using XboxPcX.Core.Hardware;

namespace XboxPcX.Core.XSEmu;

/// <summary>
/// What the XSEmu execution Core needs on the host, from XSEmu's docs/core/ARCHITECTURE.md:
/// - Windows x64; GPU upload heaps need Windows 11 24H2 (build 26100+).
/// - A Direct3D 12 GPU with Shader Model 6.6 and mesh shaders.
/// - Input through GameInput (System32\GameInput.dll); audio through XAudio2 (xaudio2_9.dll).
/// - The reference PC has 16 GB RAM and an 8 GB card; the Core watches commit headroom (warm-up keeps 1 GB free).
/// Read-only: checks files and the hardware report, starts nothing.
/// </summary>
public static class CoreDependencyChecker
{
    public sealed record HostFacts(bool IsWindows, bool Is64Bit, string System32, Func<string, bool> FileExists, long? CommitLimit, long? CommitTotal, long? FreeOnInstallDrive);

    public static HostFacts CurrentHost(string installDir)
    {
        long? free = null;
        try { free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(installDir))!).AvailableFreeSpace; } catch { }
        var mem = MemoryProbe.Read();
        return new(OperatingSystem.IsWindows(), Environment.Is64BitOperatingSystem, Environment.GetFolderPath(Environment.SpecialFolder.System),
            File.Exists, mem.CommitLimit, mem.CommitTotal, free);
    }

    public static IReadOnlyList<DependencyResult> Check(HardwareReport? hw, HostFacts host)
    {
        var list = new List<DependencyResult>();
        list.Add(host.IsWindows && host.Is64Bit
            ? new("Windows x64", true, CheckState.Pass, hw?.OsName ?? "Windows x64")
            : new("Windows x64", true, CheckState.Fail, "The XSEmu Core is a Windows x64 program."));
        if (!host.IsWindows) return list;

        list.Add(hw?.WindowsBuild switch
        {
            >= 26100 => new DependencyResult("Windows 11 24H2+", false, CheckState.Pass, $"Build {hw.WindowsBuild}"),
            null => new DependencyResult("Windows 11 24H2+", false, CheckState.Unknown, "Scan the hardware first."),
            _ => new DependencyResult("Windows 11 24H2+", false, CheckState.Fail, $"Build {hw.WindowsBuild}: GPU upload heaps need build 26100+.", "Update Windows.", "ms-settings:windowsupdate"),
        });

        var gpu = hw?.PrimaryGpu;
        list.Add(gpu is null || !gpu.D3D12Queried
            ? new("Direct3D 12, Shader Model 6.6, mesh shaders", true, CheckState.Unknown, "Not queried yet (scan the hardware).")
            : gpu.ShaderModelNumber >= 6.6 - 1e-9 && gpu.MeshShaderTier >= 1
                ? new("Direct3D 12, Shader Model 6.6, mesh shaders", true, CheckState.Pass, $"{gpu.Name}: SM {gpu.ShaderModel}, mesh tier {gpu.MeshShaderTier}")
                : new("Direct3D 12, Shader Model 6.6, mesh shaders", true, CheckState.Fail, $"{gpu.Name}: SM {gpu.ShaderModel}, mesh tier {gpu.MeshShaderTier}", "Update the GPU driver."));

        foreach (var (dll, what, req) in new[] { ("d3d12.dll", "Direct3D 12 runtime", true), ("GameInput.dll", "GameInput (controller input)", true), ("xaudio2_9.dll", "XAudio2 2.9 (audio)", true), ("d3dcompiler_47.dll", "D3D shader compiler", false) })
        {
            var ok = host.FileExists(Path.Combine(host.System32, dll));
            list.Add(ok ? new(what, req, CheckState.Pass, $"{dll} in System32")
                        : new(what, req, CheckState.Fail, $"{dll} not found in System32.", dll == "GameInput.dll" ? "Install the Xbox app or Gaming Services from the Microsoft Store." : "Update Windows.",
                              dll == "GameInput.dll" ? "ms-windows-store://pdp/?productid=9MWPM2CQNLHN" : "ms-settings:windowsupdate"));
        }

        if (hw is { InstalledRamBytes: > 0 } || hw is { VisibleRamBytes: > 0 })
        {
            var meets = HardwareProfile.RamMeetsMinimum(hw, out var gb);
            list.Add(new("16 GB RAM", true, meets ? CheckState.Pass : CheckState.Fail, $"{gb:0.#} GB"));
        }
        else list.Add(new("16 GB RAM", true, CheckState.Unknown, "Scan the hardware first."));

        list.Add(gpu is null ? new("8 GB video memory", false, CheckState.Unknown, "No GPU detected yet.")
            : new("8 GB video memory", false, gpu.VramGb >= HardwareProfile.RecommendedVramGb - 0.5 ? CheckState.Pass : CheckState.Partial, $"{gpu.Name}: {gpu.VramGb:0.#} GB"));

        if (host.CommitLimit is { } limit && host.CommitTotal is { } used)
        {
            var headroom = (limit - used) / 1024d / 1024 / 1024;
            list.Add(new("Commit headroom", false, headroom >= 8 ? CheckState.Pass : headroom >= 2 ? CheckState.Partial : CheckState.Fail,
                $"{headroom:0.#} GB free of a {limit / 1024d / 1024 / 1024:0.#} GB commit limit (title memory is committed up front; the Core keeps 1 GB spare).",
                headroom < 8 ? "Close other programs, or let Windows manage the page file size." : null));
        }
        else list.Add(new("Commit headroom", false, CheckState.Unknown, "Not readable on this system."));

        list.Add(host.FreeOnInstallDrive is { } free
            ? new("Free disk space", false, free >= 200L << 30 ? CheckState.Pass : free >= 50L << 30 ? CheckState.Partial : CheckState.Fail, $"{free / 1024d / 1024 / 1024:0} GB free for games and shader caches")
            : new("Free disk space", false, CheckState.Unknown, "Not readable."));
        return list;
    }
}
