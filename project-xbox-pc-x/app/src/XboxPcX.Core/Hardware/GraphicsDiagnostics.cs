using System.Diagnostics;
using System.Runtime.Versioning;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace XboxPcX.Core.Hardware;

public sealed class AdapterMemory
{
    public string Name { get; set; } = "";
    public uint VendorId { get; set; }
    public bool IsSoftware { get; set; }
    public long DedicatedVideoMemory { get; set; }
    public long DedicatedSystemMemory { get; set; }
    public long SharedSystemMemory { get; set; }
    /// <summary>From IDXGIAdapter3.QueryVideoMemoryInfo; null when unavailable.</summary>
    public long? LocalBudget { get; set; }
    public long? LocalUsage { get; set; }
    public long? NonLocalBudget { get; set; }
    public long? NonLocalUsage { get; set; }
    /// <summary>Windows' order for "high performance" (0 = first choice); null when IDXGIFactory6 is unavailable.</summary>
    public int? HighPerformanceRank { get; set; }
}

public sealed class GraphicsDiagnosticsReport
{
    public List<AdapterMemory> Adapters { get; set; } = new();
    /// <summary>The adapter Windows hands out first for "high performance" requests.</summary>
    public string? HighPerformanceAdapter { get; set; }
    /// <summary>The adapter Windows picks by default (adapter 0).</summary>
    public string? DefaultAdapter { get; set; }
    public List<string> Errors { get; set; } = new();
    public DateTimeOffset CollectedAt { get; set; } = DateTimeOffset.Now;

    /// <summary>The GPU to prefer: most dedicated video memory (an RTX 5060 over a Radeon 780M, for example).</summary>
    public AdapterMemory? Preferred => Adapters.Where(a => !a.IsSoftware).OrderByDescending(a => a.DedicatedVideoMemory).FirstOrDefault();
    public bool WindowsAgreesWithPreferred => Preferred is not null && HighPerformanceAdapter == Preferred.Name;
}

public sealed record GpuSelfTestStep(string Name, bool Ok, string Detail, double Ms);

public sealed record GpuSelfTestResult(string Adapter, bool Ok, IReadOnlyList<GpuSelfTestStep> Steps)
{
    public string Summary => Ok ? $"{Adapter}: Direct3D 12 device, queue, memory, GPU work and fence all worked." : $"{Adapter}: failed at {Steps.FirstOrDefault(s => !s.Ok)?.Name}.";
}

/// <summary>Graphics details beyond the hardware scan: per-adapter memory budgets, Windows' GPU order, and a small D3D12 self-test.</summary>
public static class GraphicsDiagnostics
{
    [System.Runtime.InteropServices.DllImport("d3dcompiler_47.dll", CharSet = System.Runtime.InteropServices.CharSet.Ansi)]
    private static extern int D3DCompile(byte[] src, nint size, string? name, nint defines, nint include, string entry, string target, uint flags1, uint flags2, out nint code, out nint errors);

    /// <summary>Compiles a small pixel shader with the system's d3dcompiler_47.dll: proves the shader compiler works. (The Core's own DXIL pipeline isn't documented; this tests the Windows side only.)</summary>
    private static string CompileTestShader()
    {
        var hlsl = System.Text.Encoding.ASCII.GetBytes("float4 main(float4 p : SV_Position) : SV_Target { return float4(p.xy * 0.001, 0.5, 1); }");
        var hr = D3DCompile(hlsl, hlsl.Length, "selftest.hlsl", 0, 0, "main", "ps_5_0", 0, 0, out var code, out var errors);
        var msg = "";
        if (errors != 0) { msg = "compiler errors"; System.Runtime.InteropServices.Marshal.Release(errors); }
        if (code != 0) System.Runtime.InteropServices.Marshal.Release(code);
        if (hr < 0) throw new InvalidOperationException($"D3DCompile failed: 0x{hr:X8} {msg}");
        return "ps_5_0 test shader compiled with d3dcompiler_47.dll";
    }

    public static GraphicsDiagnosticsReport Collect()
    {
        var r = new GraphicsDiagnosticsReport();
        if (!OperatingSystem.IsWindows()) { r.Errors.Add("Graphics diagnostics use DXGI and Direct3D 12, which need Windows."); return r; }
        try { CollectWindows(r); } catch (Exception ex) { r.Errors.Add("DXGI: " + ex.Message); }
        return r;
    }

