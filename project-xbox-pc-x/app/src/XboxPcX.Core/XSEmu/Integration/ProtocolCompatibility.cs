using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace XboxPcX.Core.XSEmu.Integration;

/// <summary>
/// The launcher protocol has its own version, separate from both this app's version and XSEmu's release tags.
/// The Core announces it in <c>hello.proto</c>; XSEmu's docs/launcher-protocol.md defines v1 and v2's settings messages.
/// This class decides whether a Core speaking a given protocol can be driven by this app.
/// </summary>
public static class LauncherProtocol
{
    /// <summary>Protocol versions this app implements (v1 control channel, v2 settings messages).</summary>
    public const int MinSupported = 1;
    public const int MaxSupported = 2;

    /// <summary>The official document the adapters were written against (XSEmu main, commit cdce145, 2026-12-17).</summary>
    public const string BaselineDocCommit = "cdce145";
    public const string BaselineDocDate = "2026-12-17";
    /// <summary>SHA-256 of that document's text with line endings normalised to LF.</summary>
    public const string BaselineDocSha256 = "66386f1e2b75c80d7e50173962816b979d38575a842b0ebc0ea5b1fe4fcdc150";
    public const string DocPath = "docs/launcher-protocol.md";

    /// <summary>Every message name ("ev") the baseline document defines, Core → launcher, control channel and warm-up.</summary>
    public static readonly string[] KnownEvents =
    {
        "hello", "state", "stats", "key", "exit", "settings", "setting", "setting_error",
        "warmup_start", "warmup_progress", "warmup_done", "warmup_check", "error",
    };

    /// <summary>Every command ("cmd") the baseline document defines, launcher → Core.</summary>
    public static readonly string[] KnownCommands = { "pause", "resume", "stop", "focus", "settings", "overlay", "set", "cancel" };

    public static ProtocolCheck Check(int proto) => proto switch
    {
        < MinSupported => new(false, proto, $"The Core reported protocol {proto}, which isn't a valid version."),
        > MaxSupported => new(false, proto, $"The Core speaks protocol {proto}; this app supports {MinSupported} to {MaxSupported}. Update PROJECT XBOX PC X before running it."),
        1 => new(true, proto, "Protocol 1: the control channel works; the Core's settings messages are a v2 feature."),
        _ => new(true, proto, $"Protocol {proto}: control channel and settings messages are supported."),
    };

    /// <summary>SHA-256 of a document's text with CRLF/CR folded to LF, so a checkout's line endings don't count as a change.</summary>
    public static string DocSha256(string text)
    {
        var lf = text.Replace("\r\n", "\n").Replace('\r', '\n');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(lf))).ToLowerInvariant();
    }

    /// <summary>Compares the official document as fetched now with the baseline the adapters implement.</summary>
    public static ProtocolDocReport CompareDoc(string? currentText, DateTimeOffset checkedAt)
    {
        if (currentText is null)
            return new(ProtocolDocState.Unavailable, null, Array.Empty<string>(), Array.Empty<string>(), checkedAt,
                "The official protocol document couldn't be read, so changes can't be checked right now.");
        var sha = DocSha256(currentText);
        if (sha == BaselineDocSha256)
            return new(ProtocolDocState.Unchanged, sha, Array.Empty<string>(), Array.Empty<string>(), checkedAt,
                $"Unchanged since {BaselineDocDate} ({BaselineDocCommit}): the adapters match the official protocol.");
        var events = Regex.Matches(currentText, "\"ev\"\\s*:\\s*\"([a-z_]+)\"").Select(m => m.Groups[1].Value).Distinct().ToList();
        var commands = Regex.Matches(currentText, "\"cmd\"\\s*:\\s*\"([a-z_]+)\"").Select(m => m.Groups[1].Value).Distinct().ToList();
        var newEvents = events.Except(KnownEvents).ToList();
        var newCommands = commands.Except(KnownCommands).ToList();
        var removed = KnownEvents.Where(e => !currentText.Contains($"\"{e}\"", StringComparison.Ordinal)).ToList();
        var parts = new List<string> { $"The official protocol document changed after {BaselineDocDate}." };
        if (newEvents.Count > 0) parts.Add("New messages: " + string.Join(", ", newEvents) + ".");
        if (newCommands.Count > 0) parts.Add("New commands: " + string.Join(", ", newCommands) + ".");
        if (removed.Count > 0) parts.Add("No longer mentioned: " + string.Join(", ", removed) + ".");
        if (newEvents.Count == 0 && newCommands.Count == 0 && removed.Count == 0) parts.Add("No message or command was added or removed; the wording or details changed.");
        parts.Add("The adapters may need an update; new messages are logged and otherwise ignored until then.");
        return new(ProtocolDocState.Changed, sha, newEvents.Concat(newCommands.Select(c => "cmd " + c)).ToList(), removed, checkedAt, string.Join(" ", parts));
    }
}

public sealed record ProtocolCheck(bool Compatible, int Proto, string Detail);

public enum ProtocolDocState { NotChecked, Unchanged, Changed, Unavailable }

public sealed record ProtocolDocReport(ProtocolDocState State, string? Sha256, IReadOnlyList<string> Added, IReadOnlyList<string> Removed, DateTimeOffset CheckedAt, string Detail);
