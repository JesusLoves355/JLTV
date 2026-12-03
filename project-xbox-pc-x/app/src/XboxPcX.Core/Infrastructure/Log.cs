using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace XboxPcX.Core.Infrastructure;

public enum LogLevel { Debug, Info, Warning, Error, Critical }

public sealed record LogEntry(DateTimeOffset Time, LogLevel Level, string Source, string Message, string? Detail = null)
{
    public string TimeText => Time.ToLocalTime().ToString("HH:mm:ss");
    public string LevelText => Level.ToString().ToUpperInvariant();
}

/// <summary>Structured logger: one JSON object per line in logs\app-YYYYMMDD.jsonl, plus an in-memory ring for the UI.</summary>
public static class Log
{
    private static readonly object FileLock = new();
    private static readonly ConcurrentQueue<LogEntry> Ring = new();
    private const int RingSize = 2000;
    private static string? _dir;
    private static readonly JsonSerializerOptions Json = new()
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static LogLevel MinimumLevel { get; set; } = LogLevel.Info;
    public static event Action<LogEntry>? Written;

    public static void Initialize(string logDirectory)
    {
        Directory.CreateDirectory(logDirectory);
        _dir = logDirectory;
        // Keep 14 days of logs.
        foreach (var f in Directory.EnumerateFiles(logDirectory, "app-*.jsonl"))
            try { if (File.GetLastWriteTimeUtc(f) < DateTime.UtcNow.AddDays(-14)) File.Delete(f); } catch { }
    }

    public static string? CurrentFile => _dir is null ? null : Path.Combine(_dir, $"app-{DateTime.Now:yyyyMMdd}.jsonl");

    public static IReadOnlyList<LogEntry> Recent() => Ring.ToArray();

    public static void Debug(string source, string message) => Write(LogLevel.Debug, source, message);
    public static void Info(string source, string message) => Write(LogLevel.Info, source, message);
    public static void Warn(string source, string message, Exception? ex = null) => Write(LogLevel.Warning, source, message, ex?.ToString());
    public static void Error(string source, string message, Exception? ex = null) => Write(LogLevel.Error, source, message, ex?.ToString());
    public static void Critical(string source, string message, Exception? ex = null) => Write(LogLevel.Critical, source, message, ex?.ToString());

    public static void Write(LogLevel level, string source, string message, string? detail = null)
    {
        if (level < MinimumLevel) return;
        var entry = new LogEntry(DateTimeOffset.Now, level, source, message, detail);
        Ring.Enqueue(entry);
        while (Ring.Count > RingSize && Ring.TryDequeue(out _)) { }
        var file = CurrentFile;
        if (file is not null)
        {
            try
            {
                var line = JsonSerializer.Serialize(new { t = entry.Time, level = entry.Level, src = source, msg = message, detail }, Json);
                lock (FileLock) File.AppendAllText(file, line + Environment.NewLine);
            }
            catch { /* logging must never crash the app */ }
        }
        try { Written?.Invoke(entry); } catch { }
    }
}
