using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using XboxPcX.App.Services;
using XboxPcX.Core.Infrastructure;

namespace XboxPcX.App.ViewModels;

public sealed partial class SettingsViewModel : PageViewModel
{
    private bool _loading;

    public SettingsViewModel(MainWindowViewModel shell) : base(shell) => Load();

    public override string Title => "Settings";
    public override string Subtitle => "Preferences are saved automatically, with a backup copy";

    public LogLevel[] LogLevels { get; } = Enum.GetValues<LogLevel>();
    public ObservableCollection<string> LibraryFolders { get; } = new();
    public ObservableCollection<FileInfo> Backups { get; } = new();

    [ObservableProperty] private bool _fullscreen;
    [ObservableProperty] private bool _animations;
    [ObservableProperty] private bool _controllerEnabled;
    [ObservableProperty] private bool _checkReleasesOnStart;
    [ObservableProperty] private bool _showSecurityWarnings;
    [ObservableProperty] private bool _autoAdjustToHardware;
    [ObservableProperty] private LogLevel _logLevel;
    [ObservableProperty] private decimal _cacheMinutes;
    [ObservableProperty] private string _installDir = "";
    [ObservableProperty] private string _downloadDir = "";
    [ObservableProperty] private string _repository = "";

    public string Version => Shell.Version;
    public string SettingsFile => Services.Paths.SettingsFile;

    private void Load()
    {
        _loading = true;
        var s = Services.Settings.Current;
        Fullscreen = s.Fullscreen;
        Animations = s.Animations;
        ControllerEnabled = s.ControllerEnabled;
        CheckReleasesOnStart = s.CheckReleasesOnStart;
        ShowSecurityWarnings = s.ShowSecurityWarnings;
        AutoAdjustToHardware = s.AutoAdjustToHardware;
        LogLevel = s.LogLevel;
        CacheMinutes = s.ReleaseCacheMinutes;
        InstallDir = Services.Settings.XsemuInstallDir;
        DownloadDir = Services.Settings.DownloadDir;
        Repository = s.XsemuRepository;
        LibraryFolders.Clear();
        foreach (var f in s.LibraryFolders) LibraryFolders.Add(f);
        LoadBackups();
        _loading = false;
    }

    private void LoadBackups()
    {
        Backups.Clear();
        foreach (var b in Services.Settings.ListBackups().Take(15)) Backups.Add(b);
    }

    private void Save(Action<AppSettings> change)
    {
        if (_loading) return;
        try { Services.Settings.Update(change); }
        catch (Exception ex) { Shell.Notify("Settings not saved", ex.Message, ToastKind.Error); }
    }

    partial void OnFullscreenChanged(bool value) => Save(s => s.Fullscreen = value);
    partial void OnAnimationsChanged(bool value) => Save(s => s.Animations = value);
    partial void OnControllerEnabledChanged(bool value) => Save(s => s.ControllerEnabled = value);
    partial void OnCheckReleasesOnStartChanged(bool value) => Save(s => s.CheckReleasesOnStart = value);
    partial void OnShowSecurityWarningsChanged(bool value) => Save(s => s.ShowSecurityWarnings = value);
    partial void OnAutoAdjustToHardwareChanged(bool value)
    {
        Save(s => s.AutoAdjustToHardware = value);
        if (value && Services.Hardware.Profile.Tier != XboxPcX.Core.Hardware.ProfileTier.Unknown) Services.ApplyHardwareAdjustments();
    }
    partial void OnLogLevelChanged(LogLevel value) => Save(s => s.LogLevel = value);
    partial void OnCacheMinutesChanged(decimal value) => Save(s => s.ReleaseCacheMinutes = (int)value);

    [RelayCommand] private async Task ChooseInstallDir()
    {
        var f = await UiHost.PickFolderAsync("Folder for verified XSEmu installs");
        if (f is null) return;
        Save(s => s.XsemuInstallDir = f);
        InstallDir = Services.Settings.XsemuInstallDir;
        Services.Xsemu.RefreshInstalls();
    }

    [RelayCommand] private async Task ChooseDownloadDir()
    {
        var f = await UiHost.PickFolderAsync("Folder for downloads");
        if (f is null) return;
        Save(s => s.DownloadDir = f);
        DownloadDir = Services.Settings.DownloadDir;
    }

    [RelayCommand] private async Task AddLibraryFolder()
    {
        var f = await UiHost.PickFolderAsync("Folder that holds unpacked game folders");
        if (f is null) return;
        Save(s => s.LibraryFolders.Add(f));
        Load();
    }

    [RelayCommand] private void RemoveLibraryFolder(string folder)
    {
        Save(s => s.LibraryFolders.Remove(folder));
        Load();
    }

    [RelayCommand] private void ResetRepository()
    {
        Save(s => s.XsemuRepository = "zortos293/XSEmu");
        Repository = Services.Settings.Current.XsemuRepository;
    }

    [RelayCommand] private Task Backup() => Shell.Guard("Backup", () =>
    {
        var zip = Services.Settings.CreateBackup();
        LoadBackups();
        Shell.Notify("Backup created", Path.GetFileName(zip), ToastKind.Success);
        return Task.CompletedTask;
    });

    [RelayCommand] private Task Restore(FileInfo backup) => Shell.Guard("Restore", async () =>
    {
        if (!await Shell.ConfirmAsync("Restore this backup?", $"{backup.Name}\n\nYour current settings, library options, download history and test reports are backed up first, then replaced.", "Restore")) return;
        Services.Settings.RestoreBackup(backup.FullName);
        Load();
        Shell.Notify("Backup restored", "Some changes apply after restarting the app.", ToastKind.Success);
    });

    [RelayCommand] private Task ResetDefaults() => Shell.Guard("Reset", async () =>
    {
        if (!await Shell.ConfirmAsync("Reset all settings?", "A backup is made first. Downloads, installs and test reports are kept.", "Reset", danger: true)) return;
        Services.Settings.CreateBackup();
        Services.Settings.ResetToDefaults();
        Load();
    });

    [RelayCommand] private void OpenBackups() => UiHost.OpenFolder(Services.Paths.Backups);
}
