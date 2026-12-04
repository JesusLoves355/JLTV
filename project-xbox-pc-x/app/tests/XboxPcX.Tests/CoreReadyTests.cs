using System.IO.Compression;
using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;
using XboxPcX.Core.Compat;
using XboxPcX.Core.Downloads;
using XboxPcX.Core.Games;
using XboxPcX.Core.Hardware;
using XboxPcX.Core.Net;
using XboxPcX.Core.XSEmu;
using XboxPcX.Core.XSEmu.Integration;
using Xunit;

namespace XboxPcX.Tests;

/// <summary>Runs only on Windows; elsewhere the test is reported as skipped (never as passed).</summary>
public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute() { if (!OperatingSystem.IsWindows()) Skip = "Windows-only: needs the real Windows API on the target PC."; }
}

public static class CoreFixtures
{
    /// <summary>The smallest file whose PE header says x64 (or another machine).</summary>
    public static byte[] Pe(ushort machine = 0x8664)
    {
        var b = new byte[0x100];
        b[0] = (byte)'M'; b[1] = (byte)'Z';
        BitConverter.GetBytes(0x40).CopyTo(b, 0x3C);
        b[0x40] = (byte)'P'; b[0x41] = (byte)'E';
        BitConverter.GetBytes(machine).CopyTo(b, 0x44);
        return b;
    }

    public static byte[] Zip(params (string Name, byte[] Data)[] entries)
    {
        using var ms = new MemoryStream();
        using (var z = new ZipArchive(ms, ZipArchiveMode.Create, true))
            foreach (var (n, d) in entries) { using var s = z.CreateEntry(n).Open(); s.Write(d); }
        return ms.ToArray();
    }

    public static byte[] ReleaseZip(bool withCore, ushort machine = 0x8664)
    {
        var e = new List<(string, byte[])> { ("XSEmuLauncher/bin/XSEmuLauncher.exe", Pe()), ("XSEmuLauncher/bin/Qt6Core.dll", Pe()) };
        if (withCore) { e.Add(("XSEmuLauncher/bin/core/xsemu-core.exe", Pe(machine))); e.Add(("XSEmuLauncher/bin/core/core-runtime.dll", Pe())); }
        return Zip(e.ToArray());
    }

    public static GitHubRelease Release(string tag, byte[] zip, bool digest = true) => new()
    {
        Tag = tag,
        Assets =
        {
            new GitHubAsset { Name = "XSEmuLauncher-windows.zip", Size = zip.Length, Digest = digest ? "sha256:" + Fixtures.Sha(zip) : null, DownloadUrl = $"https://github.com/zortos293/XSEmu/releases/download/{tag}/XSEmuLauncher-windows.zip" },
            new GitHubAsset { Name = "xsemu-manifest.json", Size = 100, DownloadUrl = "https://github.com/x" },
        },
    };

    /// <summary>Installs a release zip through the real install manager, as the app does after verification.</summary>
    public static XsemuInstall Install(TempDir t, byte[] zip, string tag)
    {
        var path = t.File("rel.zip");
        File.WriteAllBytes(path, zip);
        return new XsemuInstallManager(() => t.File("xsemu")).InstallFromZip(path, tag, Fixtures.Sha(zip));
    }

    public static IReadOnlyList<DependencyResult> DepsOk() => new[] { new DependencyResult("Windows x64", true, CheckState.Pass, "ok") };
    public static IReadOnlyList<DependencyResult> DepsMissing() => new[] { new DependencyResult("GameInput (controller input)", true, CheckState.Fail, "missing") };
}

public class SemVersionTests
{
    [Theory]
    [InlineData("v0.1.1-pre.1", "0.1.0")]
    [InlineData("0.4.0", "0.4.0-pre.9")]
    [InlineData("v1.0.0", "v0.99.99")]
    [InlineData("0.1.0-pre.10", "0.1.0-pre.2")]
    [InlineData("0.1.0-rc.1", "0.1.0-beta.3")]
    public void Orders_versions_like_the_xsemu_launcher(string higher, string lower)
    {
        Assert.True(SemVersion.TryParse(higher, out var a));
        Assert.True(SemVersion.TryParse(lower, out var b));
        Assert.True(a > b, $"{higher} should be above {lower}");
    }

    [Theory]
    [InlineData("nightly")]
    [InlineData("")]
    [InlineData("1.2.3.4")]
    [InlineData("1.x")]
    public void Rejects_tags_that_are_not_versions(string tag) => Assert.False(SemVersion.TryParse(tag, out _));

    [Fact] public void Build_metadata_is_ignored() { SemVersion.TryParse("v0.5.0+abc", out var v); Assert.Equal("0.5.0", v.ToString()); }
}

public class ReleaseClassifierTests
{
    private static IReadOnlyDictionary<string, IReadOnlyList<string>> Listing(byte[] zip)
    {
        using var z = new ZipArchive(new MemoryStream(zip));
        return new Dictionary<string, IReadOnlyList<string>> { ["XSEmuLauncher-windows.zip"] = z.Entries.Select(e => e.FullName).ToList() };
    }

    [Fact]
    public void Launcher_only_zip_is_confirmed_launcher_only()
    {
        var zip = CoreFixtures.ReleaseZip(false);
        var a = ReleaseClassifier.Classify(CoreFixtures.Release("v0.4.0", zip), XsemuGitHubClient.ParseManifest(Fixtures.Manifest("v0.4.0", zip)), Listing(zip));
        Assert.Equal(ReleaseKind.LauncherOnly, a.Kind);
        Assert.True(a.Confirmed);
        Assert.True(a.ChecksumsPublished);
    }

    [Fact]
    public void Zip_containing_xsemu_core_exe_contains_the_core()
    {
        var zip = CoreFixtures.ReleaseZip(true);
        var a = ReleaseClassifier.Classify(CoreFixtures.Release("v0.5.0", zip), null, Listing(zip));
        Assert.Equal(ReleaseKind.ContainsCore, a.Kind);
        Assert.True(a.Confirmed);
        Assert.Contains(a.CoreEntries, e => e.EndsWith("core/xsemu-core.exe"));
    }

