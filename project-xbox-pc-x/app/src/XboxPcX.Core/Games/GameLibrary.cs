using System.Xml;
using XboxPcX.Core.Compat;
using XboxPcX.Core.Infrastructure;

namespace XboxPcX.Core.Games;

public enum InstallStatus { NotInstalled, Installed, ExecutableMissing, EncryptedPackage, ConfigUnreadable }

public sealed class GamePackageInfo
{
    public string? IdentityName { get; init; }
    public string? Publisher { get; init; }
    public string? Version { get; init; }
    public string? DisplayName { get; init; }
    public string? PublisherDisplayName { get; init; }
    public string? Description { get; init; }
    public string? TitleId { get; init; }
    public string? StoreId { get; init; }
    public List<string> Executables { get; init; } = new();
    public string? LogoRelativePath { get; init; }
    public bool SmtEnabled { get; init; }
}

public sealed class LaunchOptions
{
    /// <summary>Always "XSEmu Core". Third-party runners are not offered.</summary>
    public string ExecutionPath { get; set; } = "XSEmu Core";
    public bool InspectBeforeLaunch { get; set; } = true;
    public string Notes { get; set; } = "";
}

public sealed class GameEntry
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Publisher { get; set; }
    public string? Description { get; set; }
    public string? Version { get; set; }
    public string? TitleId { get; set; }
    public string? Folder { get; set; }
    public string? ExecutablePath { get; set; }
    public string? CoverPath { get; set; }
    public InstallStatus Status { get; set; }
    public string? StatusDetail { get; set; }
    public bool IsTrackedTitle { get; set; }
    public LaunchOptions Launch { get; set; } = new();
    public DateTimeOffset? AddedAt { get; set; }

    public string StatusText => Status switch
    {
        InstallStatus.Installed => "Installed",
        InstallStatus.NotInstalled => "Not installed",
        InstallStatus.ExecutableMissing => "Executable missing",
        InstallStatus.EncryptedPackage => "Encrypted package (unsupported)",
        InstallStatus.ConfigUnreadable => "Unreadable package",
        _ => Status.ToString(),
    };

    public string Initials => string.Concat(Name.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => char.IsLetterOrDigit(w[0])).Take(3).Select(w => char.ToUpperInvariant(w[0])));
}

public sealed class LibraryState
{
    public Dictionary<string, LaunchOptions> LaunchOptions { get; set; } = new();
    public List<GameEntry> LastScan { get; set; } = new();
}

/// <summary>Reads MicrosoftGame.config the way XSEmu's launcher does: found without regard to case, UTF-8 or UTF-16, comments ignored.</summary>
public static class GameConfigParser
{
    public const string ConfigName = "MicrosoftGame.config";

    public static string? FindConfig(string folder) =>
        Directory.Exists(folder)
            ? Directory.EnumerateFiles(folder).FirstOrDefault(f => Path.GetFileName(f).Equals(ConfigName, StringComparison.OrdinalIgnoreCase))
            : null;

    public static GamePackageInfo Parse(string configPath)
    {
        var doc = new XmlDocument { XmlResolver = null };
        using (var reader = XmlReader.Create(configPath, new XmlReaderSettings { IgnoreComments = true, DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null }))
            doc.Load(reader);
        var root = doc.DocumentElement ?? throw new XmlException("Empty config");

        XmlElement? El(XmlNode parent, string name) => parent.ChildNodes.OfType<XmlElement>().FirstOrDefault(e => e.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase));
        string? Attr(XmlElement? e, string name) => e?.Attributes.OfType<XmlAttribute>().FirstOrDefault(a => a.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase))?.Value;
        string? Text(string name) => El(root, name)?.InnerText.Trim() is { Length: > 0 } t ? t : null;

        var identity = El(root, "Identity");
        var visuals = El(root, "ShellVisuals");
        var exes = El(root, "ExecutableList")?.ChildNodes.OfType<XmlElement>()
            .Where(e => e.LocalName.Equals("Executable", StringComparison.OrdinalIgnoreCase))
            .Select(e => Attr(e, "Name")).Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n!).ToList() ?? new();
        var vm = El(root, "VirtualMachine");
        var smt = vm is not null && (El(vm, "SMTEnabled")?.InnerText.Trim().Equals("true", StringComparison.OrdinalIgnoreCase) ?? false);

        return new GamePackageInfo
        {
            IdentityName = Attr(identity, "Name"),
            Publisher = Attr(identity, "Publisher"),
            Version = Attr(identity, "Version"),
            DisplayName = Attr(visuals, "DefaultDisplayName"),
            PublisherDisplayName = Attr(visuals, "PublisherDisplayName"),
            Description = Attr(visuals, "Description"),
            TitleId = Text("TitleId"),
            StoreId = Text("StoreId"),
            Executables = exes,
            LogoRelativePath = Attr(visuals, "Square480x480Logo") ?? Attr(visuals, "Square150x150Logo") ?? Attr(visuals, "StoreLogo") ?? Attr(visuals, "Square44x44Logo"),
            SmtEnabled = smt,
        };
    }

    /// <summary>Resolves a path from the config inside the game folder; null if it would leave the folder.</summary>
    public static string? SafeResolve(string folder, string? relative)
    {
        if (string.IsNullOrWhiteSpace(relative)) return null;
        var full = Path.GetFullPath(Path.Combine(folder, relative.Replace('\\', Path.DirectorySeparatorChar)));
        var root = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return full.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? full : null;
    }
}

