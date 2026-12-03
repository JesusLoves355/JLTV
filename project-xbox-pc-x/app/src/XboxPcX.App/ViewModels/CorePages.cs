using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using XboxPcX.App.Services;
using XboxPcX.Core.Compat;
using XboxPcX.Core.Games;
using XboxPcX.Core.Hardware;
using XboxPcX.Core.Infrastructure;
using XboxPcX.Core.XSEmu;
using XboxPcX.Core.XSEmu.Integration;

namespace XboxPcX.App.ViewModels;

/// <summary>Core Readiness: the Core status, every readiness check, what the latest release contains, the integration map and the install history.</summary>
public sealed partial class CoreReadinessViewModel : PageViewModel
{
    public CoreReadinessViewModel(MainWindowViewModel shell) : base(shell)
    {
        Xsemu.PropertyChanged += (_, e) => { if (e.PropertyName is nameof(XsemuState.Readiness)) Rebuild(); };
        Services.InstallHistory.Changed += () => Avalonia.Threading.Dispatcher.UIThread.Post(() => OnPropertyChanged(nameof(History)));
        Rebuild();
    }

    public override string Title => "Core Readiness";
    public override string Subtitle => "Is the official XSEmu execution Core released, installed, complete and ready on this PC?";
    public XsemuState Xsemu => Services.Xsemu;
    public CoreReadinessReport Readiness => Xsemu.Readiness;
    public IReadOnlyList<InstallEvent> History => Services.InstallHistory.Items.Take(60).ToList();

    [ObservableProperty] private IReadOnlyList<IntegrationModule> _modules = Array.Empty<IntegrationModule>();
    [ObservableProperty] private IReadOnlyList<GameEntry> _testableGames = Array.Empty<GameEntry>();
    [ObservableProperty] private GameEntry? _diagnosticGame;
    [ObservableProperty] private string _diagnosticReason = "";
    [ObservableProperty] private bool _canRunDiagnostic;
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private string? _lastSessionText;

    public bool ShowDownload => Readiness.Status == CoreStatus.Detected;
    public string ReleaseKindText => Readiness.Latest?.KindText ?? "Not checked";
    public string ReleaseEvidence => Readiness.Latest?.Evidence ?? "";
    public IReadOnlyList<string> ReleaseNotes => Readiness.Latest?.Notes ?? Array.Empty<string>();
    public IReadOnlyList<string> CoreEntries => Readiness.Latest?.CoreEntries ?? Array.Empty<string>();

    public override void OnActivated()
    {
        TestableGames = Services.Library.State.LastScan.Where(g => g.Status == InstallStatus.Installed).ToList();
        DiagnosticGame ??= TestableGames.FirstOrDefault(g => g.IsTrackedTitle) ?? TestableGames.FirstOrDefault();
        Rebuild();
    }

    partial void OnDiagnosticGameChanged(GameEntry? value) => UpdateGate();

    private void Rebuild()
    {
        Modules = IntegrationModules.Describe(Readiness.Status);
        foreach (var n in new[] { nameof(Readiness), nameof(ShowDownload), nameof(ReleaseKindText), nameof(ReleaseEvidence), nameof(ReleaseNotes), nameof(CoreEntries), nameof(History) })
            OnPropertyChanged(n);
        UpdateGate();
    }

    private void UpdateGate()
    {
        var d = CoreSession.CanStart(Readiness, Xsemu.ActiveInstall, Services.Hardware.Profile, DiagnosticGame);
        CanRunDiagnostic = d.Allowed && !IsRunning;
        DiagnosticReason = d.Reason;
    }

    [RelayCommand] private Task Refresh() => Shell.Guard("Release check", async () =>
    {
        await Xsemu.RefreshAsync(true);
        Shell.Notify(Readiness.Status.Label(), Readiness.Headline, Xsemu.LastError is null ? ToastKind.Info : ToastKind.Warning);
    });

