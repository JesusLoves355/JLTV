using System.Net;
using System.Text.RegularExpressions;
using XboxPcX.Core.Infrastructure;
using XboxPcX.Core.Net;
using XboxPcX.Core.XSEmu;

namespace XboxPcX.Core.Downloads;

public enum DownloadState { Queued, Downloading, Verifying, Completed, Failed, Cancelled }

public sealed class DownloadRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Url { get; set; } = "";
    public string FileName { get; set; } = "";
    public string Repository { get; set; } = "";
    public string Tag { get; set; } = "";
    public string ExpectedSha256 { get; set; } = "";
    public long ExpectedSize { get; set; }
    public string? ActualSha256 { get; set; }
    public string? FilePath { get; set; }
    public DownloadState State { get; set; } = DownloadState.Queued;
    public long BytesReceived { get; set; }
    public string? Error { get; set; }
    public int Attempts { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset? FinishedAt { get; set; }

    public double Progress => ExpectedSize > 0 ? Math.Clamp((double)BytesReceived / ExpectedSize, 0, 1) : 0;
}

public sealed class DownloadHistory
{
    public List<DownloadRecord> Items { get; set; } = new();
}

/// <summary>
/// Downloads approved files only: assets of the configured official XSEmu GitHub releases, each with a SHA-256
/// published by GitHub. Partial downloads resume with HTTP Range. A file is kept only when size and SHA-256 match.
/// Nothing downloaded is ever executed.
/// </summary>
public sealed partial class DownloadManager
{
    private readonly SafeHttp _http;
    private readonly string _historyFile;
    private readonly Func<string> _downloadDir;
    private readonly object _lock = new();
    private readonly Dictionary<string, CancellationTokenSource> _running = new();
    public DownloadHistory History { get; }
    public event Action<DownloadRecord>? Changed;

    /// <summary>File types we never download, even from an approved release.</summary>
    private static readonly string[] BlockedExtensions = { ".xvc", ".msixvc", ".xvd", ".ekb", ".cik", ".key", ".iso" };

    public DownloadManager(SafeHttp http, string historyFile, Func<string> downloadDir)
    {
        _http = http;
        _historyFile = historyFile;
        _downloadDir = downloadDir;
        History = JsonStore.Load(historyFile, () => new DownloadHistory(), out var note);
        if (note is not null) Log.Warn("Downloads", note);
        foreach (var r in History.Items.Where(r => r.State is DownloadState.Downloading or DownloadState.Verifying or DownloadState.Queued))
        {
            r.State = DownloadState.Failed;
            r.Error = "Interrupted when the app closed. Resume to continue.";
        }
    }

    [GeneratedRegex(@"^/([A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+)/releases/download/([^/]+)/([^/]+)$")]
    private static partial Regex ReleaseDownloadPath();

