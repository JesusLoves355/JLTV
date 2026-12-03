using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using XboxPcX.App.Services;
using XboxPcX.Core.Compat;
using XboxPcX.Core.Games;
using XboxPcX.Core.Infrastructure;
using XboxPcX.Core.XSEmu;

namespace XboxPcX.App.ViewModels;

public sealed partial class GameCardViewModel : ObservableObject
{
    public GameCardViewModel(GameEntry game, CompatStatus compat)
    {
        Game = game;
        Compat = compat;
    }

    public GameEntry Game { get; }
    public CompatStatus Compat { get; }
    public string Name => Game.Name;
    public string Initials => Game.Initials;
    public string? CoverPath => Game.CoverPath;
    public bool HasCover => Game.CoverPath is not null;
    public InstallStatus Status => Game.Status;
    public string StatusText => Game.StatusText;
    public string Publisher => Game.Publisher ?? "Unknown publisher";
}

public sealed partial class LibraryViewModel : PageViewModel
{
    public LibraryViewModel(MainWindowViewModel shell) : base(shell)
    {
        Services.Xsemu.PropertyChanged += (_, _) => UpdateLaunchState();
        Rebuild();
    }

    public override string Title => "Game Library";
    public override string Subtitle => "Unpacked Xbox Series X|S game folders you own, read from MicrosoftGame.config";

    public string[] Filters { get; } = { "All games", "Installed", "Not installed", "Unsupported", "Tracked titles" };

    public ObservableCollection<GameCardViewModel> Games { get; } = new();
    [ObservableProperty] private string _search = "";
    [ObservableProperty] private string _filter = "All games";
    [ObservableProperty] private GameCardViewModel? _selected;
    [ObservableProperty] private bool _isScanning;
    [ObservableProperty] private string _resultText = "";
    [ObservableProperty] private bool _canLaunch;
    [ObservableProperty] private string _launchReason = "";
    [ObservableProperty] private bool _canInspect;
    [ObservableProperty] private string? _inspectOutput;
    [ObservableProperty] private bool _inspectBeforeLaunch = true;
    [ObservableProperty] private string _gameNotes = "";

    public IReadOnlyList<string> LibraryFolders => Services.Settings.Current.LibraryFolders;
    public bool HasLibraryFolders => LibraryFolders.Count > 0;

    partial void OnSearchChanged(string value) => Rebuild();
    partial void OnFilterChanged(string value) => Rebuild();

    partial void OnSelectedChanged(GameCardViewModel? value)
    {
        InspectOutput = null;
        InspectBeforeLaunch = value?.Game.Launch.InspectBeforeLaunch ?? true;
        GameNotes = value?.Game.Launch.Notes ?? "";
        UpdateLaunchState();
    }

    private void UpdateLaunchState()
    {
        if (Selected is null) { CanLaunch = CanInspect = false; LaunchReason = ""; return; }
        var install = Services.Xsemu.ActiveInstall;
        var launch = LaunchGuard.CanLaunchGame(Selected.Game, install, Services.Hardware.Profile);
        CanLaunch = launch.Allowed;
        LaunchReason = launch.Reason;
        CanInspect = LaunchGuard.CanInspect(Selected.Game, install).Allowed;
    }

