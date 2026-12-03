using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using XboxPcX.App.Services;
using XboxPcX.Core.Hardware;
using XboxPcX.Core.Infrastructure;
using XboxPcX.Core.XSEmu;

namespace XboxPcX.App.ViewModels;

public sealed record InfoRow(string Name, string Value, string Note = "");

/// <summary>Graphics: every adapter's memory, which one Windows uses for "high performance", and a Direct3D 12 self-test.</summary>
public sealed partial class GraphicsViewModel : PageViewModel
{
    public GraphicsViewModel(MainWindowViewModel shell) : base(shell) { }
    public override string Title => "Graphics";
    public override string Subtitle => "Active GPU, video memory, driver, Direct3D 12 features and Windows' graphics preference";

    [ObservableProperty] private GraphicsDiagnosticsReport? _report;
    [ObservableProperty] private IReadOnlyList<InfoRow> _rows = Array.Empty<InfoRow>();
    [ObservableProperty] private GpuSelfTestResult? _selfTest;
    [ObservableProperty] private bool _busy;
    [ObservableProperty] private string _preferenceText = "";

    public override void OnActivated() { if (Report is null) _ = Refresh(); }

    [RelayCommand] private Task Refresh() => Shell.Guard("Graphics diagnostics", async () =>
    {
        Busy = true;
        try { Report = await Task.Run(GraphicsDiagnostics.Collect); Build(); }
        finally { Busy = false; }
    });

    private void Build()
    {
        var r = Report!;
        var hw = Services.Hardware.Report;
        var target = r.Preferred;
        var gpu = hw?.Gpus.FirstOrDefault(g => g.Name == target?.Name) ?? hw?.PrimaryGpu;
        string Gb(long? b) => b is { } v ? $"{v / 1073741824.0:0.0} GB" : "not available";
        var rows = new List<InfoRow>
        {
            new("GPU XSEmu should use", target?.Name ?? "none detected", "Chosen by the most dedicated video memory"),
            new("Windows' high-performance GPU", r.HighPerformanceAdapter ?? "not available", r.HighPerformanceAdapter is null ? "" : r.WindowsAgreesWithPreferred ? "Matches" : "Differs from the GPU XSEmu should use"),
            new("Windows' default GPU (adapter 0)", r.DefaultAdapter ?? "not available"),
            new("Dedicated video memory", Gb(target?.DedicatedVideoMemory)),
            new("Shared system memory", Gb(target?.SharedSystemMemory), "System RAM the GPU may borrow"),
            new("Video memory budget / in use", target?.LocalBudget is { } b ? $"{Gb(b)} / {Gb(target.LocalUsage)}" : "not available", "From DXGI QueryVideoMemoryInfo"),
            new("Driver", gpu?.DriverVersion ?? "not detected"),
            new("Direct3D feature level", gpu?.MaxFeatureLevel ?? "not queried"),
            new("Shader Model", gpu?.ShaderModel ?? "not queried", "XSEmu needs 6.6"),
            new("Mesh shaders", gpu?.MeshShaderTier is { } t ? (t >= 1 ? $"Tier {t}" : "Not supported") : "not queried", "XSEmu needs tier 1"),
            new("GPU upload heaps", gpu?.GpuUploadHeaps switch { true => "Supported", false => "Not supported", _ => "not queried" }),
            new("Resizable BAR", gpu?.ResizableBar switch { true => "On", false => "Off", _ => "not detected" }),
        };
        Rows = rows;
        var install = Services.Xsemu.ActiveInstall;
        PreferenceText = install is not { Verified: true } ? "XSEmu isn't installed; the preference is set when it is."
            : !GpuPreference.IsSupported ? "Needs Windows."
            : LaunchGuard.GraphicsExecutables(install).All(GpuPreference.IsHighPerformance) ? "XSEmu is set to High performance graphics." : "XSEmu isn't set to High performance graphics yet.";
    }

    [RelayCommand] private void SetPreference()
    {
        if (Services.Xsemu.ActiveInstall is not { Verified: true } install) { Shell.Notify("No verified XSEmu install", "Install XSEmu first.", ToastKind.Warning); return; }
        if (!GpuPreference.IsSupported) { Shell.Notify("Needs Windows", "The graphics preference is a Windows setting.", ToastKind.Warning); return; }
        var n = GpuPreference.SetHighPerformance(LaunchGuard.GraphicsExecutables(install));
        if (Report is not null) Build();
        Shell.Notify("Graphics preference", n > 0 ? $"{n} XSEmu program(s) set to High performance" : "Already set", ToastKind.Success);
    }

