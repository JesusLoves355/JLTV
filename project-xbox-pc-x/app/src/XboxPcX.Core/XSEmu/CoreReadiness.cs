using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using XboxPcX.Core.Downloads;
using XboxPcX.Core.Hardware;
using XboxPcX.Core.Infrastructure;
using XboxPcX.Core.Net;

namespace XboxPcX.Core.XSEmu;

/// <summary>Where the official XSEmu execution Core stands on this PC.</summary>
public enum CoreStatus
{
    /// <summary>No official release contains xsemu-core.exe.</summary>
    NotReleased,
    /// <summary>The latest official release contains the Core (or names a Core asset), and it isn't installed.</summary>
    Detected,
    Downloading,
    Verifying,
    /// <summary>Installed from a verified release, every recorded file present and unchanged, x64 program, dependencies met.</summary>
    Ready,
    /// <summary>Core files installed from a verified release, but a readiness check (dependencies) isn't met yet.</summary>
    Installed,
    /// <summary>The release or the installed Core can't be used by this app or on this PC.</summary>
    Incompatible,
    /// <summary>Installed Core files are missing or changed, or the release check failed with no cached answer.</summary>
    Error,
}

public static class CoreStatusText
{
    public static string Label(this CoreStatus s) => s switch
    {
        CoreStatus.NotReleased => "CORE NOT RELEASED",
        CoreStatus.Detected => "CORE DETECTED",
        CoreStatus.Downloading => "CORE DOWNLOADING",
        CoreStatus.Verifying => "CORE VERIFYING",
        CoreStatus.Ready => "CORE READY",
        CoreStatus.Installed => "CORE INSTALLED",
        CoreStatus.Incompatible => "CORE INCOMPATIBLE",
        _ => "CORE ERROR",
    };

    public static string Meaning(this CoreStatus s) => s switch
    {
        CoreStatus.NotReleased => "No official XSEmu release contains xsemu-core.exe. Games can't run through official XSEmu yet.",
        CoreStatus.Detected => "The latest official release contains the execution Core, and it isn't installed here yet.",
        CoreStatus.Downloading => "The release with the Core is downloading from GitHub.",
        CoreStatus.Verifying => "The download is being checked against GitHub's SHA-256.",
        CoreStatus.Ready => "Installed from a verified release: every file is present and unchanged, xsemu-core.exe is an x64 Windows program, and the dependencies are met.",
        CoreStatus.Installed => "The Core is installed from a verified release, but a dependency isn't met yet (see the checks).",
        CoreStatus.Incompatible => "This release or Core can't be used by this version of the app or on this PC.",
        _ => "Core files are missing or changed, or the release check failed. See the details.",
    };
}