    [SupportedOSPlatform("windows")]
    private static void CollectWindows(GraphicsDiagnosticsReport r)
    {
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        for (uint i = 0; factory.EnumAdapters1(i, out var adapter).Success; i++)
        {
            using (adapter)
            {
                var d = adapter.Description1;
                var a = new AdapterMemory
                {
                    Name = d.Description.Trim(), VendorId = d.VendorId, IsSoftware = (d.Flags & AdapterFlags.Software) != 0,
                    DedicatedVideoMemory = (long)(ulong)d.DedicatedVideoMemory, DedicatedSystemMemory = (long)(ulong)d.DedicatedSystemMemory,
                    SharedSystemMemory = (long)(ulong)d.SharedSystemMemory,
                };
                try
                {
                    using var a3 = adapter.QueryInterfaceOrNull<IDXGIAdapter3>();
                    if (a3 is not null)
                    {
                        var local = a3.QueryVideoMemoryInfo(0, MemorySegmentGroup.Local);
                        var non = a3.QueryVideoMemoryInfo(0, MemorySegmentGroup.NonLocal);
                        a.LocalBudget = (long)local.Budget; a.LocalUsage = (long)local.CurrentUsage;
                        a.NonLocalBudget = (long)non.Budget; a.NonLocalUsage = (long)non.CurrentUsage;
                    }
                }
                catch (Exception ex) { r.Errors.Add($"{a.Name} memory budget: {ex.Message}"); }
                if (i == 0) r.DefaultAdapter = a.Name;
                r.Adapters.Add(a);
            }
        }
        try
        {
            using var f6 = factory.QueryInterfaceOrNull<IDXGIFactory6>();
            if (f6 is not null)
                for (uint i = 0; f6.EnumAdapterByGpuPreference(i, Vortice.DXGI.GpuPreference.HighPerformance, out IDXGIAdapter1? ad).Success && ad is not null; i++)
                    using (ad)
                    {
                        var name = ad.Description1.Description.Trim();
                        if (i == 0) r.HighPerformanceAdapter = name;
                        var match = r.Adapters.FirstOrDefault(x => x.Name == name && x.HighPerformanceRank is null);
                        if (match is not null) match.HighPerformanceRank = (int)i;
                    }
        }
        catch (Exception ex) { r.Errors.Add("GPU preference order: " + ex.Message); }
    }

    /// <summary>
    /// Creates a D3D12 device on the preferred adapter and makes it do real GPU work: a command queue, a committed
    /// buffer, a copy between buffers and a fence wait. Proves the driver and the GPU respond; it measures nothing about games.
    /// </summary>
    /// <summary>Feature levels asked for, newest first. 12_2 must be listed explicitly: without it the check stops at 12_1.</summary>
    public static readonly FeatureLevel[] KnownFeatureLevels =
        { FeatureLevel.Level_12_2, FeatureLevel.Level_12_1, FeatureLevel.Level_12_0, FeatureLevel.Level_11_1, FeatureLevel.Level_11_0 };

    /// <summary>The highest feature level the device supports, as "12_2".</summary>
    public static string MaxFeatureLevel(ID3D12Device device) =>
        device.CheckMaxSupportedFeatureLevel(KnownFeatureLevels).ToString().Replace("Level_", "");

    public static GpuSelfTestResult SelfTest()
    {
        var steps = new List<GpuSelfTestStep>();
        if (!OperatingSystem.IsWindows()) return new("none", false, new[] { new GpuSelfTestStep("Windows", false, "Direct3D 12 needs Windows.", 0) });
        return SelfTestWindows(steps);
    }

