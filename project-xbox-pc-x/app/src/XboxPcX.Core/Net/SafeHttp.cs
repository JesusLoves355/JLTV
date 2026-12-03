using System.Net;
using System.Net.Http.Headers;
using XboxPcX.Core.Infrastructure;

namespace XboxPcX.Core.Net;

public sealed class BlockedHostException(string message) : Exception(message);

/// <summary>Only official GitHub hosts. xsemu.org and every runner host are refused.</summary>
public static class HostPolicy
{
    public static readonly IReadOnlySet<string> Allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "api.github.com",
        "github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com",
        "raw.githubusercontent.com",
    };

    /// <summary>Hosts we name explicitly in error messages because users are most likely to try them.</summary>
    public static readonly IReadOnlySet<string> KnownUnsafe = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "xsemu.org", "git.gtahub.st", "files.zortos.me", "codeberg.org",
    };

    public static void Check(Uri uri)
    {
        if (uri.Scheme != Uri.UriSchemeHttps)
            throw new BlockedHostException($"Refused {uri}: only HTTPS is allowed.");
        if (!Allowed.Contains(uri.Host))
        {
            var why = KnownUnsafe.Contains(uri.Host) ? " This host is on the project's do-not-use list (see docs/XSEMU_TRACKING.md)." : "";
            throw new BlockedHostException($"Refused host {uri.Host}: only official GitHub release hosts are allowed.{why}");
        }
    }

    public static bool IsAllowed(Uri uri)
    {
        try { Check(uri); return true; } catch (BlockedHostException) { return false; }
    }
}

/// <summary>HTTP client that follows redirects itself so every hop is checked against <see cref="HostPolicy"/>.</summary>
public sealed class SafeHttp : IDisposable
{
    private readonly HttpClient _client;
    public const int MaxRedirects = 5;

    public SafeHttp(HttpMessageHandler? handler = null)
    {
        handler ??= new SocketsHttpHandler { AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.All };
        _client = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        _client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("ProjectXboxPcX", "0.5"));
    }

    public async Task<HttpResponseMessage> SendAsync(Func<Uri, HttpRequestMessage> build, Uri uri, CancellationToken ct,
        HttpCompletionOption completion = HttpCompletionOption.ResponseHeadersRead, TimeSpan? timeout = null)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout ?? TimeSpan.FromSeconds(30));
        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            HostPolicy.Check(uri);
            var request = build(uri);
            var token = Environment.GetEnvironmentVariable("GITHUB_TOKEN");
            if (!string.IsNullOrEmpty(token) && uri.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            HttpResponseMessage response;
            try
            {
                response = await _client.SendAsync(request, completion, timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException($"{uri.Host} did not answer in time.");
            }
            var code = (int)response.StatusCode;
            if (code is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location)
            {
                uri = location.IsAbsoluteUri ? location : new Uri(uri, location);
                response.Dispose();
                continue;
            }
            return response;
        }
        throw new HttpRequestException($"Too many redirects for {uri}.");
    }

    public async Task<string> GetStringAsync(Uri uri, CancellationToken ct, string accept = "application/vnd.github+json")
    {
        using var response = await SendAsync(u => Get(u, accept), uri, ct, HttpCompletionOption.ResponseContentRead).ConfigureAwait(false);
        await EnsureSuccess(response, uri).ConfigureAwait(false);
        return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }

    public static HttpRequestMessage Get(Uri uri, string accept)
    {
        var r = new HttpRequestMessage(HttpMethod.Get, uri);
        r.Headers.Accept.ParseAdd(accept);
        return r;
    }

    public static async Task EnsureSuccess(HttpResponseMessage response, Uri uri)
    {
        if (response.IsSuccessStatusCode) return;
        var body = "";
        try { body = (await response.Content.ReadAsStringAsync().ConfigureAwait(false)).Trim(); } catch { }
        if (body.Length > 300) body = body[..300];
        var hint = response.StatusCode switch
        {
            HttpStatusCode.Forbidden when response.Headers.TryGetValues("x-ratelimit-remaining", out var v) && v.FirstOrDefault() == "0"
                => " GitHub's hourly limit for unauthenticated requests is used up; wait or set a GITHUB_TOKEN environment variable.",
            HttpStatusCode.NotFound => " Not found.",
            _ => "",
        };
        Log.Warn("Http", $"{(int)response.StatusCode} from {uri}: {body}");
        throw new HttpRequestException($"{uri.Host} answered {(int)response.StatusCode} {response.ReasonPhrase}.{hint}", null, response.StatusCode);
    }

    public void Dispose() => _client.Dispose();
}
