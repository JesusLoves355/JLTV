using XboxPcX.Core.XSEmu.Integration;
using XboxPcX.Core.XSEmu;
using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using XboxPcX.Core.Compat;
using XboxPcX.Core.Downloads;
using XboxPcX.Core.Games;
using XboxPcX.Core.Hardware;
using XboxPcX.Core.Infrastructure;

namespace XboxPcX.App.Services;

public static class Palette
{
    public static readonly IBrush Green = new SolidColorBrush(Color.Parse("#3DCC4A"));
    public static readonly IBrush DeepGreen = new SolidColorBrush(Color.Parse("#107C10"));
    public static readonly IBrush Amber = new SolidColorBrush(Color.Parse("#F5A524"));
    public static readonly IBrush Orange = new SolidColorBrush(Color.Parse("#F97316"));
    public static readonly IBrush Red = new SolidColorBrush(Color.Parse("#E5484D"));
    public static readonly IBrush Grey = new SolidColorBrush(Color.Parse("#6B7280"));
    public static readonly IBrush Blue = new SolidColorBrush(Color.Parse("#3B82F6"));
}

/// <summary>Colour for a status: CompatStatus, CheckState, DownloadState, InstallStatus, LogLevel or bool.</summary>
public sealed class StatusBrushConverter : IValueConverter
{
    public static readonly StatusBrushConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        CoreStatus.Ready => Palette.Green,
        CoreStatus.Installed or CoreStatus.Detected => Palette.Blue,
        CoreStatus.Downloading or CoreStatus.Verifying => Palette.Blue,
        CoreStatus.NotReleased => Palette.Amber,
        CoreStatus.Incompatible or CoreStatus.Error => Palette.Red,
        LabStatus.Passed => Palette.Green,
        LabStatus.PartiallyWorking => Palette.Orange,
        LabStatus.Failed => Palette.Red,
        LabStatus.Blocked => Palette.Red,
        LabStatus.InDevelopment => Palette.Amber,
        LabStatus.NotAvailable or LabStatus.NotTested => Palette.Grey,
        GameReadiness.ReadyForCoreTesting or GameReadiness.Tested => Palette.Green,
        GameReadiness.FolderFound or GameReadiness.InspectionRequired => Palette.Blue,
        GameReadiness.Incomplete => Palette.Amber,
        GameReadiness.UnsupportedFormat => Palette.Red,
        GameReadiness.NotInstalled => Palette.Grey,
        ModuleState.WorksNow => Palette.Green,
        ModuleState.WaitsForCore => Palette.Amber,
        ModuleState.Placeholder => Palette.Grey,
        CompatStatus.Verified => Palette.Green,
        CompatStatus.Playable => Palette.DeepGreen,
        CompatStatus.PartiallyWorking => Palette.Orange,
        CompatStatus.InDevelopment => Palette.Amber,
        CompatStatus.NotSupported => Palette.Red,
        CompatStatus.NotTested => Palette.Grey,
        ProfileTier.Recommended => Palette.Green,
        ProfileTier.Minimum => Palette.Amber,
        ProfileTier.BelowMinimum => Palette.Red,
        ProfileTier.Unknown => Palette.Grey,
        CheckState.Pass => Palette.Green,
        CheckState.Partial => Palette.Amber,
        CheckState.Fail => Palette.Red,
        CheckState.Unknown => Palette.Grey,
        DownloadState.Completed => Palette.Green,
        DownloadState.Downloading or DownloadState.Verifying => Palette.Blue,
        DownloadState.Failed => Palette.Red,
        DownloadState.Cancelled or DownloadState.Queued => Palette.Grey,
        InstallStatus.Installed => Palette.Green,
        InstallStatus.NotInstalled => Palette.Grey,
        InstallStatus.ExecutableMissing or InstallStatus.ConfigUnreadable => Palette.Amber,
        InstallStatus.EncryptedPackage => Palette.Red,
        LogLevel.Critical or LogLevel.Error => Palette.Red,
        LogLevel.Warning => Palette.Amber,
        LogLevel.Info => Palette.Green,
        LogLevel.Debug => Palette.Grey,
        true => Palette.Green,
        false => Palette.Red,
        _ => Palette.Grey,
    };

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class StatusTextConverter : IValueConverter
{
    public static readonly StatusTextConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        CompatStatus s => s.Label(),
        CoreStatus c => c.Label(),
        LabStatus l => l.Label(),
        LabCategory lc => lc.Name(),
        GameReadiness g => g.Label(),
        ModuleState.WorksNow => "WORKS NOW",
        ModuleState.WaitsForCore => "WAITS FOR CORE",
        ModuleState.Placeholder => "PLACEHOLDER",
        ProfileTier.Recommended => "RECOMMENDED",
        ProfileTier.Minimum => "MINIMUM",
        ProfileTier.BelowMinimum => "BELOW MINIMUM",
        ProfileTier.Unknown => "NOT SCANNED",
        CheckState.Pass => "PASS",
        CheckState.Partial => "PARTIAL",
        CheckState.Fail => "FAIL",
        CheckState.Unknown => "UNKNOWN",
        DownloadState d => d.ToString().ToUpperInvariant(),
        null => "",
        _ => value.ToString(),
    };

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>File path → Bitmap, cached; null for a missing or unreadable image.</summary>
public sealed class PathToBitmapConverter : IValueConverter
{
    public static readonly PathToBitmapConverter Instance = new();
    private static readonly Dictionary<string, Bitmap?> Cache = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not string path || string.IsNullOrWhiteSpace(path)) return null;
        if (Cache.TryGetValue(path, out var b)) return b;
        try { b = File.Exists(path) ? Bitmap.DecodeToWidth(File.OpenRead(path), 320) : null; }
        catch { b = null; }
        Cache[path] = b;
        return b;
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class PercentConverter : IValueConverter
{
    public static readonly PercentConverter Instance = new();
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is double d ? d * 100 : 0d;
    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class BytesConverter : IValueConverter
{
    public static readonly BytesConverter Instance = new();
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        long l => XboxPcX.Core.XSEmu.Format.Bytes(l),
        null => "",
        _ => value.ToString(),
    };
    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
