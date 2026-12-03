using XboxPcX.Core.Hardware;
using XboxPcX.Core.Infrastructure;

namespace XboxPcX.Core.Games;

public enum GameReadiness { NotInstalled, FolderFound, InspectionRequired, Incomplete, UnsupportedFormat, ReadyForCoreTesting, Tested }

public static class GameReadinessText
{
    public static string Label(this GameReadiness r) => r switch
    {
        GameReadiness.NotInstalled => "NOT INSTALLED",
        GameReadiness.FolderFound => "FOLDER FOUND",
        GameReadiness.InspectionRequired => "INSPECTION REQUIRED",
        GameReadiness.Incomplete => "INCOMPLETE",
        GameReadiness.UnsupportedFormat => "UNSUPPORTED FORMAT",
        GameReadiness.ReadyForCoreTesting => "READY FOR CORE TESTING",
        _ => "TESTED",
    };
}

public sealed class FileFingerprint
{
    public string Path { get; set; } = "";
    public long Size { get; set; }
    public DateTime ModifiedUtc { get; set; }
    /// <summary>SHA-256 for executables and the config only; other files are compared by size and date.</summary>
    public string? Sha256 { get; set; }
}

public sealed class GameInspection
{
    public string GameId { get; set; } = "";
    public string Folder { get; set; } = "";
    public DateTimeOffset InspectedAt { get; set; } = DateTimeOffset.Now;
    public GameReadiness Result { get; set; }
    public int FileCount { get; set; }
    public long TotalBytes { get; set; }
    public List<InspectionCheck> Checks { get; set; } = new();
    public List<FileFingerprint> Baseline { get; set; } = new();
    public List<string> Changes { get; set; } = new();
    public bool Truncated { get; set; }
}

public sealed record InspectionCheck(string Name, CheckState State, string Detail);

public sealed class GameInspectionFile { public Dictionary<string, GameInspection> Items { get; set; } = new(); }

/// <summary>
/// Inspects an unpacked game folder without running, decrypting or changing anything. It reads MicrosoftGame.config,
/// checks that the files it names exist, finds encrypted packages and empty files, and records a baseline (size and
/// date of every file, SHA-256 of executables) to notice later changes.
/// It CAN'T tell whether a folder is a complete copy of the original package (Xbox packages ship no file list that's
/// readable without decryption), whether code would run, or where the files came from.
/// </summary>
public static class GameInspector
{
    public const int MaxFiles = 200_000;
    public static readonly string[] EncryptedExtensions = { ".xvc", ".msixvc", ".xvd" };
    public static readonly string[] HashedExtensions = { ".exe", ".dll", ".config" };

    public const string Limits =
        "What inspection can check: MicrosoftGame.config is readable, the executables and logo it names exist, no encrypted package files, no empty program files, and whether files changed since the last inspection.\n" +
        "What it can't check: that the folder is a complete copy of the original package (Xbox packages carry no readable file list), that the game will run, or where the files came from. Encrypted packages are never decrypted.";

    /// <param name="changedSince">Files changed since the last inspection (from <see cref="GameInspectionStore.QuickChanges"/>).</param>
    public static GameReadiness Status(GameEntry game, GameInspection? last, bool tested, IReadOnlyCollection<string>? changedSince = null)
    {
        if (game.Status == InstallStatus.NotInstalled || game.Folder is null) return GameReadiness.NotInstalled;
        if (!Directory.Exists(game.Folder)) return GameReadiness.NotInstalled;
        if (game.Status == InstallStatus.EncryptedPackage) return GameReadiness.UnsupportedFormat;
        if (last is null || last.Folder != game.Folder) return game.Status == InstallStatus.Installed ? GameReadiness.InspectionRequired : GameReadiness.FolderFound;
        if (last.Result is GameReadiness.Incomplete or GameReadiness.UnsupportedFormat) return last.Result;
        if (changedSince is { Count: > 0 }) return GameReadiness.InspectionRequired;
        return tested ? GameReadiness.Tested : last.Result;
    }

