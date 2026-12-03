using CommunityToolkit.Mvvm.ComponentModel;
using XboxPcX.Core.Hardware;
using XboxPcX.Core.Infrastructure;
using XboxPcX.Core.XSEmu;

namespace XboxPcX.App.Services;

/// <summary>XSEmu facts shared by several pages: releases, what the latest release contains, installs, and the Core readiness status.</summary>
public sealed partial class XsemuState : ObservableObject
{
    private readonly XsemuGitHubClient _github;
    private readonly XsemuInstallManager _installs;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public XsemuState(XsemuGitHubClient github, XsemuInstallManager installs, InstallHistory? history = null, XboxPcX.Core.Downloads.DownloadManager? downloads = null)
    {
        _github = github;
        _installs = installs;
        History = history;
        _downloads = downloads;
        if (downloads is not null) downloads.Changed += _ => Avalonia.Threading.Dispatcher.UIThread.Post(Reevaluate);
        Readiness = CoreReadinessEvaluator.Evaluate(new CoreReadinessInput());
    }

    private readonly XboxPcX.Core.Downloads.DownloadManager? _downloads;
    public InstallHistory? History { get; }

    [ObservableProperty] private IReadOnlyList<GitHubRelease> _releases = Array.Empty<GitHubRelease>();
    [ObservableProperty] private GitHubRelease? _latest;
    [ObservableProperty] private XsemuManifest? _latestManifest;
    [ObservableProperty] private ReleaseAnalysis? _latestAnalysis;
    [ObservableProperty] private CoreDevelopmentStatus? _coreStatus;
    [ObservableProperty] private IReadOnlyList<XsemuInstall> _installed = Array.Empty<XsemuInstall>();
    [ObservableProperty] private IReadOnlyList<string> _runnerFolders = Array.Empty<string>();
    [ObservableProperty] private bool _isRefreshing;
    [ObservableProperty] private string? _lastError;
    [ObservableProperty] private string? _offlineWarning;
    [ObservableProperty] private DateTimeOffset? _lastChecked;
    [ObservableProperty] private CoreReadinessReport _readiness;
    /// <summary>Results of the last Core dependency check; null until it runs.</summary>
    [ObservableProperty] private IReadOnlyList<DependencyResult>? _coreDependencies;

    /// <summary>Raised once per new official release (tag the user hasn't been told about).</summary>
    public event Action<ReleaseAnalysis>? NewRelease;
    public Func<string?>? LastNotifiedTag { get; set; }

    public XsemuInstall? ActiveInstall => Installed.FirstOrDefault(i => i.Verified) ?? Installed.FirstOrDefault();

    /// <summary>Coarse Core availability, from the readiness evaluation (never from a manifest "core" entry).</summary>
    public CoreAvailability Core => Readiness.Availability;
    public CoreStatus CoreState => Readiness.Status;
    public string CoreLabel => Readiness.Status.Label();
    public string CoreText => $"{Readiness.Status.Label()}: {Readiness.Headline}";

    public string InstalledText => ActiveInstall is { } i ? $"{i.Label}{(i.Verified ? " (verified)" : " (unverified)")}" : "Not installed";
    public string LatestText => Latest is { } l ? $"{l.Tag} · {l.PublishedText}" : "Unknown";

    public bool UpdateAvailable => Latest is not null && !Installed.Any(i => string.Equals(i.Tag, Latest.Tag, StringComparison.OrdinalIgnoreCase));

    public void RefreshInstalls()
    {
        try
        {
            Installed = _installs.Detect();
            RunnerFolders = _installs.FindRunnerFolders();
        }
        catch (Exception ex)
        {
            Log.Error("XSEmu", "Install detection failed", ex);
            LastError = "Install detection failed: " + ex.Message;
        }
        Reevaluate();
    }