    [Fact]
    public void A_manifest_core_entry_alone_is_not_the_core()
    {
        // XSEmu's launcher ignores a manifest "core" entry (legacy Core); so must we.
        var zip = CoreFixtures.ReleaseZip(false);
        var a = ReleaseClassifier.Classify(CoreFixtures.Release("v0.4.1", zip), XsemuGitHubClient.ParseManifest(Fixtures.Manifest("v0.4.1", zip, withCore: true)), Listing(zip));
        Assert.Equal(ReleaseKind.LauncherOnly, a.Kind);
        Assert.Contains(a.Notes, n => n.Contains("ignores it"));
    }

    [Fact]
    public void Newer_manifest_schema_is_incompatible()
    {
        var zip = CoreFixtures.ReleaseZip(true);
        var manifest = XsemuGitHubClient.ParseManifest("""{"schema":2,"tag":"v1.0.0","launcher":{"asset":"x.zip"}}""");
        var a = ReleaseClassifier.Classify(CoreFixtures.Release("v1.0.0", zip), manifest, Listing(zip));
        Assert.Equal(ReleaseKind.Incompatible, a.Kind);
    }

    [Fact]
    public void Missing_checksum_is_reported()
    {
        var zip = CoreFixtures.ReleaseZip(false);
        var a = ReleaseClassifier.Classify(CoreFixtures.Release("v0.4.0", zip, digest: false), null, null);
        Assert.False(a.ChecksumsPublished);
        Assert.Equal(ReleaseKind.Unknown, a.Kind);
    }

    [Theory]
    [InlineData("bin/xsemu-core.exe", true)]
    [InlineData("bin\\XSEMU-CORE.EXE", true)]
    [InlineData("bin/xsemu-core.exe.bak", false)]
    [InlineData("bin/not-xsemu-core.exe", false)]
    public void Core_entry_matching_is_exact(string entry, bool expected) => Assert.Equal(expected, ReleaseClassifier.IsCoreEntry(entry));
}

public class RemoteZipListerTests
{
    private const string Url = "https://release-assets.githubusercontent.com/v0.5.0/zip";

    [Fact]
    public async Task Lists_a_remote_zip_with_range_requests_only()
    {
        var zip = CoreFixtures.ReleaseZip(true);
        var gh = new FakeHandler().Bytes(Url, zip);
        using var http = new SafeHttp(gh);
        var names = await RemoteZipLister.ListAsync(http, new Uri(Url), zip.Length, CancellationToken.None);
        Assert.Contains("XSEmuLauncher/bin/core/xsemu-core.exe", names);
        Assert.Equal(4, names.Count);
    }

    [Fact]
    public async Task Refuses_when_the_server_ignores_range()
    {
        var zip = CoreFixtures.ReleaseZip(false);
        using var http = new SafeHttp(new FakeHandler().Bytes(Url, zip, supportRange: false));
        await Assert.ThrowsAsync<InvalidDataException>(() => RemoteZipLister.ListAsync(http, new Uri(Url), zip.Length, CancellationToken.None));
    }

    [Fact]
    public async Task Rejects_data_that_is_not_a_zip()
    {
        var junk = Encoding.ASCII.GetBytes(new string('x', 5000));
        using var http = new SafeHttp(new FakeHandler().Bytes(Url, junk));
        await Assert.ThrowsAsync<InvalidDataException>(() => RemoteZipLister.ListAsync(http, new Uri(Url), junk.Length, CancellationToken.None));
    }

    [Fact]
    public async Task Blocked_hosts_stay_blocked()
    {
        using var http = new SafeHttp(new FakeHandler());
        await Assert.ThrowsAnyAsync<Exception>(() => RemoteZipLister.ListAsync(http, new Uri("https://files.zortos.me/x.zip"), 1000, CancellationToken.None));
    }
}

public class CoreReadinessTests
{
    private static ReleaseAnalysis Analysis(ReleaseKind kind, string tag = "v0.5.0") => new(tag, null, kind, true, "test", Array.Empty<string>(), Array.Empty<string>(), true);

    [Fact]
    public void Launcher_only_install_is_never_core_ready()
    {
        using var t = new TempDir();
        var install = CoreFixtures.Install(t, CoreFixtures.ReleaseZip(false), "v0.4.0");
        var r = CoreReadinessEvaluator.Evaluate(new CoreReadinessInput { Latest = Analysis(ReleaseKind.LauncherOnly, "v0.4.0"), HaveReleaseData = true, Installs = new[] { install }, Dependencies = CoreFixtures.DepsOk() });
        Assert.Equal(CoreStatus.NotReleased, r.Status);
        Assert.False(r.CanRunGames);
    }

    [Fact]
    public void Verified_complete_x64_core_with_dependencies_is_ready()
    {
        using var t = new TempDir();
        var install = CoreFixtures.Install(t, CoreFixtures.ReleaseZip(true), "v0.5.0");
        var r = CoreReadinessEvaluator.Evaluate(new CoreReadinessInput { Latest = Analysis(ReleaseKind.ContainsCore), HaveReleaseData = true, Installs = new[] { install }, Dependencies = CoreFixtures.DepsOk() });
        Assert.Equal(CoreStatus.Ready, r.Status);
        Assert.Equal(CoreAvailability.Installed, r.Availability);
    }

    [Fact]
    public void Missing_dependencies_or_unchecked_keep_it_installed_not_ready()
    {
        using var t = new TempDir();
        var install = CoreFixtures.Install(t, CoreFixtures.ReleaseZip(true), "v0.5.0");
        Assert.Equal(CoreStatus.Installed, CoreReadinessEvaluator.Evaluate(new CoreReadinessInput { Installs = new[] { install }, Dependencies = CoreFixtures.DepsMissing() }).Status);
        Assert.Equal(CoreStatus.Installed, CoreReadinessEvaluator.Evaluate(new CoreReadinessInput { Installs = new[] { install } }).Status);
    }

    [Fact]
    public void A_changed_core_file_is_an_error()
    {
        using var t = new TempDir();
        var install = CoreFixtures.Install(t, CoreFixtures.ReleaseZip(true), "v0.5.0");
        var dll = Directory.GetFiles(install.Folder, "core-runtime.dll", SearchOption.AllDirectories).Single();
        File.WriteAllBytes(dll, CoreFixtures.Pe(0x14C));
        var r = CoreReadinessEvaluator.Evaluate(new CoreReadinessInput { Installs = new[] { XsemuInstallManager.Inspect(install.Folder) }, Dependencies = CoreFixtures.DepsOk() });
        Assert.Equal(CoreStatus.Error, r.Status);
    }

