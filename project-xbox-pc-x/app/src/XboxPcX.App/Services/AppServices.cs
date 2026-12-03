using XboxPcX.Core.Compat;
using XboxPcX.Core.Downloads;
using XboxPcX.Core.Games;
using XboxPcX.Core.Hardware;
using XboxPcX.Core.Infrastructure;
using XboxPcX.Core.Net;
using XboxPcX.Core.XSEmu;

namespace XboxPcX.App.Services;

/// <summary>Composition root: every service the UI uses, created once at startup.</summary>
public sealed class AppServices
{
    public required AppPaths Paths { get; init; }
    public required SettingsService Settings { get; init; }
    public required CrashReporter Crash { get; init; }
    public required SafeHttp Http { get; init; }
    public required XsemuGitHubClient GitHub { get; init; }
    public required XsemuInstallManager Installs { get; init; }
    public required DownloadManager Downloads { get; init; }
    public required GameLibrary Library { get; init; }
    public required TestReportStore Reports { get; init; }
    public required XsemuState Xsemu { get; init; }
    public required HardwareState Hardware { get; init; }
    public required InstallHistory InstallHistory { get; init; }
    public required LabStore Lab { get; init; }
    public required GameInspectionStore Inspections { get; init; }
    public required SystemMonitor Monitor { get; init; }

    public static AppServices Create(string? root = null, HttpMessageHandler? handler = null)
    {
        var paths = new AppPaths(root);
        paths.EnsureCreated();
        Log.Initialize(paths.Logs);
        var crash = new CrashReporter(paths.Crashes);
        crash.BeginSession();
        crash.InstallGlobalHandlers();
        var settings = new SettingsService(paths);
        Log.MinimumLevel = settings.Current.LogLevel;
        Log.Info("App", $"PROJECT XBOX PC X {typeof(AppServices).Assembly.GetName().Version} starting; data in {paths.Root}");
        if (crash.PreviousSessionEndedUnexpectedly) Log.Warn("App", "The previous session did not close normally.");

        var http = new SafeHttp(handler);
        var github = new XsemuGitHubClient(http, paths.Cache, () => settings.Current.XsemuRepository, () => TimeSpan.FromMinutes(settings.Current.ReleaseCacheMinutes));
        var installs = new XsemuInstallManager(() => settings.XsemuInstallDir);
        var downloads = new DownloadManager(http, paths.DownloadHistoryFile, () => settings.DownloadDir);
        var library = new GameLibrary(paths.LibraryFile);
        var reports = new TestReportStore(paths.ReportsFile);
        var history = new InstallHistory(paths.InstallHistoryFile);
        var lab = new LabStore(paths.LabFile);
        try { lab.MigrateFrom(reports); } catch (Exception ex) { Log.Warn("Lab", "Couldn't migrate old test reports: " + ex.Message); }
        LaunchGuard.AutoGpuPreference = settings.Current.AutoAdjustToHardware;
        var services = new AppServices
        {
            Paths = paths, Settings = settings, Crash = crash, Http = http, GitHub = github, Installs = installs,
            Downloads = downloads, Library = library, Reports = reports,
            Xsemu = new XsemuState(github, installs, history, downloads) { LastNotifiedTag = () => settings.Current.LastNotifiedTag },
            Hardware = new HardwareState(settings),
            InstallHistory = history, Lab = lab,
            Inspections = new GameInspectionStore(paths.InspectionsFile),
            Monitor = new SystemMonitor(OperatingSystem.IsWindows() ? new NvidiaSmiSampler() : null),
        };
        settings.Changed += _ => LaunchGuard.AutoGpuPreference = settings.Current.AutoAdjustToHardware;
        services.Hardware.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(HardwareState.Profile)) return;
            services.ApplyHardwareAdjustments();
            services.RecordHardwareLab();
            services.CheckCoreDependencies();
        };
        services.Xsemu.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(XsemuState.Installed)) services.ApplyHardwareAdjustments(); };
        return services;
    }

    /// <summary>What the last automatic adjustment did, for the Hardware page.</summary>
    public string LastAdjustment { get; private set; } = "Not applied yet.";

    /// <summary>
    /// Applies the hardware profile when "Adjust to this PC automatically" is on: app animations to suit the PC, and
    /// Windows' "High performance" graphics setting for the verified XSEmu executables on multi-GPU PCs.
    /// </summary>
    public string ApplyHardwareAdjustments(bool force = false)
    {
        var profile = Hardware.Profile;
        if (profile.Tier == ProfileTier.Unknown) return LastAdjustment = "Scan the hardware first.";
        if (!force && !Settings.Current.AutoAdjustToHardware) return LastAdjustment = "Automatic adjustment is off (Settings).";
        var notes = new List<string>();
        if (Settings.Current.Animations != profile.AppAnimations)
        {
            Settings.Update(s => s.Animations = profile.AppAnimations);
            notes.Add($"animations {(profile.AppAnimations ? "on" : "off")}");
        }
        if (profile.HybridGraphics && Xsemu.ActiveInstall is not { Verified: true })
            notes.Add("XSEmu isn't installed yet; its graphics card will be set when it is");
        if (profile.HybridGraphics && Xsemu.ActiveInstall is { Verified: true } install)
        {
            if (!GpuPreference.IsSupported) notes.Add("graphics preference needs Windows");
            else
            {
                try
                {
                    var n = GpuPreference.SetHighPerformance(LaunchGuard.GraphicsExecutables(install));
                    notes.Add(n > 0 ? $"XSEmu set to High performance graphics ({n} program(s))" : "XSEmu already on High performance graphics");
                }
                catch (Exception ex) { notes.Add("couldn't set the graphics preference: " + ex.Message); }
            }
        }
        LastAdjustment = $"{DateTime.Now:HH:mm}: " + (notes.Count > 0 ? string.Join("; ", notes) : "nothing needed changing") + ".";
        Log.Info("Hardware", "Auto-adjust: " + LastAdjustment);
        return LastAdjustment;
    }

    public string HardwareSummary => Hardware.Report is { } r
        ? $"{r.CpuName}; {r.InstalledRamGb:0} GB RAM; {r.PrimaryGpu?.Name ?? "no GPU"}; {r.OsName}"
        : "Hardware not scanned";

    /// <summary>Hardware and Windows Lab categories are measured by the app after each scan.</summary>
    public void RecordHardwareLab()
    {
        if (Hardware.Report is not { } r) return;
        var (hs, hsum) = LabEvaluator.HardwareResult(Hardware.Profile);
        Lab.RecordAutomatic(LabCategory.Hardware, hs, hsum, HardwareSummary);
        var (ws, wsum) = LabEvaluator.WindowsResult(r);
        Lab.RecordAutomatic(LabCategory.Windows, ws, wsum, HardwareSummary);
    }

    /// <summary>Runs the Core dependency check (read-only) and feeds it into the readiness status.</summary>
    public IReadOnlyList<DependencyResult> CheckCoreDependencies()
    {
        var deps = CoreDependencyChecker.Check(Hardware.Report, CoreDependencyChecker.CurrentHost(Settings.XsemuInstallDir));
        Xsemu.CoreDependencies = deps;
        if (Xsemu.Readiness.CoreInstall is not null)
            InstallHistory.Add(InstallEventKind.DependencyCheck, Xsemu.Readiness.CoreInstall.Tag,
                $"{deps.Count(d => d.State == CheckState.Pass)} of {deps.Count} met", !deps.Any(d => d.Required && d.State == CheckState.Fail));
        return deps;
    }

    public void Shutdown()
    {
        Log.Info("App", "Shutting down");
        Crash.EndSession();
        Http.Dispose();
    }
}