    public static GameInspection Inspect(GameEntry game, GameInspection? previous, bool tested, CancellationToken ct = default)
    {
        var folder = game.Folder ?? throw new InvalidOperationException("The game has no folder.");
        var ins = new GameInspection { GameId = game.Id, Folder = folder };
        var checks = ins.Checks;
        if (!Directory.Exists(folder)) { checks.Add(new("Folder", CheckState.Fail, "The folder no longer exists.")); ins.Result = GameReadiness.NotInstalled; return ins; }
        checks.Add(new("Folder", CheckState.Pass, folder));

        var files = new List<string>();
        try
        {
            foreach (var f in Directory.EnumerateFiles(folder, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }))
            {
                ct.ThrowIfCancellationRequested();
                if (files.Count >= MaxFiles) { ins.Truncated = true; break; }
                files.Add(f);
            }
        }
        catch (IOException ex) { checks.Add(new("Read files", CheckState.Fail, ex.Message)); }

        var encrypted = files.Where(f => EncryptedExtensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase)).ToList();
        var config = GameConfigParser.FindConfig(folder);
        if (config is null)
        {
            checks.Add(new("MicrosoftGame.config", CheckState.Fail, "Not found. An unpacked Xbox game has it at the top of its folder."));
            if (encrypted.Count > 0) checks.Add(new("Package format", CheckState.Fail, $"Encrypted package ({Path.GetFileName(encrypted[0])}). The Core needs an unpacked folder; this app never decrypts."));
            ins.Result = encrypted.Count > 0 ? GameReadiness.UnsupportedFormat : GameReadiness.Incomplete;
            Fingerprint(ins, folder, files, ct);
            return ins;
        }

        GamePackageInfo? info = null;
        try { info = GameConfigParser.Parse(config); checks.Add(new("MicrosoftGame.config", CheckState.Pass, $"{info.IdentityName} {info.Version}, title ID {info.TitleId ?? "none"}")); }
        catch (Exception ex) when (ex is System.Xml.XmlException or IOException or UnauthorizedAccessException)
        { checks.Add(new("MicrosoftGame.config", CheckState.Fail, "Unreadable: " + ex.Message)); }

        var incomplete = info is null;
        if (info is not null)
        {
            if (info.Executables.Count == 0) { checks.Add(new("Executables", CheckState.Fail, "The config names no executable.")); incomplete = true; }
            foreach (var exe in info.Executables)
            {
                var p = GameConfigParser.SafeResolve(folder, exe);
                if (p is null) { checks.Add(new($"Executable {exe}", CheckState.Fail, "Path leaves the game folder; refused.")); incomplete = true; continue; }
                var fi = new FileInfo(p);
                if (!fi.Exists) { checks.Add(new($"Executable {exe}", CheckState.Fail, "Missing.")); incomplete = true; }
                else if (fi.Length == 0) { checks.Add(new($"Executable {exe}", CheckState.Fail, "Empty file.")); incomplete = true; }
                else
                {
                    var machine = XSEmu.CoreComponents.ReadPeMachine(p, out var why);
                    checks.Add(machine == XSEmu.CoreComponents.MachineAmd64
                        ? new($"Executable {exe}", CheckState.Pass, $"{Format(fi.Length)}, x64 program")
                        : new($"Executable {exe}", CheckState.Partial, why ?? "Not an x64 program header; it may be protected or not a program."));
                }
            }
            if (info.LogoRelativePath is { } logo)
            {
                var lp = GameConfigParser.SafeResolve(folder, logo);
                checks.Add(lp is not null && File.Exists(lp) ? new("Logo", CheckState.Pass, logo) : new("Logo", CheckState.Partial, $"{logo} is missing (cosmetic)."));
            }
        }
        if (encrypted.Count > 0) checks.Add(new("Encrypted files", CheckState.Partial, $"{encrypted.Count} encrypted package file(s) next to the unpacked files; they are ignored."));
        var empty = files.Where(f => HashedExtensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase) && SafeLength(f) == 0).Take(5).ToList();
        if (empty.Count > 0) { checks.Add(new("Empty program files", CheckState.Fail, string.Join(", ", empty.Select(Path.GetFileName)))); incomplete = true; }

        Fingerprint(ins, folder, files, ct);
        if (previous is not null && previous.Folder == folder) ins.Changes = Compare(previous.Baseline, ins.Baseline);
        if (ins.Changes.Count > 0) checks.Add(new("Changes since last inspection", CheckState.Partial, $"{ins.Changes.Count}: {string.Join("; ", ins.Changes.Take(3))}"));
        if (ins.Truncated) checks.Add(new("File count", CheckState.Partial, $"Stopped after {MaxFiles} files."));
        try
        {
            var free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))!).AvailableFreeSpace;
            checks.Add(new("Free space on this drive", free >= 50L << 30 ? CheckState.Pass : free >= 10L << 30 ? CheckState.Partial : CheckState.Fail,
                $"{free / 1073741824.0:0} GB free (shader caches and saves need room; 50 GB+ recommended)"));
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { checks.Add(new("Free space on this drive", CheckState.Unknown, ex.Message)); }
        checks.Add(new("Package completeness", CheckState.Unknown, "Can't be checked: Xbox packages ship no file list readable without decryption."));

        ins.Result = incomplete ? GameReadiness.Incomplete : tested ? GameReadiness.Tested : GameReadiness.ReadyForCoreTesting;
        return ins;
    }

    private static void Fingerprint(GameInspection ins, string folder, List<string> files, CancellationToken ct)
    {
        foreach (var f in files)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var fi = new FileInfo(f);
                var fp = new FileFingerprint { Path = Path.GetRelativePath(folder, f), Size = fi.Length, ModifiedUtc = fi.LastWriteTimeUtc };
                if (HashedExtensions.Contains(fi.Extension, StringComparer.OrdinalIgnoreCase) && fi.Length < 4L << 30) fp.Sha256 = Hashing.Sha256File(f);
                ins.Baseline.Add(fp);
                ins.TotalBytes += fi.Length;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        ins.FileCount = ins.Baseline.Count;
    }

    public static List<string> Compare(IReadOnlyList<FileFingerprint> before, IReadOnlyList<FileFingerprint> after)
    {
        var a = before.ToDictionary(f => f.Path, StringComparer.OrdinalIgnoreCase);
        var b = after.ToDictionary(f => f.Path, StringComparer.OrdinalIgnoreCase);
        var changes = new List<string>();
        foreach (var (p, f) in a)
        {
            if (!b.TryGetValue(p, out var g)) changes.Add("removed " + p);
            else if (f.Sha256 is not null && g.Sha256 is not null ? f.Sha256 != g.Sha256 : f.Size != g.Size || f.ModifiedUtc != g.ModifiedUtc) changes.Add("changed " + p);
        }
        changes.AddRange(b.Keys.Where(p => !a.ContainsKey(p)).Select(p => "added " + p));
        return changes;
    }

    private static long SafeLength(string f) { try { return new FileInfo(f).Length; } catch { return -1; } }
    private static string Format(long b) => XSEmu.Format.Bytes(b);
}

