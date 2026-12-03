namespace XboxPcX.Core.Infrastructure;

/// <summary>Every folder the app writes to. Root is %LOCALAPPDATA%\ProjectXboxPcX unless XBOXPCX_HOME overrides it.</summary>
public sealed class AppPaths
{
    public string Root { get; }
    public string Logs => Path.Combine(Root, "logs");
    public string Crashes => Path.Combine(Root, "crashes");
    public string Cache => Path.Combine(Root, "cache");
    public string Backups => Path.Combine(Root, "backups");
    public string Data => Path.Combine(Root, "data");
    public string DefaultDownloads => Path.Combine(Root, "downloads");
    public string DefaultXsemuInstall => Path.Combine(Root, "xsemu");
    public string SettingsFile => Path.Combine(Root, "settings.json");
    public string DownloadHistoryFile => Path.Combine(Data, "downloads.json");
    public string LibraryFile => Path.Combine(Data, "library.json");
    public string ReportsFile => Path.Combine(Data, "test-reports.json");

    public AppPaths(string? root = null)
    {
        Root = root
               ?? Environment.GetEnvironmentVariable("XBOXPCX_HOME")
               ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ProjectXboxPcX");
    }

    public void EnsureCreated()
    {
        foreach (var d in new[] { Root, Logs, Crashes, Cache, Backups, Data })
            Directory.CreateDirectory(d);
    }
}
