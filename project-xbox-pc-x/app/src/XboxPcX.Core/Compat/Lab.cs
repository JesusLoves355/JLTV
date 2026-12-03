using XboxPcX.Core.Hardware;
using XboxPcX.Core.Infrastructure;
using XboxPcX.Core.XSEmu;
using XboxPcX.Core.Games;

namespace XboxPcX.Core.Compat;

public enum LabCategory
{
    Hardware, Windows, CoreAvailability, CoreInitialization, GameFolderInspection, GameLoading, CpuExecution,
    GraphicsInitialization, ShaderCompilation, AudioInitialization, ControllerInput, MemoryManagement, Gameplay,
}

public enum LabStatus { NotTested, NotAvailable, Blocked, InDevelopment, Passed, Failed, PartiallyWorking }

public static class LabText
{
    public static string Label(this LabStatus s) => s switch
    {
        LabStatus.NotTested => "NOT TESTED",
        LabStatus.NotAvailable => "NOT AVAILABLE",
        LabStatus.Blocked => "BLOCKED",
        LabStatus.InDevelopment => "IN DEVELOPMENT",
        LabStatus.Passed => "PASSED",
        LabStatus.Failed => "FAILED",
        _ => "PARTIALLY WORKING",
    };

    public static string Name(this LabCategory c) => c switch
    {
        LabCategory.Hardware => "Hardware compatibility",
        LabCategory.Windows => "Windows compatibility",
        LabCategory.CoreAvailability => "Core availability",
        LabCategory.CoreInitialization => "Core initialization",
        LabCategory.GameFolderInspection => "Game-folder inspection",
        LabCategory.GameLoading => "Game loading",
        LabCategory.CpuExecution => "CPU execution",
        LabCategory.GraphicsInitialization => "Graphics initialization",
        LabCategory.ShaderCompilation => "Shader compilation",
        LabCategory.AudioInitialization => "Audio initialization",
        LabCategory.ControllerInput => "Controller input",
        LabCategory.MemoryManagement => "Memory management",
        _ => "Gameplay",
    };

    /// <summary>Categories that can only be tested by running the game through a released Core.</summary>
    public static bool NeedsCore(this LabCategory c) => c >= LabCategory.CoreInitialization && c != LabCategory.GameFolderInspection;
    /// <summary>Categories that also need the game files.</summary>
    public static bool NeedsGame(this LabCategory c) => c >= LabCategory.GameFolderInspection;
}

public enum LabSource { Automatic, Manual, Migrated }

public sealed class LabTestRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public DateTimeOffset Time { get; set; } = DateTimeOffset.Now;
    public string GameKey { get; set; } = CompatibilityCatalog.GtaVi.Key;
    public LabCategory Category { get; set; }
    public LabStatus Result { get; set; }
    public LabSource Source { get; set; } = LabSource.Manual;
    public string AppVersion { get; set; } = AppInfo.Version;
    public string? XsemuVersion { get; set; }
    public string? CoreVersion { get; set; }
    public string Hardware { get; set; } = "";
    public string Summary { get; set; } = "";
    public List<string> Errors { get; set; } = new();
    public List<string> Logs { get; set; } = new();
    public string? EvidencePath { get; set; }
    public string? EvidenceSha256 { get; set; }
    public string Notes { get; set; } = "";
    /// <summary>The Core install was checksum-verified when this was tested.</summary>
    public bool CoreVerified { get; set; }
}

public sealed class LabFile
{
    public int Schema { get; set; } = 1;
    public bool MigratedReports { get; set; }
    public List<LabTestRecord> Records { get; set; } = new();
}

public static class AppInfo
{
    public static string Version => typeof(AppInfo).Assembly.GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{v.Build}" : "0.0.0";
}

/// <summary>The GTA VI Compatibility Lab: a chronological record of every test, in 13 categories.</summary>
public sealed class LabStore
{
    private readonly string _path;
    private readonly object _lock = new();
    public LabFile Data { get; }
    public event Action? Changed;

    public LabStore(string path)
    {
        _path = path;
        Data = JsonStore.Load(path, () => new LabFile(), out var note);
        if (note is not null) Log.Warn("Lab", note);
    }

    public IReadOnlyList<LabTestRecord> Records { get { lock (_lock) return Data.Records.OrderByDescending(r => r.Time).ToList(); } }

