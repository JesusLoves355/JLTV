using System.Collections.ObjectModel;
using System.IO.Compression;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using XboxPcX.App.Services;
using XboxPcX.Core.Hardware;
using XboxPcX.Core.Infrastructure;
using XboxPcX.Core.XSEmu;

namespace XboxPcX.App.ViewModels;

public sealed record SelfTestResult(string Name, CheckState State, string Detail);

public sealed partial class DiagnosticsViewModel : PageViewModel
{
    public DiagnosticsViewModel(MainWindowViewModel shell) : base(shell)
    {
        foreach (var e in Log.Recent().Reverse().Take(500)) Logs.Add(e);
        Log.Written += e => Dispatcher.UIThread.Post(() =>
        {
            if (!Passes(e)) return;
            Logs.Insert(0, e);
            while (Logs.Count > 500) Logs.RemoveAt(Logs.Count - 1);
        });
        LoadCrashes();
    }

    public override string Title => "System Diagnostics";
    public override string Subtitle => "Self-test, live logs, crash reports and a diagnostic bundle";

    public ObservableCollection<LogEntry> Logs { get; } = new();
    public ObservableCollection<SelfTestResult> Results { get; } = new();
    public ObservableCollection<FileInfo> Crashes { get; } = new();
    public string[] LevelFilters { get; } = { "All", "Info+", "Warnings+", "Errors" };
    [ObservableProperty] private string _levelFilter = "All";
    [ObservableProperty] private bool _isTesting;
    [ObservableProperty] private string _summary = "Run the self-test to check this installation.";
    [ObservableProperty] private string? _crashText;
    public string LogFolder => Services.Paths.Logs;
    public string DataFolder => Services.Paths.Root;

    partial void OnLevelFilterChanged(string value)
    {
        Logs.Clear();
        foreach (var e in Log.Recent().Reverse().Where(Passes).Take(500)) Logs.Add(e);
    }

    private bool Passes(LogEntry e) => LevelFilter switch
    {
        "Info+" => e.Level >= LogLevel.Info,
        "Warnings+" => e.Level >= LogLevel.Warning,
        "Errors" => e.Level >= LogLevel.Error,
        _ => true,
    };

    public override void OnActivated() => LoadCrashes();

    private void LoadCrashes()
    {
        Crashes.Clear();
        foreach (var c in Services.Crash.ListReports().Take(20)) Crashes.Add(c);
    }