    private void Rebuild()
    {
        var reports = Services.Reports;
        var core = Services.Xsemu.Core;
        var all = Services.Library.State.LastScan;
        IEnumerable<GameEntry> q = all;
        if (!string.IsNullOrWhiteSpace(Search))
            q = q.Where(g => g.Name.Contains(Search, StringComparison.OrdinalIgnoreCase) || (g.Publisher?.Contains(Search, StringComparison.OrdinalIgnoreCase) ?? false) || (g.TitleId?.Contains(Search, StringComparison.OrdinalIgnoreCase) ?? false));
        q = Filter switch
        {
            "Installed" => q.Where(g => g.Status == InstallStatus.Installed),
            "Not installed" => q.Where(g => g.Status == InstallStatus.NotInstalled),
            "Unsupported" => q.Where(g => g.Status is InstallStatus.EncryptedPackage or InstallStatus.ConfigUnreadable or InstallStatus.ExecutableMissing),
            "Tracked titles" => q.Where(g => g.IsTrackedTitle),
            _ => q,
        };
        var keep = Selected?.Game.Id;
        Games.Clear();
        foreach (var g in q)
        {
            var key = g.IsTrackedTitle ? CompatibilityCatalog.GtaVi.Key : g.Id;
            var status = g.IsTrackedTitle
                ? GtaCompatibilityEvaluator.Evaluate(core, reports.For(key), Services.Hardware.Report).Overall
                : reports.For(key).FirstOrDefault()?.Status ?? CompatStatus.NotTested;
            Games.Add(new GameCardViewModel(g, status));
        }
        Selected = Games.FirstOrDefault(c => c.Game.Id == keep) ?? Games.FirstOrDefault();
        ResultText = $"{Games.Count} of {all.Count} titles";
    }

    [RelayCommand] private Task Rescan() => Shell.Guard("Library scan", async () =>
    {
        IsScanning = true;
        try
        {
            var found = await Task.Run(() => Services.Library.Scan(Services.Settings.Current.LibraryFolders));
            Rebuild();
            Shell.Notify("Library scanned", $"{found.Count(g => g.Status == InstallStatus.Installed)} installed package(s) found.", ToastKind.Success);
        }
        finally { IsScanning = false; }
    });

    [RelayCommand] private Task AddFolder() => Shell.Guard("Add library folder", async () =>
    {
        var folder = await UiHost.PickFolderAsync("Choose a folder that holds unpacked game folders");
        if (folder is null) return;
        Services.Settings.Update(s => s.LibraryFolders.Add(folder));
        OnPropertyChanged(nameof(LibraryFolders));
        OnPropertyChanged(nameof(HasLibraryFolders));
        await RescanCommand.ExecuteAsync(null);
    });

    [RelayCommand] private void SaveOptions()
    {
        if (Selected is null) return;
        Services.Library.SetLaunchOptions(Selected.Game, new LaunchOptions { InspectBeforeLaunch = InspectBeforeLaunch, Notes = GameNotes });
        Shell.Notify("Launch options saved", Selected.Name, ToastKind.Success);
    }

    [RelayCommand] private void OpenFolder() => UiHost.OpenFolder(Selected?.Game.Folder);

    [RelayCommand] private Task Inspect() => Shell.Guard("Package inspection", async () =>
    {
        if (Selected is null || Services.Xsemu.ActiveInstall is not { } install) return;
        InspectOutput = "Running xsemu-core inspect…";
        InspectOutput = await LaunchGuard.InspectAsync(Selected.Game, install, CancellationToken.None);
    });

    [RelayCommand] private Task Launch() => Shell.Guard("Launch", async () =>
    {
        if (Selected is null || Services.Xsemu.ActiveInstall is not { } install) return;
        var decision = LaunchGuard.CanLaunchGame(Selected.Game, install, Services.Hardware.Profile);
        if (!decision.Allowed) { Shell.Notify("Can't launch", decision.Reason, ToastKind.Warning); return; }
        if (InspectBeforeLaunch && CanInspect) await InspectCommand.ExecuteAsync(null);
        var ok = await Shell.ConfirmAsync("Launch through XSEmu",
            $"This opens the verified XSEmu launcher ({install.Label}). In the launcher, add \"{Selected.Game.Folder}\" and choose XSEmu Core under \"Runs with\".\n\n" +
            "Never choose a third-party runner. Game code runs natively on your PC and is not sandboxed.", "Open XSEmu");
        if (!ok) return;
        LaunchGuard.OpenLauncher(install);
        Log.Info("Launch", $"Opened XSEmu for {Selected.Name}");
    });
}
