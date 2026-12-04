using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using XboxPcX.App.Services;
using XboxPcX.App.ViewModels;
using XboxPcX.App.Views;
using XboxPcX.Core.Hardware;
using Xunit;

[assembly: AvaloniaTestApplication(typeof(XboxPcX.Tests.TestAppBuilder))]

namespace XboxPcX.Tests;

public static class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<XboxPcX.App.App>()
        .UseSkia()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
        .WithInterFont();
}

/// <summary>Drives the real window headlessly against a fake GitHub serving the real v0.4.0 facts, and saves screenshots.</summary>
public class UiTests
{
    public static string ScreenshotDir => Environment.GetEnvironmentVariable("PXPCX_SCREENSHOTS") ?? Path.Combine(AppContext.BaseDirectory, "screenshots");

    private static (MainWindow, MainWindowViewModel, TempDir) Start(FakeHandler? github = null, IHardwareProbe? probe = null)
    {
        var t = new TempDir();
        var services = AppServices.Create(t.Path, github ?? Fixtures.GitHub());
        if (probe is not null) services.Hardware.Probe = probe;
        services.Settings.Update(s => { s.Fullscreen = false; s.Animations = false; });
        XboxPcX.App.App.Services = services;
        var vm = new MainWindowViewModel(services);
        var window = new MainWindow { DataContext = vm, Width = 1600, Height = 1000 };
        UiHost.Top = window;
        window.Show();
        return (window, vm, t);
    }

    private static async Task Settle()
    {
        for (var i = 0; i < 20; i++) { Dispatcher.UIThread.RunJobs(); await Task.Delay(10); }
    }

    private static void Snap(Window w, string name)
    {
        Directory.CreateDirectory(ScreenshotDir);
        var frame = w.CaptureRenderedFrame();
        Assert.NotNull(frame);
        frame!.Save(Path.Combine(ScreenshotDir, name + ".png"));
    }

    [AvaloniaFact]
    public async Task Loading_screen_then_every_section_renders()
    {
        var (w, vm, t) = Start();
        using var _ = t;
        Assert.True(vm.IsLoading);
        await Settle();
        Snap(w, "00-loading");
        await vm.InitializeAsync();
        await Settle();
        Assert.False(vm.IsLoading);
        Assert.Equal("v0.4.0", vm.Services.Xsemu.Latest?.Tag);
        Assert.Equal(XboxPcX.Core.XSEmu.CoreAvailability.NotReleased, vm.Services.Xsemu.Core);

        var i = 1;
        foreach (var section in vm.Sections)
        {
            vm.SelectedSection = section;
            await Settle();
            Assert.Same(section.Page, vm.CurrentPage);
            Snap(w, $"{i++:00}-{section.Key}");
        }
    }

    [AvaloniaFact]
    public async Task Gta_page_never_claims_playable_without_reports()
    {
        var (w, vm, t) = Start();
        using var _ = t;
        await vm.InitializeAsync();
        vm.Navigate("gta");
        await Settle();
        var gta = Assert.IsType<GtaViewModel>(vm.CurrentPage);
        Assert.Equal(XboxPcX.Core.Compat.CompatStatus.NotSupported, gta.Summary!.Overall);
        Assert.Equal(XboxPcX.Core.Compat.CompatStatus.InDevelopment, gta.Summary.CoreStatus);
        // The form refuses a PLAYABLE report without evidence.
        gta.ShowFormCommand.Execute(null);
        gta.NewLevel = XboxPcX.Core.Compat.ResultLevel.Playable;
        gta.NewXsemuVersion = "v0.4.0";
        gta.ConfirmedCore = true;
        gta.SubmitReportCommand.Execute(null);
        await Settle();
        Assert.Contains("evidence", gta.FormErrors);
        Assert.Empty(gta.Reports);
        Snap(w, "20-gta-report-rejected");
    }

    [AvaloniaFact]
    public async Task Download_install_flow_works_end_to_end()
    {
        var (w, vm, t) = Start();
        using var _ = t;
        await vm.InitializeAsync();
        vm.Navigate("downloads");
        var dl = Assert.IsType<DownloadsViewModel>(vm.CurrentPage);
        var asset = dl.SelectedRelease!.Asset("XSEmuLauncher-windows.zip")!;
        dl.DownloadCommand.Execute(asset);
        for (var i = 0; i < 100 && dl.Items.FirstOrDefault()?.State != XboxPcX.Core.Downloads.DownloadState.Completed; i++) await Settle();
        var item = Assert.Single(dl.Items);
        Assert.Equal(XboxPcX.Core.Downloads.DownloadState.Completed, item.State);
        Assert.True(item.CanInstall);
        Snap(w, "21-download-verified");

        var install = dl.InstallCommand.ExecuteAsync(item);
        await Settle();
        Assert.True(vm.DialogVisible); // confirmation is required
        Snap(w, "22-install-confirm");
        vm.DialogConfirmCommand.Execute(null);
        await install;
        await Settle();
        var installed = Assert.Single(vm.Services.Xsemu.Installed);
        Assert.True(installed.Verified);
        Assert.False(installed.HasCore);
        vm.Navigate("xsemu");
        await Settle();
        Snap(w, "23-xsemu-installed");
    }

