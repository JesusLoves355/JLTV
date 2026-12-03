using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using XboxPcX.App.Services;
using XboxPcX.Core.Infrastructure;

namespace XboxPcX.App.ViewModels;

public abstract partial class PageViewModel : ObservableObject
{
    protected PageViewModel(MainWindowViewModel shell) => Shell = shell;
    public MainWindowViewModel Shell { get; }
    public AppServices Services => Shell.Services;
    public abstract string Title { get; }
    public abstract string Subtitle { get; }
    public virtual void OnActivated() { }
}

public sealed record NavItem(string Key, string Title, Geometry Icon, Func<PageViewModel> Create)
{
    public PageViewModel? Instance { get; set; }
    public PageViewModel Page => Instance ??= Create();
}

public enum ToastKind { Info, Success, Warning, Error }

public sealed record Toast(string Title, string Message, ToastKind Kind)
{
    public IBrush Accent => Kind switch
    {
        ToastKind.Success => Palette.Green,
        ToastKind.Warning => Palette.Amber,
        ToastKind.Error => Palette.Red,
        _ => Palette.Blue,
    };
}

public sealed partial class MainWindowViewModel : ObservableObject
{
    public AppServices Services { get; }
    public ObservableCollection<NavItem> Sections { get; }
    public ObservableCollection<Toast> Toasts { get; } = new();

    [ObservableProperty] private NavItem? _selectedSection;
    [ObservableProperty] private PageViewModel? _currentPage;
    [ObservableProperty] private bool _isLoading = true;
    [ObservableProperty] private string _loadingText = "Starting…";
    [ObservableProperty] private double _loadingProgress;
    [ObservableProperty] private string _clock = DateTime.Now.ToString("HH:mm");
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ControllerText))]
    private bool _controllerConnected;
    public string ControllerText => ControllerConnected ? "Xbox controller connected" : "No controller (keyboard and mouse)";
    [ObservableProperty] private bool _animations;
    [ObservableProperty] private string? _banner;

    // Confirmation dialog
    [ObservableProperty] private bool _dialogVisible;
    [ObservableProperty] private string _dialogTitle = "";
    [ObservableProperty] private string _dialogMessage = "";
    [ObservableProperty] private string _dialogConfirmText = "OK";
    [ObservableProperty] private bool _dialogDanger;
    private TaskCompletionSource<bool>? _dialogResult;

    public string Version => "v" + (typeof(MainWindowViewModel).Assembly.GetName().Version?.ToString(3) ?? "0.5.0");

    public MainWindowViewModel(AppServices services)
    {
        Services = services;
        Animations = services.Settings.Current.Animations;
        Sections = new ObservableCollection<NavItem>
        {
            new("home", "Home", Icons.Home, () => new HomeViewModel(this)),
            new("library", "Game Library", Icons.Library, () => new LibraryViewModel(this)),
            new("xsemu", "XSEmu", Icons.Xsemu, () => new XsemuViewModel(this)),
            new("gta", "GTA VI Compatibility", Icons.Star, () => new GtaViewModel(this)),
            new("hardware", "Hardware", Icons.Chip, () => new HardwareViewModel(this)),
            new("downloads", "Downloads", Icons.Download, () => new DownloadsViewModel(this)),
            new("diagnostics", "System Diagnostics", Icons.Pulse, () => new DiagnosticsViewModel(this)),
            new("settings", "Settings", Icons.Sliders, () => new SettingsViewModel(this)),
        };
        services.Settings.Changed += s => Animations = s.Animations;
        DispatcherTimer.Run(() => { Clock = DateTime.Now.ToString("HH:mm"); return true; }, TimeSpan.FromSeconds(15));
        var notes = new List<string>();
        if (services.Crash.PreviousSessionEndedUnexpectedly) notes.Add("The last session didn't close normally. Crash reports are in System Diagnostics.");
        if (services.Settings.RecoveryNote is { } rn) notes.Add(rn);
        Banner = notes.Count > 0 ? string.Join("  ", notes) : null;
    }

    partial void OnSelectedSectionChanged(NavItem? value)
    {
        if (value is null) return;
        CurrentPage = value.Page;
        CurrentPage.OnActivated();
        if (!IsLoading) Services.Settings.Update(s => s.LastSection = value.Key);
    }

    public void Navigate(string key)
    {
        var item = Sections.FirstOrDefault(s => s.Key == key);
        if (item is not null) SelectedSection = item;
    }

    [RelayCommand] private void Go(string key) => Navigate(key);

    public void NavigateRelative(int delta)
    {
        var i = SelectedSection is null ? 0 : Sections.IndexOf(SelectedSection);
        SelectedSection = Sections[(i + delta + Sections.Count) % Sections.Count];
    }

    [RelayCommand] private void DismissBanner() => Banner = null;

    public async Task InitializeAsync()
    {
        var steps = new (string Text, Func<Task> Work)[]
        {
            ("Loading settings and logs", () => Task.CompletedTask),
            ("Scanning hardware", () => Services.Hardware.ScanAsync()),
            ("Detecting XSEmu installs", () => { Services.Xsemu.RefreshInstalls(); return Task.CompletedTask; }),
            ("Scanning game library", () => Task.Run(() => Services.Library.Scan(Services.Settings.Current.LibraryFolders))),
            ("Checking official XSEmu releases", () => Services.Settings.Current.CheckReleasesOnStart ? Services.Xsemu.RefreshAsync(false) : Task.CompletedTask),
        };
        for (var i = 0; i < steps.Length; i++)
        {
            LoadingText = steps[i].Text + "…";
            LoadingProgress = (double)i / steps.Length * 100;
            try { await steps[i].Work(); }
            catch (Exception ex)
            {
                Log.Error("Startup", $"{steps[i].Text} failed", ex);
                Notify("Startup problem", $"{steps[i].Text} failed: {ex.Message}", ToastKind.Error);
            }
        }
        LoadingProgress = 100;
        LoadingText = "Ready";
        if (Services.Xsemu.LastError is { } err) Notify("XSEmu release check failed", err, ToastKind.Warning);
        else if (Services.Xsemu.OfflineWarning is { } warn) Notify("Offline", warn, ToastKind.Warning);
        await Task.Delay(Animations ? 350 : 0);
        Navigate(Services.Settings.Current.LastSection);
        if (SelectedSection is null) Navigate("home");
        IsLoading = false;
    }

    public void Notify(string title, string message, ToastKind kind = ToastKind.Info)
    {
        Dispatcher.UIThread.Post(async () =>
        {
            var t = new Toast(title, message, kind);
            Toasts.Add(t);
            while (Toasts.Count > 4) Toasts.RemoveAt(0);
            await Task.Delay(kind == ToastKind.Error ? 9000 : 5000);
            Toasts.Remove(t);
        });
    }

    [RelayCommand] private void DismissToast(Toast t) => Toasts.Remove(t);

    public Task<bool> ConfirmAsync(string title, string message, string confirmText = "Continue", bool danger = false)
    {
        _dialogResult?.TrySetResult(false);
        _dialogResult = new TaskCompletionSource<bool>();
        DialogTitle = title;
        DialogMessage = message;
        DialogConfirmText = confirmText;
        DialogDanger = danger;
        DialogVisible = true;
        return _dialogResult.Task;
    }

    [RelayCommand] private void DialogConfirm() { DialogVisible = false; _dialogResult?.TrySetResult(true); }
    [RelayCommand] public void DialogCancel() { DialogVisible = false; _dialogResult?.TrySetResult(false); }

    /// <summary>Runs an action with error reporting: a failure becomes a toast and a log entry, never a crash.</summary>
    public async Task Guard(string what, Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex)
        {
            Log.Error("UI", $"{what} failed", ex);
            Notify($"{what} failed", ex.Message, ToastKind.Error);
        }
    }
}

