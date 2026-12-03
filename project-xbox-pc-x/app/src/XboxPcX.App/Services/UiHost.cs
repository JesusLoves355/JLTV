using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using XboxPcX.Core.Infrastructure;

namespace XboxPcX.App.Services;

/// <summary>Access to the main window for pickers, plus opening folders and web pages with the OS.</summary>
public static class UiHost
{
    public static TopLevel? Top { get; set; }

    public static async Task<string?> PickFolderAsync(string title)
    {
        if (Top is null) return null;
        var result = await Top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title, AllowMultiple = false });
        return result.FirstOrDefault()?.TryGetLocalPath();
    }

    public static async Task<string?> PickFileAsync(string title, params string[] patterns)
    {
        if (Top is null) return null;
        var result = await Top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title, AllowMultiple = false,
            FileTypeFilter = patterns.Length == 0 ? null : new[] { new FilePickerFileType("Allowed files") { Patterns = patterns } },
        });
        return result.FirstOrDefault()?.TryGetLocalPath();
    }

    /// <summary>Opens a folder in Explorer. Only existing local folders are accepted.</summary>
    public static void OpenFolder(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        if (File.Exists(path)) path = Path.GetDirectoryName(path);
        if (!Directory.Exists(path)) { Log.Warn("UI", $"Folder not found: {path}"); return; }
        Shell(path!);
    }

    /// <summary>Opens a text/image file with its default app (crash reports, evidence).</summary>
    public static void OpenDocument(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is not (".txt" or ".json" or ".jsonl" or ".png" or ".jpg" or ".jpeg" or ".mp4" or ".md" or ".zip")) { OpenFolder(path); return; }
        if (File.Exists(path)) Shell(path);
    }

    /// <summary>Opens https:// links and the two Windows settings/store schemes used by dependency fixes.</summary>
    public static void OpenUrl(string url)
    {
        if (!(url.StartsWith("https://") || url.StartsWith("ms-settings:") || url.StartsWith("ms-windows-store:"))) return;
        Shell(url);
    }

    private static void Shell(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
        catch (Exception ex) { Log.Warn("UI", $"Could not open {target}: {ex.Message}"); }
    }
}
