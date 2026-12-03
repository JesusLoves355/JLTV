using System.Text;
using XboxPcX.Core.Compat;
using XboxPcX.Core.Downloads;
using XboxPcX.Core.Games;
using XboxPcX.Core.Hardware;
using XboxPcX.Core.Infrastructure;
using XboxPcX.Core.Net;
using XboxPcX.Core.XSEmu;
using Xunit;

namespace XboxPcX.Tests;

public class SettingsAndStorageTests
{
    [Fact]
    public void JsonStore_round_trips_and_recovers_from_backup()
    {
        using var t = new TempDir();
        var f = t.File("s.json");
        JsonStore.Save(f, new AppSettings { LastSection = "gta" });
        JsonStore.Save(f, new AppSettings { LastSection = "hardware" });
        Assert.Equal("hardware", JsonStore.Load(f, () => new AppSettings()).LastSection);

        File.WriteAllText(f, "{ this is not json");
        var loaded = JsonStore.Load(f, () => new AppSettings(), out var note);
        Assert.Equal("gta", loaded.LastSection); // the .bak holds the previous good save
        Assert.Contains("restored", note);
        Assert.NotEmpty(Directory.GetFiles(t.Path, "s.json.corrupt-*"));
    }

    [Fact]
    public void JsonStore_uses_defaults_when_corrupt_without_backup()
    {
        using var t = new TempDir();
        var f = t.File("s.json");
        File.WriteAllText(f, "garbage");
        var loaded = JsonStore.Load(f, () => new AppSettings { LastSection = "default" }, out var note);
        Assert.Equal("default", loaded.LastSection);
        Assert.Contains("defaults", note);
    }

    [Fact]
    public void Settings_normalize_rejects_bad_repository_and_clamps()
    {
        var s = new AppSettings { XsemuRepository = "https://evil/x y", ReleaseCacheMinutes = 99999, LibraryFolders = new() { "a", "A", " " } }.Normalize();
        Assert.Equal("zortos293/XSEmu", s.XsemuRepository);
        Assert.Equal(1440, s.ReleaseCacheMinutes);
        Assert.Single(s.LibraryFolders);
    }

    [Fact]
    public void Backup_and_restore_round_trip()
    {
        using var t = new TempDir();
        var paths = new AppPaths(t.Path);
        paths.EnsureCreated();
        var svc = new SettingsService(paths);
        svc.Update(s => s.LastSection = "downloads");
        var zip = svc.CreateBackup();
        svc.Update(s => s.LastSection = "settings");
        svc.RestoreBackup(zip);
        Assert.Equal("downloads", svc.Current.LastSection);
    }

    [Fact]
    public void Crash_reporter_writes_reports_and_detects_unclean_exit()
    {
        using var t = new TempDir();
        var c1 = new CrashReporter(t.Path);
        c1.BeginSession(); // never ended: simulates a crash
        var c2 = new CrashReporter(t.Path);
        c2.BeginSession();
        Assert.True(c2.PreviousSessionEndedUnexpectedly);
        var path = c2.Write(new InvalidOperationException("boom"), "test", fatal: false);
        Assert.Contains("boom", File.ReadAllText(path));
        c2.EndSession();
        var c3 = new CrashReporter(t.Path);
        c3.BeginSession();
        Assert.False(c3.PreviousSessionEndedUnexpectedly);
    }
}

public class NetworkPolicyTests
{
    [Theory]
    [InlineData("https://xsemu.org/downloads/XSEmuLauncher.zip")]
    [InlineData("https://git.gtahub.st/github/x")]
    [InlineData("https://files.zortos.me/whiplash/x")]
    [InlineData("https://codeberg.org/TrustNo1-Coder/Darner")]
    [InlineData("https://github.com.evil.example/x")]
    [InlineData("http://github.com/zortos293/XSEmu")]
    public void Blocks_unsafe_urls(string url) => Assert.Throws<BlockedHostException>(() => HostPolicy.Check(new Uri(url)));

    [Fact]
    public void Allows_github_hosts() => HostPolicy.Check(new Uri("https://release-assets.githubusercontent.com/x"));

    [Fact]
    public async Task Redirect_to_blocked_host_is_refused()
    {
        var h = new FakeHandler().Redirect("https://github.com/a/b/releases/download/v1/x.zip", "https://xsemu.org/x.zip");
        using var http = new SafeHttp(h);
        await Assert.ThrowsAsync<BlockedHostException>(() => http.GetStringAsync(new Uri("https://github.com/a/b/releases/download/v1/x.zip"), CancellationToken.None));
        Assert.DoesNotContain(h.Requests, r => r.Contains("xsemu.org"));
    }
}

