using System.Runtime.Versioning;
using Microsoft.Win32;

namespace XboxPcX.Core.Hardware;

public sealed record DependencyResult(string Name, bool Required, CheckState State, string Detail, string? Fix = null, string? FixUrl = null)
{
    public string RequiredText => Required ? "Required" : "Optional";
}

/// <summary>Checks what XSEmu needs on Windows. Read-only: registry, files and the hardware report.</summary>
public static class DependencyChecker
{
    public static IReadOnlyList<DependencyResult> Check(HardwareReport hw, string installDrivePath)
    {
        var list = new List<DependencyResult>();
        if (!OperatingSystem.IsWindows())
        {
            list.Add(new("Windows", true, CheckState.Fail, "PROJECT XBOX PC X targets Windows; dependency checks need Windows."));
            return list;
        }
        CheckWindows(list, hw, installDrivePath);
        return list;
    }

    [SupportedOSPlatform("windows")]
    private static void CheckWindows(List<DependencyResult> list, HardwareReport hw, string installDrivePath)
    {
        list.Add(hw.WindowsBuild >= 19041 && hw.Is64BitOs
            ? new("Windows 10/11 x64", true, CheckState.Pass, $"{hw.OsName}")
            : new("Windows 10/11 x64", true, hw.WindowsBuild is null ? CheckState.Unknown : CheckState.Fail, $"{hw.OsName}", "Update Windows.", "ms-settings:windowsupdate"));

        list.Add(hw.WindowsBuild >= 26100
            ? new("Windows 11 24H2 or newer", false, CheckState.Pass, $"Build {hw.WindowsBuild} {hw.WindowsDisplayVersion}")
            : new("Windows 11 24H2 or newer", false, CheckState.Fail, $"Build {hw.WindowsBuild}. Needed only for D3D12 GPU upload heaps.", "Windows Update → Windows 11 24H2.", "ms-settings:windowsupdate"));

        var system32 = Environment.GetFolderPath(Environment.SpecialFolder.System);
        list.Add(File.Exists(Path.Combine(system32, "d3d12.dll"))
            ? new("Direct3D 12 runtime", true, CheckState.Pass, "d3d12.dll present in System32")
            : new("Direct3D 12 runtime", true, CheckState.Fail, "d3d12.dll not found", "Update Windows.", "ms-settings:windowsupdate"));

        string? vc = null;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64")
                            ?? Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Microsoft\VisualStudio\14.0\VC\Runtimes\x64");
            if (key?.GetValue("Installed") is int installed && installed == 1) vc = key.GetValue("Version") as string ?? "installed";
        }
        catch { }
        list.Add(vc is not null
            ? new("Microsoft Visual C++ 2015-2022 (x64)", true, CheckState.Pass, vc)
            : new("Microsoft Visual C++ 2015-2022 (x64)", true, CheckState.Fail, "Not installed. The XSEmu launcher needs it.",
                "Install it from Microsoft, or run vc_redist.x64.exe from a verified XSEmu release.", "https://aka.ms/vs/17/release/vc_redist.x64.exe"));

        var gaming = false;
        try { using var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\GamingServices"); gaming = k is not null; } catch { }
        list.Add(gaming
            ? new("Gaming Services", false, CheckState.Pass, "Installed")
            : new("Gaming Services", false, CheckState.Fail, "Not installed. XSEmu says some features use it.", "Install it from the Microsoft Store (Xbox app).", "ms-windows-store://pdp/?productid=9MWPM2CQNLHN"));

        var gpu = hw.PrimaryGpu;
        list.Add(gpu?.DriverVersion is { } drv
            ? new("GPU driver", true, CheckState.Pass, $"{gpu.Name}: {drv}")
            : new("GPU driver", true, CheckState.Unknown, "Driver version not detected.", "Install the latest driver from your GPU vendor.", "https://www.nvidia.com/Download/index.aspx"));

        list.Add(gpu?.ShaderModelNumber >= 6.6 && gpu.MeshShaderTier >= 1
            ? new("Shader Model 6.6 + mesh shaders", true, CheckState.Pass, $"SM {gpu.ShaderModel}, mesh tier {gpu.MeshShaderTier}")
            : new("Shader Model 6.6 + mesh shaders", true, gpu?.D3D12Queried == true ? CheckState.Fail : CheckState.Unknown,
                gpu?.D3D12Queried == true ? $"SM {gpu.ShaderModel}, mesh tier {gpu.MeshShaderTier}" : "Not queried", "Update the GPU driver."));

        list.Add(gpu?.ResizableBar switch
        {
            true => new DependencyResult("Resizable BAR", false, CheckState.Pass, "Enabled (BAR1 covers VRAM)"),
            false => new DependencyResult("Resizable BAR", false, CheckState.Fail, "Off or limited. Needed only for GPU upload heaps.", "Enable it in the laptop's BIOS if offered."),
            _ => new DependencyResult("Resizable BAR", false, CheckState.Unknown, "Not detected (needs nvidia-smi from the NVIDIA driver)."),
        });

        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(installDrivePath))!;
            var free = new DriveInfo(root).AvailableFreeSpace / 1024d / 1024 / 1024;
            list.Add(free >= 200
                ? new("Free disk space", false, CheckState.Pass, $"{free:0} GB free on {root}")
                : new("Free disk space", false, free >= 100 ? CheckState.Partial : CheckState.Fail, $"{free:0} GB free on {root}. A large title plus shader caches needs 200 GB+."));
        }
        catch (Exception ex) { list.Add(new("Free disk space", false, CheckState.Unknown, ex.Message)); }

        list.Add(new("Git, Rust, Visual Studio build tools", false, CheckState.Pass,
            "Not needed. The XSEmu launcher wants these only to build third-party runners, which PROJECT XBOX PC X does not use."));
    }
}