    /// <summary>Reasons a record can't be accepted. A result that needs the Core needs a verified Core; PASSED gameplay needs evidence.</summary>
    public static IReadOnlyList<string> Validate(LabTestRecord r)
    {
        var e = new List<string>();
        if (r.Time > DateTimeOffset.Now.AddMinutes(5)) e.Add("The test time is in the future.");
        if (r.Source == LabSource.Manual && r.Category is LabCategory.Hardware or LabCategory.Windows or LabCategory.CoreAvailability)
            e.Add($"{r.Category.Name()} is measured by the app; it can't be entered by hand.");
        var tested = r.Result is LabStatus.Passed or LabStatus.Failed or LabStatus.PartiallyWorking;
        if (tested && r.Category.NeedsCore())
        {
            if (string.IsNullOrWhiteSpace(r.CoreVersion)) e.Add("Enter the XSEmu Core version that was tested.");
            if (!r.CoreVerified) e.Add("A Core test result needs a checksum-verified Core install (CORE READY). Third-party runners don't count.");
        }
        if (r.Result == LabStatus.Passed && r.Category == LabCategory.Gameplay)
        {
            if (string.IsNullOrWhiteSpace(r.EvidencePath) || !File.Exists(r.EvidencePath)) e.Add("PASSED gameplay needs evidence: a screenshot or video of the game being played.");
            if (r.Notes.Trim().Length < 20) e.Add("PASSED gameplay needs notes describing what was played (at least 20 characters).");
        }
        if (r.Source == LabSource.Manual && r.Result is LabStatus.NotAvailable or LabStatus.Blocked or LabStatus.InDevelopment)
            e.Add("Record a test outcome (PASSED, FAILED, PARTIALLY WORKING or NOT TESTED); availability is worked out by the app.");
        return e;
    }

    public LabTestRecord Add(LabTestRecord r)
    {
        var errors = Validate(r);
        if (errors.Count > 0) throw new InvalidOperationException(string.Join(" ", errors));
        if (r.EvidencePath is { } ev && File.Exists(ev)) r.EvidenceSha256 = Hashing.Sha256File(ev);
        lock (_lock) { Data.Records.Add(r); JsonStore.Save(_path, Data); }
        Log.Info("Lab", $"{r.Category.Name()}: {r.Result.Label()} ({r.Source}) {r.Summary}");
        Changed?.Invoke();
        return r;
    }

    /// <summary>Automatic measurements replace the previous automatic record of the same category when the result is unchanged, so the history isn't flooded.</summary>
    public LabTestRecord? RecordAutomatic(LabCategory c, LabStatus result, string summary, string hardware, string? xsemu = null, string? core = null, IEnumerable<string>? errors = null)
    {
        lock (_lock)
        {
            var last = Data.Records.Where(r => r.Category == c && r.Source == LabSource.Automatic).MaxBy(r => r.Time);
            if (last is not null && last.Result == result && last.Summary == summary) return null;
        }
        return Add(new LabTestRecord { Category = c, Result = result, Source = LabSource.Automatic, Summary = summary, Hardware = hardware, XsemuVersion = xsemu, CoreVersion = core, Errors = errors?.ToList() ?? new() });
    }

    /// <summary>Moves v0.5 test reports into the Gameplay category once. The old file is left untouched.</summary>
    public int MigrateFrom(TestReportStore old)
    {
        if (Data.MigratedReports) return 0;
        var n = 0;
        lock (_lock)
        {
            foreach (var t in old.Data.Reports)
            {
                Data.Records.Add(new LabTestRecord
                {
                    Id = "report-" + t.Id, Time = t.Date, GameKey = t.GameKey, Category = LabCategory.Gameplay, Source = LabSource.Migrated,
                    Result = t.Level switch { ResultLevel.Playable => LabStatus.Passed, ResultLevel.FailsToStart => LabStatus.Failed, _ => LabStatus.PartiallyWorking },
                    XsemuVersion = t.XsemuVersion, CoreVersion = t.XsemuVersion, CoreVerified = t.InstallWasVerified, Hardware = t.HardwareSummary,
                    Summary = t.LevelText, Notes = t.Notes, EvidencePath = t.EvidencePath, EvidenceSha256 = t.EvidenceSha256, AppVersion = "0.5",
                });
                n++;
            }
            Data.MigratedReports = true;
            JsonStore.Save(_path, Data);
        }
        if (n > 0) { Log.Info("Lab", $"Migrated {n} v0.5 test report(s) into the Gameplay category."); Changed?.Invoke(); }
        return n;
    }
}

public sealed record LabCategoryState(LabCategory Category, LabStatus Status, string Detail, LabTestRecord? Latest, bool Derived);

public sealed class LabSummary
{
    public IReadOnlyList<LabCategoryState> Categories { get; init; } = Array.Empty<LabCategoryState>();
    public bool Playable { get; init; }
    public string Overall { get; init; } = "";
    public string OverallDetail { get; init; } = "";
}