    [RelayCommand] private Task RunSelfTest() => Shell.Guard("Self-test", async () =>
    {
        IsTesting = true;
        Results.Clear();
        try
        {
            void Add(string n, CheckState s, string d) => Results.Add(new SelfTestResult(n, s, d));

            // 1. Data folder writable
            try
            {
                var probe = Path.Combine(Services.Paths.Root, ".write-test");
                await File.WriteAllTextAsync(probe, "ok");
                File.Delete(probe);
                Add("Data folder writable", CheckState.Pass, Services.Paths.Root);
            }
            catch (Exception ex) { Add("Data folder writable", CheckState.Fail, ex.Message); }

            // 2. Settings
            Add("Settings file", Services.Settings.RecoveryNote is null ? CheckState.Pass : CheckState.Partial,
                Services.Settings.RecoveryNote ?? (File.Exists(Services.Paths.SettingsFile) ? "Valid" : "Defaults (not saved yet)"));

            // 3. Network to GitHub (allow-listed host only)
            try
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                await Services.Http.GetStringAsync(new Uri("https://api.github.com/rate_limit"), CancellationToken.None);
                Add("GitHub API reachable", CheckState.Pass, $"api.github.com answered in {sw.ElapsedMilliseconds} ms");
            }
            catch (Exception ex) { Add("GitHub API reachable", CheckState.Fail, ex.Message); }

            // 4. Host policy
            var blocked = new[] { "https://xsemu.org/", "https://git.gtahub.st/" }.All(u => !Core.Net.HostPolicy.IsAllowed(new Uri(u)));
            Add("Unsafe hosts blocked", blocked ? CheckState.Pass : CheckState.Fail, "xsemu.org and runner mirrors are refused by the network policy");

            // 5. XSEmu install integrity
            Services.Xsemu.RefreshInstalls();
            if (Services.Xsemu.ActiveInstall is { } install)
            {
                var r = await Task.Run(() => XsemuInstallManager.VerifyIntegrity(install));
                Add("XSEmu install integrity", r.Ok ? CheckState.Pass : CheckState.Fail, r.Ok ? $"{install.Label}: all executables unchanged" : string.Join("; ", r.Problems.Take(3)));
            }
            else Add("XSEmu install integrity", CheckState.Unknown, "No XSEmu install yet");

            // 6. Runners present?
            var runners = Services.Xsemu.RunnerFolders;
            Add("Third-party runners", runners.Count == 0 ? CheckState.Pass : CheckState.Partial,
                runners.Count == 0 ? "None found" : "Runner folders exist (PROJECT XBOX PC X never runs them): " + string.Join(", ", runners));

            // 7. Hardware probe
            if (Services.Hardware.Report is null) await Services.Hardware.ScanAsync();
            var hw = Services.Hardware.Report;
            Add("Hardware detection", hw is null ? CheckState.Fail : hw.ProbeErrors.Count == 0 ? CheckState.Pass : CheckState.Partial,
                hw is null ? "Failed" : hw.ProbeErrors.Count == 0 ? "All probes succeeded" : string.Join("; ", hw.ProbeErrors));

            // 8. Dependencies
            var deps = Services.Hardware.Dependencies;
            var missing = deps.Where(d => d.Required && d.State == CheckState.Fail).Select(d => d.Name).ToList();
            Add("Required dependencies", missing.Count == 0 ? CheckState.Pass : CheckState.Fail, missing.Count == 0 ? "All present" : "Missing: " + string.Join(", ", missing));

            // 9. Crashes
            var crashes = Services.Crash.ListReports();
            Add("Crash reports", crashes.Count == 0 ? CheckState.Pass : CheckState.Partial, crashes.Count == 0 ? "None" : $"{crashes.Count} report(s); newest {crashes[0].LastWriteTime:yyyy-MM-dd HH:mm}");

            var fails = Results.Count(r => r.State == CheckState.Fail);
            Summary = fails == 0 ? $"Self-test passed ({Results.Count} checks)." : $"{fails} of {Results.Count} checks failed. See details below.";
            Log.Info("Diagnostics", Summary);
        }
        finally { IsTesting = false; LoadCrashes(); }
    });

    [RelayCommand] private void ViewCrash(FileInfo f)
    {
        try { CrashText = File.ReadAllText(f.FullName); } catch (Exception ex) { CrashText = ex.Message; }
    }

    [RelayCommand] private Task ExportBundle() => Shell.Guard("Export diagnostics", async () =>
    {
        var dir = Path.Combine(Services.Paths.Root, "reports");
        Directory.CreateDirectory(dir);
        var zip = Path.Combine(dir, $"diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.zip");
        await Task.Run(() =>
        {
            using var a = ZipFile.Open(zip, ZipArchiveMode.Create);
            foreach (var f in Directory.EnumerateFiles(Services.Paths.Logs, "*.jsonl").OrderByDescending(f => f).Take(3)) a.CreateEntryFromFile(f, "logs/" + Path.GetFileName(f));
            foreach (var f in Services.Crash.ListReports().Take(10)) a.CreateEntryFromFile(f.FullName, "crashes/" + f.Name);
            if (File.Exists(Services.Paths.SettingsFile)) a.CreateEntryFromFile(Services.Paths.SettingsFile, "settings.json");
            if (Services.Hardware.Report is { } hw)
            {
                var e = a.CreateEntry("hardware.txt");
                using var w = new StreamWriter(e.Open());
                w.Write(HardwareViewModel.ToText(hw, Services.Hardware.Score, Services.Hardware.Dependencies));
            }
            var s = a.CreateEntry("self-test.txt");
            using (var w = new StreamWriter(s.Open()))
                foreach (var r in Results) w.WriteLine($"[{r.State}] {r.Name}: {r.Detail}");
        });
        Shell.Notify("Diagnostic bundle saved", zip, ToastKind.Success);
        UiHost.OpenFolder(zip);
    });

    [RelayCommand] private void OpenLogs() => UiHost.OpenFolder(LogFolder);
    [RelayCommand] private void OpenData() => UiHost.OpenFolder(DataFolder);
}
