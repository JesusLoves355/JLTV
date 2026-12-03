using System.Runtime.InteropServices;
using System.Text;

namespace XboxPcX.Core.Infrastructure;

/// <summary>Writes crash-*.txt files for unhandled exceptions and reports them on the next start.</summary>
public sealed class CrashReporter
{
    private readonly string _dir;
    private readonly string _marker;

    public CrashReporter(string crashDirectory)
    {
        _dir = crashDirectory;
        Directory.CreateDirectory(_dir);
        _marker = Path.Combine(_dir, "session.running");
    }

    /// <summary>True when the previous session did not shut down cleanly.</summary>
    public bool PreviousSessionEndedUnexpectedly { get; private set; }

    public void BeginSession()
    {
        PreviousSessionEndedUnexpectedly = File.Exists(_marker);
        File.WriteAllText(_marker, DateTimeOffset.Now.ToString("O"));
    }

    public void EndSession()
    {
        try { File.Delete(_marker); } catch { }
    }

    public void InstallGlobalHandlers()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Write(e.ExceptionObject as Exception ?? new Exception(e.ExceptionObject?.ToString()), "AppDomain.UnhandledException");
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Write(e.Exception, "TaskScheduler.UnobservedTaskException", fatal: false);
            e.SetObserved();
        };
    }

    public string Write(Exception ex, string origin, bool fatal = true)
    {
        var path = Path.Combine(_dir, $"crash-{DateTime.Now:yyyyMMdd-HHmmss-fff}.txt");
        var sb = new StringBuilder();
        sb.AppendLine("PROJECT XBOX PC X crash report");
        sb.AppendLine($"Time:      {DateTimeOffset.Now:O}");
        sb.AppendLine($"Version:   {typeof(CrashReporter).Assembly.GetName().Version}");
        sb.AppendLine($"Origin:    {origin}");
        sb.AppendLine($"Fatal:     {fatal}");
        sb.AppendLine($"OS:        {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})");
        sb.AppendLine($"Runtime:   {RuntimeInformation.FrameworkDescription}");
        sb.AppendLine();
        sb.AppendLine(ex.ToString());
        try { File.WriteAllText(path, sb.ToString()); } catch { }
        Log.Critical("Crash", $"{origin}: {ex.Message}", ex);
        return path;
    }

    public IReadOnlyList<FileInfo> ListReports() =>
        new DirectoryInfo(_dir).EnumerateFiles("crash-*.txt").OrderByDescending(f => f.LastWriteTimeUtc).ToList();
}