public class XsemuClientTests
{
    private static XsemuGitHubClient Client(FakeHandler h, string cache) =>
        new(new SafeHttp(h), cache, () => Fixtures.Repo, () => TimeSpan.FromMinutes(10));

    [Fact]
    public async Task Reads_releases_and_manifest_without_core()
    {
        using var t = new TempDir();
        var c = Client(Fixtures.GitHub(), t.Path);
        var releases = await c.GetReleasesAsync(false, CancellationToken.None);
        var latest = Assert.Single(releases.Value);
        Assert.Equal("v0.4.0", latest.Tag);
        Assert.NotNull(latest.Asset("XSEmuLauncher-windows.zip")!.Sha256);
        Assert.Contains("Runners only", latest.Body);
        var manifest = (await c.GetManifestAsync(latest, false, CancellationToken.None)).Value!;
        Assert.Equal(1, manifest.Schema);
        Assert.False(manifest.HasCoreEntry);
    }

    [Fact]
    public void Manifest_core_entry_is_detected()
    {
        var m = XsemuGitHubClient.ParseManifest(Fixtures.Manifest("v9", Fixtures.LauncherZip(), withCore: true));
        Assert.True(m.HasCoreEntry);
    }

    [Fact]
    public async Task Falls_back_to_cache_when_offline()
    {
        using var t = new TempDir();
        var h = Fixtures.GitHub();
        var c = Client(h, t.Path);
        await c.GetReleasesAsync(false, CancellationToken.None);
        h.Offline = true;
        var again = await c.GetReleasesAsync(true, CancellationToken.None);
        Assert.True(again.FromCache);
        Assert.NotNull(again.Warning);
        Assert.Single(again.Value);
    }

    [Fact]
    public async Task Core_status_parses_the_real_architecture_doc()
    {
        using var t = new TempDir();
        var c = Client(Fixtures.GitHub(), t.Path);
        var status = await c.GetCoreStatusAsync(false, CancellationToken.None);
        Assert.StartsWith("Status:", status.StatusLine);
        Assert.Contains(status.BuiltPhases, p => p.Title.StartsWith("Phase 1 as built"));
        Assert.Contains(status.BuiltPhases, p => p.Title.StartsWith("Phase 2 as built"));
        Assert.Single(status.RecentCoreCommits);
    }
}

public class DownloadTests
{
    private static (DownloadManager, GitHubRelease, TempDir) Setup(FakeHandler h, byte[] zip, bool digest = true)
    {
        var t = new TempDir();
        var dm = new DownloadManager(new SafeHttp(h), t.File("history.json"), () => t.File("dl"));
        var release = System.Text.Json.JsonSerializer.Deserialize<List<GitHubRelease>>(Fixtures.ReleasesJson("v0.4.0", zip, digest))![0];
        return (dm, release, t);
    }

    [Fact]
    public async Task Downloads_and_verifies()
    {
        var zip = Fixtures.LauncherZip();
        var (dm, rel, t) = Setup(Fixtures.GitHub(zip: zip), zip);
        using var _ = t;
        var r = dm.Enqueue(Fixtures.Repo, rel, rel.Asset("XSEmuLauncher-windows.zip")!);
        await dm.StartAsync(r);
        Assert.Equal(DownloadState.Completed, r.State);
        Assert.Equal(Fixtures.Sha(zip), r.ActualSha256);
        Assert.True(File.Exists(r.FilePath));
        // History persists.
        var reloaded = new DownloadManager(new SafeHttp(new FakeHandler()), t.File("history.json"), () => t.File("dl"));
        Assert.Equal(DownloadState.Completed, reloaded.History.Items[0].State);
    }

