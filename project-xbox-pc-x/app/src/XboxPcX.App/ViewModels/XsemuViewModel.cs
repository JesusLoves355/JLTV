using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using XboxPcX.App.Services;
using XboxPcX.Core.Infrastructure;
using XboxPcX.Core.XSEmu;

namespace XboxPcX.App.ViewModels;

public sealed partial class XsemuViewModel : PageViewModel
{
    public XsemuViewModel(MainWindowViewModel shell) : base(shell)
    {
        Xsemu.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(XsemuState.Releases) && (SelectedRelease is null || !Xsemu.Releases.Contains(SelectedRelease)))
                SelectedRelease = Xsemu.Releases.FirstOrDefault();
            if (e.PropertyName is nameof(XsemuState.Installed)) UpdateInstall();
        };
        SelectedRelease = Xsemu.Releases.FirstOrDefault();
        UpdateInstall();
    }

    public override string Title => "XSEmu";
    public override string Subtitle => "Official releases, the new XSEmu Core and your verified installs";
    public XsemuState Xsemu => Services.Xsemu;
    public string Repository => Services.GitHub.Repository;
    public string RepositoryUrl => $"https://github.com/{Repository}";

    [ObservableProperty] private GitHubRelease? _selectedRelease;
    [ObservableProperty] private string _integrityText = "Not checked";
    [ObservableProperty] private bool _integrityOk;
    [ObservableProperty] private bool _canOpenLauncher;
    [ObservableProperty] private string _openLauncherReason = "";

    public string ReleaseNotes => SelectedRelease?.Body?.Trim() is { Length: > 0 } b ? b : "This release has no notes.";
    partial void OnSelectedReleaseChanged(GitHubRelease? value) => OnPropertyChanged(nameof(ReleaseNotes));

    public override void OnActivated() => Xsemu.RefreshInstalls();

    private void UpdateInstall()
    {
        var d = LaunchGuard.CanOpenLauncher(Xsemu.ActiveInstall);
        CanOpenLauncher = d.Allowed;
        OpenLauncherReason = d.Reason;
        if (Xsemu.ActiveInstall is null) { IntegrityText = "No install"; IntegrityOk = false; }
    }

    [RelayCommand] private Task Refresh() => Shell.Guard("Release check", async () =>
    {
        await Xsemu.RefreshAsync(true);
        if (Xsemu.LastError is { } e) Shell.Notify("Release check failed", e, ToastKind.Error);
        else Shell.Notify("Up to date", $"Latest official release: {Xsemu.LatestText}", ToastKind.Success);
    });

    [RelayCommand] private void Download(GitHubAsset asset) => _ = Shell.Guard("Download", () =>
    {
        if (SelectedRelease is null) return Task.CompletedTask;
        var record = Services.Downloads.Enqueue(Repository, SelectedRelease, asset);
        _ = Services.Downloads.StartAsync(record);
        Shell.Notify("Download started", $"{asset.Name} ({SelectedRelease.Tag}). It will be checked against GitHub's SHA-256.", ToastKind.Info);
        Shell.Navigate("downloads");
        return Task.CompletedTask;
    });

    [RelayCommand] private Task VerifyIntegrity() => Shell.Guard("Integrity check", async () =>
    {
        if (Xsemu.ActiveInstall is not { } install) return;
        var r = await Task.Run(() => XsemuInstallManager.VerifyIntegrity(install));
        IntegrityOk = r.Ok;
        IntegrityText = r.Ok ? $"All {install.Record?.Files.Count} executables match their install-time SHA-256." : string.Join("\n", r.Problems.Take(8));
        Shell.Notify(r.Ok ? "Integrity OK" : "Integrity problem", r.Ok ? install.Label : r.Problems[0], r.Ok ? ToastKind.Success : ToastKind.Error);
        UpdateInstall();
    });

    [RelayCommand] private Task OpenLauncher() => Shell.Guard("Open XSEmu", async () =>
    {
        if (Xsemu.ActiveInstall is not { } install) return;
        var ok = await Shell.ConfirmAsync("Open the XSEmu launcher?",
            $"This starts XSEmuLauncher.exe from your verified {install.Label} install.\n\n" +
            (install.HasCore ? "" : "This release has no XSEmu Core: the launcher will offer only third-party runners. PROJECT XBOX PC X does not support or verify runners. Don't install them.\n\n") +
            "Unsigned programs make Windows SmartScreen warn once.", "Open launcher");
        if (!ok) return;
        LaunchGuard.OpenLauncher(install);
    });

    [RelayCommand] private Task Uninstall() => Shell.Guard("Remove install", async () =>
    {
        if (Xsemu.ActiveInstall is not { } install) return;
        if (!await Shell.ConfirmAsync("Remove XSEmu install?", $"Deletes {install.Folder}. Downloaded zips are kept.", "Remove", danger: true)) return;
        Services.Installs.Uninstall(install);
        Xsemu.RefreshInstalls();
        Shell.Notify("Removed", install.Label, ToastKind.Success);
    });

    [RelayCommand] private void OpenRepo() => UiHost.OpenUrl(RepositoryUrl);
    [RelayCommand] private void OpenReleasePage() { if (SelectedRelease?.HtmlUrl is { } u) UiHost.OpenUrl(u); }
    [RelayCommand] private void OpenInstallFolder() => UiHost.OpenFolder(Xsemu.ActiveInstall?.Folder ?? Services.Settings.XsemuInstallDir);
    [RelayCommand] private void OpenCommit(GitHubCommit c) { if (c.HtmlUrl is { } u) UiHost.OpenUrl(u); }
}
