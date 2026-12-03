using System.Text.Json;
using System.Text.Json.Nodes;

namespace XboxPcX.Core.XSEmu.Integration;

// The XSEmu launcher ↔ Core control protocol, exactly as documented in XSEmu's docs/launcher-protocol.md:
// UTF-8 JSON, one object per line, over \\.\pipe\<name>. Core messages carry "ev", launcher messages carry "cmd".
// Anything not documented there is not sent and not assumed.

public abstract record CoreEvent(string Raw);
public sealed record HelloEvent(string Raw, int Proto, int? Pid, string? Version, string? Title, string? DeviceType, long? Hwnd) : CoreEvent(Raw);
public sealed record StateEvent(string Raw, string State) : CoreEvent(Raw);
/// <summary>Live stats. The Core omits fields it hasn't measured, so every field is nullable and never filled in.</summary>
public sealed record StatsEvent(string Raw, double? Fps, double? FrameMs, long? RamFreeMb, long? VramUsedMb, long? VramBudgetMb, long? Stalls, double? WorstMs, long? Pipelines, long? Compiling) : CoreEvent(Raw);
public sealed record KeyEvent(string Raw, string Key) : CoreEvent(Raw);
public sealed record ExitEvent(string Raw, int? Code, string Reason, string? Message) : CoreEvent(Raw)
{
    public bool IsFailure => Reason is "crash" or "device_removed" or "error";
}
public sealed record CoreSettingSchema(string Id, string? Group, string? Label, string? Help, string? Apply, JsonNode? Default, string Type, double? Min, double? Max, string? Unit, IReadOnlyList<string> Options);
public sealed record SettingsEvent(string Raw, IReadOnlyList<CoreSettingSchema> Schema, IReadOnlyDictionary<string, JsonNode?> Values) : CoreEvent(Raw);
public sealed record SettingEvent(string Raw, string Id, JsonNode? Value, string? Source) : CoreEvent(Raw);
public sealed record SettingErrorEvent(string Raw, string Id, string Message) : CoreEvent(Raw);
/// <summary>A line the documented protocol doesn't define (newer Core, or noise). Logged, otherwise ignored.</summary>
public sealed record UnknownEvent(string Raw, string? Ev, string? Error) : CoreEvent(Raw);

public static class CoreProtocol
{
    public static readonly string[] States = { "booting", "running", "paused", "stopping" };
    public static readonly string[] ExitReasons = { "stopped", "title_exit", "crash", "device_removed", "error" };
    public static readonly string[] Keys = { "F1", "F3", "F11", "Escape" };
    public static readonly int[] SupportedProtos = { 1, 2 };
    public const int MaxLineBytes = 1 << 20;

    public static CoreEvent Parse(string line)
    {
        JsonObject? o;
        try { o = JsonNode.Parse(line) as JsonObject; }
        catch (JsonException ex) { return new UnknownEvent(line, null, "Not JSON: " + ex.Message); }
        if (o is null) return new UnknownEvent(line, null, "Not a JSON object.");
        var ev = Str(o, "ev");
        try
        {
            return ev switch
            {
                "hello" => new HelloEvent(line, Int(o, "proto") ?? 1, Int(o, "pid"), Str(o, "version"), Str(o, "title"), Str(o, "device_type"), Long(o, "hwnd")),
                "state" when Str(o, "state") is { } s && States.Contains(s) => new StateEvent(line, s),
                "stats" => new StatsEvent(line, Dbl(o, "fps"), Dbl(o, "frame_ms"), Long(o, "ram_free_mb"), Long(o, "vram_used_mb"), Long(o, "vram_budget_mb"),
                    Long(o, "stalls"), Dbl(o, "worst_ms"), Long(o, "pipelines"), Long(o, "compiling")),
                "key" when Str(o, "key") is { } k => new KeyEvent(line, k),
                "exit" => new ExitEvent(line, Int(o, "code"), Str(o, "reason") ?? "error", Str(o, "message")),
                "settings" => ParseSettings(line, o),
                "setting" when Str(o, "id") is { } id => new SettingEvent(line, id, o["value"]?.DeepClone(), Str(o, "source")),
                "setting_error" when Str(o, "id") is { } id => new SettingErrorEvent(line, id, Str(o, "message") ?? ""),
                _ => new UnknownEvent(line, ev, ev is null ? "No \"ev\" field." : $"Undocumented or malformed \"{ev}\" message."),
            };
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException) { return new UnknownEvent(line, ev, ex.Message); }
    }

    private static SettingsEvent ParseSettings(string line, JsonObject o)
    {
        var schema = new List<CoreSettingSchema>();
        if (o["schema"] is JsonArray arr)
            foreach (var n in arr.OfType<JsonObject>())
            {
                if (Str(n, "id") is not { } id) continue;
                var options = n["options"] is JsonArray opts ? opts.Select(x => x?.ToString() ?? "").ToList() : new List<string>();
                schema.Add(new(id, Str(n, "group"), Str(n, "label"), Str(n, "help"), Str(n, "apply"), n["default"]?.DeepClone(), Str(n, "type") ?? "string",
                    Dbl(n, "min"), Dbl(n, "max"), Str(n, "unit"), options));
            }
        var values = new Dictionary<string, JsonNode?>();
        if (o["values"] is JsonObject vals) foreach (var (k, v) in vals) values[k] = v?.DeepClone();
        return new SettingsEvent(line, schema, values);
    }

    // ---- launcher → Core commands (documented set only)
    public static string Pause() => Cmd("pause");
    public static string Resume() => Cmd("resume");
    /// <summary>Asks the Core to stop; the launcher kills the process tree if it hasn't exited after 5 s.</summary>
    public static string Stop() => Cmd("stop");
    public static string Focus() => Cmd("focus");
    public static string RequestSettings() => Cmd("settings");
    public static string Overlay(bool on) => new JsonObject { ["cmd"] = "overlay", ["on"] = on }.ToJsonString();
    public static string Set(string id, JsonNode? value) => new JsonObject { ["cmd"] = "set", ["id"] = id, ["value"] = value?.DeepClone() }.ToJsonString();
    private static string Cmd(string c) => new JsonObject { ["cmd"] = c }.ToJsonString();

    private static string? Str(JsonObject o, string k) => o[k] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    private static double? Dbl(JsonObject o, string k) => o[k] is JsonValue v && v.TryGetValue<double>(out var d) ? d : null;
    private static long? Long(JsonObject o, string k) => o[k] is JsonValue v ? v.TryGetValue<long>(out var l) ? l : v.TryGetValue<double>(out var d) ? (long)d : v.TryGetValue<string>(out var s) && TryHex(s, out var h) ? h : null : null;
    private static int? Int(JsonObject o, string k) => Long(o, k) is { } l ? (int)l : null;
    private static bool TryHex(string s, out long v) =>
        long.TryParse(s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? s[2..] : s, System.Globalization.NumberStyles.HexNumber, null, out v);
}