    public async Task RefreshAsync(bool force)
    {
        if (!await _gate.WaitAsync(0)) return;
        IsRefreshing = true;
        LastError = null;
        try
        {
            RefreshInstalls();
            var releases = await _github.GetReleasesAsync(force, CancellationToken.None);
            Releases = releases.Value;
            Latest = releases.Value.FirstOrDefault(r => !r.Prerelease) ?? releases.Value.FirstOrDefault();
            OfflineWarning = releases.Warning;
            if (Latest is not null)
            {
                try { LatestManifest = (await _github.GetManifestAsync(Latest, force, CancellationToken.None)).Value; }
                catch (Exception ex) { Log.Warn("XSEmu", "Manifest unavailable: " + ex.Message); LatestManifest = null; }
                LatestAnalysis = await AnalyzeAsync(Latest, LatestManifest);
            }
            try { CoreStatus = await _github.GetCoreStatusAsync(force, CancellationToken.None); }
            catch (Exception ex) { Log.Warn("XSEmu", "Core status unavailable: " + ex.Message); }
            LastChecked = DateTimeOffset.Now;
            Reevaluate();
            Log.Info("XSEmu", $"Release check: latest {Latest?.Tag ?? "none"}; {CoreText}");
            if (LatestAnalysis is { } a && !string.Equals(LastNotifiedTag?.Invoke(), a.Tag, StringComparison.OrdinalIgnoreCase))
            {
                History?.Add(InstallEventKind.ReleaseNoticed, a.Tag, a.KindText + ". " + a.Evidence);
                if (a.Kind == ReleaseKind.ContainsCore) History?.Add(InstallEventKind.CoreDetected, a.Tag, a.Evidence);
                NewRelease?.Invoke(a);
            }
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            Log.Error("XSEmu", "Release check failed: " + ex.Message, ex is HttpRequestException or TimeoutException ? null : ex);
            Reevaluate();
        }
        finally
        {
            IsRefreshing = false;
            _gate.Release();
        }
    }

    /// <summary>Reads the file list of each zip asset that has a GitHub SHA-256, then classifies the release.</summary>
    public async Task<ReleaseAnalysis> AnalyzeAsync(GitHubRelease release, XsemuManifest? manifest)
    {
        var listings = new Dictionary<string, IReadOnlyList<string>>();
        foreach (var zip in release.Assets.Where(a => a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && a.Sha256 is not null))
        {
            try { listings[zip.Name] = await _github.GetZipListingAsync(zip, CancellationToken.None); }
            catch (Exception ex) { Log.Warn("XSEmu", $"Couldn't read the file list of {zip.Name}: {ex.Message}"); }
        }
        return ReleaseClassifier.Classify(release, manifest, listings);
    }

    public void Reevaluate()
    {
        Readiness = CoreReadinessEvaluator.Evaluate(new CoreReadinessInput
        {
            Latest = LatestAnalysis,
            HaveReleaseData = Latest is not null,
            CheckError = LastError,
            LastChecked = LastChecked,
            Installs = Installed,
            Downloads = _downloads?.History.Items.ToList() ?? new List<XboxPcX.Core.Downloads.DownloadRecord>(),
            Dependencies = CoreDependencies,
            LastInitDiagnostic = History?.Last(InstallEventKind.InitDiagnostic),
        });
    }

    partial void OnReadinessChanged(CoreReadinessReport value)
    {
        OnPropertyChanged(nameof(Core));
        OnPropertyChanged(nameof(CoreState));
        OnPropertyChanged(nameof(CoreLabel));
        OnPropertyChanged(nameof(CoreText));
        OnPropertyChanged(nameof(ActiveInstall));
        OnPropertyChanged(nameof(InstalledText));
        OnPropertyChanged(nameof(LatestText));
        OnPropertyChanged(nameof(UpdateAvailable));
    }

    partial void OnCoreDependenciesChanged(IReadOnlyList<DependencyResult>? value) => Reevaluate();
}

/// <summary>The last hardware scan, its score and dependency checks.</summary>
public sealed partial class HardwareState : ObservableObject
{
    private readonly SettingsService _settings;
    public HardwareState(SettingsService settings) => _settings = settings;

    [ObservableProperty] private HardwareReport? _report;
    [ObservableProperty] private CompatibilityScore? _score;
    [ObservableProperty] private IReadOnlyList<DependencyResult> _dependencies = Array.Empty<DependencyResult>();
    [ObservableProperty] private bool _isScanning;
    /// <summary>How the app adapts to this PC; recalculated after every scan.</summary>
    [ObservableProperty] private HardwareProfile _profile = HardwareProfile.Build(null);

    /// <summary>Tests can replace the probe.</summary>
    public IHardwareProbe Probe { get; set; } = HardwareProbe.CreateForCurrentOs();

    public async Task ScanAsync()
    {
        if (IsScanning) return;
        IsScanning = true;
        try
        {
            var (report, deps) = await Task.Run(() =>
            {
                var r = Probe.Collect();
                return (r, DependencyChecker.Check(r, _settings.XsemuInstallDir));
            });
            Report = report;
            Score = CompatibilityScorer.Score(report);
            Profile = HardwareProfile.Build(report);
            Dependencies = deps;
            Log.Info("Hardware", $"Scan: {report.CpuName}; GPU {report.PrimaryGpu?.Name ?? "?"}; score {Score.Score}/{Score.Max}");
        }
        catch (Exception ex)
        {
            Log.Error("Hardware", "Hardware scan failed", ex);
        }
        finally { IsScanning = false; }
    }
}
