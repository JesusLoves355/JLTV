using XboxPcX.Core.Games;
using XboxPcX.Core.Hardware;
using XboxPcX.Core.Infrastructure;
using XboxPcX.Core.XSEmu;

namespace XboxPcX.Core.Compat;

public enum CompatStatus { NotTested, NotSupported, InDevelopment, PartiallyWorking, Playable, Verified }

public static class CompatStatusText
{
    public static string Label(this CompatStatus s) => s switch
    {
        CompatStatus.NotTested => "NOT TESTED",
        CompatStatus.NotSupported => "NOT SUPPORTED",
        CompatStatus.InDevelopment => "IN DEVELOPMENT",
        CompatStatus.PartiallyWorking => "PARTIALLY WORKING",
        CompatStatus.Playable => "PLAYABLE",
        CompatStatus.Verified => "VERIFIED",
        _ => s.ToString().ToUpperInvariant(),
    };
}

/// <summary>What the tester observed in one run. Maps to a <see cref="CompatStatus"/>.</summary>
public enum ResultLevel { FailsToStart, Boots, InGameBroken, Playable }

public sealed class TestReport
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public DateTimeOffset Date { get; set; } = DateTimeOffset.Now;
    public string GameKey { get; set; } = "";
    public string GameName { get; set; } = "";
    public string XsemuVersion { get; set; } = "";
    /// <summary>Must be "XSEmu Core". Reports from third-party runners are rejected.</summary>
    public string ExecutionPath { get; set; } = "XSEmu Core";
    public ResultLevel Level { get; set; }
    public bool InstallWasVerified { get; set; }
    public string? EvidencePath { get; set; }
    public string? EvidenceSha256 { get; set; }
    public string HardwareSummary { get; set; } = "";
    public string Notes { get; set; } = "";
    public double? AverageFps { get; set; }

    public CompatStatus Status => Level switch
    {
        ResultLevel.FailsToStart => CompatStatus.NotSupported,
        ResultLevel.Boots or ResultLevel.InGameBroken => CompatStatus.PartiallyWorking,
        ResultLevel.Playable => CompatStatus.Playable,
        _ => CompatStatus.NotTested,
    };
    public string LevelText => Level switch
    {
        ResultLevel.FailsToStart => "Fails to start",
        ResultLevel.Boots => "Boots (logos/menus)",
        ResultLevel.InGameBroken => "In-game, broken",
        ResultLevel.Playable => "Playable",
        _ => Level.ToString(),
    };
}

public sealed class TestReportFile
{
    public List<TestReport> Reports { get; set; } = new();
}

public sealed record TrackedTitle(string Key, string Name, string Publisher, string? TitleId, string Description, string[] NameMatches);

public sealed record KnownIssue(string Title, string Detail, string Source, string Date);

public static class CompatibilityCatalog
{
    public static readonly TrackedTitle GtaVi = new(
        "gta6", "Grand Theft Auto VI", "Rockstar Games", "7952987A",
        "Rockstar's open-world game, released on Xbox Series X|S and PlayStation 5. PROJECT XBOX PC X tracks whether the " +
        "Xbox Series X version can run on Windows through the official XSEmu Core. The title ID shown is the one XSEmu's old " +
        "Core used for this game (from xsemu.org); it is not verified by us.",
        new[] { "Grand Theft Auto VI", "GTA VI", "Grand Theft Auto 6" });

    public static readonly IReadOnlyList<TrackedTitle> TrackedTitles = new[] { GtaVi };

    public static bool Matches(TrackedTitle t, GameEntry g) =>
        (t.TitleId is not null && string.Equals(g.TitleId, t.TitleId, StringComparison.OrdinalIgnoreCase)) ||
        t.NameMatches.Any(n => g.Name.Contains(n, StringComparison.OrdinalIgnoreCase));

    /// <summary>Upstream observations, each with its source. None is our own test.</summary>
    public static readonly IReadOnlyList<KnownIssue> GtaViKnownIssues = new[]
    {
        new KnownIssue("No XSEmu Core in current releases", "XSEmu v0.4.0 removed the bundled Core; the new Core is being rebuilt and has not been released. No official XSEmu release can run a game by itself.", "XSEmu README and v0.4.0 release notes", "2026-12-02"),
        new KnownIssue("World renders unlit", "On the old Core (0.1.0-pre.1), the game reached its world but rendered without lighting.", "xsemu.org/gta-6", "2026-12-03"),
        new KnownIssue("Missing or wrong effects", "Many effects were missing or wrong on the old Core.", "xsemu.org/gta-6", "2026-12-03"),
        new KnownIssue("High memory use", "The game process used more than 11 GB of RAM in upstream testing.", "xsemu.org/gta-6", "2026-12-03"),
        new KnownIssue("Only tested on one GPU upstream", "Upstream results come from a single RTX 3080. No laptop GPU and no RTX 50 card has a published result.", "xsemu.org", "2026-12-03"),
        new KnownIssue("Game files must be legally obtained", "XSEmu needs an unpacked game folder and does not decrypt packages. Unpacking an encrypted Series X package generally requires circumventing its protection, which is illegal in many countries. PROJECT XBOX PC X does not help with this step.", "XSEmu README (Legal)", "2026-12-03"),
    };
}