    [Fact]
    public async Task Mismatched_file_is_deleted_and_fails()
    {
        var zip = Fixtures.LauncherZip();
        var tampered = Fixtures.LauncherZip(withCore: true); // different bytes served
        var h = Fixtures.GitHub(zip: zip).Bytes("https://release-assets.githubusercontent.com/v0.4.0/zip", tampered.Take(zip.Length).Concat(new byte[Math.Max(0, zip.Length - tampered.Length)]).ToArray());
        var (dm, rel, t) = Setup(h, zip);
        using var _ = t;
        var r = dm.Enqueue(Fixtures.Repo, rel, rel.Asset("XSEmuLauncher-windows.zip")!);
        await dm.StartAsync(r);
        Assert.Equal(DownloadState.Failed, r.State);
        Assert.Contains("MISMATCH", r.Error);
        Assert.Empty(Directory.GetFiles(t.File("dl"), "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Resumes_partial_download_with_range()
    {
        var zip = Fixtures.LauncherZip();
        var h = Fixtures.GitHub(zip: zip);
        var (dm, rel, t) = Setup(h, zip);
        using var _ = t;
        var r = dm.Enqueue(Fixtures.Repo, rel, rel.Asset("XSEmuLauncher-windows.zip")!);
        Directory.CreateDirectory(Path.Combine(t.File("dl"), "v0.4.0"));
        File.WriteAllBytes(Path.Combine(t.File("dl"), "v0.4.0", "XSEmuLauncher-windows.zip.part"), zip.Take(100).ToArray());
        await dm.StartAsync(r);
        Assert.Equal(DownloadState.Completed, r.State);
        Assert.Equal(Fixtures.Sha(zip), r.ActualSha256);
    }

    [Fact]
    public void Refuses_unapproved_assets()
    {
        var zip = Fixtures.LauncherZip();
        var rel = System.Text.Json.JsonSerializer.Deserialize<List<GitHubRelease>>(Fixtures.ReleasesJson("v0.4.0", zip, digest: false))![0];
        var asset = rel.Asset("XSEmuLauncher-windows.zip")!;
        Assert.Throws<InvalidOperationException>(() => DownloadManager.Approve(Fixtures.Repo, "v0.4.0", asset)); // no digest
        var other = new GitHubAsset { Name = "x.zip", Digest = "sha256:" + new string('a', 64), DownloadUrl = "https://github.com/someone/else/releases/download/v1/x.zip" };
        Assert.Throws<InvalidOperationException>(() => DownloadManager.Approve(Fixtures.Repo, "v1", other));
        var game = new GitHubAsset { Name = "gta6.xvc", Digest = "sha256:" + new string('a', 64), DownloadUrl = $"https://github.com/{Fixtures.Repo}/releases/download/v1/gta6.xvc" };
        Assert.Throws<InvalidOperationException>(() => DownloadManager.Approve(Fixtures.Repo, "v1", game));
        var site = new GitHubAsset { Name = "x.zip", Digest = "sha256:" + new string('a', 64), DownloadUrl = "https://xsemu.org/downloads/XSEmuLauncher.zip" };
        Assert.Throws<BlockedHostException>(() => DownloadManager.Approve(Fixtures.Repo, "v1", site));
    }
}

public class InstallTests
{
    [Fact]
    public void Installs_verified_zip_records_hashes_and_detects_tampering()
    {
        using var t = new TempDir();
        var zip = Fixtures.LauncherZip();
        File.WriteAllBytes(t.File("l.zip"), zip);
        var mgr = new XsemuInstallManager(() => t.File("installs"));
        var install = mgr.InstallFromZip(t.File("l.zip"), "v0.4.0", Fixtures.Sha(zip));
        Assert.True(install.Verified);
        Assert.False(install.HasCore);
        Assert.NotNull(install.LauncherExe);
        Assert.True(XsemuInstallManager.VerifyIntegrity(install).Ok);
        Assert.Single(mgr.Detect());

        File.AppendAllText(install.LauncherExe!, "tampered");
        var check = XsemuInstallManager.VerifyIntegrity(install);
        Assert.False(check.Ok);
        Assert.Contains(check.Problems, p => p.StartsWith("changed:"));
        Assert.False(LaunchGuard.CanOpenLauncher(XsemuInstallManager.Inspect(install.Folder)).Allowed);
    }

    [Fact]
    public void Refuses_wrong_hash_and_unsafe_zip()
    {
        using var t = new TempDir();
        var zip = Fixtures.LauncherZip();
        File.WriteAllBytes(t.File("l.zip"), zip);
        var mgr = new XsemuInstallManager(() => t.File("installs"));
        Assert.Throws<InvalidDataException>(() => mgr.InstallFromZip(t.File("l.zip"), "v1", new string('0', 64)));

        var evil = Fixtures.Zip(("../../evil.exe", "MZ"));
        File.WriteAllBytes(t.File("e.zip"), evil);
        Assert.Throws<InvalidDataException>(() => mgr.InstallFromZip(t.File("e.zip"), "v2", Fixtures.Sha(evil)));
        Assert.False(Directory.Exists(t.File("installs")) && Directory.EnumerateFileSystemEntries(t.File("installs")).Any(d => !Path.GetFileName(d).StartsWith(".staging")));
    }

    [Fact]
    public void Preview_detects_core_in_zip()
    {
        using var t = new TempDir();
        File.WriteAllBytes(t.File("c.zip"), Fixtures.LauncherZip(withCore: true));
        var (launcher, core, bad) = XsemuInstallManager.PreviewZip(t.File("c.zip"));
        Assert.True(launcher);
        Assert.True(core);
        Assert.Empty(bad);
    }

    [Fact]
    public void Unverified_folder_is_never_launched()
    {
        using var t = new TempDir();
        var dir = Directory.CreateDirectory(t.File("installs/manual/XSEmuLauncher/bin")).FullName;
        File.WriteAllText(Path.Combine(dir, "XSEmuLauncher.exe"), "MZ");
        var install = new XsemuInstallManager(() => t.File("installs")).Detect().Single();
        Assert.False(install.Verified);
        var d = LaunchGuard.CanOpenLauncher(install);
        Assert.False(d.Allowed);
        Assert.Contains("checksum-verified", d.Reason);
    }
}

public class LibraryTests
{
    [Fact]
    public void Parses_utf16_config_with_comments_case_insensitively()
    {
        using var t = new TempDir();
        var dir = Fixtures.MakeGameFolder(t.Path, "Sample");
        var cfg = GameConfigParser.FindConfig(dir)!;
        var info = GameConfigParser.Parse(cfg);
        Assert.Equal("Sample Game", info.DisplayName);
        Assert.Equal("1234ABCD", info.TitleId);
        Assert.Equal("SampleGame.exe", Assert.Single(info.Executables));
        Assert.True(info.SmtEnabled);
    }

    [Fact]
    public void SafeResolve_blocks_traversal()
    {
        using var t = new TempDir();
        Assert.Null(GameConfigParser.SafeResolve(t.Path, "..\\..\\Windows\\win.ini"));
        Assert.NotNull(GameConfigParser.SafeResolve(t.Path, "Assets\\Logo.png"));
    }

    [Fact]
    public void Scan_finds_games_flags_encrypted_and_always_tracks_gta()
    {
        using var t = new TempDir();
        Fixtures.MakeGameFolder(t.Path, "Sample");
        Fixtures.MakeGameFolder(t.Path, "Broken", withExe: false);
        var enc = Directory.CreateDirectory(Path.Combine(t.Path, "Encrypted")).FullName;
        File.WriteAllText(Path.Combine(enc, "game.xvc"), "x");
        var lib = new GameLibrary(t.File("lib.json"));
        var games = lib.Scan(new[] { t.Path });
        Assert.Contains(games, g => g.Name == "Sample Game" && g.Status == InstallStatus.Installed);
        Assert.Contains(games, g => g.Status == InstallStatus.ExecutableMissing);
        Assert.Contains(games, g => g.Status == InstallStatus.EncryptedPackage);
        var gta = Assert.Single(games, g => g.IsTrackedTitle);
        Assert.Equal(InstallStatus.NotInstalled, gta.Status);
    }

    [Fact]
    public void Gta_package_is_matched_by_title_id()
    {
        using var t = new TempDir();
        Fixtures.MakeGameFolder(t.Path, "G", Fixtures.GameConfig.Replace("1234ABCD", "7952987A").Replace("Sample Game", "Some Name"));
        var games = new GameLibrary(t.File("lib.json")).Scan(new[] { t.Path });
        var gta = Assert.Single(games, g => g.IsTrackedTitle);
        Assert.Equal(InstallStatus.Installed, gta.Status);
    }

    [Fact]
    public void Launch_options_cannot_select_a_runner()
    {
        using var t = new TempDir();
        var lib = new GameLibrary(t.File("lib.json"));
        var g = new GameEntry { Id = "x", Name = "X" };
        lib.SetLaunchOptions(g, new LaunchOptions { ExecutionPath = "Darner", Notes = "n" });
        Assert.Equal("XSEmu Core", g.Launch.ExecutionPath);
    }

    [Fact]
    public void Game_launch_needs_core()
    {
        using var t = new TempDir();
        var zip = Fixtures.LauncherZip();
        File.WriteAllBytes(t.File("l.zip"), zip);
        var install = new XsemuInstallManager(() => t.File("i")).InstallFromZip(t.File("l.zip"), "v0.4.0", Fixtures.Sha(zip));
        var game = new GameEntry { Id = "g", Name = "G", Status = InstallStatus.Installed, Folder = t.Path };
        if (OperatingSystem.IsWindows())
        {
            var d = LaunchGuard.CanLaunchGame(game, install, HardwareProfile.Build(HardwareTests.FullSpec()));
            Assert.False(d.Allowed);
            Assert.Contains("no XSEmu Core", d.Reason);
        }
        else Assert.False(LaunchGuard.CanLaunchGame(game, install, HardwareProfile.Build(HardwareTests.FullSpec())).Allowed);
    }
}

public class CompatibilityTests
{
    private static TestReport Report(ResultLevel level, DateTimeOffset date, string? evidence = null, bool verified = true) => new()
    {
        GameKey = "gta6", GameName = "Grand Theft Auto VI", XsemuVersion = "v0.5.0", Level = level, Date = date,
        InstallWasVerified = verified, EvidencePath = evidence, Notes = "Played the first two missions without crashes.",
    };

    [Fact]
    public void No_core_and_no_reports_is_not_supported()
    {
        var s = GtaCompatibilityEvaluator.Evaluate(CoreAvailability.NotReleased, Array.Empty<TestReport>(), null);
        Assert.Equal(CompatStatus.NotSupported, s.Overall);
        Assert.Equal(CompatStatus.InDevelopment, s.CoreStatus);
        Assert.False(s.TestedByUs);
    }

    [Fact]
    public void Core_installed_without_reports_is_not_tested()
    {
        var s = GtaCompatibilityEvaluator.Evaluate(CoreAvailability.Installed, Array.Empty<TestReport>(), null);
        Assert.Equal(CompatStatus.NotTested, s.Overall);
    }

    [Fact]
    public void Playable_without_evidence_is_rejected_and_never_shown()
    {
        var r = Report(ResultLevel.Playable, DateTimeOffset.Now.AddDays(-1));
        Assert.NotEmpty(TestReportStore.Validate(r));
        var s = GtaCompatibilityEvaluator.Evaluate(CoreAvailability.Installed, new[] { r }, null);
        Assert.NotEqual(CompatStatus.Playable, s.Overall);
        Assert.NotEqual(CompatStatus.Verified, s.Overall);
    }

    [Fact]
    public void Runner_reports_are_rejected()
    {
        var r = Report(ResultLevel.Boots, DateTimeOffset.Now);
        r.ExecutionPath = "Darner";
        Assert.Contains(TestReportStore.Validate(r), e => e.Contains("official XSEmu Core"));
    }

    [Fact]
    public void Evidence_backed_reports_become_playable_then_verified()
    {
        using var t = new TempDir();
        var ev = t.File("shot.png");
        File.WriteAllBytes(ev, new byte[] { 1, 2, 3 });
        var one = Report(ResultLevel.Playable, DateTimeOffset.Now.AddDays(-2), ev);
        Assert.Empty(TestReportStore.Validate(one));
        Assert.Equal(CompatStatus.Playable, GtaCompatibilityEvaluator.Evaluate(CoreAvailability.Installed, new[] { one }, null).Overall);
        var two = Report(ResultLevel.Playable, DateTimeOffset.Now.AddDays(-1), ev);
        Assert.Equal(CompatStatus.Verified, GtaCompatibilityEvaluator.Evaluate(CoreAvailability.Installed, new[] { one, two }, null).Overall);
    }

    [Fact]
    public void Partial_results_map_to_partially_working()
    {
        var s = GtaCompatibilityEvaluator.Evaluate(CoreAvailability.Installed, new[] { Report(ResultLevel.InGameBroken, DateTimeOffset.Now) }, null);
        Assert.Equal(CompatStatus.PartiallyWorking, s.Overall);
    }

    [Fact]
    public void Store_persists_and_hashes_evidence()
    {
        using var t = new TempDir();
        var ev = t.File("shot.png");
        File.WriteAllBytes(ev, new byte[] { 9 });
        var store = new TestReportStore(t.File("r.json"));
        store.Add(Report(ResultLevel.Playable, DateTimeOffset.Now, ev));
        var again = new TestReportStore(t.File("r.json"));
        Assert.NotNull(Assert.Single(again.For("gta6")).EvidenceSha256);
        Assert.Throws<InvalidOperationException>(() => store.Add(Report(ResultLevel.Playable, DateTimeOffset.Now, null)));
    }
}

public class HardwareTests
{
    public static HardwareReport FullSpec() => new()
    {
        IsWindows = true, Is64BitOs = true, WindowsBuild = 26100, WindowsDisplayVersion = "24H2", OsName = "Microsoft Windows 11 Home",
        Manufacturer = "Acer", Model = "Nitro V 16S", CpuName = "Test CPU", CpuCores = 8, CpuThreads = 16, HasAvx2 = true,
        InstalledRamBytes = 32L << 30,
        Gpus = { new GpuInfo { Name = "NVIDIA GeForce RTX 5060 Laptop GPU", VendorId = 0x10DE, DedicatedVideoMemory = 8L << 30, MaxFeatureLevel = "12_2", ShaderModel = "6.8", MeshShaderTier = 1 } },
    };

    [Fact]
    public void Weights_add_up_to_100_and_full_spec_scores_100()
    {
        var s = CompatibilityScorer.Score(FullSpec());
        Assert.Equal(100, s.Max);
        Assert.Equal(100, s.Score);
        Assert.All(s.Criteria, c => Assert.Equal(CheckState.Pass, c.State));
    }

    [Fact]
    public void Undetected_values_score_zero_and_are_unknown()
    {
        var s = CompatibilityScorer.Score(new HardwareReport { IsWindows = true, HasAvx2 = true });
        Assert.True(s.UnknownPoints >= 70);
        Assert.Contains(s.Criteria, c => c.Name == "Shader Model" && c.State == CheckState.Unknown && c.Points == 0);
    }

    [Fact]
    public void Low_vram_is_partial()
    {
        var hw = FullSpec();
        hw.Gpus[0].DedicatedVideoMemory = 6L << 30;
        var c = CompatibilityScorer.Score(hw).Criteria.Single(c => c.Name == "Dedicated VRAM");
        Assert.Equal(CheckState.Partial, c.State);
        Assert.Equal(7, c.Points);
    }

    [Theory]
    [InlineData("32.0.15.6094", "560.94")]
    [InlineData("32.0.15.7283", "572.83")]
    [InlineData("31.0.15.5222", "552.22")]
    public void Converts_nvidia_driver_versions(string windows, string nvidia) =>
#pragma warning disable CA1416 // pure string conversion, runs anywhere
        Assert.Equal(nvidia, WindowsHardwareProbe.NvidiaVersionFromWindows(windows));
#pragma warning restore CA1416

    [Fact]
    public void Generic_probe_runs_on_any_os()
    {
        var r = new GenericHardwareProbe().Collect();
        Assert.True(r.CpuThreads > 0);
        Assert.NotEmpty(r.ProbeErrors);
    }

    [Fact]
    public void Gta_requirements_reflect_hardware()
    {
        var s = GtaCompatibilityEvaluator.Evaluate(CoreAvailability.NotReleased, Array.Empty<TestReport>(), FullSpec());
        Assert.All(s.Requirements, r => Assert.Equal(CheckState.Pass, r.State));
    }
}

public class HeadlessTests
{
    [Fact]
    public void Hardware_report_mode_writes_files_without_a_window()
    {
        using var t = new TempDir();
        var services = XboxPcX.App.Services.AppServices.Create(t.Path, new FakeHandler());
        try
        {
            var outDir = t.File("out");
            Assert.True(XboxPcX.App.Services.HeadlessCommands.TryRun(new[] { "--hardware-report", outDir }, services, out var code));
            Assert.Equal(0, code);
            var txt = Assert.Single(Directory.GetFiles(outDir, "hardware-*.txt"));
            Assert.Contains("PROJECT XBOX PC X hardware report", File.ReadAllText(txt));
            Assert.Single(Directory.GetFiles(outDir, "hardware-*.json"));
            Assert.False(XboxPcX.App.Services.HeadlessCommands.TryRun(Array.Empty<string>(), services, out _));
        }
        finally { services.Shutdown(); }
    }
}

public class HardwareProfileTests
{
    private static HardwareReport WithRam(long installedGb, long visibleBytes = 0)
    {
        var hw = HardwareTests.FullSpec();
        hw.InstalledRamBytes = installedGb << 30;
        hw.VisibleRamBytes = visibleBytes;
        return hw;
    }

    [Fact]
    public void Full_spec_laptop_is_recommended()
    {
        var p = HardwareProfile.Build(HardwareTests.FullSpec());
        Assert.Equal(ProfileTier.Recommended, p.Tier);
        Assert.True(p.MeetsMinimum);
        Assert.True(p.AppAnimations);
    }

    [Fact]
    public void Sixteen_gb_is_minimum_tier_and_can_launch()
    {
        var p = HardwareProfile.Build(WithRam(16));
        Assert.Equal(ProfileTier.Minimum, p.Tier);
        Assert.True(p.MeetsMinimum);
        Assert.Contains(p.Adjustments, a => a.Value == "16 GB mode");
    }

    [Fact]
    public void Visible_ram_allows_windows_reserve_on_a_16_gb_pc()
    {
        var p = HardwareProfile.Build(WithRam(0, (long)(15.3 * (1L << 30))));
        Assert.True(p.MeetsMinimum);
    }

    [Theory]
    [InlineData(8)]
    [InlineData(12)]
    public void Below_16_gb_blocks_game_launch(long gb)
    {
        var p = HardwareProfile.Build(WithRam(gb));
        Assert.Equal(ProfileTier.BelowMinimum, p.Tier);
        Assert.False(p.MeetsMinimum);
        Assert.False(p.AppAnimations);
        Assert.Contains("16 GB minimum", p.Limits[0]);

        using var t = new TempDir();
        var zip = Fixtures.LauncherZip(withCore: true);
        File.WriteAllBytes(t.File("l.zip"), zip);
        var install = new XsemuInstallManager(() => t.File("i")).InstallFromZip(t.File("l.zip"), "v9", Fixtures.Sha(zip));
        var game = new GameEntry { Id = "g", Name = "G", Status = InstallStatus.Installed, Folder = t.Path };
        var d = LaunchGuard.CanLaunchGame(game, install, p);
        Assert.False(d.Allowed);
        Assert.Contains("16 GB minimum", d.Reason);
    }

    [Fact]
    public void Unscanned_pc_cannot_launch()
    {
        var game = new GameEntry { Id = "g", Name = "G", Status = InstallStatus.Installed };
        Assert.Contains("Scan the hardware", LaunchGuard.CanLaunchGame(game, null, HardwareProfile.Build(null)).Reason);
        Assert.Contains("Scan the hardware", LaunchGuard.CanLaunchGame(game, null, null).Reason);
    }

    [Fact]
    public void Hybrid_laptop_targets_the_dedicated_gpu()
    {
        var hw = HardwareTests.FullSpec();
        hw.Gpus.Insert(0, new GpuInfo { Name = "AMD Radeon 780M Graphics", VendorId = 0x1002, DedicatedVideoMemory = 512L << 20, MaxFeatureLevel = "12_1", ShaderModel = "6.7", MeshShaderTier = 1 });
        hw.Gpus.Add(new GpuInfo { Name = "Microsoft Basic Render Driver", IsSoftware = true });
        var p = HardwareProfile.Build(hw);
        Assert.True(p.HybridGraphics);
        Assert.Equal("NVIDIA GeForce RTX 5060 Laptop GPU", p.TargetGpu!.Name);
        Assert.Contains(p.Adjustments, a => a.Name == "Graphics card for XSEmu" && a.Automatic);
    }

    [Fact]
    public void Weak_gpu_and_cpu_are_reported_as_limits()
    {
        var hw = HardwareTests.FullSpec();
        hw.CpuCores = 4; hw.CpuThreads = 8; hw.HasAvx2 = false;
        hw.Gpus[0].DedicatedVideoMemory = 4L << 30;
        hw.Gpus[0].ShaderModel = "6.5"; hw.Gpus[0].MeshShaderTier = 0;
        var p = HardwareProfile.Build(hw);
        Assert.Equal(ProfileTier.Minimum, p.Tier);
        Assert.Contains(p.Limits, l => l.Contains("8 GB the XSEmu Core"));
        Assert.Contains(p.Limits, l => l.Contains("Shader Model 6.6"));
        Assert.Contains(p.Limits, l => l.Contains("4 CPU cores"));
        Assert.Contains(p.Limits, l => l.Contains("AVX2"));
    }
}
