using CommunityToolkit.Mvvm.ComponentModel;
using XboxPcX.Core.Hardware;
using XboxPcX.Core.Infrastructure;
using XboxPcX.Core.XSEmu;

namespace XboxPcX.App.Services;

/// <summary>XSEmu facts shared by several pages: releases, manifest, Core availability, installs.</summary>
public sealed partial class XsemuState : ObservableObject
{
    private readonly XsemuGitHubClient _github;
    private readonly XsemuInstallManager _installs;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public XsemuState(XsemuGitHubClient github, XsemuInstallManager installs)
    {
        _github = github;
        _installs = installs;
    }

    [ObservableProperty] private IReadOnlyList<GitHubRelease> _releases = Array.Empty<GitHubRelease>();
    [ObservableProperty] private GitHubRelease? _latest;
    [ObservableProperty] private XsemuManifest? _latestManifest;
    [ObservableProperty] private CoreDevelopmentStatus? _coreStatus;
    [ObservableProperty] private IReadOnlyList<XsemuInstall> _installed = Array.Empty<XsemuInstall>();
    [ObservableProperty] private IReadOnlyList<string> _runnerFolders = Array.Empty<string>();
    [ObservableProperty] private bool _isRefreshing;
    [ObservableProperty] private string? _lastError;
    [ObservableProperty] private string? _offlineWarning;
    [ObservableProperty] private DateTimeOffset? _lastChecked;

    public XsemuInstall? ActiveInstall => Installed.FirstOrDefault(i => i.Verified) ?? Installed.FirstOrDefault();

    public CoreAvailability Core =>
        Installed.Any(i => i.Verified && i.HasCore) ? CoreAvailability.Installed
        : LatestManifest?.HasCoreEntry == true ? CoreAvailability.InLatestRelease
        : LatestManifest is not null ? CoreAvailability.NotReleased
        : Latest is not null ? CoreAvailability.NotReleased
        : CoreAvailability.Unknown;

    public string CoreText => Core switch
    {
        CoreAvailability.Installed => "Installed (verified)",
        CoreAvailability.InLatestRelease => "Available in latest release",
        CoreAvailability.NotReleased => "Not released (in development)",
        _ => "Unknown (not checked yet)",
    };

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
        RaiseDerived();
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
            }
            try { CoreStatus = await _github.GetCoreStatusAsync(force, CancellationToken.None); }
            catch (Exception ex) { Log.Warn("XSEmu", "Core status unavailable: " + ex.Message); }
            LastChecked = DateTimeOffset.Now;
            Log.Info("XSEmu", $"Release check: latest {Latest?.Tag ?? "none"}, Core: {CoreText}");
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            Log.Error("XSEmu", "Release check failed: " + ex.Message, ex is HttpRequestException or TimeoutException ? null : ex);
        }
        finally
        {
            IsRefreshing = false;
            RaiseDerived();
            _gate.Release();
        }
    }

    private void RaiseDerived()
    {
        OnPropertyChanged(nameof(Core));
        OnPropertyChanged(nameof(CoreText));
        OnPropertyChanged(nameof(ActiveInstall));
        OnPropertyChanged(nameof(InstalledText));
        OnPropertyChanged(nameof(LatestText));
        OnPropertyChanged(nameof(UpdateAvailable));
    }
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