/// <summary>Stores the last inspection of each game in data/game-inspections.json.</summary>
public sealed class GameInspectionStore
{
    private readonly string _path;
    private readonly object _lock = new();
    public GameInspectionFile Data { get; }

    public GameInspectionStore(string path)
    {
        _path = path;
        Data = JsonStore.Load(path, () => new GameInspectionFile(), out var note);
        if (note is not null) Log.Warn("Inspect", note);
    }

    public GameInspection? Get(string gameId) { lock (_lock) return Data.Items.TryGetValue(gameId, out var i) ? i : null; }

    public void Save(GameInspection ins)
    {
        lock (_lock) { Data.Items[ins.GameId] = ins; JsonStore.Save(_path, Data); }
        Log.Info("Inspect", $"{ins.GameId}: {ins.Result.Label()} ({ins.FileCount} files)");
    }

    /// <summary>Re-checks sizes and dates against the baseline without hashing; lists what changed.</summary>
    public static List<string> QuickChanges(GameInspection last)
    {
        var now = last.Baseline.Select(f =>
        {
            var full = Path.Combine(last.Folder, f.Path);
            var fi = new FileInfo(full);
            return fi.Exists ? new FileFingerprint { Path = f.Path, Size = fi.Length, ModifiedUtc = fi.LastWriteTimeUtc } : null;
        }).Where(f => f is not null).ToList()!;
        var baseline = last.Baseline.Select(f => new FileFingerprint { Path = f.Path, Size = f.Size, ModifiedUtc = f.ModifiedUtc }).ToList();
        return GameInspector.Compare(baseline, now!).Where(c => !c.StartsWith("added", StringComparison.Ordinal)).ToList();
    }
}