    [Fact]
    public void A_deleted_core_file_is_an_error()
    {
        using var t = new TempDir();
        var install = CoreFixtures.Install(t, CoreFixtures.ReleaseZip(true), "v0.5.0");
        File.Delete(Directory.GetFiles(install.Folder, "core-runtime.dll", SearchOption.AllDirectories).Single());
        var r = CoreReadinessEvaluator.Evaluate(new CoreReadinessInput { Installs = new[] { XsemuInstallManager.Inspect(install.Folder) }, Dependencies = CoreFixtures.DepsOk() });
        Assert.Equal(CoreStatus.Error, r.Status);
        Assert.Contains("missing", r.Detail);
    }

    [Fact]
    public void A_core_built_for_another_cpu_is_incompatible()
    {
        using var t = new TempDir();
        var install = CoreFixtures.Install(t, CoreFixtures.ReleaseZip(true, machine: 0xAA64), "v0.5.0");
        var r = CoreReadinessEvaluator.Evaluate(new CoreReadinessInput { Installs = new[] { install }, Dependencies = CoreFixtures.DepsOk() });
        Assert.Equal(CoreStatus.Incompatible, r.Status);
    }

    [Fact]
    public void An_unverified_core_exe_is_ignored()
    {
        using var t = new TempDir();
        var dir = Path.Combine(t.Path, "xsemu", "manual");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "xsemu-core.exe"), CoreFixtures.Pe());
        var install = XsemuInstallManager.Inspect(dir);
        var r = CoreReadinessEvaluator.Evaluate(new CoreReadinessInput { Latest = Analysis(ReleaseKind.LauncherOnly), HaveReleaseData = true, Installs = new[] { install }, Dependencies = CoreFixtures.DepsOk() });
        Assert.NotEqual(CoreStatus.Ready, r.Status);
        Assert.Contains("ignored", r.Detail);
    }

    [Fact]
    public void Download_states_map_to_downloading_and_verifying()
    {
        var d = new DownloadRecord { Tag = "v0.5.0", FileName = "XSEmuLauncher-windows.zip", State = DownloadState.Downloading, ExpectedSize = 100, BytesReceived = 40 };
        var input = new CoreReadinessInput { Latest = Analysis(ReleaseKind.ContainsCore), HaveReleaseData = true, Downloads = new[] { d } };
        Assert.Equal(CoreStatus.Downloading, CoreReadinessEvaluator.Evaluate(input).Status);
        d.State = DownloadState.Verifying;
        Assert.Equal(CoreStatus.Verifying, CoreReadinessEvaluator.Evaluate(input).Status);
        d.State = DownloadState.Completed;
        Assert.Equal(CoreStatus.Detected, CoreReadinessEvaluator.Evaluate(input).Status);
    }

    [Fact]
    public void Downloading_a_launcher_only_release_is_not_core_downloading()
    {
        var d = new DownloadRecord { Tag = "v0.4.0", State = DownloadState.Downloading };
        var r = CoreReadinessEvaluator.Evaluate(new CoreReadinessInput { Latest = Analysis(ReleaseKind.LauncherOnly, "v0.4.0"), HaveReleaseData = true, Downloads = new[] { d } });
        Assert.Equal(CoreStatus.NotReleased, r.Status);
    }

    [Fact]
    public void Offline_with_no_data_is_an_error_and_cached_data_is_used_otherwise()
    {
        Assert.Equal(CoreStatus.Error, CoreReadinessEvaluator.Evaluate(new CoreReadinessInput { CheckError = "offline" }).Status);
        Assert.Equal(CoreStatus.Detected, CoreReadinessEvaluator.Evaluate(new CoreReadinessInput { CheckError = "offline", HaveReleaseData = true, Latest = Analysis(ReleaseKind.ContainsCore) }).Status);
    }

    [Fact]
    public void Every_status_has_a_distinct_label()
    {
        var labels = Enum.GetValues<CoreStatus>().Select(s => s.Label()).ToList();
        Assert.Equal(8, labels.Distinct().Count());
        Assert.All(labels, l => Assert.StartsWith("CORE ", l));
    }

    [Fact]
    public void Install_history_persists_newest_first()
    {
        using var t = new TempDir();
        var h = new InstallHistory(t.File("h.json"));
        h.Add(InstallEventKind.ReleaseNoticed, "v0.4.0", "launcher only");
        h.Add(InstallEventKind.CoreDetected, "v0.5.0", "core");
        var again = new InstallHistory(t.File("h.json"));
        Assert.Equal(InstallEventKind.CoreDetected, again.Items[0].Kind);
        Assert.Equal("v0.4.0", again.Last(InstallEventKind.ReleaseNoticed)!.Tag);
    }

    [Fact]
    public async Task App_state_detects_a_core_release_through_the_zip_listing()
    {
        // End to end through XsemuState: the fake GitHub serves a release whose zip contains xsemu-core.exe,
        // with a manifest that has NO core entry. Detection must come from the zip's file list.
        using var t = new TempDir();
        var zip = CoreFixtures.ReleaseZip(true);
        var services = XboxPcX.App.Services.AppServices.Create(t.Path, Fixtures.GitHub("v0.5.0", withCore: false, zip: zip));
        ReleaseAnalysis? announced = null;
        services.Xsemu.NewRelease += a => announced = a;
        await services.Xsemu.RefreshAsync(true);
        Assert.Equal(CoreStatus.Detected, services.Xsemu.Readiness.Status);
        Assert.Equal(ReleaseKind.ContainsCore, announced?.Kind);
        Assert.Contains(services.InstallHistory.Items, e => e.Kind == InstallEventKind.CoreDetected);
    }
}