/// <summary>
/// A release version, ordered the way XSEmu's launcher orders them (launcher README, "Versions order by version
/// alone"): 0.1.1-pre.1 is above 0.1.0, and a release is above its own pre-releases.
/// </summary>
public readonly record struct SemVersion(int Major, int Minor, int Patch, string? Pre) : IComparable<SemVersion>
{
    public static bool TryParse(string? text, out SemVersion version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var s = text.Trim();
        if (s.StartsWith('v') || s.StartsWith('V')) s = s[1..];
        var plus = s.IndexOf('+');
        if (plus >= 0) s = s[..plus];
        string? pre = null;
        var dash = s.IndexOf('-');
        if (dash >= 0) { pre = s[(dash + 1)..]; s = s[..dash]; if (pre.Length == 0) return false; }
        var parts = s.Split('.');
        if (parts.Length is < 1 or > 3) return false;
        var nums = new int[3];
        for (var i = 0; i < parts.Length; i++)
            if (!int.TryParse(parts[i], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out nums[i])) return false;
        version = new SemVersion(nums[0], nums[1], nums[2], pre);
        return true;
    }

    public int CompareTo(SemVersion other)
    {
        var c = Major.CompareTo(other.Major);
        if (c == 0) c = Minor.CompareTo(other.Minor);
        if (c == 0) c = Patch.CompareTo(other.Patch);
        if (c != 0) return c;
        if (Pre is null && other.Pre is null) return 0;
        if (Pre is null) return 1;          // a release is above its own pre-releases
        if (other.Pre is null) return -1;
        var a = Pre.Split('.');
        var b = other.Pre.Split('.');
        for (var i = 0; i < Math.Min(a.Length, b.Length); i++)
        {
            var an = int.TryParse(a[i], out var ai);
            var bn = int.TryParse(b[i], out var bi);
            c = an && bn ? ai.CompareTo(bi) : an ? -1 : bn ? 1 : string.CompareOrdinal(a[i], b[i]);
            if (c != 0) return c;
        }
        return a.Length.CompareTo(b.Length);
    }

    public static bool operator >(SemVersion a, SemVersion b) => a.CompareTo(b) > 0;
    public static bool operator <(SemVersion a, SemVersion b) => a.CompareTo(b) < 0;
    public override string ToString() => $"{Major}.{Minor}.{Patch}{(Pre is null ? "" : "-" + Pre)}";
}

public enum ReleaseKind { Unknown, LauncherOnly, ContainsCore, Incompatible }

/// <summary>What one official release contains, and how sure we are.</summary>
public sealed record ReleaseAnalysis(
    string Tag,
    SemVersion? Version,
    ReleaseKind Kind,
    /// <summary>True when the zip's file list was read and xsemu-core.exe was (or wasn't) in it.</summary>
    bool Confirmed,
    string Evidence,
    IReadOnlyList<string> CoreEntries,
    IReadOnlyList<string> Notes,
    bool ChecksumsPublished)
{
    public string KindText => Kind switch
    {
        ReleaseKind.LauncherOnly => "Launcher only: games still can't run",
        ReleaseKind.ContainsCore => Confirmed ? "Contains the XSEmu Core (xsemu-core.exe found in the zip)" : "Names a Core asset (not confirmed until its file list is read)",
        ReleaseKind.Incompatible => "Incompatible with this app",
        _ => "Unknown",
    };
}

/// <summary>
/// Decides whether a release contains the execution Core. Only the file list of a release zip can confirm it:
/// xsemu-core.exe inside (docs/core/ARCHITECTURE.md: the Core is its own process, xsemu-core.exe). A "core" entry in
/// xsemu-manifest.json is NOT evidence: XSEmu's launcher README says such an entry comes from older releases (the
/// legacy Core, removed 2026-12-02) and is ignored.
/// </summary>
public static class ReleaseClassifier
{
    /// <summary>The xsemu-manifest.json schema this app understands.</summary>
    public const int SupportedManifestSchema = 1;
    public const string CoreExeName = XsemuInstallManager.CoreExeName;

    public static bool IsCoreEntry(string zipEntry)
    {
        var name = zipEntry.Replace('\\', '/');
        var file = name[(name.LastIndexOf('/') + 1)..];
        return file.Equals(CoreExeName, StringComparison.OrdinalIgnoreCase);
    }

    /// <param name="zipListings">File lists of the release's zip assets, keyed by asset name, where they could be read.</param>
    public static ReleaseAnalysis Classify(GitHubRelease release, XsemuManifest? manifest, IReadOnlyDictionary<string, IReadOnlyList<string>>? zipListings)
    {
        SemVersion? version = SemVersion.TryParse(release.Tag, out var v) ? v : null;
        var notes = new List<string>();
        var zips = release.Assets.Where(a => a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)).ToList();
        var checksums = zips.Count > 0 && zips.All(a => a.Sha256 is not null);
        if (!checksums) notes.Add("Not every zip asset has a SHA-256 published by GitHub, so those can't be downloaded.");
        if (version is null) notes.Add($"The tag \"{release.Tag}\" isn't a version number; it can't be ordered against other releases.");