    [RelayCommand] private Task RunSelfTest() => Shell.Guard("GPU self-test", async () =>
    {
        Busy = true;
        try
        {
            SelfTest = await Task.Run(GraphicsDiagnostics.SelfTest);
            Log.Write(SelfTest.Ok ? LogLevel.Info : LogLevel.Warning, "Graphics", SelfTest.Summary);
            Shell.Notify("GPU self-test", SelfTest.Summary, SelfTest.Ok ? ToastKind.Success : ToastKind.Error);
        }
        finally { Busy = false; }
    });
}

/// <summary>CPU and memory: architecture, instruction sets, RAM, commit and virtual memory, and a safe allocation test.</summary>
public sealed partial class CpuMemoryViewModel : PageViewModel
{
    public CpuMemoryViewModel(MainWindowViewModel shell) : base(shell) { }
    public override string Title => "CPU & Memory";
    public override string Subtitle => "Processor, instruction sets, installed and available memory, commit and a real allocation test";

    [ObservableProperty] private IReadOnlyList<InfoRow> _cpuRows = Array.Empty<InfoRow>();
    [ObservableProperty] private IReadOnlyList<InfoRow> _memoryRows = Array.Empty<InfoRow>();
    [ObservableProperty] private IReadOnlyList<InfoRow> _diskRows = Array.Empty<InfoRow>();
    [ObservableProperty] private AllocationTestResult? _allocation;
    [ObservableProperty] private bool _busy;
    public IReadOnlyList<int> AllocationSizesGb { get; } = new[] { 1, 2, 4, 8 };
    [ObservableProperty] private int _allocationGb = 2;

    public override void OnActivated() => Refresh();

    [RelayCommand] private void Refresh()
    {
        var hw = Services.Hardware.Report;
        var arch = CpuArchitecture.Read();
        string Gb(long? b) => b is { } v ? $"{v / 1073741824.0:0.0} GB" : "not available";
        CpuRows = new[]
        {
            new InfoRow("Processor", hw?.CpuName ?? "Scan the hardware"),
            new InfoRow("Architecture", $"{arch.OsArchitecture} (this app: {arch.ProcessArchitecture})", arch.Detail),
            new InfoRow("Cores / logical processors", $"{hw?.CpuCores?.ToString() ?? "?"} / {arch.LogicalProcessors}", "Series X|S games expect 7 cores of their own"),
            new InfoRow("AVX2", hw is null ? "unknown" : hw.HasAvx2 ? "Yes" : "No", "Xbox game code is built for CPUs with AVX2"),
            new InfoRow("Instruction sets", hw is null ? "unknown" : string.Join(" ", hw.CpuFeatures)),
            new InfoRow("Max clock", hw?.CpuMaxMhz is > 0 ? $"{hw.CpuMaxMhz} MHz" : "not reported"),
        };
        var m = MemoryProbe.Read();
        MemoryRows = new[]
        {
            new InfoRow("Installed RAM", hw is { InstalledRamBytes: > 0 } ? Gb(hw.InstalledRamBytes) : "not reported"),
            new InfoRow("Visible to Windows", Gb(m.TotalPhysical), "A little is reserved by firmware and integrated graphics"),
            new InfoRow("Available now", Gb(m.AvailablePhysical), m.UsedPercent is { } u ? $"{u:0}% in use" : ""),
            new InfoRow("Committed / commit limit", m.CommitLimit is { } l ? $"{Gb(m.CommitTotal)} / {Gb(l)}" : "not available", "The Core commits title memory up front"),
            new InfoRow("Commit headroom", Gb(m.CommitHeadroom)),
            new InfoRow("Virtual address space (this app)", m.TotalVirtual is { } tv ? $"{Gb(m.AvailableVirtual)} free of {tv / 1099511627776.0:0} TB" : "not available"),
            new InfoRow("Source", m.Source),
        };
        DiskRows = (hw?.Drives ?? new()).Select(d => new InfoRow(d.Name, $"{d.FreeGb:0} GB free of {d.TotalGb:0} GB", d.Format)).ToList();
    }