public sealed class TestReportStore
{
    private readonly string _file;
    public TestReportFile Data { get; }

    public TestReportStore(string file)
    {
        _file = file;
        Data = JsonStore.Load(file, () => new TestReportFile(), out var note);
        if (note is not null) Log.Warn("Reports", note);
    }

    /// <summary>Returns the reasons a report would be rejected; empty when it's acceptable.</summary>
    public static IReadOnlyList<string> Validate(TestReport r)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(r.GameKey)) errors.Add("Choose the game that was tested.");
        if (string.IsNullOrWhiteSpace(r.XsemuVersion)) errors.Add("Enter the XSEmu version that was used.");
        if (!string.Equals(r.ExecutionPath, "XSEmu Core", StringComparison.Ordinal))
            errors.Add("Only runs with the official XSEmu Core are accepted. Third-party runners are not part of this project.");
        if (r.Date > DateTimeOffset.Now.AddMinutes(5)) errors.Add("The test date is in the future.");
        if (r.Level == ResultLevel.Playable)
        {
            if (!r.InstallWasVerified) errors.Add("PLAYABLE needs a run on a checksum-verified XSEmu install.");
            if (string.IsNullOrWhiteSpace(r.EvidencePath) || !File.Exists(r.EvidencePath))
                errors.Add("PLAYABLE needs evidence: attach a screenshot or video of the game running.");
            if (string.IsNullOrWhiteSpace(r.Notes) || r.Notes.Trim().Length < 20)
                errors.Add("PLAYABLE needs notes describing what was played (at least 20 characters).");
        }
        return errors;
    }

    public void Add(TestReport report)
    {
        var errors = Validate(report);
        if (errors.Count > 0) throw new InvalidOperationException(string.Join(" ", errors));
        if (report.EvidencePath is { } ev && File.Exists(ev)) report.EvidenceSha256 = Hashing.Sha256File(ev);
        Data.Reports.Insert(0, report);
        JsonStore.Save(_file, Data);
        Log.Info("Reports", $"Test report added: {report.GameName} on XSEmu {report.XsemuVersion}: {report.LevelText}");
    }

    public void Remove(TestReport report)
    {
        Data.Reports.RemoveAll(r => r.Id == report.Id);
        JsonStore.Save(_file, Data);
    }

    public IReadOnlyList<TestReport> For(string gameKey) =>
        Data.Reports.Where(r => r.GameKey == gameKey).OrderByDescending(r => r.Date).ToList();
}

public sealed record StatusLine(string Area, CompatStatus? Status, string Value, string Detail, CheckState State);

public sealed class GtaCompatibilitySummary
{
    public CompatStatus Overall { get; init; }
    public string OverallReason { get; init; } = "";
    public CompatStatus CoreStatus { get; init; }
    public string CoreReason { get; init; } = "";
    public bool TestedByUs { get; init; }
    public IReadOnlyList<StatusLine> Requirements { get; init; } = Array.Empty<StatusLine>();
    public IReadOnlyList<TestReport> Reports { get; init; } = Array.Empty<TestReport>();
    public TestReport? LatestEvidenceBacked { get; init; }
}