public class CoreProtocolTests
{
    [Fact]
    public void Parses_every_documented_core_message()
    {
        Assert.Equal(2, Assert.IsType<HelloEvent>(CoreProtocol.Parse("""{"ev":"hello","proto":2,"pid":1234,"version":"0.5.0","title":"Game","device_type":"Scarlett","hwnd":"0x1A2B"}""")).Proto);
        Assert.Equal(0x1A2B, ((HelloEvent)CoreProtocol.Parse("""{"ev":"hello","proto":1,"hwnd":"1A2B"}""")).Hwnd);
        Assert.Equal("running", Assert.IsType<StateEvent>(CoreProtocol.Parse("""{"ev":"state","state":"running"}""")).State);
        var stats = Assert.IsType<StatsEvent>(CoreProtocol.Parse("""{"ev":"stats","fps":59.8,"frame_ms":16.7,"vram_used_mb":5120}"""));
        Assert.Equal(59.8, stats.Fps);
        Assert.Null(stats.RamFreeMb); // unmeasured fields stay empty, never filled in
        Assert.Equal("F3", Assert.IsType<KeyEvent>(CoreProtocol.Parse("""{"ev":"key","key":"F3"}""")).Key);
        var exit = Assert.IsType<ExitEvent>(CoreProtocol.Parse("""{"ev":"exit","code":1,"reason":"device_removed","message":"GPU hung"}"""));
        Assert.True(exit.IsFailure);
        Assert.False(((ExitEvent)CoreProtocol.Parse("""{"ev":"exit","code":0,"reason":"title_exit"}""")).IsFailure);
        Assert.Equal("present.frame_cap", Assert.IsType<SettingEvent>(CoreProtocol.Parse("""{"ev":"setting","id":"present.frame_cap","value":60,"source":"overlay"}""")).Id);
        Assert.Equal("bad", Assert.IsType<SettingErrorEvent>(CoreProtocol.Parse("""{"ev":"setting_error","id":"x","message":"bad"}""")).Message);
    }

    [Fact]
    public void Parses_the_settings_schema()
    {
        var s = Assert.IsType<SettingsEvent>(CoreProtocol.Parse("""{"ev":"settings","schema":[{"id":"present.frame_cap","group":"Display","label":"Frame cap","apply":"live","default":0,"type":"int","min":0,"max":240,"unit":"fps"},{"id":"input.gameinput","type":"choice","options":["host","core"],"default":"host"}],"values":{"present.frame_cap":60}}"""));
        Assert.Equal(2, s.Schema.Count);
        Assert.Equal(240, s.Schema[0].Max);
        Assert.Equal(new[] { "host", "core" }, s.Schema[1].Options);
        Assert.Equal(60, s.Values["present.frame_cap"]!.GetValue<long>());
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[1,2]")]
    [InlineData("""{"no_ev":1}""")]
    [InlineData("""{"ev":"state","state":"exploding"}""")]
    [InlineData("""{"ev":"warp_drive"}""")]
    public void Unknown_or_malformed_lines_are_not_trusted(string line) => Assert.IsType<UnknownEvent>(CoreProtocol.Parse(line));

    [Fact]
    public void Commands_are_the_documented_json()
    {
        Assert.Equal("""{"cmd":"stop"}""", CoreProtocol.Stop());
        Assert.Equal("""{"cmd":"overlay","on":true}""", CoreProtocol.Overlay(true));
        Assert.Equal("""{"cmd":"set","id":"present.frame_cap","value":30}""", CoreProtocol.Set("present.frame_cap", JsonValue.Create(30)));
    }

    [Fact]
    public void Run_arguments_follow_the_documented_order()
    {
        var args = CoreSession.BuildRunArgs("pxpcx-1", @"C:\s\core-settings.toml", @"D:\Games\GTA VI");
        Assert.Equal(new[] { "run", "--control-pipe", "pxpcx-1", "--settings", @"C:\s\core-settings.toml", @"D:\Games\GTA VI" }, args);
    }
}

/// <summary>A stand-in for xsemu-core.exe: connects to the control pipe and speaks the protocol. No program is started.</summary>
internal sealed class FakeCoreLauncher(Func<NamedPipeClientStream, StreamReader, StreamWriter, Task> script) : ICoreProcessLauncher
{
    public IReadOnlyList<string>? Args;
    public ICoreProcess Start(string coreExe, IReadOnlyList<string> args, string workingDir)
    {
        Args = args;
        var pipe = args[args.ToList().IndexOf("--control-pipe") + 1];
        return new Proc(pipe, script);
    }

    private sealed class Proc : ICoreProcess
    {
        private readonly Task _run;
        private readonly CancellationTokenSource _kill = new();
        public Proc(string pipe, Func<NamedPipeClientStream, StreamReader, StreamWriter, Task> script)
        {
            _run = Task.Run(async () =>
            {
                using var c = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous);
                await c.ConnectAsync(5000);
                using var r = new StreamReader(c);
                using var w = new StreamWriter(c) { AutoFlush = true, NewLine = "\n" };
                await script(c, r, w).WaitAsync(_kill.Token);
            });
        }
        public int Id => 4242;
        public bool HasExited => _run.IsCompleted;
        public int? ExitCode => HasExited ? (Killed ? -1 : 0) : null;
        public bool Killed;
        public async Task WaitForExitAsync(CancellationToken ct) { try { await _run.WaitAsync(ct); } catch (OperationCanceledException) when (!ct.IsCancellationRequested) { } catch (IOException) { } }
        public void KillTree() { Killed = true; _kill.Cancel(); }
        public event Action<string>? OutputLine { add { } remove { } }
        public void Dispose() { }
    }
}