    /// <summary>Throws unless the asset is an approved download.</summary>
    public static void Approve(string approvedRepository, string tag, GitHubAsset asset)
    {
        if (!Uri.TryCreate(asset.DownloadUrl, UriKind.Absolute, out var uri)) throw new InvalidOperationException("Bad download URL.");
        HostPolicy.Check(uri);
        if (!uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Only github.com release download links are accepted.");
        var m = ReleaseDownloadPath().Match(uri.AbsolutePath);
        if (!m.Success || !m.Groups[1].Value.Equals(approvedRepository, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Not a release asset of the approved repository {approvedRepository}.");
        if (BlockedExtensions.Any(e => asset.Name.EndsWith(e, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"{asset.Name}: this file type is never downloaded (game packages, keys and images are not allowed).");
        if (asset.Name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || asset.Name.Contains(".."))
            throw new InvalidOperationException("Unsafe file name.");
        if (asset.Sha256 is null)
            throw new InvalidOperationException($"GitHub publishes no SHA-256 for {asset.Name}, so it can't be verified. Download refused.");
    }

    public DownloadRecord Enqueue(string repository, GitHubRelease release, GitHubAsset asset)
    {
        Approve(repository, release.Tag, asset);
        var record = new DownloadRecord
        {
            Url = asset.DownloadUrl, FileName = asset.Name, Repository = repository, Tag = release.Tag,
            ExpectedSha256 = asset.Sha256!, ExpectedSize = asset.Size,
        };
        lock (_lock) History.Items.Insert(0, record);
        Persist();
        return record;
    }

    public bool IsRunning(string id) { lock (_lock) return _running.ContainsKey(id); }

    public Task StartAsync(DownloadRecord record)
    {
        CancellationTokenSource cts;
        lock (_lock)
        {
            if (_running.ContainsKey(record.Id)) return Task.CompletedTask;
            cts = new CancellationTokenSource();
            _running[record.Id] = cts;
        }
        return Task.Run(async () =>
        {
            try { await RunAsync(record, cts.Token).ConfigureAwait(false); }
            finally { lock (_lock) _running.Remove(record.Id); cts.Dispose(); }
        });
    }

    public void Cancel(string id)
    {
        lock (_lock) if (_running.TryGetValue(id, out var cts)) cts.Cancel();
    }

    public void Remove(DownloadRecord record, bool deleteFile)
    {
        Cancel(record.Id);
        lock (_lock) History.Items.Remove(record);
        if (deleteFile)
        {
            foreach (var p in new[] { record.FilePath, PartPath(record) })
                try { if (p is not null && File.Exists(p)) File.Delete(p); } catch (Exception ex) { Log.Warn("Downloads", "Could not delete " + p, ex); }
        }
        Persist();
    }

    public void ClearFinished()
    {
        lock (_lock) History.Items.RemoveAll(r => r.State is DownloadState.Completed or DownloadState.Cancelled && !_running.ContainsKey(r.Id));
        Persist();
    }

    private string PartPath(DownloadRecord r) => Path.Combine(_downloadDir(), r.Tag, r.FileName + ".part");

    private async Task RunAsync(DownloadRecord r, CancellationToken ct)
    {
        var dir = Path.Combine(_downloadDir(), r.Tag);
        Directory.CreateDirectory(dir);
        var part = PartPath(r);
        var final = Path.Combine(dir, r.FileName);
        r.Attempts++;
        r.Error = null;
        r.State = DownloadState.Downloading;
        Notify(r);
        try
        {
            var existing = File.Exists(part) ? new FileInfo(part).Length : 0;
            if (existing > r.ExpectedSize) { File.Delete(part); existing = 0; }
            var uri = new Uri(r.Url);
            using var response = await _http.SendAsync(u =>
            {
                var req = SafeHttp.Get(u, "application/octet-stream");
                if (existing > 0) req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(existing, null);
                return req;
            }, uri, ct, timeout: TimeSpan.FromHours(6)).ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable) { File.Delete(part); throw new IOException("Server rejected the resume point; retry to start over."); }
            await SafeHttp.EnsureSuccess(response, uri).ConfigureAwait(false);
            var append = existing > 0 && response.StatusCode == HttpStatusCode.PartialContent;
            if (!append) existing = 0;
            r.BytesReceived = existing;
            Notify(r);

            await using (var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var output = new FileStream(part, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
            {
                var buffer = new byte[1 << 20];
                var lastNotify = DateTime.UtcNow;
                int n;
                while ((n = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                    r.BytesReceived += n;
                    if (r.BytesReceived > r.ExpectedSize) throw new InvalidDataException($"Received more than the {r.ExpectedSize} bytes GitHub announced.");
                    if ((DateTime.UtcNow - lastNotify).TotalMilliseconds > 150) { Notify(r); lastNotify = DateTime.UtcNow; }
                }
            }

            r.State = DownloadState.Verifying;
            Notify(r);
            var size = new FileInfo(part).Length;
            if (size != r.ExpectedSize) throw new InvalidDataException($"Size mismatch: got {size} bytes, GitHub says {r.ExpectedSize}. Retry to resume.");
            var sha = await Task.Run(() => Hashing.Sha256File(part), ct).ConfigureAwait(false);
            r.ActualSha256 = sha;
            if (sha != r.ExpectedSha256)
            {
                File.Delete(part);
                throw new InvalidDataException($"SHA-256 MISMATCH. File {sha}, GitHub says {r.ExpectedSha256}. The file was deleted. Do not use it.");
            }
            if (r.FileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                var bad = ZipSafety.UnsafeEntries(part);
                if (bad.Count > 0) { File.Delete(part); throw new InvalidDataException("Zip has unsafe entry names; deleted: " + string.Join(", ", bad.Take(5))); }
            }
            File.Move(part, final, overwrite: true);
            r.FilePath = final;
            r.State = DownloadState.Completed;
            r.FinishedAt = DateTimeOffset.Now;
            Log.Info("Downloads", $"Verified {r.FileName} ({r.Tag}) sha256 {sha}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            r.State = DownloadState.Cancelled;
            r.Error = "Cancelled. Resume continues from where it stopped.";
        }
        catch (Exception ex)
        {
            r.State = DownloadState.Failed;
            r.Error = ex.Message;
            Log.Error("Downloads", $"{r.FileName}: {ex.Message}", ex is InvalidDataException ? null : ex);
        }
        Notify(r);
    }

    private void Notify(DownloadRecord r)
    {
        if (r.State is not DownloadState.Downloading) Persist();
        try { Changed?.Invoke(r); } catch (Exception ex) { Log.Warn("Downloads", "Listener failed", ex); }
    }

    private void Persist()
    {
        try { lock (_lock) JsonStore.Save(_historyFile, History); }
        catch (Exception ex) { Log.Warn("Downloads", "Could not save download history", ex); }
    }
}