    [AvaloniaFact]
    public async Task Core_readiness_shows_a_detected_core_release_and_announces_it()
    {
        var zip = CoreFixtures.ReleaseZip(true);
        var (w, vm, t) = Start(Fixtures.GitHub("v0.5.0", zip: zip), new FixedProbe(HardwareTests.FullSpec()));
        using var _ = t;
        await vm.InitializeAsync();
        await Settle();
        Assert.Equal(XboxPcX.Core.XSEmu.CoreStatus.Detected, vm.Services.Xsemu.Readiness.Status);
        Assert.Equal("v0.5.0", vm.Services.Settings.Current.LastNotifiedTag);
        Assert.Contains(vm.Toasts, x => x.Title.Contains("contains the Core"));
        vm.Navigate("core");
        await Settle();
        var page = Assert.IsType<CoreReadinessViewModel>(vm.CurrentPage);
        Assert.True(page.ShowDownload);
        Assert.False(page.CanRunDiagnostic); // detected is not ready: nothing can start
        Snap(w, "30-core-detected");
    }

    [AvaloniaFact]
    public async Task Lab_and_inspection_pages_reflect_a_launcher_only_world()
    {
        var (w, vm, t) = Start(probe: new FixedProbe(HardwareTests.FullSpec()));
        using var _ = t;
        var games = System.IO.Path.Combine(t.Path, "games");
        var dir = Fixtures.MakeGameFolder(games, "SampleGame");
        System.IO.File.WriteAllBytes(System.IO.Path.Combine(dir, "SampleGame.exe"), CoreFixtures.Pe());
        vm.Services.Settings.Update(s => s.LibraryFolders = new List<string> { games });
        await vm.InitializeAsync();
        vm.Navigate("inspect");
        await Settle();
        var ins = Assert.IsType<GameInspectionViewModel>(vm.CurrentPage);
        var row = ins.Rows.First(r => r.Game.Name == "Sample Game");
        Assert.Equal(XboxPcX.Core.Games.GameReadiness.InspectionRequired, row.Readiness);
        ins.Selected = row;
        await ins.InspectCommand.ExecuteAsync(row);
        await Settle();
        Assert.Equal(XboxPcX.Core.Games.GameReadiness.ReadyForCoreTesting, ins.Rows.First(r => r.Game.Name == "Sample Game").Readiness);
        Snap(w, "31-inspection");

        vm.Navigate("lab");
        await Settle();
        var lab = Assert.IsType<LabViewModel>(vm.CurrentPage);
        Assert.Equal("NOT SUPPORTED", lab.OverallText);
        Assert.Contains(lab.Records, r => r.Category == XboxPcX.Core.Compat.LabCategory.Hardware);
        lab.ShowFormCommand.Execute(null);
        lab.NewCategory = XboxPcX.Core.Compat.LabCategory.Gameplay;
        lab.NewResult = XboxPcX.Core.Compat.LabStatus.Passed;
        lab.SubmitCommand.Execute(null);
        Assert.Contains("checksum-verified", lab.FormErrors);
        Snap(w, "32-lab-rejects-unverified");
    }

    private sealed class FixedProbe(HardwareReport r) : IHardwareProbe { public HardwareReport Collect() => r; }

    [AvaloniaFact]
    public async Task Hardware_page_shows_the_adjustments_for_a_hybrid_laptop()
    {
        // Test data shaped like the owner's laptop (two GPUs, 32 GB); not a real scan.
        var hw = HardwareTests.FullSpec();
        hw.Gpus.Insert(0, new GpuInfo { Name = "AMD Radeon 780M Graphics", VendorId = 0x1002, DedicatedVideoMemory = 512L << 20, MaxFeatureLevel = "12_1", ShaderModel = "6.7", MeshShaderTier = 1 });
        var (w, vm, t) = Start(probe: new FixedProbe(hw));
        using var _ = t;
        await vm.InitializeAsync();
        vm.Navigate("hardware");
        await Settle();
        Assert.Equal(ProfileTier.Recommended, vm.Services.Hardware.Profile.Tier);
        Assert.True(vm.Services.Hardware.Profile.HybridGraphics);
        var page = (HardwareViewModel)vm.CurrentPage!;
        page.ApplyAdjustmentsCommand.Execute(null);
        await Settle();
        Snap(w, "25-hardware-adjusted");
    }

    [AvaloniaFact]
    public async Task Pc_below_16_gb_is_flagged()
    {
        var hw = HardwareTests.FullSpec();
        hw.InstalledRamBytes = 8L << 30;
        var (w, vm, t) = Start(probe: new FixedProbe(hw));
        using var _ = t;
        await vm.InitializeAsync();
        vm.Navigate("hardware");
        await Settle();
        Assert.False(vm.Services.Hardware.Profile.MeetsMinimum);
        Assert.False(vm.Services.Settings.Current.Animations);
        Snap(w, "26-hardware-below-minimum");
    }

    [AvaloniaFact]
    public async Task Settings_persist_and_section_is_remembered()
    {
        var (w, vm, t) = Start();
        using var _ = t;
        // This test is about persistence, not hardware: without this, the real scan on a capable PC turns animations on.
        vm.Services.Settings.Update(s => s.AutoAdjustToHardware = false);
        await vm.InitializeAsync();
        vm.Navigate("hardware");
        await Settle();
        Assert.Equal("hardware", vm.Services.Settings.Current.LastSection);
        var reloaded = new XboxPcX.Core.Infrastructure.SettingsService(vm.Services.Paths);
        Assert.Equal("hardware", reloaded.Current.LastSection);
        Assert.False(reloaded.Current.Animations);
    }

    [AvaloniaFact]
    public async Task Offline_start_shows_error_but_does_not_crash()
    {
        var gh = Fixtures.GitHub();
        gh.Offline = true;
        var (w, vm, t) = Start(gh);
        using var _ = t;
        await vm.InitializeAsync();
        await Settle();
        Assert.False(vm.IsLoading);
        Assert.NotNull(vm.Services.Xsemu.LastError);
        Assert.NotEmpty(vm.Toasts);
        Snap(w, "24-offline");
    }
}