    [SupportedOSPlatform("windows")]
    private static GpuSelfTestResult SelfTestWindows(List<GpuSelfTestStep> steps)
    {
        var sw = Stopwatch.StartNew();
        bool Step(string name, Func<string> act)
        {
            sw.Restart();
            try { var d = act(); steps.Add(new(name, true, d, sw.Elapsed.TotalMilliseconds)); return true; }
            catch (Exception ex) { steps.Add(new(name, false, ex.Message, sw.Elapsed.TotalMilliseconds)); return false; }
        }

        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        IDXGIAdapter1? best = null;
        for (uint i = 0; factory.EnumAdapters1(i, out var a).Success; i++)
        {
            var d = a.Description1;
            if ((d.Flags & AdapterFlags.Software) != 0) { a.Dispose(); continue; }
            if (best is null || (ulong)d.DedicatedVideoMemory > (ulong)best.Description1.DedicatedVideoMemory) { best?.Dispose(); best = a; }
            else a.Dispose();
        }
        if (best is null) return new("none", false, new[] { new GpuSelfTestStep("Find GPU", false, "No hardware adapter.", 0) });
        var name = best.Description1.Description.Trim();
        ID3D12Device? device = null; ID3D12CommandQueue? queue = null; ID3D12CommandAllocator? alloc = null; ID3D12GraphicsCommandList? list = null;
        ID3D12Resource? src = null, dst = null, rt = null, tex = null; ID3D12Fence? fence = null; ID3D12DescriptorHeap? rtvHeap = null;
        CpuDescriptorHandle rtv = default;
        try
        {
            var ok = Step("Create device", () =>
            {
                D3D12.D3D12CreateDevice(best, FeatureLevel.Level_12_0, out device).CheckError();
                return $"Feature level {MaxFeatureLevel(device!)}";
            })
            && Step("Command queue", () => { queue = device!.CreateCommandQueue(new CommandQueueDescription(CommandListType.Direct)); return "Direct queue created"; })
            && Step("Allocate GPU memory", () =>
            {
                const ulong size = 64UL << 20;
                src = device!.CreateCommittedResource(new HeapProperties(HeapType.Default), HeapFlags.None, ResourceDescription.Buffer(size), ResourceStates.Common);
                dst = device.CreateCommittedResource(new HeapProperties(HeapType.Default), HeapFlags.None, ResourceDescription.Buffer(size), ResourceStates.Common);
                return "2 × 64 MB buffers in video memory";
            })
            && Step("Texture", () =>
            {
                tex = device!.CreateCommittedResource(new HeapProperties(HeapType.Default), HeapFlags.None,
                    ResourceDescription.Texture2D(Format.BC7_UNorm, 2048, 2048, 1, 1), ResourceStates.Common);
                return "2048×2048 BC7 texture (block-compressed, as console titles use)";
            })
            && Step("Render target", () =>
            {
                rt = device!.CreateCommittedResource(new HeapProperties(HeapType.Default), HeapFlags.None,
                    ResourceDescription.Texture2D(Format.R8G8B8A8_UNorm, 1920, 1080, 1, 1, 1, 0, ResourceFlags.AllowRenderTarget), ResourceStates.RenderTarget);
                rtvHeap = device.CreateDescriptorHeap(new DescriptorHeapDescription(DescriptorHeapType.RenderTargetView, 1));
                rtv = rtvHeap.GetCPUDescriptorHandleForHeapStart();
                device.CreateRenderTargetView(rt, null, rtv);
                return "1920×1080 render target and view";
            })
            && Step("Record and submit GPU work", () =>
            {
                alloc = device!.CreateCommandAllocator(CommandListType.Direct);
                list = device.CreateCommandList<ID3D12GraphicsCommandList>(0, CommandListType.Direct, alloc, null);
                list.ClearRenderTargetView(rtv, new Vortice.Mathematics.Color4(0.06f, 0.49f, 0.06f, 1f));
                list.CopyResource(dst!, src!);
                list.Close();
                queue!.ExecuteCommandList(list);
                return "Render-target clear and 64 MB GPU copy submitted";
            })
            && Step("Fence wait", () =>
            {
                fence = device!.CreateFence(0);
                queue!.Signal(fence, 1).CheckError();
                using var ev = new AutoResetEvent(false);
                fence.SetEventOnCompletion(1, ev.SafeWaitHandle.DangerousGetHandle()).CheckError();
                if (!ev.WaitOne(5000)) throw new TimeoutException("The GPU didn't finish within 5 s.");
                var removed = device.DeviceRemovedReason;
                if (removed.Failure) throw new InvalidOperationException("Device removed: " + removed);
                return "GPU finished the work";
            });
            if (ok) ok = Step("Shader compiler", CompileTestShader);
            return new(name, ok, steps);
        }
        finally
        {
            rt?.Dispose(); tex?.Dispose(); rtvHeap?.Dispose();
            fence?.Dispose(); list?.Dispose(); alloc?.Dispose(); src?.Dispose(); dst?.Dispose(); queue?.Dispose(); device?.Dispose(); best.Dispose();
        }
    }
}
