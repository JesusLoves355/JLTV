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
        LaunchGuard.AutoGpuPreference = settings.Current.AutoAdjustToHardware;
        var services = new AppServices
        {
            Paths = paths, Settings = settings, Crash = crash, Http = http, GitHub = github, Installs = installs,
            Downloads = downloads, Library = library, Reports = reports,
            Xsemu = new XsemuState(github, installs),
            Hardware = new HardwareState(settings),
        };
        settings.Changed += _ => LaunchGuard.AutoGpuPreference = settings.Current.AutoAdjustToHardware;
        services.Hardware.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(HardwareState.Profile)) services.ApplyHardwareAdjustments(); };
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

    public void Shutdown()
    {
        Log.Info("App", "Shutting down");
        Crash.EndSession();
        Http.Dispose();
    }
}