    [RelayCommand] private Task RunAllocation() => Shell.Guard("Allocation test", async () =>
    {
        if (!await Shell.ConfirmAsync("Run the memory allocation test?", $"Commits and touches up to {AllocationGb} GB, then frees it. At least 2 GB is always left free, so it can't push the PC into heavy paging.", "Run test")) return;
        Busy = true;
        try
        {
            Allocation = await Task.Run(() => AllocationTest.Run((long)AllocationGb << 30));
            Log.Info("Memory", Allocation.Detail);
            Refresh();
        }
        finally { Busy = false; }
    });
}

public sealed partial class PadRow : ObservableObject
{
    public int Slot { get; init; }
    public string Name => $"Controller {Slot + 1}";
    [ObservableProperty] private bool _connected;
    [ObservableProperty] private string _buttons = "";
    [ObservableProperty] private string _sticks = "";
    [ObservableProperty] private string _triggers = "";
    [ObservableProperty] private string _battery = "";
    [ObservableProperty] private double _leftTrigger;
    [ObservableProperty] private double _rightTrigger;
}

/// <summary>Controllers: four XInput slots live, buttons, sticks with dead zones, triggers, vibration, mapping and reconnection.</summary>
public sealed partial class ControllersViewModel : PageViewModel
{
    private DispatcherTimer? _timer;
    private readonly ConnectionLog _log = new();

    public ControllersViewModel(MainWindowViewModel shell) : base(shell)
    {
        var s = Services.Settings.Current;
        _leftDeadZone = s.ControllerLeftDeadZone; _rightDeadZone = s.ControllerRightDeadZone; _triggerThreshold = s.ControllerTriggerThreshold;
        _swapAB = s.ControllerSwapAB; _invertY = s.ControllerInvertY;
        for (var i = 0; i < 4; i++) Pads.Add(new PadRow { Slot = i });
    }

    public override string Title => "Controllers";
    public override string Subtitle => "Xbox controllers through XInput, mapping for this app, and a keyboard and mouse check";
    public ObservableCollection<PadRow> Pads { get; } = new();
    public ObservableCollection<string> Events { get; } = new();
    [ObservableProperty] private int _leftDeadZone;
    [ObservableProperty] private int _rightDeadZone;
    [ObservableProperty] private int _triggerThreshold;
    [ObservableProperty] private bool _swapAB;
    [ObservableProperty] private bool _invertY;
    [ObservableProperty] private string _keyboardText = "Press any key while this page is open.";
    [ObservableProperty] private string _mouseText = "Move or click the mouse over the test area.";
    public string CoreNote => "Games read controllers themselves through GameInput, the input system the XSEmu Core uses. These settings change this app's navigation only.";
    public string PlatformNote => OperatingSystem.IsWindows() ? (ControllerDiagnostics.LastError ?? "") : "XInput needs Windows: no controllers can be read here.";