        if (manifest is not null)
        {
            if (manifest.HasCoreEntry) notes.Add("The manifest has a \"core\" entry. XSEmu's launcher ignores it (it belongs to the removed legacy Core), so it isn't counted as the new Core.");
            if (manifest.Schema > SupportedManifestSchema)
            {
                notes.Insert(0, $"xsemu-manifest.json uses schema {manifest.Schema}; this app understands schema {SupportedManifestSchema}. Update PROJECT XBOX PC X before using this release.");
                return new(release.Tag, version, ReleaseKind.Incompatible, true, $"Manifest schema {manifest.Schema}", Array.Empty<string>(), notes, checksums);
            }
        }

        if (zipListings is { Count: > 0 })
        {
            var entries = zipListings.SelectMany(kv => kv.Value.Where(IsCoreEntry).Select(e => $"{kv.Key}: {e}")).ToList();
            if (entries.Count > 0)
                return new(release.Tag, version, ReleaseKind.ContainsCore, true, "xsemu-core.exe is in the release zip's file list.", entries, notes, checksums);
            var read = string.Join(", ", zipListings.Keys);
            if (zips.All(z => zipListings.ContainsKey(z.Name)))
                return new(release.Tag, version, ReleaseKind.LauncherOnly, true, $"File list read ({read}): no xsemu-core.exe.", Array.Empty<string>(), notes, checksums);
            notes.Add($"Only some zip file lists could be read ({read}).");
        }

        var coreAsset = release.Assets.FirstOrDefault(a => a.Name.Contains("core", StringComparison.OrdinalIgnoreCase) && !a.Name.Equals(XsemuGitHubClient.ManifestAsset, StringComparison.OrdinalIgnoreCase));
        if (coreAsset is not null)
            return new(release.Tag, version, ReleaseKind.ContainsCore, false, $"The release has an asset named {coreAsset.Name}.", Array.Empty<string>(), notes, checksums);

        if (manifest is not null)
            return new(release.Tag, version, ReleaseKind.LauncherOnly, false, "The manifest lists only the launcher; the zip's file list wasn't read.", Array.Empty<string>(), notes, checksums);
        return new(release.Tag, version, ReleaseKind.Unknown, false, "Neither the manifest nor the zip's file list could be read.", Array.Empty<string>(), notes, checksums);
    }
}

/// <summary>
/// Reads a remote zip's file list without downloading it: HTTP Range requests for the end-of-central-directory
/// record and the central directory. Uses the same host allowlist as every other request.
/// </summary>
public static class RemoteZipLister
{
    private const uint EocdSig = 0x06054b50, Zip64LocatorSig = 0x07064b50, Zip64EocdSig = 0x06064b50, CentralSig = 0x02014b50;
    private const int MaxCentralDirectory = 8 * 1024 * 1024;