/// <summary>
/// Turns the facts we have (Core availability, our test reports, hardware) into honest statuses.
/// PLAYABLE only comes from an accepted PLAYABLE report; VERIFIED needs two PLAYABLE reports on different days.
/// </summary>
public static class GtaCompatibilityEvaluator
{
    public static GtaCompatibilitySummary Evaluate(CoreAvailability core, IReadOnlyList<TestReport> reports, HardwareReport? hw)
    {
        var accepted = reports.Where(r => TestReportStore.Validate(r).Count == 0).OrderByDescending(r => r.Date).ToList();
        var playable = accepted.Where(r => r.Level == ResultLevel.Playable).ToList();

        var (coreStatus, coreReason) = core switch
        {
            CoreAvailability.Installed => (CompatStatus.NotTested, "An official XSEmu Core is installed and verified. It hasn't been proven to run GTA VI until a test report says so."),
            CoreAvailability.InLatestRelease => (CompatStatus.NotTested, "The latest official release contains the XSEmu Core. Download, verify and install it to test."),
            CoreAvailability.NotReleased => (CompatStatus.InDevelopment, "The new XSEmu Core is being rebuilt and isn't in any release. v0.4.0 is launcher-only, so no official XSEmu release can run games."),
            _ => (CompatStatus.InDevelopment, "Core availability hasn't been checked yet (offline?). Last known: the new Core is in development."),
        };

        CompatStatus overall;
        string reason;
        if (playable.Select(r => r.Date.Date).Distinct().Count() >= 2)
        {
            overall = CompatStatus.Verified;
            reason = $"{playable.Count} evidence-backed PLAYABLE reports on different days.";
        }
        else if (playable.Count > 0)
        {
            overall = CompatStatus.Playable;
            reason = $"One evidence-backed PLAYABLE report ({playable[0].Date.LocalDateTime:yyyy-MM-dd}, XSEmu {playable[0].XsemuVersion}). A second report on another day makes it VERIFIED.";
        }
        else if (accepted.Count > 0)
        {
            var best = accepted.MaxBy(r => (int)r.Level)!;
            overall = best.Status;
            reason = $"Best result so far: {best.LevelText} on XSEmu {best.XsemuVersion} ({best.Date.LocalDateTime:yyyy-MM-dd}).";
        }
        else if (core is CoreAvailability.NotReleased or CoreAvailability.Unknown)
        {
            overall = CompatStatus.NotSupported;
            reason = "No released XSEmu Core can run games, so GTA VI can't run through official XSEmu today. We haven't tested it.";
        }
        else
        {
            overall = CompatStatus.NotTested;
            reason = "An XSEmu Core is available, but GTA VI hasn't been tested on this PC yet.";
        }

        return new GtaCompatibilitySummary
        {
            Overall = overall, OverallReason = reason, CoreStatus = coreStatus, CoreReason = coreReason,
            TestedByUs = accepted.Count > 0, Requirements = Requirements(hw), Reports = accepted, LatestEvidenceBacked = playable.FirstOrDefault(),
        };
    }

    private static IReadOnlyList<StatusLine> Requirements(HardwareReport? hw)
    {
        var lines = new List<StatusLine>();
        var gpu = hw?.PrimaryGpu;
        if (gpu is null || !gpu.D3D12Queried)
            lines.Add(new("Graphics", null, "Unknown", "Direct3D 12 couldn't be queried. XSEmu needs Shader Model 6.6 and mesh shaders.", CheckState.Unknown));
        else
        {
            var ok = gpu.ShaderModelNumber >= 6.6 && gpu.MeshShaderTier >= 1;
            lines.Add(new("Graphics", null, $"DX12 {gpu.MaxFeatureLevel} · SM {gpu.ShaderModel} · mesh tier {gpu.MeshShaderTier}",
                ok ? "Meets XSEmu's graphics requirements (SM 6.6 + mesh shaders). Lighting and effects issues seen upstream are emulator bugs, not hardware." : "Below XSEmu's graphics requirements.",
                ok ? CheckState.Pass : CheckState.Fail));
        }
        if (hw is null || hw.InstalledRamGb <= 0)
            lines.Add(new("Memory", null, "Unknown", "The game used over 11 GB of RAM upstream; the new Core targets 16 GB.", CheckState.Unknown));
        else
            lines.Add(new("Memory", null, $"{hw.InstalledRamGb:0} GB RAM",
                hw.InstalledRamGb >= 15 ? "Above the over-11 GB observed upstream and the 16 GB design target." : "Below the 16 GB design target; GTA VI used over 11 GB upstream.",
                hw.InstalledRamGb >= 15 ? CheckState.Pass : CheckState.Fail));
        if (hw is null)
            lines.Add(new("CPU", null, "Unknown", "Title code runs natively; it expects 7 cores and AVX2 (Zen 2).", CheckState.Unknown));
        else
        {
            var ok = (hw.CpuCores ?? 0) >= 8 && hw.HasAvx2;
            lines.Add(new("CPU", null, $"{hw.CpuName} · {hw.CpuCores?.ToString() ?? "?"} cores · AVX2 {(hw.HasAvx2 ? "yes" : "no")}",
                ok ? "Enough cores for the title's 7 plus the Core's own threads; AVX2 present." : "The title expects 7 cores and AVX2; this CPU falls short on at least one.",
                hw.CpuCores is null ? CheckState.Unknown : ok ? CheckState.Pass : CheckState.Partial));
        }
        if (gpu is null || gpu.DedicatedVideoMemory <= 0)
            lines.Add(new("GPU", null, "Unknown", "The new Core targets an 8 GB NVIDIA card.", CheckState.Unknown));
        else
            lines.Add(new("GPU", null, $"{gpu.Name} · {gpu.VramGb:0.0} GB",
                gpu.VramGb >= 7.5 ? $"Matches the new Core's 8 GB design target{(gpu.Vendor == "NVIDIA" ? "; NVIDIA is the Core's first-priority vendor" : "")}. No upstream result exists for this GPU." : "Below the 8 GB design target.",
                gpu.VramGb >= 7.5 ? CheckState.Pass : CheckState.Partial));
        return lines;
    }
}