public class CoreSessionTests
{
    private static XsemuInstall FakeInstall(TempDir t)
    {
        var dir = Path.Combine(t.Path, "core");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "xsemu-core.exe"), CoreFixtures.Pe());
        return new XsemuInstall { Folder = dir, CoreExe = Path.Combine(dir, "xsemu-core.exe"), Tag = "v0.5.0" };
    }

    [Fact]
    public async Task Init_diagnostic_sees_hello_and_stops_the_core()
    {
        using var t = new TempDir();
        var game = Fixtures.MakeGameFolder(t.Path, "game");
        var launcher = new FakeCoreLauncher(async (_, r, w) =>
        {
            await w.WriteLineAsync("""{"ev":"hello","proto":2,"pid":4242,"version":"0.5.0","device_type":"Scarlett"}""");
            await w.WriteLineAsync("""{"ev":"state","state":"booting"}""");
            var cmd = await r.ReadLineAsync();
            Assert.Equal("""{"cmd":"stop"}""", cmd);
            await w.WriteLineAsync("""{"ev":"exit","code":0,"reason":"stopped"}""");
        });
        await using var s = new CoreSession(launcher, t.File("logs"));
        var result = await s.RunAsync(FakeInstall(t), game, null, CoreSessionMode.InitDiagnostic, CancellationToken.None);
        Assert.True(result.Initialized);
        Assert.False(result.Crashed);
        Assert.Equal("stopped", result.Exit?.Reason);
        Assert.Equal("0.5.0", result.Hello?.Version);
        Assert.Contains("ev  {\"ev\":\"hello\"", File.ReadAllText(result.LogPath!));
    }

    [Fact]
    public async Task Ending_without_an_exit_line_is_a_crash()
    {
        using var t = new TempDir();
        var game = Fixtures.MakeGameFolder(t.Path, "game");
        var launcher = new FakeCoreLauncher(async (_, _, w) =>
        {
            await w.WriteLineAsync("""{"ev":"hello","proto":1}""");
            await w.WriteLineAsync("""{"ev":"state","state":"running"}""");
            await w.WriteLineAsync("""{"ev":"stats","fps":30}""");
        });
        await using var s = new CoreSession(launcher, t.File("logs"));
        var result = await s.RunAsync(FakeInstall(t), game, null, CoreSessionMode.Run, CancellationToken.None);
        Assert.True(result.Crashed, $"summary: {result.Summary}; error: {result.Error}; exit: {result.Exit?.Reason}");
        Assert.True(result.ReachedRunning);
        Assert.Equal(30, result.LastStats?.Fps);
    }

    [Fact]
    public async Task Every_line_written_before_exit_is_counted_even_when_handling_is_slow()
    {
        using var t = new TempDir();
        var game = Fixtures.MakeGameFolder(t.Path, "game");
        var launcher = new FakeCoreLauncher(async (_, _, w) =>
        {
            await w.WriteLineAsync("""{"ev":"hello","proto":1}""");
            for (var i = 0; i < 40; i++) await w.WriteLineAsync("""{"ev":"stats","fps":30}""");
            await w.WriteLineAsync("""{"ev":"exit","code":0,"reason":"quit"}""");
        });
        await using var s = new CoreSession(launcher, t.File("logs"));
        s.EventReceived += _ => Thread.Sleep(10); // 42 lines x 10 ms is far longer than any fixed grace period
        var result = await s.RunAsync(FakeInstall(t), game, null, CoreSessionMode.Run, CancellationToken.None);
        Assert.Equal(40, result.StatsCount);
        Assert.Equal("quit", result.Exit?.Reason);
        Assert.False(result.Crashed);
    }

    [Fact]
    public async Task A_crash_exit_reason_is_a_crash()
    {
        using var t = new TempDir();
        var game = Fixtures.MakeGameFolder(t.Path, "game");
        var launcher = new FakeCoreLauncher(async (_, _, w) =>
        {
            await w.WriteLineAsync("""{"ev":"hello","proto":2}""");
            await w.WriteLineAsync("""{"ev":"exit","code":3,"reason":"crash","message":"access violation"}""");
        });
        await using var s = new CoreSession(launcher, t.File("logs"));
        var result = await s.RunAsync(FakeInstall(t), game, null, CoreSessionMode.Run, CancellationToken.None);
        Assert.True(result.Crashed);
        Assert.Contains("access violation", result.Summary);
    }

    [Fact]
    public async Task The_run_command_needs_a_game_folder()
    {
        using var t = new TempDir();
        await using var s = new CoreSession(new FakeCoreLauncher((_, _, _) => Task.CompletedTask), t.File("logs"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => s.RunAsync(FakeInstall(t), t.File("missing"), null, CoreSessionMode.InitDiagnostic, CancellationToken.None));
    }

    [Fact]
    public void The_core_cannot_start_unless_core_ready()
    {
        var notReady = CoreReadinessEvaluator.Evaluate(new CoreReadinessInput());
        var d = CoreSession.CanStart(notReady, null, HardwareProfile.Build(HardwareTests.FullSpec()), null);
        Assert.False(d.Allowed);
        Assert.Contains("CORE READY", d.Reason);
    }
}

public class CoreConfigurationTests
{
    [Fact]
    public void Reads_and_writes_the_flat_settings_file()
    {
        var problems = new List<string>();
        var v = CoreConfiguration.Parse("""
            # comment
            "present.frame_cap" = 60
            "input.gameinput" = "host"  # trailing comment
            "gpu.async" = true
            "audio.volume" = 0.75
            [table]
            bad line
            """, problems);
        Assert.Equal(60, v["present.frame_cap"]!.GetValue<long>());
        Assert.Equal("host", v["input.gameinput"]!.GetValue<string>());
        Assert.True(v["gpu.async"]!.GetValue<bool>());
        Assert.Equal(0.75, v["audio.volume"]!.GetValue<double>());
        Assert.Equal(2, problems.Count);
        var round = CoreConfiguration.Parse(CoreConfiguration.Serialize(v));
        Assert.Equal(v.Keys.OrderBy(k => k), round.Keys.OrderBy(k => k));
        Assert.Contains("\"present.frame_cap\" = 60", CoreConfiguration.Serialize(v));
    }

    [Fact]
    public void Settings_path_follows_the_protocol_document()
    {
        Assert.Equal(Path.Combine("X:", "data", "core-settings.toml"), CoreConfiguration.PathFor("Game", k => k == "XCL_DATA_ROOT" ? Path.Combine("X:", "data") : null));
        Assert.Equal(Path.Combine("L", "XCL", "A_B", "core-settings.toml"), CoreConfiguration.PathFor("A/B", k => k == "LOCALAPPDATA" ? "L" : null));
    }

    [Fact]
    public void Values_are_checked_against_the_cores_schema()
    {
        var cap = new CoreSettingSchema("present.frame_cap", null, null, null, "live", null, "int", 0, 240, "fps", Array.Empty<string>());
        Assert.Null(CoreConfiguration.Validate(cap, JsonValue.Create(60)));
        Assert.NotNull(CoreConfiguration.Validate(cap, JsonValue.Create(500)));
        Assert.NotNull(CoreConfiguration.Validate(cap, JsonValue.Create(1.5)));
        var choice = new CoreSettingSchema("input.gameinput", null, null, null, null, null, "choice", null, null, null, new[] { "host", "core" });
        Assert.Null(CoreConfiguration.Validate(choice, JsonValue.Create("core")));
        Assert.NotNull(CoreConfiguration.Validate(choice, JsonValue.Create("runner")));
    }
}