/// <summary>
/// Works out each category's current status. Categories 1-3 come from the app's own measurements; the rest are
/// BLOCKED until the Core is CORE READY, then NOT TESTED until a real test is recorded. PLAYABLE appears only when
/// the latest valid Gameplay record is PASSED with evidence.
/// </summary>
public static class LabEvaluator
{
    public static LabSummary Evaluate(IReadOnlyList<LabTestRecord> records, CoreReadinessReport readiness, HardwareReport? hw, Games.GameReadiness game)
    {
        var valid = records.Where(r => r.Source != LabSource.Manual || LabStore.Validate(r).Count == 0).ToList();
        var list = new List<LabCategoryState>();
        foreach (var c in Enum.GetValues<LabCategory>())
        {
            var latest = valid.Where(r => r.Category == c).MaxBy(r => r.Time);
            list.Add(c switch
            {
                LabCategory.Hardware => Measured(c, latest, hw is null ? "Scan the hardware." : null),
                LabCategory.Windows => Measured(c, latest, hw is null ? "Scan the hardware." : null),
                LabCategory.CoreAvailability => new(c, readiness.Status switch
                {
                    CoreStatus.Ready => LabStatus.Passed,
                    CoreStatus.Installed or CoreStatus.Detected or CoreStatus.Downloading or CoreStatus.Verifying => LabStatus.PartiallyWorking,
                    CoreStatus.NotReleased => LabStatus.InDevelopment,
                    CoreStatus.Incompatible => LabStatus.Failed,
                    _ => LabStatus.NotAvailable,
                }, $"{readiness.Status.Label()}: {readiness.Headline}", latest, true),
                LabCategory.GameFolderInspection => latest is not null ? new(c, latest.Result, latest.Summary, latest, false)
                    : new(c, game == Games.GameReadiness.NotInstalled ? LabStatus.NotAvailable : LabStatus.NotTested,
                        game == Games.GameReadiness.NotInstalled ? "No GTA VI folder in the library." : "Inspect the GTA VI folder in Game Inspection.", null, true),
                _ when !readiness.CanRunGames => new(c, LabStatus.Blocked,
                    readiness.Status == CoreStatus.NotReleased ? "Blocked: no released XSEmu Core can run games yet." : $"Blocked: the Core is {readiness.Status.Label()}, not CORE READY.",
                    latest, true),
                _ when game is Games.GameReadiness.NotInstalled or Games.GameReadiness.UnsupportedFormat or Games.GameReadiness.Incomplete =>
                    new(c, LabStatus.Blocked, $"Blocked: the game folder is {game.Label()}.", latest, true),
                _ => latest is not null ? new(c, latest.Result, latest.Summary, latest, false) : new(c, LabStatus.NotTested, "Ready to test with the Core.", null, true),
            });
        }
        var gameplay = list.Single(s => s.Category == LabCategory.Gameplay);
        var playable = gameplay.Latest is { Result: LabStatus.Passed } g && g.EvidenceSha256 is not null && g.CoreVerified && !gameplay.Derived;
        return new LabSummary
        {
            Categories = list,
            Playable = playable,
            Overall = playable ? "PLAYABLE" : list.Any(s => s.Status == LabStatus.Passed && s.Category.NeedsCore()) ? "PARTIALLY WORKING" : readiness.CanRunGames ? "NOT TESTED" : "NOT SUPPORTED",
            OverallDetail = playable ? $"Gameplay PASSED on {gameplay.Latest!.Time:yyyy-MM-dd} with Core {gameplay.Latest.CoreVersion}, with evidence."
                : readiness.CanRunGames ? "The Core is ready; GTA VI hasn't passed a gameplay test on this PC."
                : "GTA VI can't run through official XSEmu until an XSEmu release contains the Core.",
        };
    }

    private static LabCategoryState Measured(LabCategory c, LabTestRecord? latest, string? missing) =>
        latest is not null ? new(c, latest.Result, latest.Summary, latest, false) : new(c, LabStatus.NotTested, missing ?? "Not measured yet.", null, true);

    /// <summary>The app's own hardware and Windows measurements, as Lab results.</summary>
    public static (LabStatus Status, string Summary) HardwareResult(HardwareProfile p) => p.Tier switch
    {
        ProfileTier.Recommended => (LabStatus.Passed, p.Summary),
        ProfileTier.Minimum => (LabStatus.PartiallyWorking, p.Summary + (p.Limits.Count > 0 ? " " + p.Limits[0] : "")),
        ProfileTier.BelowMinimum => (LabStatus.Failed, p.MinimumReason),
        _ => (LabStatus.NotTested, "Not scanned."),
    };

    public static (LabStatus Status, string Summary) WindowsResult(HardwareReport r) =>
        !r.IsWindows ? (LabStatus.Failed, $"{r.OsName}: the Core is a Windows program.")
        : r.WindowsBuild >= 26100 && r.Is64BitOs ? (LabStatus.Passed, $"{r.OsName} build {r.WindowsBuild} x64")
        : r.WindowsBuild >= 19041 ? (LabStatus.PartiallyWorking, $"Build {r.WindowsBuild}: GPU upload heaps need 26100+.")
        : (LabStatus.Failed, $"Build {r.WindowsBuild?.ToString() ?? "unknown"} is too old.");
}