    public static async Task<IReadOnlyList<string>> ListAsync(SafeHttp http, Uri url, long size, CancellationToken ct)
    {
        if (size < 22) throw new InvalidDataException("Too small to be a zip.");
        var tailLength = (int)Math.Min(size, 65_557 + 20);
        var tailStart = size - tailLength;
        var tail = await RangeAsync(http, url, tailStart, size - 1, ct);
        var eocd = -1;
        for (var i = tail.Length - 22; i >= 0; i--)
            if (BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(i)) == EocdSig) { eocd = i; break; }
        if (eocd < 0) throw new InvalidDataException("No end-of-central-directory record: not a zip.");
        long cdSize = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(eocd + 12));
        long cdOffset = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(eocd + 16));
        if (cdOffset == 0xFFFFFFFF || cdSize == 0xFFFFFFFF)
        {
            var loc = eocd - 20;
            if (loc < 0 || BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(loc)) != Zip64LocatorSig) throw new InvalidDataException("Zip64 locator missing.");
            var z64Offset = (long)BinaryPrimitives.ReadUInt64LittleEndian(tail.AsSpan(loc + 8));
            var z64 = z64Offset >= tailStart ? tail.AsSpan((int)(z64Offset - tailStart)).ToArray() : await RangeAsync(http, url, z64Offset, z64Offset + 55, ct);
            if (BinaryPrimitives.ReadUInt32LittleEndian(z64) != Zip64EocdSig) throw new InvalidDataException("Zip64 record missing.");
            cdSize = (long)BinaryPrimitives.ReadUInt64LittleEndian(z64.AsSpan(40));
            cdOffset = (long)BinaryPrimitives.ReadUInt64LittleEndian(z64.AsSpan(48));
        }
        if (cdSize > MaxCentralDirectory || cdOffset + cdSize > size) throw new InvalidDataException("Central directory size is implausible.");
        var cd = cdOffset >= tailStart ? tail.AsSpan((int)(cdOffset - tailStart), (int)cdSize).ToArray() : await RangeAsync(http, url, cdOffset, cdOffset + cdSize - 1, ct);
        return ParseCentralDirectory(cd);
    }

    public static IReadOnlyList<string> ParseCentralDirectory(ReadOnlySpan<byte> cd)
    {
        var names = new List<string>();
        var p = 0;
        while (p + 46 <= cd.Length && BinaryPrimitives.ReadUInt32LittleEndian(cd[p..]) == CentralSig)
        {
            var flags = BinaryPrimitives.ReadUInt16LittleEndian(cd[(p + 8)..]);
            int nameLen = BinaryPrimitives.ReadUInt16LittleEndian(cd[(p + 28)..]);
            int extraLen = BinaryPrimitives.ReadUInt16LittleEndian(cd[(p + 30)..]);
            int commentLen = BinaryPrimitives.ReadUInt16LittleEndian(cd[(p + 32)..]);
            if (p + 46 + nameLen > cd.Length) break;
            var raw = cd.Slice(p + 46, nameLen);
            names.Add((flags & 0x800) != 0 ? Encoding.UTF8.GetString(raw) : Encoding.Latin1.GetString(raw));
            p += 46 + nameLen + extraLen + commentLen;
        }
        return names;
    }

    private static async Task<byte[]> RangeAsync(SafeHttp http, Uri url, long from, long to, CancellationToken ct)
    {
        using var response = await http.SendAsync(u =>
        {
            var r = SafeHttp.Get(u, "application/octet-stream");
            r.Headers.Range = new RangeHeaderValue(from, to);
            return r;
        }, url, ct, HttpCompletionOption.ResponseContentRead);
        if (response.StatusCode != HttpStatusCode.PartialContent)
            throw new InvalidDataException($"The server didn't honour the range request (HTTP {(int)response.StatusCode}).");
        var bytes = await response.Content.ReadAsByteArrayAsync(ct);
        if (bytes.Length != to - from + 1) throw new InvalidDataException("Short range response.");
        return bytes;
    }
}

/// <summary>The state of the Core files in one install.</summary>
public sealed record CoreComponentReport(
    bool Present,
    bool Recorded,
    bool IsX64Program,
    bool IntegrityOk,
    string? CoreExe,
    IReadOnlyList<string> Missing,
    IReadOnlyList<string> Problems)
{
    public bool Complete => Present && Recorded && IsX64Program && IntegrityOk && Missing.Count == 0;
}

/// <summary>
/// Checks an install's Core files without running anything: xsemu-core.exe must be present, recorded at install
/// from a verified zip, a 64-bit x86 Windows program (PE header), and every file recorded at install must still be
/// there with the same SHA-256. "Complete" means complete relative to the verified release that was installed:
/// XSEmu publishes no list of the Core's required files beyond xsemu-core.exe.
/// </summary>
public static class CoreComponents
{
    public const ushort MachineAmd64 = 0x8664;