public class CoreDependencyTests
{
    private static CoreDependencyChecker.HostFacts Host(params string[] present) =>
        new(true, true, @"C:\Windows\System32", p => present.Any(f => p.EndsWith(f, StringComparison.OrdinalIgnoreCase)), 64L << 30, 20L << 30, 300L << 30);

    [Fact]
    public void All_present_passes_required_checks()
    {
        var deps = CoreDependencyChecker.Check(HardwareTests.FullSpec(), Host("d3d12.dll", "GameInput.dll", "xaudio2_9.dll", "d3dcompiler_47.dll"));
        Assert.DoesNotContain(deps, d => d.Required && d.State == CheckState.Fail);
        Assert.Contains(deps, d => d.Name == "Commit headroom" && d.State == CheckState.Pass);
    }

    [Fact]
    public void Missing_gameinput_fails()
    {
        var deps = CoreDependencyChecker.Check(HardwareTests.FullSpec(), Host("d3d12.dll", "xaudio2_9.dll"));
        Assert.Contains(deps, d => d.Name.StartsWith("GameInput") && d.State == CheckState.Fail);
    }

    [Fact]
    public void Not_windows_fails_immediately()
    {
        var deps = CoreDependencyChecker.Check(null, new(false, true, "/", _ => false, null, null, null));
        Assert.Single(deps);
        Assert.Equal(CheckState.Fail, deps[0].State);
    }
}

public class GameInspectorTests
{
    private static GameEntry Entry(string folder) => GameLibrary.TryReadGame(folder)!;

    [Fact]
    public void A_complete_folder_is_ready_for_core_testing()
    {
        using var t = new TempDir();
        var dir = Fixtures.MakeGameFolder(t.Path, "g");
        File.WriteAllBytes(Path.Combine(dir, "SampleGame.exe"), CoreFixtures.Pe());
        File.WriteAllText(Path.Combine(dir, "Logo.png"), "png");
        var ins = GameInspector.Inspect(Entry(dir), null, false);
        Assert.Equal(GameReadiness.ReadyForCoreTesting, ins.Result);
        Assert.Contains(ins.Checks, c => c.Name == "Package completeness" && c.State == CheckState.Unknown);
        Assert.NotNull(ins.Baseline.Single(f => f.Path == "SampleGame.exe").Sha256);
    }

    [Fact]
    public void A_missing_executable_is_incomplete()
    {
        using var t = new TempDir();
        var dir = Fixtures.MakeGameFolder(t.Path, "g", withExe: false);
        Assert.Equal(GameReadiness.Incomplete, GameInspector.Inspect(Entry(dir), null, false).Result);
    }

    [Fact]
    public void An_empty_executable_is_incomplete()
    {
        using var t = new TempDir();
        var dir = Fixtures.MakeGameFolder(t.Path, "g");
        File.WriteAllBytes(Path.Combine(dir, "SampleGame.exe"), Array.Empty<byte>());
        Assert.Equal(GameReadiness.Incomplete, GameInspector.Inspect(Entry(dir), null, false).Result);
    }

    [Fact]
    public void An_encrypted_package_is_unsupported()
    {
        using var t = new TempDir();
        var dir = Path.Combine(t.Path, "enc");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "game.xvc"), "encrypted");
        var g = Entry(dir);
        Assert.Equal(GameReadiness.UnsupportedFormat, GameInspector.Status(g, null, false));
        Assert.Equal(GameReadiness.UnsupportedFormat, GameInspector.Inspect(g, null, false).Result);
    }

    [Fact]
    public void Changes_after_inspection_require_a_new_inspection()
    {
        using var t = new TempDir();
        var dir = Fixtures.MakeGameFolder(t.Path, "g");
        var g = Entry(dir);
        var ins = GameInspector.Inspect(g, null, false);
        Assert.Empty(GameInspectionStore.QuickChanges(ins));
        Assert.Equal(GameReadiness.InspectionRequired, GameInspector.Status(g, null, false));
        File.AppendAllText(Path.Combine(dir, "SampleGame.exe"), "patched");
        var changes = GameInspectionStore.QuickChanges(ins);
        Assert.Contains("changed SampleGame.exe", changes);
        Assert.Equal(GameReadiness.InspectionRequired, GameInspector.Status(g, ins, false, changes));
        var again = GameInspector.Inspect(g, ins, false);
        Assert.Contains(again.Changes, c => c.Contains("SampleGame.exe"));
    }

    [Fact]
    public void Executable_paths_cannot_leave_the_game_folder()
    {
        using var t = new TempDir();
        var cfg = Fixtures.GameConfig.Replace("Name=\"SampleGame.exe\"", "Name=\"..\\..\\evil.exe\"");
        var dir = Fixtures.MakeGameFolder(t.Path, "g", cfg);
        var g = Entry(dir);
        var ins = GameInspector.Inspect(g, null, false);
        Assert.Equal(GameReadiness.Incomplete, ins.Result);
        Assert.Contains(ins.Checks, c => c.Detail.Contains("leaves the game folder"));
    }

    [Fact]
    public void Inspection_store_round_trips()
    {
        using var t = new TempDir();
        var dir = Fixtures.MakeGameFolder(t.Path, "g");
        var store = new GameInspectionStore(t.File("i.json"));
        store.Save(GameInspector.Inspect(Entry(dir), null, false));
        Assert.NotNull(new GameInspectionStore(t.File("i.json")).Get(Entry(dir).Id));
    }
}

public class LabTests
{
    private static CoreReadinessReport NotReleased => CoreReadinessEvaluator.Evaluate(new CoreReadinessInput { HaveReleaseData = true, Latest = new("v0.4.0", null, ReleaseKind.LauncherOnly, true, "", Array.Empty<string>(), Array.Empty<string>(), true) });

