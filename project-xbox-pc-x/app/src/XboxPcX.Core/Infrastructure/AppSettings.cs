using System.IO.Compression;

namespace XboxPcX.Core.Infrastructure;

public sealed class AppSettings
{
    public int SchemaVersion { get; set; } = 1;
    public bool Fullscreen { get; set; } = true;
    public bool Animations { get; set; } = true;
    public bool ControllerEnabled { get; set; } = true;
    public bool CheckReleasesOnStart { get; set; } = true;
    public bool ShowSecurityWarnings { get; set; } = true;
    /// <summary>Adapt the app and XSEmu's graphics-card choice to the detected hardware.</summary>
    public bool AutoAdjustToHardware { get; set; } = true;
    /// <summary>The newest release tag the user was already told about (release response).</summary>
    public string? LastNotifiedTag { get; set; }
    /// <summary>How often to re-check GitHub for releases while the app is open; 0 = only at start and on request.</summary>
    public int ReleaseCheckHours { get; set; } = 6;
    /// <summary>Controller mapping for the app's own navigation (the Core reads controllers itself).</summary>
    public int ControllerLeftDeadZone { get; set; } = 7849;
    public int ControllerRightDeadZone { get; set; } = 8689;
    public int ControllerTriggerThreshold { get; set; } = 30;
    public bool ControllerSwapAB { get; set; }
    public bool ControllerInvertY { get; set; }
    public string LastSection { get; set; } = "home";
    public string XsemuRepository { get; set; } = "zortos293/XSEmu";
    public string? XsemuInstallDir { get; set; }
    public string? DownloadDir { get; set; }
    public List<string> LibraryFolders { get; set; } = new();
    public LogLevel LogLevel { get; set; } = LogLevel.Info;
    public int ReleaseCacheMinutes { get; set; } = 15;

    /// <summary>Clamp anything a hand-edited file could break.</summary>
    public AppSettings Normalize()
    {
        if (string.IsNullOrWhiteSpace(XsemuRepository) || !System.Text.RegularExpressions.Regex.IsMatch(XsemuRepository, @"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$"))
            XsemuRepository = "zortos293/XSEmu";
        ReleaseCacheMinutes = Math.Clamp(ReleaseCacheMinutes, 1, 1440);
        ReleaseCheckHours = Math.Clamp(ReleaseCheckHours, 0, 168);
        ControllerLeftDeadZone = Math.Clamp(ControllerLeftDeadZone, 0, 30000);
        ControllerRightDeadZone = Math.Clamp(ControllerRightDeadZone, 0, 30000);
        ControllerTriggerThreshold = Math.Clamp(ControllerTriggerThreshold, 0, 250);
        LibraryFolders = (LibraryFolders ?? new()).Where(f => !string.IsNullOrWhiteSpace(f)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (string.IsNullOrWhiteSpace(LastSection)) LastSection = "home";
        return this;
    }
}

public sealed class SettingsService
{
    private readonly AppPaths _paths;
    public AppSettings Current { get; private set; }
    public string? RecoveryNote { get; private set; }
    public event Action<AppSettings>? Changed;

    public SettingsService(AppPaths paths)
    {
        _paths = paths;
        Current = JsonStore.Load(paths.SettingsFile, () => new AppSettings(), out var note).Normalize();
        RecoveryNote = note;
        if (note is not null) Log.Warn("Settings", note);
    }

    public string XsemuInstallDir => string.IsNullOrWhiteSpace(Current.XsemuInstallDir) ? _paths.DefaultXsemuInstall : Current.XsemuInstallDir!;
    public string DownloadDir => string.IsNullOrWhiteSpace(Current.DownloadDir) ? _paths.DefaultDownloads : Current.DownloadDir!;

    public void Update(Action<AppSettings> change)
    {
        change(Current);
        Current.Normalize();
        Save();
    }

    public void Save()
    {
        try
        {
            JsonStore.Save(_paths.SettingsFile, Current);
            Log.MinimumLevel = Current.LogLevel;
            Changed?.Invoke(Current);
        }
        catch (Exception ex)
        {
            Log.Error("Settings", "Could not save settings", ex);
            throw;
        }
    }

    public void ResetToDefaults()
    {
        Current = new AppSettings();
        Save();
        Log.Info("Settings", "Settings reset to defaults");
    }

    /// <summary>The user-data files a backup covers.</summary>
    private IEnumerable<string> BackupFiles() => new[]
    {
        _paths.SettingsFile, _paths.DownloadHistoryFile, _paths.LibraryFile, _paths.ReportsFile,
    }.Where(File.Exists);

    public string CreateBackup()
    {
        Directory.CreateDirectory(_paths.Backups);
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var zip = Path.Combine(_paths.Backups, $"config-{stamp}.zip");
        for (var n = 2; File.Exists(zip); n++) zip = Path.Combine(_paths.Backups, $"config-{stamp}-{n}.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
            foreach (var f in BackupFiles())
                archive.CreateEntryFromFile(f, Path.GetRelativePath(_paths.Root, f).Replace('\\', '/'));
        Log.Info("Backup", $"Created backup {Path.GetFileName(zip)}");
        return zip;
    }

    public IReadOnlyList<FileInfo> ListBackups() =>
        Directory.Exists(_paths.Backups)
            ? new DirectoryInfo(_paths.Backups).EnumerateFiles("config-*.zip").OrderByDescending(f => f.Name).ToList()
            : Array.Empty<FileInfo>();

    /// <summary>Restores a backup made by <see cref="CreateBackup"/>. Only the known data files are restored.</summary>
    public void RestoreBackup(string zipPath)
    {
        var allowed = new[] { "settings.json", "data/downloads.json", "data/library.json", "data/test-reports.json" };
        CreateBackup(); // safety copy of the current state first
        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries)
        {
            var name = entry.FullName.Replace('\\', '/');
            if (!allowed.Contains(name)) { Log.Warn("Backup", $"Skipped unexpected entry {name}"); continue; }
            var target = Path.Combine(_paths.Root, name.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(target, overwrite: true);
        }
        Current = JsonStore.Load(_paths.SettingsFile, () => new AppSettings()).Normalize();
        Changed?.Invoke(Current);
        Log.Info("Backup", $"Restored {Path.GetFileName(zipPath)}");
    }
}
