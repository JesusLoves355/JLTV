using System.Text.Json.Serialization;

namespace XboxPcX.Core.XSEmu;

public sealed class GitHubAsset
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("size")] public long Size { get; set; }
    [JsonPropertyName("digest")] public string? Digest { get; set; }
    [JsonPropertyName("browser_download_url")] public string DownloadUrl { get; set; } = "";
    [JsonPropertyName("download_count")] public long DownloadCount { get; set; }
    [JsonPropertyName("updated_at")] public DateTimeOffset? UpdatedAt { get; set; }

    public string? Sha256 => Infrastructure.Hashing.NormalizeSha256(Digest);
    public string SizeText => Format.Bytes(Size);
}

public sealed class GitHubRelease
{
    [JsonPropertyName("tag_name")] public string Tag { get; set; } = "";
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("body")] public string? Body { get; set; }
    [JsonPropertyName("html_url")] public string? HtmlUrl { get; set; }
    [JsonPropertyName("published_at")] public DateTimeOffset? PublishedAt { get; set; }
    [JsonPropertyName("prerelease")] public bool Prerelease { get; set; }
    [JsonPropertyName("draft")] public bool Draft { get; set; }
    [JsonPropertyName("assets")] public List<GitHubAsset> Assets { get; set; } = new();

    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? Tag : Name!;
    public string PublishedText => PublishedAt?.ToLocalTime().ToString("yyyy-MM-dd") ?? "unknown date";
    public GitHubAsset? Asset(string name) => Assets.FirstOrDefault(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
}

public sealed class GitHubCommit
{
    [JsonPropertyName("sha")] public string Sha { get; set; } = "";
    [JsonPropertyName("html_url")] public string? HtmlUrl { get; set; }
    [JsonPropertyName("commit")] public CommitBody Commit { get; set; } = new();

    public sealed class CommitBody
    {
        [JsonPropertyName("message")] public string Message { get; set; } = "";
        [JsonPropertyName("author")] public Person? Author { get; set; }
    }

    public sealed class Person
    {
        [JsonPropertyName("date")] public DateTimeOffset? Date { get; set; }
    }

    public string ShortSha => Sha.Length > 7 ? Sha[..7] : Sha;
    public string Title => Commit.Message.Split('\n')[0];
    public string DateText => Commit.Author?.Date?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? "";
}

/// <summary>xsemu-manifest.json, schema 1 (scripts/package_release.py in the XSEmu repo).</summary>
public sealed class XsemuManifest
{
    public int Schema { get; init; }
    public string? Tag { get; init; }
    public string? Version { get; init; }
    public string? LauncherAsset { get; init; }
    public string? LauncherSha256 { get; init; }
    public long? LauncherSize { get; init; }
    /// <summary>
    /// True when the manifest carries a "core" entry. XSEmu's launcher ignores such an entry (it comes from releases of
    /// the removed legacy Core), so it is NOT evidence of the new Core; see <see cref="ReleaseClassifier"/>.
    /// </summary>
    public bool HasCoreEntry { get; init; }
    public IReadOnlyList<string> TopLevelKeys { get; init; } = Array.Empty<string>();
}

public enum CoreAvailability
{
    Unknown,
    /// <summary>The new Core is in development; the latest release does not ship it.</summary>
    NotReleased,
    /// <summary>The latest release contains xsemu-core.exe (or names a Core asset).</summary>
    InLatestRelease,
    /// <summary>A verified local install contains xsemu-core.exe.</summary>
    Installed,
}

public sealed record CorePhase(int Section, string Title);

public sealed class CoreDevelopmentStatus
{
    public string? StatusLine { get; init; }
    public IReadOnlyList<CorePhase> BuiltPhases { get; init; } = Array.Empty<CorePhase>();
    public IReadOnlyList<GitHubCommit> RecentCoreCommits { get; init; } = Array.Empty<GitHubCommit>();
    public DateTimeOffset FetchedAt { get; init; }
    public bool FromCache { get; init; }
}

public static class Format
{
    public static string Bytes(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double v = bytes;
        var i = 0;
        while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
        return i == 0 ? $"{bytes} B" : $"{v:0.0} {units[i]}";
    }
}
