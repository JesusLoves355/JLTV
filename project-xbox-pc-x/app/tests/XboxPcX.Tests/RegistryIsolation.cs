using System.Runtime.CompilerServices;
using Microsoft.Win32;
using Xunit;
using XboxPcX.Core.Hardware;

namespace XboxPcX.Tests;

/// <summary>
/// Keeps the tests out of the user's real Windows graphics settings. Tests that set up a fake verified XSEmu install make the
/// app apply "High performance" to its executables; without this, those writes land in HKCU\...\DirectX\UserGpuPreferences
/// and stay there, pointing at deleted temp files. Runs before any test and removes the scratch key when the run ends.
/// </summary>
internal static class RegistryIsolation
{
    public const string ScratchKeyPath = @"Software\ProjectXboxPcX.Tests\UserGpuPreferences";

    [ModuleInitializer]
    internal static void Init()
    {
        GpuPreference.KeyPath = ScratchKeyPath;
        if (!OperatingSystem.IsWindows()) return;
        Cleanup();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Cleanup();
    }

    private static void Cleanup()
    {
        if (!OperatingSystem.IsWindows()) return;
        try { Registry.CurrentUser.DeleteSubKeyTree(@"Software\ProjectXboxPcX.Tests", throwOnMissingSubKey: false); } catch { }
    }
}

public class RegistryIsolationTests
{
    [Fact]
    public void Tests_never_use_the_real_windows_gpu_preference_key()
    {
        Assert.NotEqual(GpuPreference.WindowsKeyPath, GpuPreference.KeyPath);
        Assert.Equal(RegistryIsolation.ScratchKeyPath, GpuPreference.KeyPath);
    }
}