    public static CoreComponentReport Check(XsemuInstall install)
    {
        var problems = new List<string>();
        var missing = new List<string>();
        if (install.CoreExe is null)
            return new(false, false, false, false, null, missing, new[] { "xsemu-core.exe is not in this install." });
        var x64 = ReadPeMachine(install.CoreExe, out var why) == MachineAmd64;
        if (!x64) problems.Add(why ?? "xsemu-core.exe is not a 64-bit x86 Windows program.");
        var recorded = install.Record is not null &&
                       install.Record.Files.Keys.Any(k => Path.GetFileName(k).Equals(XsemuInstallManager.CoreExeName, StringComparison.OrdinalIgnoreCase));
        if (!recorded) problems.Add("xsemu-core.exe wasn't installed from a checksum-verified release by this app, so it isn't trusted.");
        var integrityOk = true;
        if (install.Record is not null)
        {
            var integrity = XsemuInstallManager.VerifyIntegrity(install);
            foreach (var p in integrity.Problems)
            {
                if (p.StartsWith("missing:", StringComparison.Ordinal)) missing.Add(p["missing:".Length..].Trim());
                else { integrityOk = false; problems.Add(p); }
            }
        }
        return new(true, recorded, x64, integrityOk, install.CoreExe, missing, problems);
    }

    /// <summary>Reads the PE header's machine field. Returns 0 when the file isn't a PE image.</summary>
    public static ushort ReadPeMachine(string path, out string? problem)
    {
        problem = null;
        try
        {
            using var fs = File.OpenRead(path);
            Span<byte> head = stackalloc byte[64];
            if (fs.Read(head) < 64 || head[0] != 'M' || head[1] != 'Z') { problem = "xsemu-core.exe has no MZ header: not a Windows program."; return 0; }
            var peOffset = BinaryPrimitives.ReadInt32LittleEndian(head[0x3C..]);
            if (peOffset <= 0 || peOffset > fs.Length - 6) { problem = "xsemu-core.exe has a bad PE offset."; return 0; }
            fs.Position = peOffset;
            Span<byte> pe = stackalloc byte[6];
            if (fs.Read(pe) < 6 || pe[0] != 'P' || pe[1] != 'E' || pe[2] != 0 || pe[3] != 0) { problem = "xsemu-core.exe has no PE signature."; return 0; }
            var machine = BinaryPrimitives.ReadUInt16LittleEndian(pe[4..]);
            if (machine != MachineAmd64) problem = $"xsemu-core.exe is built for machine 0x{machine:X4}, not x64 (0x8664).";
            return machine;
        }
        catch (Exception ex) { problem = "Couldn't read xsemu-core.exe: " + ex.Message; return 0; }
    }
}

public enum InstallEventKind { ReleaseNoticed, CoreDetected, Downloaded, Installed, Uninstalled, IntegrityChecked, DependencyCheck, InitDiagnostic, Error }

public sealed class InstallEvent
{
    public DateTimeOffset Time { get; set; } = DateTimeOffset.Now;
    public InstallEventKind Kind { get; set; }
    public string? Tag { get; set; }
    public bool Ok { get; set; } = true;
    public string Detail { get; set; } = "";
}

public sealed class InstallHistoryFile { public List<InstallEvent> Items { get; set; } = new(); }

/// <summary>Append-only history of XSEmu release and install events (newest first), kept in data/install-history.json.</summary>
public sealed class InstallHistory
{
    public const int Max = 500;
    private readonly string _path;
    private readonly object _lock = new();
    public InstallHistoryFile State { get; }
    public event Action? Changed;

    public InstallHistory(string path)
    {
        _path = path;
        State = JsonStore.Load(path, () => new InstallHistoryFile(), out var note);
        if (note is not null) Log.Warn("XSEmu", note);
    }

