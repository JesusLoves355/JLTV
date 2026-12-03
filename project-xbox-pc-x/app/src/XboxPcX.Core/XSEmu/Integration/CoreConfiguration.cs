using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace XboxPcX.Core.XSEmu.Integration;

/// <summary>
/// The Core's settings file, per docs/launcher-protocol.md: <c>%XCL_DATA_ROOT%</c> if set, else
/// <c>%LOCALAPPDATA%\XCL\&lt;title&gt;\core-settings.toml</c>; top-level quoted keys, e.g. <c>"present.frame_cap" = 60</c>.
/// Only that flat form is read and written. Setting ids and their meaning come from the Core's own "settings" message.
/// </summary>
public static class CoreConfiguration
{
    public const string FileName = "core-settings.toml";

    public static string PathFor(string title, Func<string, string?>? env = null)
    {
        env ??= Environment.GetEnvironmentVariable;
        if (env("XCL_DATA_ROOT") is { Length: > 0 } root) return Path.Combine(root, FileName);
        var local = env("LOCALAPPDATA") ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var safe = string.Concat(title.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        return Path.Combine(local, "XCL", safe, FileName);
    }

    public static Dictionary<string, JsonNode?> Parse(string toml, List<string>? problems = null)
    {
        var values = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        var n = 0;
        foreach (var rawLine in toml.Split('\n'))
        {
            n++;
            var line = rawLine.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            if (line[0] == '[') { problems?.Add($"line {n}: tables aren't used by the Core settings file; ignored."); continue; }
            if (line[0] != '"') { problems?.Add($"line {n}: expected a quoted key."); continue; }
            var close = line.IndexOf('"', 1);
            var eq = close < 0 ? -1 : line.IndexOf('=', close);
            if (close < 0 || eq < 0) { problems?.Add($"line {n}: malformed."); continue; }
            var key = line[1..close];
            var value = StripComment(line[(eq + 1)..]).Trim();
            if (TryValue(value, out var node)) values[key] = node;
            else problems?.Add($"line {n}: can't read the value for {key}.");
        }
        return values;
    }

    private static string StripComment(string v)
    {
        var inStr = false;
        for (var i = 0; i < v.Length; i++)
        {
            if (v[i] == '"' && (i == 0 || v[i - 1] != '\\')) inStr = !inStr;
            if (v[i] == '#' && !inStr) return v[..i];
        }
        return v;
    }

    private static bool TryValue(string v, out JsonNode? node)
    {
        node = null;
        if (v is "true" or "false") { node = JsonValue.Create(v == "true"); return true; }
        if (v.Length >= 2 && v[0] == '"' && v[^1] == '"') { node = JsonValue.Create(v[1..^1].Replace("\\\"", "\"").Replace("\\\\", "\\")); return true; }
        if (long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l)) { node = JsonValue.Create(l); return true; }
        if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) { node = JsonValue.Create(d); return true; }
        return false;
    }

    public static string Serialize(IReadOnlyDictionary<string, JsonNode?> values)
    {
        var sb = new StringBuilder("# Written by PROJECT XBOX PC X. Keys come from the XSEmu Core's own settings list.\n");
        foreach (var (k, v) in values.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (k.Contains('"') || k.Contains('\n')) continue;
            sb.Append('"').Append(k).Append("\" = ").Append(Format(v)).Append('\n');
        }
        return sb.ToString();
    }

    private static string Format(JsonNode? v) => v switch
    {
        JsonValue jv when jv.TryGetValue<bool>(out var b) => b ? "true" : "false",
        JsonValue jv when jv.TryGetValue<int>(out var i) => i.ToString(CultureInfo.InvariantCulture),
        JsonValue jv when jv.TryGetValue<long>(out var l) => l.ToString(CultureInfo.InvariantCulture),
        JsonValue jv when jv.TryGetValue<double>(out var d) => d.ToString("R", CultureInfo.InvariantCulture),
        JsonValue jv when jv.TryGetValue<JsonElement>(out var e) && e.ValueKind == JsonValueKind.Number => e.GetRawText(),
        JsonValue jv when jv.TryGetValue<JsonElement>(out var e) && e.ValueKind is JsonValueKind.True or JsonValueKind.False => e.GetBoolean() ? "true" : "false",
        JsonValue jv when jv.TryGetValue<JsonElement>(out var e) && e.ValueKind == JsonValueKind.String => "\"" + e.GetString()!.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"",
        JsonValue jv when jv.TryGetValue<string>(out var s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"",
        _ => "\"\"",
    };

    /// <summary>A JSON number as a double, whether it was created from an int, long, double or parsed JSON.</summary>
    public static double? AsNumber(JsonNode? value)
    {
        if (value is not JsonValue v) return null;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<long>(out var l)) return l;
        if (v.TryGetValue<double>(out var d)) return d;
        if (v.TryGetValue<System.Text.Json.JsonElement>(out var e) && e.ValueKind == System.Text.Json.JsonValueKind.Number) return e.GetDouble();
        return null;
    }

    /// <summary>Checks a value against the schema the Core published. Returns null when valid.</summary>
    public static string? Validate(CoreSettingSchema s, JsonNode? value)
    {
        switch (s.Type)
        {
            case "bool": return value is JsonValue b && b.TryGetValue<bool>(out _) ? null : $"{s.Id} must be true or false.";
            case "int" or "float":
                if (AsNumber(value) is not { } d) return $"{s.Id} must be a number.";
                if (s.Type == "int" && Math.Abs(d % 1) > 1e-9) return $"{s.Id} must be a whole number.";
                if (s.Min is { } min && d < min) return $"{s.Id} must be at least {min}.";
                if (s.Max is { } max && d > max) return $"{s.Id} must be at most {max}.";
                return null;
            case "choice":
                return value is JsonValue cv && cv.TryGetValue<string>(out var c) && s.Options.Contains(c) ? null : $"{s.Id} must be one of: {string.Join(", ", s.Options)}.";
            default: return null;
        }
    }
}
