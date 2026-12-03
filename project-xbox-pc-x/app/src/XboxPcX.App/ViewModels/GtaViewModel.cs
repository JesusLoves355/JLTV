using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using XboxPcX.App.Services;
using XboxPcX.Core.Compat;

namespace XboxPcX.App.ViewModels;

public sealed record StatusLegend(CompatStatus Status, string Meaning);

public sealed partial class GtaViewModel : PageViewModel
{
    public GtaViewModel(MainWindowViewModel shell) : base(shell)
    {
        Services.Xsemu.PropertyChanged += (_, _) => Refresh();
        Services.Hardware.PropertyChanged += (_, _) => Refresh();
        Refresh();
    }

    public override string Title => "GTA VI Compatibility";
    public override string Subtitle => "Grand Theft Auto VI (Xbox Series X) on Windows through the official XSEmu Core";

    public IReadOnlyList<KnownIssue> KnownIssues => CompatibilityCatalog.GtaViKnownIssues;
    public TrackedTitle Title_ => CompatibilityCatalog.GtaVi;
    public string TitleId => CompatibilityCatalog.GtaVi.TitleId ?? "unknown";

    public IReadOnlyList<StatusLegend> Legend { get; } = new[]
    {
        new StatusLegend(CompatStatus.NotTested, "Nobody has run it on this setup yet."),
        new StatusLegend(CompatStatus.NotSupported, "It can't run with what's available (e.g. no released XSEmu Core), or it failed to start."),
        new StatusLegend(CompatStatus.InDevelopment, "The required component is being built upstream."),
        new StatusLegend(CompatStatus.PartiallyWorking, "Boots or reaches the game world, with major problems."),
        new StatusLegend(CompatStatus.Playable, "An evidence-backed report shows it playable."),
        new StatusLegend(CompatStatus.Verified, "Two or more evidence-backed PLAYABLE reports on different days."),
    };

    [ObservableProperty] private GtaCompatibilitySummary? _summary;
    public string TestedText => Summary?.TestedByUs == true ? $"Yes: {Summary.Reports.Count} report(s)" : "No, not tested";
    partial void OnSummaryChanged(GtaCompatibilitySummary? value) => OnPropertyChanged(nameof(TestedText));
    public ObservableCollection<TestReport> Reports { get; } = new();

    // New report form
    public ResultLevel[] Levels { get; } = Enum.GetValues<ResultLevel>();
    [ObservableProperty] private bool _formVisible;
    [ObservableProperty] private ResultLevel _newLevel = ResultLevel.FailsToStart;
    [ObservableProperty] private string _newXsemuVersion = "";
    [ObservableProperty] private string _newNotes = "";
    [ObservableProperty] private string? _newEvidence;
    [ObservableProperty] private string _newFps = "";
    [ObservableProperty] private bool _confirmedCore;
    [ObservableProperty] private string _formErrors = "";

    public string InstallVerifiedText => Services.Xsemu.ActiveInstall is { Verified: true } i ? $"Yes: {i.Label} (checksum-verified)" : "No verified XSEmu install detected";

    public override void OnActivated() => Refresh();

    private void Refresh()
    {
        var reports = Services.Reports.For(CompatibilityCatalog.GtaVi.Key);
        Summary = GtaCompatibilityEvaluator.Evaluate(Services.Xsemu.Core, reports, Services.Hardware.Report);
        Reports.Clear();
        foreach (var r in reports) Reports.Add(r);
        OnPropertyChanged(nameof(InstallVerifiedText));
        if (string.IsNullOrEmpty(NewXsemuVersion)) NewXsemuVersion = Services.Xsemu.ActiveInstall?.Label ?? "";
    }

    [RelayCommand] private void ShowForm() { FormVisible = true; FormErrors = ""; }
    [RelayCommand] private void HideForm() => FormVisible = false;

    [RelayCommand] private async Task PickEvidence() => NewEvidence = await UiHost.PickFileAsync("Screenshot or video of the test", "*.png", "*.jpg", "*.jpeg", "*.mp4");

    [RelayCommand] private void SubmitReport()
    {
        var hw = Services.Hardware.Report;
        var report = new TestReport
        {
            GameKey = CompatibilityCatalog.GtaVi.Key,
            GameName = CompatibilityCatalog.GtaVi.Name,
            XsemuVersion = NewXsemuVersion.Trim(),
            ExecutionPath = ConfirmedCore ? "XSEmu Core" : "unconfirmed",
            Level = NewLevel,
            InstallWasVerified = Services.Xsemu.ActiveInstall is { Verified: true, HasCore: true },
            EvidencePath = NewEvidence,
            Notes = NewNotes.Trim(),
            AverageFps = double.TryParse(NewFps, out var fps) ? fps : null,
            HardwareSummary = hw is null ? "" : $"{hw.Manufacturer} {hw.Model}; {hw.CpuName}; {hw.PrimaryGpu?.Name} {hw.PrimaryGpu?.VramGb:0.0} GB; {hw.InstalledRamGb:0} GB RAM; {hw.OsName}",
        };
        var errors = TestReportStore.Validate(report);
        if (errors.Count > 0) { FormErrors = "• " + string.Join("\n• ", errors); return; }
        try
        {
            Services.Reports.Add(report);
            FormVisible = false;
            NewNotes = ""; NewEvidence = null; NewFps = ""; ConfirmedCore = false;
            Refresh();
            Shell.Notify("Test report saved", $"{report.LevelText} on XSEmu {report.XsemuVersion}", ToastKind.Success);
        }
        catch (Exception ex) { FormErrors = ex.Message; }
    }

    [RelayCommand] private async Task DeleteReport(TestReport r)
    {
        if (!await Shell.ConfirmAsync("Delete test report?", $"{r.LevelText}, {r.Date.LocalDateTime:yyyy-MM-dd}", "Delete", danger: true)) return;
        Services.Reports.Remove(r);
        Refresh();
    }

    [RelayCommand] private void OpenEvidence(TestReport r) { if (r.EvidencePath is { } p) UiHost.OpenDocument(p); }
}