    [RelayCommand] private void CheckDependencies()
    {
        var deps = Services.CheckCoreDependencies();
        var missing = deps.Count(d => d.Required && d.State == CheckState.Fail);
        Shell.Notify("Core dependency check", missing == 0 ? $"{deps.Count(d => d.State == CheckState.Pass)} of {deps.Count} met" : $"{missing} required item(s) missing", missing == 0 ? ToastKind.Success : ToastKind.Warning);
    }

    [RelayCommand] private void GoDownloads() => Shell.Navigate("downloads");

    [RelayCommand] private Task RunDiagnostic() => Shell.Guard("Core initialization diagnostic", async () =>
    {
        UpdateGate();
        if (!CanRunDiagnostic || DiagnosticGame?.Folder is not { } folder || Xsemu.ActiveInstall is not { } install) return;
        if (!await Shell.ConfirmAsync("Start the XSEmu Core?",
                $"This starts xsemu-core.exe from your verified install ({install.Label}) on {DiagnosticGame.Name}, waits for it to report that it initialized, then asks it to stop (and ends it after 5 s). It is the official Core, re-hashed before it starts.",
                "Start Core")) return;
        IsRunning = true;
        UpdateGate();
        try
        {
            await using var session = new CoreSession(new SystemCoreProcessLauncher(), Services.Paths.CoreSessionLogs);
            var r = await session.RunAsync(install, folder, null, CoreSessionMode.InitDiagnostic, CancellationToken.None);
            var ok = r.Initialized && r.Error is null;
            LastSessionText = $"{(ok ? "Initialized" : "Did not initialize")}: hello {(r.Hello is { } h ? $"proto {h.Proto}, version {h.Version}, device {h.DeviceType}" : "not received")}. {r.Summary}. Log: {r.LogPath}";
            Services.InstallHistory.Add(InstallEventKind.InitDiagnostic, install.Tag, LastSessionText, ok);
            Services.Lab.Add(new LabTestRecord
            {
                Category = LabCategory.CoreInitialization, Source = LabSource.Automatic, Result = ok ? LabStatus.Passed : LabStatus.Failed,
                CoreVersion = r.Hello?.Version ?? install.Tag, XsemuVersion = install.Tag, CoreVerified = true, Hardware = Services.HardwareSummary,
                Summary = LastSessionText, Logs = r.LogPath is null ? new() : new() { r.LogPath }, Errors = r.Error is null ? new() : new() { r.Error },
            });
            Xsemu.Reevaluate();
            Shell.Notify("Core initialization", ok ? "The Core initialized and stopped cleanly." : r.Summary, ok ? ToastKind.Success : ToastKind.Error);
        }
        finally { IsRunning = false; UpdateGate(); }
    });

    [RelayCommand] private void OpenSessionLogs() => UiHost.OpenFolder(Services.Paths.CoreSessionLogs);
}

public sealed partial class InspectionRow : ObservableObject
{
    public required GameEntry Game { get; init; }
    [ObservableProperty] private GameReadiness _readiness;
    [ObservableProperty] private GameInspection? _last;
    [ObservableProperty] private string _changes = "";
}

/// <summary>Game Inspection: what can be checked about each unpacked game folder without running or decrypting anything.</summary>
public sealed partial class GameInspectionViewModel : PageViewModel
{
    public GameInspectionViewModel(MainWindowViewModel shell) : base(shell) { }

    public override string Title => "Game Inspection";
    public override string Subtitle => "Checks game folders before they reach the Core. Nothing is run, changed or decrypted.";
    public string Limits => GameInspector.Limits;
    public ObservableCollection<InspectionRow> Rows { get; } = new();
    [ObservableProperty] private InspectionRow? _selected;
    [ObservableProperty] private bool _isInspecting;

    public override void OnActivated() => Reload();

    private bool Tested(GameEntry g) => Services.Lab.Records.Any(r => r.GameKey == (g.IsTrackedTitle ? CompatibilityCatalog.GtaVi.Key : g.Id)
                                                                   && r.Category >= LabCategory.GameLoading && r.Result is LabStatus.Passed or LabStatus.PartiallyWorking && r.CoreVerified);

