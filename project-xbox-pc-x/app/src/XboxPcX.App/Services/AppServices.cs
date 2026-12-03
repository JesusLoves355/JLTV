using XboxPcX.Core.Compat;
using XboxPcX.Core.Downloads;
using XboxPcX.Core.Games;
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
        return new AppServices
        {
            Paths = paths, Settings = settings, Crash = crash, Http = http, GitHub = github, Installs = installs,
            Downloads = downloads, Library = library, Reports = reports,
            Xsemu = new XsemuState(github, installs),
            Hardware = new HardwareState(settings),
        };
    }

    public void Shutdown()
    {
        Log.Info("App", "Shutting down");
        Crash.EndSession();
        Http.Dispose();
    }
}
