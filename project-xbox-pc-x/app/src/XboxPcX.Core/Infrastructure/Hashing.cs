using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace XboxPcX.Core.Infrastructure;

public static partial class Hashing
{
    [GeneratedRegex("^[0-9a-f]{64}$")]
    private static partial Regex Hex64();

    public static string Sha256File(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    /// <summary>Accepts "sha256:abc..." or "abc..."; returns lowercase hex or null when it isn't a SHA-256.</summary>
    public static string? NormalizeSha256(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var v = value.Trim().ToLowerInvariant();
        if (v.StartsWith("sha256:")) v = v[7..];
        return Hex64().IsMatch(v) ? v : null;
    }
}

public static class ZipSafety
{
    /// <summary>Entry names that would land outside the folder the zip is unpacked into.</summary>
    public static IReadOnlyList<string> UnsafeEntries(string zipPath)
    {
        using var archive = ZipFile.OpenRead(zipPath);
        return UnsafeEntries(archive);
    }

    public static IReadOnlyList<string> UnsafeEntries(ZipArchive archive)
    {
        var bad = new List<string>();
        foreach (var e in archive.Entries)
        {
            var n = e.FullName.Replace('\\', '/');
            var parts = n.Split('/');
            if (n.StartsWith('/') || (n.Length > 1 && n[1] == ':') || parts.Contains("..") || n.Contains('\0'))
                bad.Add(e.FullName);
        }
        return bad;
    }

    public static IReadOnlyList<string> EntryNames(string zipPath)
    {
        using var archive = ZipFile.OpenRead(zipPath);
        return archive.Entries.Select(e => e.FullName.Replace('\\', '/')).ToList();
    }
}
