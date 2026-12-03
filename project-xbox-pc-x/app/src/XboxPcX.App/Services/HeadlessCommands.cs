using System.Text.Json;
using XboxPcX.App.ViewModels;
using XboxPcX.Core.Hardware;
using XboxPcX.Core.Infrastructure;
using XboxPcX.Core.XSEmu;

namespace XboxPcX.App.Services;

/// <summary>
/// Command-line modes that run without opening a window, for scripted checks:
/// <c>ProjectXboxPcX.exe --hardware-report [output folder]</c> scans this PC and writes a JSON and a text report.
/// Read-only: it changes nothing on the system.
/// </summary>
public static class HeadlessCommands
{
    public const string HardwareReportFlag = "--hardware-report";
    public const string SelfTestFlag = "--self-test";

    public static bool TryRun(string[] args, AppServices services, out int exitCode)
    {
        exitCode = 0;
        var st = Array.FindIndex(args, a => a.Equals(SelfTestFlag, StringComparison.OrdinalIgnoreCase));
        if (st >= 0)
        {
            var dir = st + 1 < args.Length && !args[st + 1].StartsWith("--") ? args[st + 1] : Path.Combine(services.Paths.Root, "reports");
            exitCode = SelfTest(services, dir).GetAwaiter().GetResult();
            return true;
        }
        var i = Array.FindIndex(args, a => a.Equals(HardwareReportFlag, StringComparison.OrdinalIgnoreCase));
        if (i < 0) return false;
        var outDir = i + 1 < args.Length && !args[i + 1].StartsWith("--") ? args[i + 1] : Path.Combine(services.Paths.Root, "reports");
        exitCode = WriteHardwareReport(services, outDir);
        return true;
    }

    public sealed record SelfTestItem(string Area, string Result, string Detail);