    public IReadOnlyList<InstallEvent> Items { get { lock (_lock) return State.Items.ToList(); } }

    public InstallEvent Add(InstallEventKind kind, string? tag, string detail, bool ok = true)
    {
        var e = new InstallEvent { Kind = kind, Tag = tag, Detail = detail, Ok = ok };
        lock (_lock)
        {
            State.Items.Insert(0, e);
            if (State.Items.Count > Max) State.Items.RemoveRange(Max, State.Items.Count - Max);
            JsonStore.Save(_path, State);
        }
        Log.Write(ok ? LogLevel.Info : LogLevel.Warning, "XSEmu", $"{kind}{(tag is null ? "" : " " + tag)}: {detail}");
        Changed?.Invoke();
        return e;
    }

    public InstallEvent? Last(InstallEventKind kind) { lock (_lock) return State.Items.FirstOrDefault(e => e.Kind == kind); }
}

public sealed record ReadinessStep(string Name, CheckState State, string Detail);

public sealed class CoreReadinessInput
{
    public ReleaseAnalysis? Latest { get; init; }
    public bool HaveReleaseData { get; init; }
    public string? CheckError { get; init; }
    public DateTimeOffset? LastChecked { get; init; }
    public IReadOnlyList<XsemuInstall> Installs { get; init; } = Array.Empty<XsemuInstall>();
    public IReadOnlyList<DownloadRecord> Downloads { get; init; } = Array.Empty<DownloadRecord>();
    /// <summary>Results of the Core dependency check; null when it hasn't run.</summary>
    public IReadOnlyList<DependencyResult>? Dependencies { get; init; }
    /// <summary>The last Core initialization diagnostic (it runs the Core, so only on request).</summary>
    public InstallEvent? LastInitDiagnostic { get; init; }
}

public sealed class CoreReadinessReport
{
    public CoreStatus Status { get; init; }
    public string Headline { get; init; } = "";
    public string Detail { get; init; } = "";
    public IReadOnlyList<ReadinessStep> Steps { get; init; } = Array.Empty<ReadinessStep>();
    public XsemuInstall? CoreInstall { get; init; }
    public CoreComponentReport? Components { get; init; }
    public ReleaseAnalysis? Latest { get; init; }
    public bool CanRunGames => Status == CoreStatus.Ready;

    /// <summary>The coarse availability the GTA VI evaluator uses.</summary>
    public CoreAvailability Availability => Status switch
    {
        CoreStatus.Ready or CoreStatus.Installed => CoreAvailability.Installed,
        CoreStatus.Detected or CoreStatus.Downloading or CoreStatus.Verifying => CoreAvailability.InLatestRelease,
        CoreStatus.Error when CoreInstall is not null => CoreAvailability.Installed,
        _ when Latest is null => CoreAvailability.Unknown,
        _ => CoreAvailability.NotReleased,
    };
}

