using System.IO.Compression;
using XboxPcX.Core.Infrastructure;

namespace XboxPcX.Core.XSEmu;

public sealed class InstallRecord
{
    public string Tag { get; set; } = "";
    public string ZipSha256 { get; set; } = "";
    public DateTimeOffset InstalledAt { get; set; }
    /// <summary>SHA-256 of every .exe and .dll at install time, keyed by relative path.</summary>
    public Dictionary<string, string> Files { get; set; } = new();
}

public sealed class XsemuInstall
{
    public required string Folder { get; init; }
    public string? Tag { get; init; }
    public string? LauncherExe { get; init; }
    public string? CoreExe { get; init; }
    public string? VcRedist { get; init; }
    public InstallRecord? Record { get; init; }
    public bool Verified => Record is not null;
    public bool HasCore => CoreExe is not null;
    public string Label => Tag ?? Path.GetFileName(Folder);
}

public sealed record IntegrityResult(bool Ok, IReadOnlyList<string> Problems);

/// <summary>
/// Detects and installs XSEmu builds. Installing only unpacks a zip whose SHA-256 was already verified; it never runs
/// anything. Each install gets a record of its executables' hashes so they can be re-checked before any launch.
/// </summary>
public sealed class XsemuInstallManager
{
    public const string RecordFile = ".pxpcx-install.json";
    public const string LauncherExeName = "XSEmuLauncher.exe";
    public const string CoreExeName = "xsemu-core.exe";

    private readonly Func<string> _root;
    public XsemuInstallManager(Func<string> installRoot) => _root = installRoot;
    public string Root => _root();

    public IReadOnlyList<XsemuInstall> Detect()
    {
        var list = new List<XsemuInstall>();
        if (!Directory.Exists(Root)) return list;
        foreach (var dir in Directory.EnumerateDirectories(Root))
        {
            var install = Inspect(dir);
            if (install.LauncherExe is not null || install.CoreExe is not null) list.Add(install);
        }
        return list.OrderByDescending(i => i.Record?.InstalledAt ?? DateTimeOffset.MinValue).ToList();
    }

    public static XsemuInstall Inspect(string folder)
    {
        InstallRecord? record = null;
        var recordPath = Path.Combine(folder, RecordFile);
        if (File.Exists(recordPath))
            record = JsonStore.Load<InstallRecord>(recordPath, () => null!);
        string? Find(string name) =>
            Directory.EnumerateFiles(folder, name, new EnumerationOptions { RecurseSubdirectories = true, MatchCasing = MatchCasing.CaseInsensitive, MaxRecursionDepth = 5 })
                .FirstOrDefault();
        return new XsemuInstall
        {
            Folder = folder,
            Tag = record?.Tag,
            LauncherExe = Find(LauncherExeName),
            CoreExe = Find(CoreExeName),
            VcRedist = Find("vc_redist.x64.exe"),
            Record = record,
        };
    }

    /// <summary>Lists what a verified zip would install, without unpacking it.</summary>
    public static (bool HasLauncher, bool HasCore, IReadOnlyList<string> Unsafe) PreviewZip(string zipPath)
    {
        using var archive = ZipFile.OpenRead(zipPath);
        var names = archive.Entries.Select(e => Path.GetFileName(e.FullName)).ToList();
        return (names.Contains(LauncherExeName, StringComparer.OrdinalIgnoreCase),
                names.Contains(CoreExeName, StringComparer.OrdinalIgnoreCase),
                ZipSafety.UnsafeEntries(archive));
    }

    public XsemuInstall InstallFromZip(string zipPath, string tag, string expectedSha256)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(tag, "^[A-Za-z0-9_.+-]+$")) throw new ArgumentException("Bad tag name.");
        var expected = Hashing.NormalizeSha256(expectedSha256) ?? throw new ArgumentException("Expected SHA-256 is missing or malformed.");
        var actual = Hashing.Sha256File(zipPath);
        if (actual != expected)
            throw new InvalidDataException($"SHA-256 mismatch: file {actual}, expected {expected}. Not installed.");

        using var archive = ZipFile.OpenRead(zipPath);
        var bad = ZipSafety.UnsafeEntries(archive);
        if (bad.Count > 0) throw new InvalidDataException("Zip has unsafe entry names: " + string.Join(", ", bad.Take(5)));

        var target = Path.Combine(Root, tag);
        if (Directory.Exists(target)) throw new IOException($"{tag} is already installed at {target}. Remove it first.");
        Directory.CreateDirectory(Root);
        var staging = Path.Combine(Root, $".staging-{tag}-{Guid.NewGuid():N}");
        try
        {
            var fullStaging = Path.GetFullPath(staging) + Path.DirectorySeparatorChar;
            foreach (var entry in archive.Entries)
            {
                var dest = Path.GetFullPath(Path.Combine(staging, entry.FullName.Replace('\\', '/')));
                if (!dest.StartsWith(fullStaging, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Zip entry escapes the folder: " + entry.FullName);
                if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\')) { Directory.CreateDirectory(dest); continue; }
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                entry.ExtractToFile(dest, overwrite: false);
            }
            var record = new InstallRecord { Tag = tag, ZipSha256 = actual, InstalledAt = DateTimeOffset.Now, Files = HashBinaries(staging) };
            JsonStore.Save(Path.Combine(staging, RecordFile), record);
            Directory.Move(staging, target);
        }
        catch
        {
            try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); } catch { }
            throw;
        }
        Log.Info("XSEmu", $"Installed {tag} to {target} (zip {actual[..12]}…). Nothing was executed.");
        return Inspect(target);
    }

    public static Dictionary<string, string> HashBinaries(string folder) =>
        Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(f => Path.GetRelativePath(folder, f).Replace('\\', '/'), Hashing.Sha256File, StringComparer.OrdinalIgnoreCase);

    /// <summary>Re-hashes every recorded binary and reports changed, missing or new executables.</summary>
    public static IntegrityResult VerifyIntegrity(XsemuInstall install)
    {
        if (install.Record is null) return new(false, new[] { "No install record: this folder wasn't installed by PROJECT XBOX PC X from a verified zip." });
        var problems = new List<string>();
        var now = HashBinaries(install.Folder);
        foreach (var (rel, sha) in install.Record.Files)
        {
            if (!now.TryGetValue(rel, out var cur)) problems.Add($"missing: {rel}");
            else if (cur != sha) problems.Add($"changed: {rel}");
        }
        foreach (var rel in now.Keys.Except(install.Record.Files.Keys, StringComparer.OrdinalIgnoreCase))
            problems.Add($"not part of the release: {rel}");
        return new(problems.Count == 0, problems);
    }

    public void Uninstall(XsemuInstall install)
    {
        var full = Path.GetFullPath(install.Folder);
        if (!full.StartsWith(Path.GetFullPath(Root), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Refusing to delete a folder outside the XSEmu install root.");
        Directory.Delete(full, recursive: true);
        Log.Info("XSEmu", $"Removed {install.Label}");
    }

    /// <summary>Folders where XSEmu's launcher may have installed third-party runners. We never run them; we only warn.</summary>
    public IReadOnlyList<string> FindRunnerFolders()
    {
        var candidates = new List<string>();
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        candidates.Add(Path.Combine(local, "XSEmu", "runners"));
        foreach (var i in Detect()) candidates.Add(Path.Combine(i.Folder, "XSEmuLauncher", "runners"));
        return candidates.Where(Directory.Exists).ToList();
    }
}
