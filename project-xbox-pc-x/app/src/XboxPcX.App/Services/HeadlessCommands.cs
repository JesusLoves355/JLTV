using System.Text.Json;
using XboxPcX.App.ViewModels;
using XboxPcX.Core.Hardware;
using XboxPcX.Core.Infrastructure;

namespace XboxPcX.App.Services;

/// <summary>
/// Command-line modes that run without opening a window, for scripted checks:
/// <c>ProjectXboxPcX.exe --hardware-report [output folder]</c> scans this PC and writes a JSON and a text report.
/// Read-only: it changes nothing on the system.
/// </summary>
public static class HeadlessCommands
{
    public const string HardwareReportFlag = "--hardware-report";

    public static bool TryRun(string[] args, AppServices services, out int exitCode)
    {
        exitCode = 0;
        var i = Array.FindIndex(args, a => a.Equals(HardwareReportFlag, StringComparison.OrdinalIgnoreCase));
        if (i < 0) return false;
        var outDir = i + 1 < args.Length && !args[i + 1].StartsWith("--") ? args[i + 1] : Path.Combine(services.Paths.Root, "reports");
        exitCode = WriteHardwareReport(services, outDir);
        return true;
    }

    public static int WriteHardwareReport(AppServices services, string outDir)
    {
        try
        {
            var report = services.Hardware.Probe.Collect();
            var score = CompatibilityScorer.Score(report);
            var deps = DependencyChecker.Check(report, services.Settings.XsemuInstallDir);
            Directory.CreateDirectory(outDir);
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var json = Path.Combine(outDir, $"hardware-{stamp}.json");
            var txt = Path.Combine(outDir, $"hardware-{stamp}.txt");
            File.WriteAllText(json, JsonSerializer.Serialize(new { report, score, dependencies = deps }, JsonStore.Options));
            var text = HardwareViewModel.ToText(report, score, deps);
            File.WriteAllText(txt, text);
            Console.Out.WriteLine(text);
            Console.Out.WriteLine($"Saved {txt}");
            Console.Out.WriteLine($"Saved {json}");
            Log.Info("Hardware", $"Headless report written to {txt}");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("Hardware report failed: " + ex);
            services.Crash.Write(ex, "HeadlessHardwareReport", fatal: false);
            return 2;
        }
    }
}