    /// <summary>
    /// <c>--self-test [folder]</c>: runs every v0.7 diagnostic that needs real Windows APIs without opening a window,
    /// and writes the results. It checks GitHub (read-only), reads hardware, memory, DXGI, Direct3D 12, WASAPI and XInput,
    /// and runs the Core dependency and readiness evaluation. It starts no XSEmu program and downloads nothing.
    /// Exit code: 0 when every item passed or was not applicable, 1 when any failed.
    /// </summary>
    public static async Task<int> SelfTest(AppServices services, string outDir)
    {
        var items = new List<SelfTestItem>();
        void Add(string area, string result, string detail) { items.Add(new(area, result, detail)); Console.Out.WriteLine($"[{result,-4}] {area}: {detail}"); }
        void Try(string area, Action a) { try { a(); } catch (Exception ex) { Add(area, "FAIL", ex.GetType().Name + ": " + ex.Message); } }
        object? hardware = null, graphics = null, audio = null, readiness = null, deps = null;

        Try("Hardware scan", () =>
        {
            var r = services.Hardware.Probe.Collect();
            hardware = r;
            services.Hardware.Report = r;
            services.Hardware.Profile = HardwareProfile.Build(r);
            Add("Hardware scan", r.ProbeErrors.Count == 0 ? "PASS" : "WARN", $"{r.CpuName}; {r.InstalledRamGb:0.#} GB; GPUs: {string.Join(", ", r.Gpus.Select(g => $"{g.Name} {g.VramGb:0.#} GB SM {g.ShaderModel}"))}; errors: {r.ProbeErrors.Count}");
        });
        Try("Memory", () =>
        {
            var m = MemoryProbe.Read();
            Add("Memory", m.TotalPhysical > 0 && m.CommitLimit > 0 ? "PASS" : "FAIL",
                $"{m.TotalPhysical / 1073741824.0:0.0} GB visible, {m.AvailablePhysical / 1073741824.0:0.0} GB available, commit {m.CommitTotal / 1073741824.0:0.0}/{m.CommitLimit / 1073741824.0:0.0} GB ({m.Source})");
        });
        Try("CPU architecture", () => { var a = CpuArchitecture.Read(); Add("CPU architecture", a.OsArchitecture == "X64" && !a.IsEmulated ? "PASS" : "FAIL", a.Detail); });
        Try("CPU usage sampler", () =>
        {
            var c = new CpuSampler(); c.Sample(); Thread.Sleep(500); var p = c.Sample();
            Add("CPU usage sampler", p is >= 0 and <= 100 ? "PASS" : "FAIL", p is null ? "no reading" : $"{p:0.0}%");
        });
        Try("Allocation test (1 GB)", () => { var a = AllocationTest.Run(1L << 30); Add("Allocation test (1 GB)", a.Succeeded ? "PASS" : "FAIL", a.Detail); });
        Try("DXGI adapters", () =>
        {
            var g = GraphicsDiagnostics.Collect();
            graphics = g;
            Add("DXGI adapters", g.Adapters.Count > 0 && g.Errors.Count == 0 ? "PASS" : "FAIL",
                string.Join("; ", g.Adapters.Select(a => $"{a.Name}: {a.DedicatedVideoMemory / 1073741824.0:0.0} GB VRAM, {a.SharedSystemMemory / 1073741824.0:0.0} GB shared, budget {(a.LocalBudget is { } b ? $"{b / 1073741824.0:0.0} GB" : "n/a")}")) + (g.Errors.Count > 0 ? " | " + string.Join("; ", g.Errors) : ""));
            Add("Preferred GPU", g.Preferred is null ? "FAIL" : g.WindowsAgreesWithPreferred ? "PASS" : "WARN",
                $"should use {g.Preferred?.Name}; Windows high-performance: {g.HighPerformanceAdapter}; default: {g.DefaultAdapter}");
        });
        Try("Direct3D 12 self-test", () =>
        {
            var t = GraphicsDiagnostics.SelfTest();
            Add("Direct3D 12 self-test", t.Ok ? "PASS" : "FAIL", t.Summary + " " + string.Join("; ", t.Steps.Select(s => $"{s.Name} {(s.Ok ? "ok" : "FAILED: " + s.Detail)} ({s.Ms:0.0} ms)")));
        });
        Try("Audio (WASAPI)", () =>
        {
            var a = AudioDiagnostics.Collect();
            audio = a;
            Add("Audio (WASAPI)", a.Errors.Count == 0 && a.Default is not null ? "PASS" : a.Errors.Count == 0 ? "WARN" : "FAIL",
                $"{a.Outputs.Count} output(s); default {a.Default?.Name ?? "none"} {a.Default?.MixSampleRate} Hz, {a.Default?.RatesText}; {string.Join("; ", a.Errors)}");
        });
        Try("Controllers (XInput)", () =>
        {
            var pads = ControllerDiagnostics.ReadAll();
            Add("Controllers (XInput)", ControllerDiagnostics.LastError is null ? "PASS" : "FAIL",
                $"{pads.Count(p => p.Connected)} of 4 slots connected{(ControllerDiagnostics.LastError is { } e ? "; " + e : "")}");
        });
        Try("GPU monitor (nvidia-smi)", () =>
        {
            var n = new NvidiaSmiSampler();
            var (u, t, used, total) = n.Sample();
            Add("GPU monitor (nvidia-smi)", !n.Available ? "N/A" : u is not null ? "PASS" : "FAIL",
                !n.Available ? "nvidia-smi not installed (non-NVIDIA GPU or driver without it)" : $"load {u}%, {t} °C, {used / 1048576} / {total / 1048576} MiB");
        });
        try
        {
            await services.Xsemu.RefreshAsync(true);
            Add("XSEmu release check", services.Xsemu.LastError is null ? "PASS" : "FAIL",
                services.Xsemu.LastError ?? $"latest {services.Xsemu.Latest?.Tag}: {services.Xsemu.LatestAnalysis?.KindText}. {services.Xsemu.LatestAnalysis?.Evidence}");
        }
        catch (Exception ex) { Add("XSEmu release check", "FAIL", ex.Message); }
        Try("Core dependencies", () =>
        {
            var d = services.CheckCoreDependencies();
            deps = d;
            Add("Core dependencies", "INFO", string.Join("; ", d.Select(x => $"{x.Name}={x.State}")));
        });
        var rd = services.Xsemu.Readiness;
        readiness = new { status = rd.Status.Label(), rd.Headline, rd.Detail, steps = rd.Steps };
        Add("Core readiness", "INFO", $"{rd.Status.Label()}: {rd.Headline}");

        Directory.CreateDirectory(outDir);
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var json = Path.Combine(outDir, $"self-test-{stamp}.json");
        var txt = Path.Combine(outDir, $"self-test-{stamp}.txt");
        File.WriteAllText(json, JsonSerializer.Serialize(new { app = Core.Compat.AppInfo.Version, os = Environment.OSVersion.VersionString, items, hardware, graphics, audio, deps, readiness }, JsonStore.Options));
        File.WriteAllText(txt, $"PROJECT XBOX PC X {Core.Compat.AppInfo.Version} self-test, {DateTime.Now:yyyy-MM-dd HH:mm}\n" + string.Join("\n", items.Select(i => $"[{i.Result,-4}] {i.Area}: {i.Detail}")) + "\n");
        Console.Out.WriteLine($"Saved {txt}");
        Console.Out.WriteLine($"Saved {json}");
        return items.Any(i => i.Result == "FAIL") ? 1 : 0;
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
