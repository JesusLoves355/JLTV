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

public sealed record NavItem(string Key, string Title, Geometry Icon, Func<PageViewModel> Create, string? Group = null)
{
    public bool HasGroup => Group is not null;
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

    public string Version => "v" + (typeof(MainWindowViewModel).Assembly.GetName().Version?.ToString(3) ?? "0.7.0");

    public MainWindowViewModel(AppServices services)
    {
        Services = services;
        Animations = services.Settings.Current.Animations;
        Sections = new ObservableCollection<NavItem>
        {
            new("home", "Home", Icons.Home, () => new HomeViewModel(this)),
            new("library", "Game Library", Icons.Library, () => new LibraryViewModel(this)),
            new("gta", "GTA VI Compatibility", Icons.Star, () => new GtaViewModel(this)),
            new("core", "Core Readiness", Icons.Core, () => new CoreReadinessViewModel(this), "XSEMU CORE"),
            new("xsemu", "XSEmu", Icons.Xsemu, () => new XsemuViewModel(this)),
            new("downloads", "Downloads", Icons.Download, () => new DownloadsViewModel(this)),
            new("inspect", "Game Inspection", Icons.Search, () => new GameInspectionViewModel(this)),
            new("lab", "GTA VI Lab", Icons.Flask, () => new LabViewModel(this)),
            new("hardware", "Hardware", Icons.Chip, () => new HardwareViewModel(this), "THIS PC"),
            new("graphics", "Graphics", Icons.Monitor, () => new GraphicsViewModel(this)),
            new("cpumem", "CPU & Memory", Icons.Memory, () => new CpuMemoryViewModel(this)),
            new("controllers", "Controllers", Icons.Pad, () => new ControllersViewModel(this)),
            new("audio", "Audio", Icons.Speaker, () => new AudioViewModel(this)),
            new("performance", "Performance", Icons.Pulse, () => new PerformanceViewModel(this)),
            new("diagnostics", "System Diagnostics", Icons.Wrench, () => new DiagnosticsViewModel(this), "APP"),
            new("settings", "Settings", Icons.Sliders, () => new SettingsViewModel(this)),
        };
        services.Settings.Changed += s => Animations = s.Animations;
        services.Xsemu.NewRelease += a => Dispatcher.UIThread.Post(() => AnnounceRelease(a));
        _releaseTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMinutes(10) };
        _releaseTimer.Tick += async (_, _) =>
        {
            var hours = Services.Settings.Current.ReleaseCheckHours;
            if (hours <= 0 || IsLoading || Services.Xsemu.LastChecked is { } t && DateTimeOffset.Now - t < TimeSpan.FromHours(hours)) return;
            await Services.Xsemu.RefreshAsync(true);
        };
        _releaseTimer.Start();
        DispatcherTimer.Run(() => { Clock = DateTime.Now.ToString("HH:mm"); return true; }, TimeSpan.FromSeconds(15));
        var notes = new List<string>();
        if (services.Crash.PreviousSessionEndedUnexpectedly) notes.Add("The last session didn't close normally. Crash reports are in System Diagnostics.");
        if (services.Settings.RecoveryNote is { } rn) notes.Add(rn);
        Banner = notes.Count > 0 ? string.Join("  ", notes) : null;
    }

    private readonly DispatcherTimer _releaseTimer;

    /// <summary>
    /// Release response: says what a new official release contains. Launcher-only releases are explained; a release
    /// with the Core points to Downloads, where nothing starts until you approve it and nothing installs until you confirm.
    /// </summary>
    public void AnnounceRelease(Core.XSEmu.ReleaseAnalysis a)
    {
        var (title, message, kind) = a.Kind switch
        {
            Core.XSEmu.ReleaseKind.ContainsCore => ($"XSEmu {a.Tag} contains the Core",
                $"{a.Evidence} Open Core Readiness or Downloads to download it; it is checked against GitHub's SHA-256 and installed only after you confirm. Nothing runs by itself.", ToastKind.Success),
            Core.XSEmu.ReleaseKind.LauncherOnly => ($"XSEmu {a.Tag}: launcher only",
                "This release doesn't contain xsemu-core.exe, so games still can't run through official XSEmu.", ToastKind.Info),
            Core.XSEmu.ReleaseKind.Incompatible => ($"XSEmu {a.Tag} is incompatible", a.Notes.FirstOrDefault() ?? a.Evidence, ToastKind.Warning),
            _ => ($"New XSEmu release {a.Tag}", "Its contents couldn't be read yet. " + a.Evidence, ToastKind.Info),
        };
        Notify(title, message, kind);
        if (a.Kind == Core.XSEmu.ReleaseKind.ContainsCore) Banner = $"{title}. Open Core Readiness to review and download it.";
        Services.Settings.Update(s => s.LastNotifiedTag = a.Tag);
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
    public static readonly Geometry Core = Geometry.Parse("M12,2 A10,10 0 1 1 11.99,2 Z M12,6 A6,6 0 1 0 12.01,6 Z M10,10 H14 V14 H10 Z");
    public static readonly Geometry Search = Geometry.Parse("M10,3 A7,7 0 1 1 9.99,3 Z M10,5 A5,5 0 1 0 10.01,5 Z M15,14 L21,20 L19.6,21.4 L13.6,15.4 Z");
    public static readonly Geometry Flask = Geometry.Parse("M9,2 H15 V4 H14 V9 L20,20 A1,1 0 0 1 19,22 H5 A1,1 0 0 1 4,20 L10,9 V4 H9 Z M8.5,15 L6.3,19 H17.7 L15.5,15 Z");
    public static readonly Geometry Monitor = Geometry.Parse("M2,4 H22 V17 H2 Z M4,6 V15 H20 V6 Z M9,19 H15 V21 H9 Z");
    public static readonly Geometry Memory = Geometry.Parse("M2,7 H22 V16 H2 Z M5,9 V14 H8 V9 Z M10,9 V14 H13 V9 Z M15,9 V14 H18 V9 Z M4,17 H6 V20 H4 Z M9,17 H11 V20 H9 Z M14,17 H16 V20 H14 Z M18,17 H20 V20 H18 Z");
    public static readonly Geometry Pad = Geometry.Parse("M6,7 H18 A4,4 0 0 1 22,11 V15 A3,3 0 0 1 16.5,17 L15,15 H9 L7.5,17 A3,3 0 0 1 2,15 V11 A4,4 0 0 1 6,7 Z M6,10 V11 H5 V12 H6 V13 H7 V12 H8 V11 H7 V10 Z M16,10 A1,1 0 1 0 16.01,10 Z M18,12 A1,1 0 1 0 18.01,12 Z");
    public static readonly Geometry Speaker = Geometry.Parse("M3,9 H7 L12,4 V20 L7,15 H3 Z M15,8 A5,5 0 0 1 15,16 L14,15 A3.5,3.5 0 0 0 14,9 Z M17,5 A9,9 0 0 1 17,19 L16,18 A7.5,7.5 0 0 0 16,6 Z");
    public static readonly Geometry Wrench = Geometry.Parse("M14,3 A5,5 0 0 1 21,9 L18,9 L16,7 L16,4 Z M15,8 L4,19 A1.5,1.5 0 0 0 6,21 L17,10 Z");
    public static readonly Geometry Sliders = Geometry.Parse("M3,5 H13 V7 H3 Z M17,5 H21 V7 H17 Z M13,3 H17 V9 H13 Z M3,17 H7 V19 H3 Z M11,17 H21 V19 H11 Z M7,15 H11 V21 H7 Z M3,11 H15 V13 H3 Z M19,11 H21 V13 H19 Z M15,9 H19 V15 H15 Z");
}