    private void Reload()
    {
        var keep = Selected?.Game.Id;
        Rows.Clear();
        foreach (var g in Services.Library.State.LastScan)
        {
            var last = Services.Inspections.Get(g.Id);
            List<string> changes = new();
            if (last is not null && last.Folder == g.Folder && Directory.Exists(last.Folder))
                try { changes = GameInspectionStore.QuickChanges(last); } catch (Exception ex) { Log.Warn("Inspect", ex.Message); }
            Rows.Add(new InspectionRow
            {
                Game = g, Last = last, Readiness = GameInspector.Status(g, last, Tested(g), changes),
                Changes = changes.Count == 0 ? "" : $"{changes.Count} file(s) changed since the last inspection: {string.Join("; ", changes.Take(3))}",
            });
        }
        Selected = Rows.FirstOrDefault(r => r.Game.Id == keep) ?? Rows.FirstOrDefault();
    }

    [RelayCommand] private Task Inspect(InspectionRow? row) => Shell.Guard("Inspection", async () =>
    {
        row ??= Selected;
        if (row is null || row.Game.Folder is null) { Shell.Notify("Nothing to inspect", "This game has no folder in your library. Add a library folder in Settings and scan.", ToastKind.Warning); return; }
        IsInspecting = true;
        try
        {
            var g = row.Game;
            var ins = await Task.Run(() => GameInspector.Inspect(g, Services.Inspections.Get(g.Id), Tested(g)));
            Services.Inspections.Save(ins);
            if (g.IsTrackedTitle)
                Services.Lab.RecordAutomatic(LabCategory.GameFolderInspection,
                    ins.Result switch { GameReadiness.ReadyForCoreTesting or GameReadiness.Tested => LabStatus.Passed, GameReadiness.Incomplete => LabStatus.PartiallyWorking, _ => LabStatus.Failed },
                    $"{ins.Result.Label()}: {ins.FileCount} files, {Format.Bytes(ins.TotalBytes)}", Services.HardwareSummary,
                    errors: ins.Checks.Where(c => c.State == CheckState.Fail).Select(c => $"{c.Name}: {c.Detail}"));
            Reload();
            Shell.Notify($"{g.Name}: {ins.Result.Label()}", $"{ins.FileCount} files checked", ins.Result is GameReadiness.ReadyForCoreTesting or GameReadiness.Tested ? ToastKind.Success : ToastKind.Warning);
        }
        finally { IsInspecting = false; }
    });

    [RelayCommand] private void Scan()
    {
        Services.Library.Scan(Services.Settings.Current.LibraryFolders);
        Reload();
        Shell.Notify("Library scanned", $"{Rows.Count(r => r.Game.Folder is not null)} folder(s) found", ToastKind.Info);
    }

    [RelayCommand] private void OpenFolder(InspectionRow? row) { if ((row ?? Selected)?.Game.Folder is { } f) UiHost.OpenFolder(f); }
}

/// <summary>The GTA VI Compatibility Lab: 13 categories, their current status, and every test in order.</summary>
public sealed partial class LabViewModel : PageViewModel
{
    public LabViewModel(MainWindowViewModel shell) : base(shell)
    {
        Services.Lab.Changed += () => Avalonia.Threading.Dispatcher.UIThread.Post(Rebuild);
        Services.Xsemu.PropertyChanged += (_, e) => { if (e.PropertyName is nameof(XsemuState.Readiness)) Rebuild(); };
        Rebuild();
    }