/// <summary>Combines release data, downloads, installs and dependency checks into one Core status. Never says READY for a launcher.</summary>
public static class CoreReadinessEvaluator
{
    public static CoreReadinessReport Evaluate(CoreReadinessInput input)
    {
        var steps = new List<ReadinessStep>();
        var latest = input.Latest;

        steps.Add(new("Official release check",
            input.HaveReleaseData ? CheckState.Pass : input.CheckError is not null ? CheckState.Fail : CheckState.Unknown,
            input.HaveReleaseData
                ? $"Checked GitHub {(input.LastChecked is { } t ? t.ToString("yyyy-MM-dd HH:mm") : "")}{(input.CheckError is not null ? " (cached; latest check failed: " + input.CheckError + ")" : "")}"
                : input.CheckError ?? "Not checked yet."));
        steps.Add(new("Latest release contains the Core",
            latest is null ? CheckState.Unknown : latest.Kind switch
            {
                ReleaseKind.ContainsCore => latest.Confirmed ? CheckState.Pass : CheckState.Partial,
                ReleaseKind.LauncherOnly => CheckState.Fail,
                ReleaseKind.Incompatible => CheckState.Fail,
                _ => CheckState.Unknown,
            },
            latest is null ? "No release data." : $"{latest.Tag}: {latest.KindText}. {latest.Evidence}"));
        steps.Add(new("Official checksums published", latest is null ? CheckState.Unknown : latest.ChecksumsPublished ? CheckState.Pass : CheckState.Fail,
            latest is null ? "No release data." : latest.ChecksumsPublished ? "GitHub publishes a SHA-256 for every zip asset." : "A zip asset has no GitHub SHA-256; it won't be downloaded."));

        var coreInstalls = input.Installs.Where(i => i.CoreExe is not null).ToList();
        var trusted = coreInstalls.FirstOrDefault(i => i.Verified);
        var untrusted = coreInstalls.Where(i => !i.Verified).ToList();
        var activeDownload = input.Downloads.FirstOrDefault(d => d.State is DownloadState.Queued or DownloadState.Downloading or DownloadState.Verifying
                                                                && latest is { Kind: ReleaseKind.ContainsCore } && string.Equals(d.Tag, latest.Tag, StringComparison.OrdinalIgnoreCase));
        var verifiedDownload = input.Downloads.FirstOrDefault(d => d.State == DownloadState.Completed && latest is { Kind: ReleaseKind.ContainsCore }
                                                                  && string.Equals(d.Tag, latest.Tag, StringComparison.OrdinalIgnoreCase));

        steps.Add(new("Downloaded and verified",
            activeDownload is not null ? CheckState.Partial : verifiedDownload is not null || trusted is not null ? CheckState.Pass : CheckState.Unknown,
            activeDownload is not null ? $"{activeDownload.FileName}: {activeDownload.State} ({activeDownload.Progress:P0})"
            : verifiedDownload is not null ? $"{verifiedDownload.FileName} ({verifiedDownload.Tag}): SHA-256 matches GitHub."
            : trusted is not null ? $"Installed from {trusted.Label}, verified at install." : "Nothing downloaded with the Core yet."));

        CoreComponentReport? comp = trusted is null ? null : CoreComponents.Check(trusted);
        steps.Add(new("Core installed from a verified release",
            trusted is not null ? CheckState.Pass : untrusted.Count > 0 ? CheckState.Fail : CheckState.Unknown,
            trusted is not null ? $"{trusted.Label}: {trusted.CoreExe}"
            : untrusted.Count > 0 ? $"xsemu-core.exe found in {untrusted[0].Folder}, but not from a verified install; it is ignored."
            : "No xsemu-core.exe installed."));
        steps.Add(new("Core files complete and unchanged",
            comp is null ? CheckState.Unknown : comp.Missing.Count == 0 && comp.IntegrityOk ? CheckState.Pass : CheckState.Fail,
            comp is null ? "No Core installed." : comp.Missing.Count == 0 && comp.IntegrityOk ? "Every file recorded at install is present with the same SHA-256."
            : string.Join("; ", comp.Missing.Select(m => "missing " + m).Concat(comp.Problems).Take(5))));
        steps.Add(new("xsemu-core.exe is an x64 Windows program",
            comp is null ? CheckState.Unknown : comp.IsX64Program ? CheckState.Pass : CheckState.Fail,
            comp is null ? "No Core installed." : comp.IsX64Program ? "PE header: machine x64 (0x8664)." : comp.Problems.FirstOrDefault() ?? "Not x64."));

        var deps = input.Dependencies;
        var depFails = deps?.Where(d => d.Required && d.State == CheckState.Fail).ToList() ?? new List<DependencyResult>();
        steps.Add(new("Core dependencies",
            deps is null ? CheckState.Unknown : depFails.Count > 0 ? CheckState.Fail : deps.Any(d => d.State is CheckState.Partial or CheckState.Unknown) ? CheckState.Partial : CheckState.Pass,
            deps is null ? "Not checked yet." : depFails.Count > 0 ? "Missing: " + string.Join(", ", depFails.Select(d => d.Name)) : $"{deps.Count(d => d.State == CheckState.Pass)} of {deps.Count} met."));
        var init = input.LastInitDiagnostic;
        steps.Add(new("Core initialization diagnostic",
            init is null ? CheckState.Unknown : init.Ok ? CheckState.Pass : CheckState.Fail,
            init is null ? "Not run. It starts xsemu-core.exe, so it runs only when you ask, after the Core is installed." : $"{init.Time:yyyy-MM-dd HH:mm}: {init.Detail}"));

        CoreStatus status;
        string headline, detail;
        if (trusted is not null && comp is not null)
        {
            if (!comp.IsX64Program)
            { status = CoreStatus.Incompatible; headline = "The installed Core isn't an x64 Windows program"; detail = comp.Problems.FirstOrDefault() ?? ""; }
            else if (comp.Missing.Count > 0 || !comp.IntegrityOk)
            { status = CoreStatus.Error; headline = "Core files are missing or changed"; detail = "Reinstall the release from Downloads. " + string.Join("; ", comp.Missing.Select(m => "missing " + m).Concat(comp.Problems).Take(4)); }
            else if (deps is null)
            { status = CoreStatus.Installed; headline = $"Core installed ({trusted.Label}); dependency check pending"; detail = "Run the dependency check on the Core page."; }
            else if (depFails.Count > 0)
            { status = CoreStatus.Installed; headline = $"Core installed ({trusted.Label}), but a dependency is missing"; detail = string.Join("; ", depFails.Select(d => $"{d.Name}: {d.Detail}")); }
            else
            { status = CoreStatus.Ready; headline = $"Core ready ({trusted.Label})"; detail = "Installed from a verified release, complete, x64, dependencies met. A game still needs a real test before it counts as working."; }
        }
        else if (activeDownload is not null)
        {
            status = activeDownload.State == DownloadState.Verifying ? CoreStatus.Verifying : CoreStatus.Downloading;
            headline = $"{(status == CoreStatus.Verifying ? "Verifying" : "Downloading")} {activeDownload.FileName} ({activeDownload.Tag})";
            detail = status == CoreStatus.Verifying ? "Checking the file against GitHub's SHA-256." : $"{activeDownload.Progress:P0} downloaded.";
        }
        else if (latest is { Kind: ReleaseKind.Incompatible })
        { status = CoreStatus.Incompatible; headline = $"{latest.Tag} is incompatible with this app"; detail = latest.Notes.FirstOrDefault() ?? latest.Evidence; }
        else if (latest is { Kind: ReleaseKind.ContainsCore })
        {
            status = CoreStatus.Detected;
            headline = latest.Confirmed ? $"{latest.Tag} contains the XSEmu Core" : $"{latest.Tag} may contain the XSEmu Core (unconfirmed)";
            detail = verifiedDownload is not null ? "Downloaded and verified. Install it from Downloads." : "Download it from Downloads; it's checked against GitHub's SHA-256 first.";
        }
        else if (!input.HaveReleaseData && input.CheckError is not null)
        { status = CoreStatus.Error; headline = "Couldn't check XSEmu releases"; detail = input.CheckError; }
        else
        {
            status = CoreStatus.NotReleased;
            headline = "The XSEmu Core isn't released";
            detail = latest is null ? "Releases haven't been checked yet." : $"Latest official release {latest.Tag}: {latest.KindText}.";
        }
        if (untrusted.Count > 0 && trusted is null) detail += " An unverified xsemu-core.exe was found and is ignored.";

        return new CoreReadinessReport { Status = status, Headline = headline, Detail = detail.Trim(), Steps = steps, CoreInstall = trusted, Components = comp, Latest = latest };
    }
}
