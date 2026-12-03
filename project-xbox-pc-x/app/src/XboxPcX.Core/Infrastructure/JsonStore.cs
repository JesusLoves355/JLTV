using System.Text.Json;
using System.Text.Json.Serialization;

namespace XboxPcX.Core.Infrastructure;

/// <summary>
/// Safe JSON persistence: writes go to a temp file then replace the target atomically, the previous good copy is
/// kept as .bak, and a corrupt file is recovered from .bak (the bad copy is kept as .corrupt-*).
/// </summary>
public static class JsonStore
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static T Load<T>(string path, Func<T> fallback, out string? recoveryNote) where T : class
    {
        recoveryNote = null;
        if (TryRead<T>(path, out var value, out var error)) return value!;
        if (error is null) return fallback(); // file missing: first run

        var corrupt = path + $".corrupt-{DateTime.Now:yyyyMMddHHmmss}";
        try { File.Copy(path, corrupt, overwrite: true); } catch { }
        if (TryRead<T>(path + ".bak", out var backup, out _))
        {
            recoveryNote = $"{Path.GetFileName(path)} was damaged ({error}); restored the last good copy. The damaged file was kept as {Path.GetFileName(corrupt)}.";
            Save(path, backup!);
            return backup!;
        }
        recoveryNote = $"{Path.GetFileName(path)} was damaged ({error}) and no backup exists; defaults were used. The damaged file was kept as {Path.GetFileName(corrupt)}.";
        return fallback();
    }

    public static T Load<T>(string path, Func<T> fallback) where T : class => Load(path, fallback, out _);

    public static void Save<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(value, Options));
        if (File.Exists(path))
        {
            // Only keep a .bak of a file that still parses, so a bad file never overwrites the good backup.
            if (TryRead<T>(path, out _, out _)) File.Copy(path, path + ".bak", overwrite: true);
            File.Replace(tmp, path, null);
        }
        else
        {
            File.Move(tmp, path);
        }
    }

    private static bool TryRead<T>(string path, out T? value, out string? error)
    {
        value = default;
        error = null;
        if (!File.Exists(path)) return false;
        try
        {
            value = JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options);
            if (value is null) { error = "empty"; return false; }
            return true;
        }
        catch (Exception ex) when (ex is JsonException or IOException or NotSupportedException)
        {
            error = ex.Message.Split('\n')[0];
            return false;
        }
    }
}
