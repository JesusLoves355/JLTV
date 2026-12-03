using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace XboxPcX.Tests;

/// <summary>A temp folder deleted after the test.</summary>
public sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "pxpcx-" + Guid.NewGuid().ToString("N"));
    public TempDir() => Directory.CreateDirectory(Path);
    public string File(string name) => System.IO.Path.Combine(Path, name);
    public void Dispose() { try { Directory.Delete(Path, true); } catch { } }
}

/// <summary>Fake HTTP server keyed by absolute URL. Supports redirects, Range requests and failures.</summary>
public sealed class FakeHandler : HttpMessageHandler
{
    private readonly Dictionary<string, Func<HttpRequestMessage, HttpResponseMessage>> _routes = new();
    public List<string> Requests { get; } = new();
    public bool Offline { get; set; }

    public FakeHandler Json(string url, string body) => Route(url, _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    public FakeHandler Text(string url, string body) => Route(url, _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
    public FakeHandler Redirect(string url, string to) => Route(url, _ => { var r = new HttpResponseMessage(HttpStatusCode.Found); r.Headers.Location = new Uri(to); return r; });

    public FakeHandler Bytes(string url, byte[] data, bool supportRange = true) => Route(url, req =>
    {
        if (supportRange && req.Headers.Range?.Ranges.FirstOrDefault() is { From: { } from })
        {
            var part = data.Skip((int)from).ToArray();
            return new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(part) };
        }
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };
    });

    public FakeHandler Route(string url, Func<HttpRequestMessage, HttpResponseMessage> f) { _routes[url] = f; return this; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var url = request.RequestUri!.AbsoluteUri;
        Requests.Add(url);
        if (Offline) throw new HttpRequestException("network down (test)");
        return Task.FromResult(_routes.TryGetValue(url, out var f) ? f(request) : new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("not found") });
    }
}

public static class Fixtures
{
    public const string Repo = "zortos293/XSEmu";
    public static string Dir => Path.Combine(AppContext.BaseDirectory, "Fixtures");
    public static string Architecture => File.ReadAllText(Path.Combine(Dir, "ARCHITECTURE.md"));
    public static string ReleaseNotes => File.ReadAllText(Path.Combine(Dir, "v0.4.0-notes.md"));

