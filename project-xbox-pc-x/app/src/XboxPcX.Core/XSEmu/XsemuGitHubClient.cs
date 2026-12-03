using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using XboxPcX.Core.Infrastructure;
using XboxPcX.Core.Net;

namespace XboxPcX.Core.XSEmu;

public sealed record Cached<T>(T Value, DateTimeOffset FetchedAt, bool FromCache, string? Warning);

/// <summary>
/// Reads XSEmu's official GitHub releases, manifest and Core development status.
/// Responses are cached on disk (with ETags) so the app works offline and stays inside GitHub's rate limit.
/// </summary>
public sealed partial class XsemuGitHubClient
{
    public const string LauncherAsset = "XSEmuLauncher-windows.zip";
    public const string ManifestAsset = "xsemu-manifest.json";

    private readonly SafeHttp _http;
    private readonly string _cacheDir;
    private readonly Func<string> _repo;
    private readonly Func<TimeSpan> _maxAge;

    public XsemuGitHubClient(SafeHttp http, string cacheDir, Func<string> repo, Func<TimeSpan> maxAge)
    {
        _http = http;
        _cacheDir = cacheDir;
        _repo = repo;
        _maxAge = maxAge;
        Directory.CreateDirectory(cacheDir);
    }

    public string Repository => _repo();

    public async Task<Cached<List<GitHubRelease>>> GetReleasesAsync(bool force, CancellationToken ct)
    {
        var r = await GetCachedAsync($"https://api.github.com/repos/{Repository}/releases?per_page=20", force, ct).ConfigureAwait(false);
        var list = JsonSerializer.Deserialize<List<GitHubRelease>>(r.Value) ?? new();
        list = list.Where(x => !x.Draft).OrderByDescending(x => x.PublishedAt).ToList();
        return new(list, r.FetchedAt, r.FromCache, r.Warning);
    }

    public async Task<Cached<XsemuManifest?>> GetManifestAsync(GitHubRelease release, bool force, CancellationToken ct)
    {
        var asset = release.Asset(ManifestAsset);
        if (asset is null) return new(null, DateTimeOffset.Now, false, $"{release.Tag} has no {ManifestAsset}.");
        var r = await GetCachedAsync(asset.DownloadUrl, force, ct, "application/octet-stream", $"manifest-{release.Tag}").ConfigureAwait(false);
        return new(ParseManifest(r.Value), r.FetchedAt, r.FromCache, r.Warning);
    }