public static class Icons
{
    public static readonly Geometry Home = Geometry.Parse("M2,12 L12,3 L22,12 L19,12 L19,21 L14,21 L14,15 L10,15 L10,21 L5,21 L5,12 Z");
    public static readonly Geometry Library = Geometry.Parse("M3,3 H10 V10 H3 Z M14,3 H21 V10 H14 Z M3,14 H10 V21 H3 Z M14,14 H21 V21 H14 Z");
    public static readonly Geometry Xsemu = Geometry.Parse("M12,2 L22,7 L12,12 L2,7 Z M2,11 L12,16 L22,11 L22,13 L12,18 L2,13 Z M2,16 L12,21 L22,16 L22,18 L12,23 L2,18 Z");
    public static readonly Geometry Star = Geometry.Parse("M12,2 L15,9 L22,9 L16.5,13.5 L18.5,21 L12,16.5 L5.5,21 L7.5,13.5 L2,9 L9,9 Z");
    public static readonly Geometry Chip = Geometry.Parse("M7,7 H17 V17 H7 Z M9,2 H11 V6 H9 Z M13,2 H15 V6 H13 Z M9,18 H11 V22 H9 Z M13,18 H15 V22 H13 Z M2,9 H6 V11 H2 Z M2,13 H6 V15 H2 Z M18,9 H22 V11 H18 Z M18,13 H22 V15 H18 Z");
    public static readonly Geometry Download = Geometry.Parse("M11,3 H13 V13 L16.5,9.5 L18,11 L12,17 L6,11 L7.5,9.5 L11,13 Z M4,19 H20 V21 H4 Z");
    public static readonly Geometry Pulse = Geometry.Parse("M2,11 H7 L9,6 L13,17 L15,11 H22 V13 H16.4 L13,21 L9,10 L8.4,13 H2 Z");
    public static readonly Geometry Sliders = Geometry.Parse("M3,5 H13 V7 H3 Z M17,5 H21 V7 H17 Z M13,3 H17 V9 H13 Z M3,17 H7 V19 H3 Z M11,17 H21 V19 H11 Z M7,15 H11 V21 H7 Z M3,11 H15 V13 H3 Z M19,11 H21 V13 H19 Z M15,9 H19 V15 H15 Z");
}