    public static string Sha(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    public static byte[] Zip(params (string Name, string Content)[] entries)
    {
        using var ms = new MemoryStream();
        using (var z = new ZipArchive(ms, ZipArchiveMode.Create, true))
            foreach (var (n, c) in entries)
            {
                var e = z.CreateEntry(n);
                using var w = new StreamWriter(e.Open());
                w.Write(c);
            }
        return ms.ToArray();
    }

    public static byte[] LauncherZip(bool withCore = false)
    {
        var entries = new List<(string, string)>
        {
            ("XSEmuLauncher/bin/XSEmuLauncher.exe", "MZ fake launcher"),
            ("XSEmuLauncher/bin/Qt6Core.dll", "MZ fake qt"),
            ("XSEmuLauncher/bin/vc_redist.x64.exe", "MZ fake redist"),
        };
        if (withCore) entries.Add(("XSEmuLauncher/bin/core/xsemu-core.exe", "MZ fake core"));
        return Zip(entries.ToArray());
    }

    /// <summary>Release JSON shaped like GitHub's API; v0.4.0's notes and pinned SHA come from the real release.</summary>
    public static string ReleasesJson(string tag, byte[] zip, bool digest = true, string? publishedAt = "2026-12-02T12:00:00Z", string? notes = null)
    {
        var sha = Sha(zip);
        var assets = new[]
        {
            new Dictionary<string, object?>
            {
                ["name"] = "XSEmuLauncher-windows.zip", ["size"] = zip.Length,
                ["digest"] = digest ? "sha256:" + sha : null,
                ["browser_download_url"] = $"https://github.com/{Repo}/releases/download/{tag}/XSEmuLauncher-windows.zip",
            },
            new Dictionary<string, object?>
            {
                ["name"] = "xsemu-manifest.json", ["size"] = 200, ["digest"] = null,
                ["browser_download_url"] = $"https://github.com/{Repo}/releases/download/{tag}/xsemu-manifest.json",
            },
        };
        var release = new Dictionary<string, object?>
        {
            ["tag_name"] = tag, ["name"] = "XSEmu " + tag, ["body"] = notes ?? ReleaseNotes, ["published_at"] = publishedAt,
            ["prerelease"] = false, ["draft"] = false, ["html_url"] = $"https://github.com/{Repo}/releases/tag/{tag}", ["assets"] = assets,
        };
        return System.Text.Json.JsonSerializer.Serialize(new[] { release });
    }

    public static string Manifest(string tag, byte[] zip, bool withCore = false) =>
        System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["schema"] = 1, ["tag"] = tag, ["version"] = tag.TrimStart('v'), ["prerelease"] = false,
            ["launcher"] = new { version = tag.TrimStart('v'), asset = "XSEmuLauncher-windows.zip", sha256 = Sha(zip), size = zip.Length },
            ["core"] = withCore ? new { asset = "xsemu-core.zip" } : null,
        }.Where(kv => kv.Value is not null).ToDictionary(kv => kv.Key, kv => kv.Value));

    public const string CoreCommitsJson = """
        [{"sha":"30c5f4c1c4560fa074724d3ae8d8bbbd4c91b51b","html_url":"https://github.com/zortos293/XSEmu/commit/30c5f4c","commit":{"message":"gpu: fill placed textures again after the title writes them (#304)","author":{"date":"2026-12-03T05:32:35Z"}}}]
        """;

    /// <summary>A fake GitHub serving one release (default: v0.4.0, launcher only, as the real one is).</summary>
    public static FakeHandler GitHub(string tag = "v0.4.0", bool withCore = false, byte[]? zip = null)
    {
        zip ??= LauncherZip(withCore);
        return new FakeHandler()
            .Json($"https://api.github.com/repos/{Repo}/releases?per_page=20", ReleasesJson(tag, zip))
            .Redirect($"https://github.com/{Repo}/releases/download/{tag}/xsemu-manifest.json", $"https://release-assets.githubusercontent.com/{tag}/manifest")
            .Text($"https://release-assets.githubusercontent.com/{tag}/manifest", Manifest(tag, zip, withCore))
            .Redirect($"https://github.com/{Repo}/releases/download/{tag}/XSEmuLauncher-windows.zip", $"https://release-assets.githubusercontent.com/{tag}/zip")
            .Bytes($"https://release-assets.githubusercontent.com/{tag}/zip", zip)
            .Text($"https://raw.githubusercontent.com/{Repo}/main/docs/core/ARCHITECTURE.md", Architecture)
            .Json($"https://api.github.com/repos/{Repo}/commits?path=core&per_page=15", CoreCommitsJson)
            .Json("https://api.github.com/rate_limit", "{}");
    }

    public const string GameConfig = """
        <?xml version="1.0" encoding="utf-16"?>
        <!-- comments are ignored -->
        <Game configVersion="1">
          <Identity Name="Contoso.SampleGame" Publisher="CN=Contoso" Version="1.2.3.0" />
          <ExecutableList><Executable Name="SampleGame.exe" Id="Game" /></ExecutableList>
          <ShellVisuals DefaultDisplayName="Sample Game" PublisherDisplayName="Contoso" Description="A test package." Square150x150Logo="Logo.png" />
          <TitleId>1234ABCD</TitleId>
          <VirtualMachine><SMTEnabled>true</SMTEnabled></VirtualMachine>
        </Game>
        """;

    public static string MakeGameFolder(string root, string name, string config = GameConfig, bool withExe = true)
    {
        var dir = Path.Combine(root, name);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "microsoftgame.CONFIG"), config.Replace("utf-16", "utf-16"), Encoding.Unicode);
        if (withExe) File.WriteAllText(Path.Combine(dir, "SampleGame.exe"), "MZ");
        return dir;
    }
}
