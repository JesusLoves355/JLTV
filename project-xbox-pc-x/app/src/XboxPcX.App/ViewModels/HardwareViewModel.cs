using System.Text;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using XboxPcX.App.Services;
using XboxPcX.Core.Hardware;
using XboxPcX.Core.Infrastructure;

namespace XboxPcX.App.ViewModels;

public sealed record ProfileCheck(string Item, string Expected, string Detected, CheckState State);

public sealed partial class HardwareViewModel : PageViewModel
{
    public HardwareViewModel(MainWindowViewModel shell) : base(shell)
    {
        Hardware.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(HardwareState.Report)) BuildProfile();
            if (e.PropertyName is nameof(HardwareState.Profile)) OnPropertyChanged(nameof(AdjustmentStatus));
        };
        BuildProfile();
    }

    public override string Title => "Hardware";
    public override string Subtitle => "What this PC has, checked against XSEmu's published requirements";
    public HardwareState Hardware => Services.Hardware;
    public string ScoreExplanation => CompatibilityScore.Explanation;
    public string AdjustmentStatus => Services.LastAdjustment;
    public bool HasLimits => Hardware.Profile.Limits.Count > 0;

    [RelayCommand] private void ApplyAdjustments()
    {
        var result = Services.ApplyHardwareAdjustments(force: true);
        OnPropertyChanged(nameof(AdjustmentStatus));
        Shell.Notify("Adjusted for this PC", result, Hardware.Profile.Tier == ProfileTier.Unknown ? ToastKind.Warning : ToastKind.Success);
    }

    [ObservableProperty] private IReadOnlyList<ProfileCheck> _profile = Array.Empty<ProfileCheck>();

    /// <summary>The owner's laptop as they described it; compared with what was actually detected.</summary>
    private void BuildProfile()
    {
        var r = Hardware.Report;
        if (r is null) { Profile = Array.Empty<ProfileCheck>(); return; }
        var gpu = r.PrimaryGpu;
        Profile = new[]
        {
            new ProfileCheck("Laptop", "Acer Nitro V 16S", $"{r.Manufacturer} {r.Model}",
                r.Manufacturer == "Unknown" ? CheckState.Unknown : (r.Manufacturer + r.Model).Contains("Nitro", StringComparison.OrdinalIgnoreCase) ? CheckState.Pass : CheckState.Partial),
            new ProfileCheck("GPU", "NVIDIA GeForce RTX 5060 Laptop GPU", gpu?.Name ?? "Not detected",
                gpu is null ? CheckState.Unknown : gpu.Name.Contains("5060", StringComparison.OrdinalIgnoreCase) ? CheckState.Pass : CheckState.Partial),
            new ProfileCheck("RAM", "32 GB", r.InstalledRamGb > 0 ? $"{r.InstalledRamGb:0} GB" : "Not detected",
                r.InstalledRamGb <= 0 ? CheckState.Unknown : r.InstalledRamGb >= 30 ? CheckState.Pass : CheckState.Partial),
            new ProfileCheck("Windows", "Windows 11", r.OsName,
                r.WindowsBuild is null ? CheckState.Unknown : r.WindowsBuild >= 22000 ? CheckState.Pass : CheckState.Partial),
        };
    }

    [RelayCommand] private Task Scan() => Shell.Guard("Hardware scan", async () =>
    {
        await Hardware.ScanAsync();
        OnPropertyChanged(nameof(AdjustmentStatus));
        OnPropertyChanged(nameof(HasLimits));
        Shell.Notify("Hardware scanned", Hardware.Score is { } s ? $"Requirement score {s.Score}/{s.Max}" : "Done", ToastKind.Success);
    });

    [RelayCommand] private Task Export() => Shell.Guard("Export hardware report", async () =>
    {
        if (Hardware.Report is not { } r) return;
        var dir = Path.Combine(Services.Paths.Root, "reports");
        Directory.CreateDirectory(dir);
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var json = Path.Combine(dir, $"hardware-{stamp}.json");
        await File.WriteAllTextAsync(json, JsonSerializer.Serialize(new { report = r, score = Hardware.Score, dependencies = Hardware.Dependencies }, JsonStore.Options));
        var txt = Path.Combine(dir, $"hardware-{stamp}.txt");
        await File.WriteAllTextAsync(txt, ToText(r, Hardware.Score, Hardware.Dependencies));
        Shell.Notify("Report saved", txt, ToastKind.Success);
        UiHost.OpenFolder(dir);
    });

    public static string ToText(HardwareReport r, CompatibilityScore? score, IReadOnlyList<DependencyResult> deps)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"PROJECT XBOX PC X hardware report, {r.CollectedAt:yyyy-MM-dd HH:mm}");
        sb.AppendLine($"Machine:  {r.Manufacturer} {r.Model}");
        sb.AppendLine($"OS:       {r.OsName} {r.WindowsDisplayVersion}");
        sb.AppendLine($"CPU:      {r.CpuName}, {r.CpuCores} cores / {r.CpuThreads} threads{(r.CpuMaxMhz > 0 ? $", {r.CpuMaxMhz} MHz" : "")}; {string.Join(" ", r.CpuFeatures)}");
        sb.AppendLine($"RAM:      {r.InstalledRamGb:0.0} GB");
        foreach (var g in r.Gpus)
            sb.AppendLine($"GPU:      {g.Name} ({g.Vendor}), {g.VramGb:0.0} GB, driver {g.DriverVersion}, FL {g.MaxFeatureLevel}, SM {g.ShaderModel}, mesh tier {g.MeshShaderTier}, RT {g.RaytracingTier}, upload heaps {g.GpuUploadHeaps}, ReBAR {g.ResizableBar}");
        sb.AppendLine($"DirectX:  {r.DirectXSummary}");
        foreach (var d in r.Drives) sb.AppendLine($"Drive:    {d.Name} {d.Format} {d.FreeGb:0} GB free of {d.TotalGb:0} GB");
        if (score is not null)
        {
            sb.AppendLine().AppendLine($"Requirement score: {score.Score}/{score.Max} ({score.Grade})");
            foreach (var c in score.Criteria) sb.AppendLine($"  [{c.State,-7}] {c.Points,2}/{c.MaxPoints,-2} {c.Name}: {c.Detail}  (needs {c.Requirement}; {c.Source})");
            sb.AppendLine(CompatibilityScore.Explanation);
        }
        var profile = HardwareProfile.Build(r);
        sb.AppendLine().AppendLine($"Adjusted for this PC: {profile.Tier} - {profile.Summary}");
        sb.AppendLine($"  {profile.MinimumReason}");
        foreach (var a in profile.Adjustments) sb.AppendLine($"  {(a.Automatic ? "[auto]" : "      ")} {a.Name}: {a.Value} ({a.Reason})");
        foreach (var l in profile.Limits) sb.AppendLine($"  [limit] {l}");
        sb.AppendLine().AppendLine("Dependencies:");
        foreach (var d in deps) sb.AppendLine($"  [{d.State,-7}] {d.Name} ({d.RequiredText}): {d.Detail}");
        if (r.ProbeErrors.Count > 0) { sb.AppendLine().AppendLine("Probe errors:"); foreach (var e in r.ProbeErrors) sb.AppendLine("  " + e); }
        return sb.ToString();
    }

    [RelayCommand] private void OpenFix(DependencyResult d) { if (d.FixUrl is { } u) UiHost.OpenUrl(u); }
}