    [Fact]
    public void Core_categories_are_blocked_until_the_core_is_ready()
    {
        var s = LabEvaluator.Evaluate(Array.Empty<LabTestRecord>(), NotReleased, HardwareTests.FullSpec(), GameReadiness.NotInstalled);
        Assert.Equal(13, s.Categories.Count);
        foreach (var c in s.Categories.Where(c => c.Category.NeedsCore())) Assert.Equal(LabStatus.Blocked, c.Status);
        Assert.Equal(LabStatus.InDevelopment, s.Categories.Single(c => c.Category == LabCategory.CoreAvailability).Status);
        Assert.False(s.Playable);
        Assert.Equal("NOT SUPPORTED", s.Overall);
    }

    [Fact]
    public void Core_results_need_a_verified_core_and_a_version()
    {
        var r = new LabTestRecord { Category = LabCategory.GameLoading, Result = LabStatus.Passed, Source = LabSource.Manual };
        var e = LabStore.Validate(r);
        Assert.Contains(e, x => x.Contains("Core version"));
        Assert.Contains(e, x => x.Contains("checksum-verified"));
    }

    [Fact]
    public void Passed_gameplay_needs_evidence_and_notes()
    {
        var r = new LabTestRecord { Category = LabCategory.Gameplay, Result = LabStatus.Passed, CoreVersion = "0.5.0", CoreVerified = true };
        Assert.Contains(LabStore.Validate(r), x => x.Contains("evidence"));
        Assert.Contains(LabStore.Validate(r), x => x.Contains("notes"));
    }

    [Fact]
    public void Measured_categories_cannot_be_entered_by_hand()
    {
        Assert.NotEmpty(LabStore.Validate(new LabTestRecord { Category = LabCategory.Hardware, Result = LabStatus.Passed }));
        Assert.NotEmpty(LabStore.Validate(new LabTestRecord { Category = LabCategory.GameLoading, Result = LabStatus.Blocked }));
    }

    [Fact]
    public void Playable_only_after_a_real_gameplay_pass_with_evidence()
    {
        using var t = new TempDir();
        var evidence = t.File("shot.png");
        File.WriteAllText(evidence, "png");
        var store = new LabStore(t.File("lab.json"));
        store.Add(new LabTestRecord { Category = LabCategory.Gameplay, Result = LabStatus.Passed, CoreVersion = "0.5.0", CoreVerified = true, EvidencePath = evidence, Notes = "Drove around the first city district for 20 minutes." });
        var ready = new CoreReadinessReport { Status = CoreStatus.Ready };
        var s = LabEvaluator.Evaluate(store.Records, ready, HardwareTests.FullSpec(), GameReadiness.ReadyForCoreTesting);
        Assert.True(s.Playable);
        Assert.Equal("PLAYABLE", s.Overall);
        // The same record is not enough while the Core isn't ready (e.g. files changed): gameplay is blocked again.
        var blocked = LabEvaluator.Evaluate(store.Records, NotReleased, HardwareTests.FullSpec(), GameReadiness.ReadyForCoreTesting);
        Assert.False(blocked.Playable);
    }

    [Fact]
    public void Old_reports_are_migrated_once_into_gameplay()
    {
        using var t = new TempDir();
        var reports = new TestReportStore(t.File("r.json"));
        reports.Add(new TestReport { GameKey = "gta6", GameName = "GTA VI", XsemuVersion = "v0.5.0", Level = ResultLevel.Boots, InstallWasVerified = true });
        var lab = new LabStore(t.File("lab.json"));
        Assert.Equal(1, lab.MigrateFrom(reports));
        Assert.Equal(0, lab.MigrateFrom(reports));
        Assert.Equal(LabStatus.PartiallyWorking, lab.Records.Single().Result);
        Assert.Equal(LabCategory.Gameplay, lab.Records.Single().Category);
    }

    [Fact]
    public void Automatic_records_are_not_duplicated()
    {
        using var t = new TempDir();
        var lab = new LabStore(t.File("lab.json"));
        Assert.NotNull(lab.RecordAutomatic(LabCategory.Hardware, LabStatus.Passed, "ok", "hw"));
        Assert.Null(lab.RecordAutomatic(LabCategory.Hardware, LabStatus.Passed, "ok", "hw"));
        Assert.NotNull(lab.RecordAutomatic(LabCategory.Hardware, LabStatus.Failed, "8 GB", "hw"));
        Assert.Equal(2, lab.Records.Count);
    }
}

public class DiagnosticsParsingTests
{
    [Theory]
    [InlineData(0, "Not supported")]
    [InlineData(10, "Tier 1.0")]
    [InlineData(11, "Tier 1.1")]
    [InlineData(12, "Tier 1.2")] // newer than the enum the app ships with; was shown as "12" on the user's RTX 5060
    public void Ray_tracing_tier_is_named_from_the_raw_d3d12_value(int raw, string expected)
        => Assert.Equal(expected, XboxPcX.Core.Hardware.GpuInfo.RaytracingTierName(raw));

    [Fact]
    public void Vram_text_shows_card_memory_only_when_the_driver_reports_more()
    {
        var g = new XboxPcX.Core.Hardware.GpuInfo { DedicatedVideoMemory = 8_268_000_000L }; // what DXGI gave the RTX 5060 (7.7 GB)
        Assert.Equal("7.7 GB", g.VramText);
        g.BoardMemoryBytes = 8151L * 1024 * 1024; // nvidia-smi: 8151 MiB
        Assert.Equal("7.7 GB usable (8.0 GB on the card)", g.VramText);
        g.BoardMemoryBytes = g.DedicatedVideoMemory;
        Assert.Equal("7.7 GB", g.VramText);
    }

    [Fact]
    public void Feature_level_check_asks_for_12_2()
        => Assert.Equal(Vortice.Direct3D.FeatureLevel.Level_12_2, XboxPcX.Core.Hardware.GraphicsDiagnostics.KnownFeatureLevels[0]);

    [Fact]
    public void Parses_proc_meminfo()
    {
        var m = MemoryProbe.ParseProcMeminfo("MemTotal:       32768000 kB\nMemAvailable:   16384000 kB\nCommitLimit:    40000000 kB\nCommitted_AS:   10000000 kB\n");
        Assert.Equal(32768000L * 1024, m.TotalPhysical);
        Assert.Equal(50, m.LoadPercent);
        Assert.Equal(30000000L * 1024, m.CommitHeadroom);
    }

