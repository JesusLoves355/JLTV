using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using XboxPcX.App.Services;
using XboxPcX.Core.Downloads;
using XboxPcX.Core.Infrastructure;
using XboxPcX.Core.XSEmu;

namespace XboxPcX.App.ViewModels;

public sealed partial class DownloadItemViewModel : ObservableObject
{
    public DownloadItemViewModel(DownloadRecord record) { Record = record; }
    public DownloadRecord Record { get; }
    public string FileName => Record.FileName;
    public string Tag => Record.Tag;
    public DownloadState State => Record.State;
    public double ProgressPercent => Record.Progress * 100;
    public string ProgressText => $"{Format.Bytes(Record.BytesReceived)} / {Format.Bytes(Record.ExpectedSize)}";
    public string? Error => Record.Error;
    public bool HasError => !string.IsNullOrEmpty(Record.Error);
    public string ExpectedSha => Record.ExpectedSha256;
    public string ShaText => Record.State == DownloadState.Completed ? $"SHA-256 verified: {Record.ActualSha256}" : $"Expected SHA-256: {Record.ExpectedSha256}";
    public string When => (Record.FinishedAt ?? Record.CreatedAt).ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    public bool CanResume => Record.State is DownloadState.Failed or DownloadState.Cancelled;
    public bool CanCancel => Record.State is DownloadState.Downloading or DownloadState.Queued;
    public bool IsActive => Record.State is DownloadState.Downloading or DownloadState.Verifying;
    public bool CanInstall => Record.State == DownloadState.Completed && Record.FileName.Equals(XsemuGitHubClient.LauncherAsset, StringComparison.OrdinalIgnoreCase) && Record.FilePath is not null && File.Exists(Record.FilePath);
    public void Refresh() => OnPropertyChanged(string.Empty);
}

public sealed partial class DownloadsViewModel : PageViewModel
{
    public DownloadsViewModel(MainWindowViewModel shell) : base(shell)
    {
        foreach (var r in Services.Downloads.History.Items) Items.Add(new DownloadItemViewModel(r));
        Services.Downloads.Changed += r => Dispatcher.UIThread.Post(() => OnChanged(r));
        Services.Xsemu.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(XsemuState.Releases)) PickDefaultRelease(); };
        PickDefaultRelease();
    }

    public override string Title => "Downloads";
    public override string Subtitle => "Approved files only: assets of official XSEmu GitHub releases, verified by SHA-256";
    public XsemuState Xsemu => Services.Xsemu;
    public ObservableCollection<DownloadItemViewModel> Items { get; } = new();
    public string DownloadFolder => Services.Settings.DownloadDir;

    [ObservableProperty] private GitHubRelease? _selectedRelease;

    private void PickDefaultRelease() => SelectedRelease ??= Xsemu.Latest ?? Xsemu.Releases.FirstOrDefault();

    private readonly HashSet<string> _announced = new();
    private readonly DateTimeOffset _sessionStart = DateTimeOffset.Now;

    private void OnChanged(DownloadRecord r)
    {
        var vm = Items.FirstOrDefault(i => i.Record.Id == r.Id);
        if (vm is null) Items.Insert(0, new DownloadItemViewModel(r));
        else vm.Refresh();
        // Announce each finished download once, and only if it finished during this session.
        if (r.State == DownloadState.Completed && r.FinishedAt > _sessionStart && _announced.Add(r.Id))
            Shell.Notify("Download verified", $"{r.FileName}: SHA-256 matches GitHub.", ToastKind.Success);
        else if (r.State == DownloadState.Failed)
            Shell.Notify("Download failed", $"{r.FileName}: {r.Error}", ToastKind.Error);
    }

    [RelayCommand] private void Download(GitHubAsset asset) => _ = Shell.Guard("Download", () =>
    {
        if (SelectedRelease is null) return Task.CompletedTask;
        var existing = Items.FirstOrDefault(i => i.Record.Url == asset.DownloadUrl && i.State is DownloadState.Completed or DownloadState.Downloading);
        if (existing is not null) { Shell.Notify("Already downloaded", asset.Name, ToastKind.Info); return Task.CompletedTask; }
        var record = Services.Downloads.Enqueue(Services.GitHub.Repository, SelectedRelease, asset);
        _ = Services.Downloads.StartAsync(record);
        return Task.CompletedTask;
    });

    [RelayCommand] private void Resume(DownloadItemViewModel item) => _ = Services.Downloads.StartAsync(item.Record);
    [RelayCommand] private void Cancel(DownloadItemViewModel item) => Services.Downloads.Cancel(item.Record.Id);

    [RelayCommand] private async Task Remove(DownloadItemViewModel item)
    {
        var delete = item.Record.FilePath is not null || item.State != DownloadState.Completed;
        if (!await Shell.ConfirmAsync("Remove download?", $"{item.FileName} ({item.Tag}) and its file will be deleted.", "Remove", danger: true)) return;
        Services.Downloads.Remove(item.Record, delete);
        Items.Remove(item);
    }

    [RelayCommand] private void ClearFinished()
    {
        Services.Downloads.ClearFinished();
        foreach (var i in Items.Where(i => i.State is DownloadState.Completed or DownloadState.Cancelled).ToList()) Items.Remove(i);
    }

    [RelayCommand] private void OpenFolder() => UiHost.OpenFolder(DownloadFolder);

    [RelayCommand] private Task Install(DownloadItemViewModel item) => Shell.Guard("Install", async () =>
    {
        var path = item.Record.FilePath!;
        var (hasLauncher, hasCore, bad) = await Task.Run(() => XsemuInstallManager.PreviewZip(path));
        if (bad.Count > 0) throw new InvalidDataException("Zip has unsafe entries; not installed.");
        var msg = $"Unpacks {item.FileName} ({item.Tag}) into {Path.Combine(Services.Settings.XsemuInstallDir, item.Tag)}.\n\n" +
                  $"SHA-256 is re-checked first. Nothing is run.\n\nLauncher: {(hasLauncher ? "yes" : "no")}    XSEmu Core: {(hasCore ? "YES" : "no (this release doesn't ship one)")}";
        if (!await Shell.ConfirmAsync("Install verified XSEmu release?", msg, "Install")) return;
        var install = await Task.Run(() => Services.Installs.InstallFromZip(path, item.Tag, item.ExpectedSha));
        Services.Xsemu.RefreshInstalls();
        Shell.Notify("Installed", $"{install.Label}: {install.Record?.Files.Count} executables recorded. Core: {(install.HasCore ? "yes" : "no")}.", ToastKind.Success);
    });
}