/// <summary>Scans the library folders for unpacked GDK packages. It only reads files; it never copies, changes or runs them.</summary>
public sealed class GameLibrary
{
    private readonly string _stateFile;
    public LibraryState State { get; }

    public GameLibrary(string stateFile)
    {
        _stateFile = stateFile;
        State = JsonStore.Load(stateFile, () => new LibraryState(), out var note);
        if (note is not null) Log.Warn("Library", note);
    }

    public IReadOnlyList<GameEntry> Scan(IEnumerable<string> libraryFolders)
    {
        var found = new List<GameEntry>();
        foreach (var root in libraryFolders.Where(Directory.Exists))
        {
            // A library folder can be a game folder itself, or hold game folders one level down.
            var candidates = new[] { root }.Concat(SafeSubdirs(root));
            foreach (var folder in candidates)
            {
                var entry = TryReadGame(folder);
                if (entry is not null) found.Add(entry);
            }
        }
        // Tracked titles (GTA VI) always appear, as "Not installed" when no package matches.
        foreach (var tracked in CompatibilityCatalog.TrackedTitles)
        {
            if (found.Any(g => CompatibilityCatalog.Matches(tracked, g))) { foreach (var g in found.Where(g => CompatibilityCatalog.Matches(tracked, g))) g.IsTrackedTitle = true; continue; }
            found.Add(new GameEntry
            {
                Id = tracked.Key, Name = tracked.Name, Publisher = tracked.Publisher, Description = tracked.Description,
                TitleId = tracked.TitleId, Status = InstallStatus.NotInstalled, IsTrackedTitle = true,
                StatusDetail = "No unpacked package for this title was found in your library folders.",
            });
        }
        foreach (var g in found)
            if (State.LaunchOptions.TryGetValue(g.Id, out var lo)) g.Launch = lo;
        State.LastScan = found.OrderByDescending(g => g.IsTrackedTitle).ThenBy(g => g.Name, StringComparer.OrdinalIgnoreCase).ToList();
        Save();
        Log.Info("Library", $"Scan found {found.Count(g => g.Status != InstallStatus.NotInstalled)} package(s)");
        return State.LastScan;
    }

    private static IEnumerable<string> SafeSubdirs(string root)
    {
        try { return Directory.EnumerateDirectories(root).ToList(); }
        catch (Exception ex) { Log.Warn("Library", $"Can't read {root}: {ex.Message}"); return Array.Empty<string>(); }
    }

    public static GameEntry? TryReadGame(string folder)
    {
        var config = GameConfigParser.FindConfig(folder);
        if (config is null)
        {
            // Encrypted packages: we can recognise them, but they can't be used (we never decrypt).
            var enc = SafeFiles(folder).FirstOrDefault(f => f.EndsWith(".xvc", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".msixvc", StringComparison.OrdinalIgnoreCase));
            if (enc is null) return null;
            return new GameEntry
            {
                Id = "enc:" + Path.GetFileName(folder), Name = Path.GetFileName(folder), Folder = folder, Status = InstallStatus.EncryptedPackage,
                StatusDetail = "This is an encrypted console package. XSEmu needs an unpacked game folder; PROJECT XBOX PC X does not decrypt packages.",
            };
        }
        try
        {
            var info = GameConfigParser.Parse(config);
            var exe = info.Executables.Select(e => GameConfigParser.SafeResolve(folder, e)).FirstOrDefault(p => p is not null && File.Exists(p));
            var cover = GameConfigParser.SafeResolve(folder, info.LogoRelativePath);
            var name = info.DisplayName is { Length: > 0 } dn && !dn.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase) ? dn : info.IdentityName ?? Path.GetFileName(folder);
            return new GameEntry
            {
                Id = info.TitleId ?? info.IdentityName ?? Path.GetFileName(folder),
                Name = name,
                Publisher = info.PublisherDisplayName is { Length: > 0 } p && !p.StartsWith("ms-resource:") ? p : info.Publisher,
                Description = info.Description is { Length: > 0 } d && !d.StartsWith("ms-resource:") ? d : null,
                Version = info.Version,
                TitleId = info.TitleId,
                Folder = folder,
                ExecutablePath = exe,
                CoverPath = cover is not null && File.Exists(cover) ? cover : null,
                Status = exe is not null ? InstallStatus.Installed : InstallStatus.ExecutableMissing,
                StatusDetail = exe is not null ? $"Package {info.IdentityName} {info.Version}" : $"MicrosoftGame.config lists {string.Join(", ", info.Executables)} but none exists.",
                AddedAt = DateTimeOffset.Now,
            };
        }
        catch (Exception ex) when (ex is XmlException or IOException or UnauthorizedAccessException)
        {
            return new GameEntry
            {
                Id = "bad:" + Path.GetFileName(folder), Name = Path.GetFileName(folder), Folder = folder,
                Status = InstallStatus.ConfigUnreadable, StatusDetail = $"MicrosoftGame.config can't be read: {ex.Message}",
            };
        }
    }

    private static IEnumerable<string> SafeFiles(string folder)
    {
        try { return Directory.EnumerateFiles(folder).ToList(); } catch { return Array.Empty<string>(); }
    }

    public void SetLaunchOptions(GameEntry game, LaunchOptions options)
    {
        options.ExecutionPath = "XSEmu Core"; // not changeable: runners are never offered
        game.Launch = options;
        State.LaunchOptions[game.Id] = options;
        Save();
    }

    private void Save()
    {
        try { JsonStore.Save(_stateFile, State); } catch (Exception ex) { Log.Warn("Library", "Could not save library", ex); }
    }
}
