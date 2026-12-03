using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using XboxPcX.App.Services;
using XboxPcX.Core.Compat;
using XboxPcX.Core.Downloads;
using XboxPcX.Core.Games;

namespace XboxPcX.App.ViewModels;

public sealed partial class HomeViewModel : PageViewModel
{
    public HomeViewModel(MainWindowViewModel shell) : base(shell)
    {
        Xsemu.PropertyChanged += (_, _) => Refresh();
        Hardware.PropertyChanged += (_, _) => Refresh();
        Services.Downloads.Changed += _ => Avalonia.Threading.Dispatcher.UIThread.Post(Refresh);
        Refresh();
    }

    public override string Title => "Home";
    public override string Subtitle => "Run the Xbox Series X version of GTA VI on Windows through XSEmu";
    public XsemuState Xsemu => Services.Xsemu;
    public HardwareState Hardware => Services.Hardware;

    [ObservableProperty] private CompatStatus _gtaStatus;
    [ObservableProperty] private string _gtaReason = "";
    [ObservableProperty] private CompatStatus _coreStatus;
    [ObservableProperty] private string _scoreText = "—";
    [ObservableProperty] private string _scoreGrade = "Not scanned";
    [ObservableProperty] private int _installedGames;
    [ObservableProperty] private int _activeDownloads;
    [ObservableProperty] private string _lastCheckedText = "Never";
    [ObservableProperty] private string _nextStep = "";

    public override void OnActivated() => Refresh();

    private void Refresh()
    {
        var summary = GtaCompatibilityEvaluator.Evaluate(Xsemu.Core, Services.Reports.For(CompatibilityCatalog.GtaVi.Key), Hardware.Report);
        GtaStatus = summary.Overall;
        GtaReason = summary.OverallReason;
        CoreStatus = summary.CoreStatus;
        ScoreText = Hardware.Score is { } s ? $"{s.Score}/{s.Max}" : "—";
        ScoreGrade = Hardware.Score?.Grade ?? "Not scanned";
        InstalledGames = Services.Library.State.LastScan.Count(g => g.Status == InstallStatus.Installed);
        ActiveDownloads = Services.Downloads.History.Items.Count(d => d.State is DownloadState.Downloading or DownloadState.Verifying);
        LastCheckedText = Xsemu.LastChecked?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? "Never";
        NextStep = Xsemu.Core switch
        {
            Core.XSEmu.CoreAvailability.Installed => "A verified XSEmu Core is installed. Next: test GTA VI with a legally obtained, unpacked copy and file a report on the GTA VI page.",
            Core.XSEmu.CoreAvailability.InLatestRelease => "A new XSEmu release includes a Core. Next: download and verify it in Downloads, then install it.",
            Core.XSEmu.CoreAvailability.NotReleased => "Waiting for the new XSEmu Core. PROJECT XBOX PC X checks GitHub for it; nothing else can be done safely until it ships.",
            _ => "Check the official XSEmu releases to see where the Core stands.",
        };
    }

    [RelayCommand] private Task CheckReleases() => Shell.Guard("Release check", async () =>
    {
        await Xsemu.RefreshAsync(true);
        if (Xsemu.LastError is { } e) Shell.Notify("Release check failed", e, ToastKind.Error);
        else Shell.Notify("XSEmu releases checked", $"Latest: {Xsemu.LatestText}. Core: {Xsemu.CoreText}.", ToastKind.Success);
    });
}
