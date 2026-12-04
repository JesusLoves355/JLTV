using System.Runtime.Versioning;
using Microsoft.Win32;
using XboxPcX.Core.Infrastructure;

namespace XboxPcX.Core.Hardware;

/// <summary>
/// Windows' per-app graphics preference: the same setting as Settings > System > Display > Graphics > "High performance".
/// Stored per user under HKCU\Software\Microsoft\DirectX\UserGpuPreferences (value name = exe path, data
/// "GpuPreference=2;"). Needs no admin rights and is removed with <see cref="Clear"/>.
/// </summary>
public static class GpuPreference
{
    public const string WindowsKeyPath = @"Software\Microsoft\DirectX\UserGpuPreferences";

    /// <summary>The HKCU key used. Always Windows' own key in the app; tests point it at a scratch key so they never touch the user's settings.</summary>
    public static string KeyPath { get; internal set; } = WindowsKeyPath;
    public const string HighPerformance = "GpuPreference=2;";

    public static bool IsSupported => OperatingSystem.IsWindows();

    [SupportedOSPlatform("windows")]
    public static string? Get(string exePath)
    {
        using var key = Registry.CurrentUser.OpenSubKey(KeyPath);
        return key?.GetValue(Path.GetFullPath(exePath)) as string;
    }

    public static bool IsHighPerformance(string exePath) =>
        IsSupported && Get(exePath)?.Contains("GpuPreference=2", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>Sets "High performance" for each existing exe. Returns how many were changed.</summary>
    public static int SetHighPerformance(IEnumerable<string> exePaths)
    {
        if (!OperatingSystem.IsWindows()) return 0;
        var changed = 0;
        using var key = Registry.CurrentUser.CreateSubKey(KeyPath, writable: true);
        foreach (var exe in exePaths.Where(File.Exists).Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if ((key.GetValue(exe) as string)?.Contains("GpuPreference=2", StringComparison.OrdinalIgnoreCase) == true) continue;
            key.SetValue(exe, HighPerformance, RegistryValueKind.String);
            Log.Info("Hardware", $"Windows graphics preference set to High performance for {exe}");
            changed++;
        }
        return changed;
    }

    public static void Clear(IEnumerable<string> exePaths)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var key = Registry.CurrentUser.OpenSubKey(KeyPath, writable: true);
        if (key is null) return;
        foreach (var exe in exePaths.Select(Path.GetFullPath)) key.DeleteValue(exe, throwOnMissingValue: false);
    }
}