    [Fact]
    public void Cpu_percent_comes_from_two_readings()
    {
        var a = CpuSampler.ParseProcStat("cpu  100 0 100 800 0 0 0 0 0 0")!.Value;
        var b = CpuSampler.ParseProcStat("cpu  150 0 150 900 0 0 0 0 0 0")!.Value;
        Assert.Equal(50.0, CpuSampler.Percent(a, b)!.Value, 3);
        Assert.Null(CpuSampler.Percent(b, a));
    }

    [Fact]
    public void Parses_nvidia_smi_and_keeps_unavailable_fields_empty()
    {
        var (u, t, used, total) = NvidiaSmiSampler.Parse("37, 61, 2048, 8151\n");
        Assert.Equal(37, u); Assert.Equal(61, t); Assert.Equal(2048L << 20, used); Assert.Equal(8151L << 20, total);
        var (u2, t2, _, _) = NvidiaSmiSampler.Parse("[N/A], [N/A], 100, 8151");
        Assert.Null(u2); Assert.Null(t2);
    }

    [Fact]
    public void Csv_export_leaves_unmeasured_values_blank()
    {
        var s = new PerfSample(DateTimeOffset.Parse("2026-12-03T10:00:00Z"), 12.5, 40, 8L << 30, 10L << 30, null, null, null, null, 100L << 30, 200L << 20, 1.5, null, null);
        var csv = SystemMonitor.ToCsv(new[] { s }).Split('\n');
        Assert.StartsWith("time,cpu_percent", csv[0]);
        Assert.EndsWith(",,", csv[1]); // no FPS without the Core
        Assert.Contains(",12.5,", csv[1]);
    }

    [Fact]
    public void Allocation_test_always_leaves_two_gb_free()
    {
        var m = new MemorySnapshot(16L << 30, 3L << 30, 32L << 30, 10L << 30, null, null, 80, "t");
        Assert.Equal(1L << 30, AllocationTest.SafeSize(m, 8L << 30));
        Assert.Equal(0, AllocationTest.SafeSize(m with { AvailablePhysical = 1L << 30 }, 8L << 30));
    }

    [Fact]
    public void Allocation_test_really_allocates()
    {
        var r = AllocationTest.Run(128L << 20);
        if (r.AllocatedBytes == 0) Assert.Contains("Not enough", r.Detail); else Assert.True(r.Succeeded, r.Detail);
    }

    [Fact]
    public void Dead_zone_removes_drift_and_rescales()
    {
        Assert.Equal((0.0, 0.0), ControllerMapping.ApplyDeadZone(5000, 3000, 7849));
        var (x, y) = ControllerMapping.ApplyDeadZone(32767, 0, 7849);
        Assert.Equal(1.0, x, 3); Assert.Equal(0.0, y, 3);
        Assert.Equal(0, new ControllerMapping().Trigger(20));
        Assert.Equal(1.0, new ControllerMapping().Trigger(255), 3);
    }

    [Fact]
    public void Connection_log_records_connects_and_disconnects()
    {
        var log = new ConnectionLog();
        PadSnapshot P(int slot, bool c) => new(slot, c, 0, 0, 0, 0, 0, 0, 0, 0, null);
        Assert.Single(log.Update(new[] { P(0, true), P(1, false) }, DateTimeOffset.Now));
        Assert.Empty(log.Update(new[] { P(0, true) }, DateTimeOffset.Now));
        Assert.Contains("disconnected", log.Update(new[] { P(0, false) }, DateTimeOffset.Now).Single());
    }

    [Fact]
    public void Pe_machine_reader_spots_non_programs()
    {
        using var t = new TempDir();
        File.WriteAllBytes(t.File("a.exe"), CoreFixtures.Pe());
        File.WriteAllText(t.File("b.exe"), "not a program");
        Assert.Equal(CoreComponents.MachineAmd64, CoreComponents.ReadPeMachine(t.File("a.exe"), out _));
        Assert.Equal(0, CoreComponents.ReadPeMachine(t.File("b.exe"), out var why));
        Assert.Contains("MZ", why);
    }
}

/// <summary>These need the real Windows APIs, so they are skipped elsewhere and run on the target laptop.</summary>
public class WindowsIntegrationTests
{
    [WindowsFact]
    public void Memory_probe_reads_commit_and_physical_memory()
    {
        var m = MemoryProbe.Read();
        Assert.True(m.TotalPhysical > 4L << 30);
        Assert.True(m.CommitLimit >= m.TotalPhysical);
        Assert.NotNull(m.CommitHeadroom);
    }

    [WindowsFact]
    public void Dxgi_lists_adapters_with_memory_budgets()
    {
        var r = GraphicsDiagnostics.Collect();
        Assert.NotEmpty(r.Adapters);
        Assert.NotNull(r.Preferred);
        Assert.NotNull(r.Preferred!.LocalBudget);
    }

    [WindowsFact]
    public void Gpu_self_test_runs_real_direct3d12_work()
    {
        var r = GraphicsDiagnostics.SelfTest();
        Assert.True(r.Ok, string.Join("; ", r.Steps.Select(s => $"{s.Name}: {s.Detail}")));
    }

    [WindowsFact]
    public void Wasapi_lists_output_devices_without_errors()
    {
        var r = AudioDiagnostics.Collect();
        Assert.Empty(r.Errors);
    }

    [WindowsFact]
    public void Xinput_reads_four_slots()
    {
        var pads = ControllerDiagnostics.ReadAll();
        Assert.Equal(4, pads.Count);
        Assert.Null(ControllerDiagnostics.LastError);
    }

    [WindowsFact]
    public void Cpu_sampler_measures_on_windows()
    {
        var c = new CpuSampler();
        c.Sample();
        Thread.Sleep(300);
        Assert.InRange(c.Sample() ?? -1, 0, 100);
    }

    [WindowsFact]
    public void Core_dependency_check_runs_against_this_pc()
    {
        var deps = CoreDependencyChecker.Check(new WindowsHardwareProbe().Collect(), CoreDependencyChecker.CurrentHost(Path.GetTempPath()));
        Assert.Contains(deps, d => d.Name == "Direct3D 12 runtime" && d.State == CheckState.Pass);
        Assert.Contains(deps, d => d.Name == "Windows x64" && d.State == CheckState.Pass);
    }
}