    public override void OnActivated()
    {
        _timer ??= new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(50) };
        _timer.Tick -= Tick;
        _timer.Tick += Tick;
        _timer.Start();
        Tick(null, EventArgs.Empty);
    }

    /// <summary>Stops polling when another page is shown (called by the shell).</summary>
    public void Deactivate() => _timer?.Stop();

    private void Tick(object? sender, EventArgs e)
    {
        if (Shell.CurrentPage != this) { _timer?.Stop(); return; }
        var map = new ControllerMapping { LeftDeadZone = LeftDeadZone, RightDeadZone = RightDeadZone, TriggerThreshold = TriggerThreshold, SwapAB = SwapAB, InvertY = InvertY };
        var pads = ControllerDiagnostics.ReadAll();
        foreach (var line in _log.Update(pads, DateTimeOffset.Now)) { Events.Insert(0, line); Log.Info("Controller", line); }
        foreach (var p in pads)
        {
            var row = Pads[p.Slot];
            row.Connected = p.Connected;
            if (!p.Connected) { row.Buttons = ""; row.Sticks = ""; row.Triggers = ""; row.Battery = ""; row.LeftTrigger = row.RightTrigger = 0; continue; }
            var pressed = p.Pressed.Select(b => SwapAB && b == "A" ? "B (mapped from A)" : SwapAB && b == "B" ? "A (mapped from B)" : b).ToList();
            row.Buttons = pressed.Count == 0 ? "none" : string.Join(", ", pressed);
            var (lx, ly) = ControllerMapping.ApplyDeadZone(p.LeftX, p.LeftY, LeftDeadZone);
            var (rx, ry) = ControllerMapping.ApplyDeadZone(p.RightX, p.RightY, RightDeadZone);
            if (InvertY) { ly = -ly; ry = -ry; }
            row.Sticks = $"Left {lx:+0.00;-0.00} {ly:+0.00;-0.00}  ·  Right {rx:+0.00;-0.00} {ry:+0.00;-0.00}   (raw {p.LeftX}, {p.LeftY})";
            row.LeftTrigger = map.Trigger(p.LeftTrigger) * 100;
            row.RightTrigger = map.Trigger(p.RightTrigger) * 100;
            row.Triggers = $"LT {p.LeftTrigger}  RT {p.RightTrigger}";
            row.Battery = p.Battery ?? "";
        }
    }

    [RelayCommand] private async Task Vibrate(PadRow row)
    {
        if (!ControllerDiagnostics.Vibrate(row.Slot, 0.6, 0.6)) { Shell.Notify("Vibration", $"{row.Name} isn't connected.", ToastKind.Warning); return; }
        await Task.Delay(500);
        ControllerDiagnostics.Vibrate(row.Slot, 0, 0);
        Events.Insert(0, $"{DateTime.Now:HH:mm:ss} vibration test on {row.Name}");
    }

    [RelayCommand] private void SaveMapping()
    {
        Services.Settings.Update(s =>
        {
            s.ControllerLeftDeadZone = LeftDeadZone; s.ControllerRightDeadZone = RightDeadZone; s.ControllerTriggerThreshold = TriggerThreshold;
            s.ControllerSwapAB = SwapAB; s.ControllerInvertY = InvertY;
        });
        Shell.Notify("Controller mapping saved", SwapAB ? "A and B are swapped in this app." : "Standard layout.", ToastKind.Success);
    }

    [RelayCommand] private void ResetMapping()
    {
        LeftDeadZone = ControllerMapping.DefaultLeftDeadZone; RightDeadZone = ControllerMapping.DefaultRightDeadZone;
        TriggerThreshold = ControllerMapping.DefaultTriggerThreshold; SwapAB = false; InvertY = false;
        SaveMapping();
    }
}

/// <summary>Audio: output devices, the default, supported sample rates, latency, a test tone and device-change events.</summary>
public sealed partial class AudioViewModel : PageViewModel
{
    private IDisposable? _watcher;
    public AudioViewModel(MainWindowViewModel shell) : base(shell) { }
    public override string Title => "Audio";
    public override string Subtitle => "Output devices, formats and latency. The XSEmu Core plays sound through XAudio2 at 48 kHz on the default device.";

    [ObservableProperty] private AudioReport? _report;
    [ObservableProperty] private AudioDevice? _selected;
    [ObservableProperty] private DependencyResult? _coreCheck;
    [ObservableProperty] private bool _busy;
    public ObservableCollection<string> Events { get; } = new();

    public override void OnActivated()
    {
        if (Report is null) _ = Refresh();
        if (_watcher is null && OperatingSystem.IsWindows())
        {
            try
            {
                var w = new AudioDiagnostics.DeviceWatcher();
                w.Changed += msg => Dispatcher.UIThread.Post(() => { Events.Insert(0, $"{DateTime.Now:HH:mm:ss} {msg}"); _ = Refresh(); });
                _watcher = w;
            }
            catch (Exception ex) { Events.Insert(0, "Device notifications unavailable: " + ex.Message); }
        }
    }

    [RelayCommand] private Task Refresh() => Shell.Guard("Audio diagnostics", async () =>
    {
        Busy = true;
        try
        {
            Report = await Task.Run(AudioDiagnostics.Collect);
            Selected = Report.Outputs.FirstOrDefault(d => d.Id == Selected?.Id) ?? Report.Default ?? Report.Outputs.FirstOrDefault();
            var def = Report.Default;
            CoreCheck = Core.XSEmu.Integration.CoreAudioAdapter.Check(def is not null, def is null ? null : def.RateSupport.TryGetValue(48000, out var s) ? s : null, def?.Name);
        }
        finally { Busy = false; }
    });

    [RelayCommand] private Task PlayTone() => Shell.Guard("Test tone", async () =>
    {
        Busy = true;
        try
        {
            var r = await Task.Run(() => AudioDiagnostics.PlayTestTone(Selected?.Id));
            Events.Insert(0, $"{DateTime.Now:HH:mm:ss} {r.Device}: {r.Detail}{(r.OpenLatencyMs is { } ms ? $" (opened in {ms:0} ms)" : "")}");
            Shell.Notify("Test tone", r.Detail, r.Ok ? ToastKind.Success : ToastKind.Error);
        }
        finally { Busy = false; }
    });