    public static XsemuManifest ParseManifest(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var keys = root.EnumerateObject().Select(p => p.Name).ToList();
        string? Str(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        JsonElement launcher = default;
        var hasLauncher = root.TryGetProperty("launcher", out launcher) && launcher.ValueKind == JsonValueKind.Object;
        return new XsemuManifest
        {
            Schema = root.TryGetProperty("schema", out var s) && s.TryGetInt32(out var si) ? si : 0,
            Tag = Str(root, "tag"),
            Version = Str(root, "version"),
            LauncherAsset = hasLauncher ? Str(launcher, "asset") : null,
            LauncherSha256 = hasLauncher ? Hashing.NormalizeSha256(Str(launcher, "sha256")) : null,
            LauncherSize = hasLauncher && launcher.TryGetProperty("size", out var z) && z.TryGetInt64(out var zl) ? zl : null,
            HasCoreEntry = root.TryGetProperty("core", out var core) && core.ValueKind == JsonValueKind.Object,
            TopLevelKeys = keys,
        };
    }

    /// <summary>
    /// The file list of a release zip, read with HTTP Range requests (no download). Cached by the asset's SHA-256,
    /// which GitHub publishes, so a listing is fetched once per file content.
    /// </summary>
    public async Task<IReadOnlyList<string>> GetZipListingAsync(GitHubAsset asset, CancellationToken ct)
    {
        var key = asset.Sha256 is { } sha ? $"ziplist-{sha}" : null;
        var path = key is null ? null : CachePath(key);
        if (path is not null && File.Exists(path))
        {
            var cached = JsonStore.Load(path, () => new List<string>());
            if (cached.Count > 0) return cached;
        }
        var list = await RemoteZipLister.ListAsync(_http, new Uri(asset.DownloadUrl), asset.Size, ct).ConfigureAwait(false);
        if (path is not null) JsonStore.Save(path, list.ToList());
        return list;
    }

    public async Task<CoreDevelopmentStatus> GetCoreStatusAsync(bool force, CancellationToken ct)
    {
        var doc = await GetCachedAsync($"https://raw.githubusercontent.com/{Repository}/main/docs/core/ARCHITECTURE.md", force, ct,
            "text/plain", "core-architecture").ConfigureAwait(false);
        List<GitHubCommit> commits = new();
        try
        {
            var c = await GetCachedAsync($"https://api.github.com/repos/{Repository}/commits?path=core&per_page=15", force, ct).ConfigureAwait(false);
            commits = JsonSerializer.Deserialize<List<GitHubCommit>>(c.Value) ?? new();
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException or JsonException)
        {
            Log.Warn("XSEmu", "Could not read Core commits: " + ex.Message);
        }
        var (status, phases) = ParseArchitecture(doc.Value);
        return new CoreDevelopmentStatus
        {
            StatusLine = status, BuiltPhases = phases, RecentCoreCommits = commits, FetchedAt = doc.FetchedAt, FromCache = doc.FromCache,
        };
    }

    [GeneratedRegex(@"^##\s+(\d+)\.\s+(Phase\s+\d+.*?as built.*)$", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex PhaseHeading();

    public static (string? Status, List<CorePhase> Phases) ParseArchitecture(string markdown)
    {
        var status = markdown.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("Status:", StringComparison.OrdinalIgnoreCase));
        if (status is not null && status.Length > 600) status = status[..600] + "…";
        var phases = PhaseHeading().Matches(markdown)
            .Select(m => new CorePhase(int.Parse(m.Groups[1].Value), m.Groups[2].Value.Trim()))
            .ToList();
        return (status, phases);
    }

    // ---------------------------------------------------------------- cache

    private sealed class CacheEntry
    {
        public DateTimeOffset FetchedAt { get; set; }
        public string? ETag { get; set; }
        public string Body { get; set; } = "";
    }

    private string CachePath(string key) =>
        Path.Combine(_cacheDir, Regex.Replace(key, "[^A-Za-z0-9_.-]", "_") + ".json");

    private async Task<Cached<string>> GetCachedAsync(string url, bool force, CancellationToken ct, string accept = "application/vnd.github+json", string? key = null)
    {
        key ??= Repository + "-" + new Uri(url).PathAndQuery;
        var path = CachePath(key);
        var cached = File.Exists(path) ? JsonStore.Load<CacheEntry>(path, () => new CacheEntry()) : null;
        if (cached is { Body.Length: > 0 } && !force && DateTimeOffset.Now - cached.FetchedAt < _maxAge())
            return new(cached.Body, cached.FetchedAt, true, null);

        var uri = new Uri(url);
        try
        {
            using var response = await _http.SendAsync(u =>
            {
                var req = SafeHttp.Get(u, accept);
                if (cached?.ETag is { } etag && cached.Body.Length > 0 && u == uri) req.Headers.TryAddWithoutValidation("If-None-Match", etag);
                return req;
            }, uri, ct, HttpCompletionOption.ResponseContentRead).ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.NotModified && cached is not null)
            {
                cached.FetchedAt = DateTimeOffset.Now;
                JsonStore.Save(path, cached);
                return new(cached.Body, cached.FetchedAt, true, null);
            }
            await SafeHttp.EnsureSuccess(response, uri).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var entry = new CacheEntry { FetchedAt = DateTimeOffset.Now, ETag = response.Headers.ETag?.ToString(), Body = body };
            JsonStore.Save(path, entry);
            Log.Debug("XSEmu", $"Fetched {url}");
            return new(body, entry.FetchedAt, false, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException && cached is { Body.Length: > 0 })
        {
            var warning = $"Offline or GitHub unavailable ({ex.Message}). Showing data from {cached!.FetchedAt.ToLocalTime():yyyy-MM-dd HH:mm}.";
            Log.Warn("XSEmu", warning);
            return new(cached.Body, cached.FetchedAt, true, warning);
        }
    }
}