    public override string Title => "GTA VI Compatibility Lab";
    public override string Subtitle => "Every GTA VI test on this PC, in 13 categories. PLAYABLE only after a real gameplay test with evidence.";
    [ObservableProperty] private LabSummary? _summary;
    [ObservableProperty] private IReadOnlyList<LabTestRecord> _records = Array.Empty<LabTestRecord>();
    [ObservableProperty] private bool _formVisible;
    [ObservableProperty] private string _formErrors = "";
    public IReadOnlyList<LabCategory> ManualCategories { get; } = Enum.GetValues<LabCategory>().Where(c => c.NeedsGame()).ToList();
    public IReadOnlyList<LabStatus> ManualResults { get; } = new[] { LabStatus.Passed, LabStatus.PartiallyWorking, LabStatus.Failed, LabStatus.NotTested };
    [ObservableProperty] private LabCategory _newCategory = LabCategory.GameLoading;
    [ObservableProperty] private LabStatus _newResult = LabStatus.Failed;
    [ObservableProperty] private string _newCoreVersion = "";
    [ObservableProperty] private string _newNotes = "";
    [ObservableProperty] private string _newErrors = "";
    [ObservableProperty] private string _newEvidence = "";

    public string OverallText => Summary?.Overall ?? "";
    public string OverallDetail => Summary?.OverallDetail ?? "";

    public override void OnActivated() => Rebuild();

    private GameReadiness GtaReadiness()
    {
        var g = Services.Library.State.LastScan.FirstOrDefault(x => x.IsTrackedTitle && x.Status != InstallStatus.NotInstalled)
                ?? Services.Library.State.LastScan.FirstOrDefault(x => x.IsTrackedTitle);
        if (g is null) return GameReadiness.NotInstalled;
        var last = Services.Inspections.Get(g.Id);
        return GameInspector.Status(g, last, false);
    }

    private void Rebuild()
    {
        var recs = Services.Lab.Records.Where(r => r.GameKey == CompatibilityCatalog.GtaVi.Key).ToList();
        Records = recs;
        Summary = LabEvaluator.Evaluate(recs, Services.Xsemu.Readiness, Services.Hardware.Report, GtaReadiness());
        OnPropertyChanged(nameof(OverallText));
        OnPropertyChanged(nameof(OverallDetail));
        if (string.IsNullOrEmpty(NewCoreVersion)) NewCoreVersion = Services.Xsemu.Readiness.CoreInstall?.Tag ?? "";
    }

    [RelayCommand] private void ShowForm() { FormVisible = !FormVisible; FormErrors = ""; }

    [RelayCommand] private void Submit()
    {
        var core = Services.Xsemu.Readiness;
        var r = new LabTestRecord
        {
            Category = NewCategory, Result = NewResult, Source = LabSource.Manual, CoreVersion = NewCoreVersion.Trim(),
            XsemuVersion = core.CoreInstall?.Tag, CoreVerified = core.Status == CoreStatus.Ready, Hardware = Services.HardwareSummary,
            Notes = NewNotes.Trim(), Summary = NewNotes.Trim().Split('\n')[0], EvidencePath = string.IsNullOrWhiteSpace(NewEvidence) ? null : NewEvidence.Trim(),
            Errors = NewErrors.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList(),
        };
        var errors = LabStore.Validate(r);
        if (errors.Count > 0) { FormErrors = string.Join("\n", errors); return; }
        Services.Lab.Add(r);
        FormVisible = false; FormErrors = ""; NewNotes = ""; NewErrors = ""; NewEvidence = "";
        Shell.Notify("Lab result recorded", $"{r.Category.Name()}: {r.Result.Label()}", ToastKind.Success);
    }

    [RelayCommand] private Task PickEvidence() => Shell.Guard("Choose evidence", async () =>
    {
        if (await UiHost.PickFileAsync("Choose a screenshot or video") is { } f) NewEvidence = f;
    });

    [RelayCommand] private Task Export() => Shell.Guard("Export Lab", async () =>
    {
        var dir = Path.Combine(Services.Paths.Root, "reports");
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, $"gta6-lab-{DateTime.Now:yyyyMMdd-HHmmss}.json");
        await File.WriteAllTextAsync(file, JsonSerializer.Serialize(new { summary = Summary, records = Records }, JsonStore.Options));
        Shell.Notify("Lab exported", file, ToastKind.Success);
        UiHost.OpenFolder(dir);
    });
}