    [RelayCommand] private void OpenSoundSettings() => UiHost.OpenUrl("ms-settings:sound");
}

/// <summary>Performance: live measured values, history, CSV export, and the crash and Core session logs. No FPS unless the Core sends it.</summary>
public sealed partial class PerformanceViewModel : PageViewModel
{
    private DispatcherTimer? _timer;
    public PerformanceViewModel(MainWindowViewModel shell) : base(shell) { }
    public override string Title => "Performance";
    public override string Subtitle => "Measured CPU, memory, GPU, storage and app usage. Frame rate appears only when the XSEmu Core reports it.";

    [ObservableProperty] private IReadOnlyList<InfoRow> _current = Array.Empty<InfoRow>();
    [ObservableProperty] private int _sampleCount;
    [ObservableProperty] private bool _recording = true;
    public ObservableCollection<string> Recent { get; } = new();

    public override void OnActivated()
    {
        _timer ??= new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(2) };
        _timer.Tick -= Tick;
        _timer.Tick += Tick;
        _timer.Start();
        Tick(null, EventArgs.Empty);
    }

    private async void Tick(object? sender, EventArgs e)
    {
        if (Shell.CurrentPage != this && !Recording) { _timer?.Stop(); return; }
        PerfSample s;
        try { s = await Task.Run(Services.Monitor.Sample); } catch (Exception ex) { Log.Warn("Performance", ex.Message); return; }
        SampleCount = Services.Monitor.History.Count;
        string P(double? v) => v is { } x ? $"{x:0}%" : "not available";
        string Gb(long? b) => b is { } v ? $"{v / 1073741824.0:0.0} GB" : "not available";
        Current = new[]
        {
            new InfoRow("CPU (whole PC)", P(s.CpuPercent)),
            new InfoRow("RAM in use", P(s.RamUsedPercent), $"{Gb(s.RamAvailableBytes)} available"),
            new InfoRow("Committed memory", Gb(s.CommitBytes)),
            new InfoRow("GPU load", P(s.GpuPercent), s.GpuPercent is null ? "Needs nvidia-smi from the NVIDIA driver" : "nvidia-smi"),
            new InfoRow("GPU temperature", s.GpuTempC is { } t ? $"{t:0} °C" : "not available"),
            new InfoRow("Video memory in use", s.VramUsedBytes is { } vu ? $"{Gb(vu)} of {Gb(s.VramTotalBytes)}" : "not available"),
            new InfoRow("CPU temperature", "not available", "Windows doesn't expose it without vendor tools or admin rights"),
            new InfoRow("System drive free", Gb(s.SystemDriveFreeBytes)),
            new InfoRow("This app: memory", Gb(s.AppWorkingSetBytes)),
            new InfoRow("This app: CPU", P(s.AppCpuPercent)),
            new InfoRow("Frame rate", s.CoreFps is { } f ? $"{f:0.0} FPS ({s.CoreFrameMs:0.0} ms)" : "no game running", "Only from the Core's own stats messages"),
        };
        Recent.Insert(0, $"{s.Time:HH:mm:ss}  CPU {P(s.CpuPercent)}  RAM {P(s.RamUsedPercent)}  GPU {P(s.GpuPercent)}");
        while (Recent.Count > 30) Recent.RemoveAt(Recent.Count - 1);
    }

    [RelayCommand] private Task ExportCsv() => Shell.Guard("Export performance", async () =>
    {
        Directory.CreateDirectory(Services.Paths.PerformanceDir);
        var file = Path.Combine(Services.Paths.PerformanceDir, $"performance-{DateTime.Now:yyyyMMdd-HHmmss}.csv");
        await File.WriteAllTextAsync(file, SystemMonitor.ToCsv(Services.Monitor.History));
        Shell.Notify("Performance exported", $"{SampleCount} samples → {file}", ToastKind.Success);
        UiHost.OpenFolder(Services.Paths.PerformanceDir);
    });

    [RelayCommand] private void OpenCrashLogs() => UiHost.OpenFolder(Services.Paths.Crashes);
    [RelayCommand] private void OpenCoreLogs() => UiHost.OpenFolder(Services.Paths.CoreSessionLogs);
    [RelayCommand] private void OpenAppLogs() => UiHost.OpenFolder(Services.Paths.Logs);
}
