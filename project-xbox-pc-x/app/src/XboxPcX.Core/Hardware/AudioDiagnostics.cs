using System.Diagnostics;
using System.Runtime.Versioning;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;

namespace XboxPcX.Core.Hardware;

public sealed class AudioDevice
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public bool IsDefault { get; set; }
    public string State { get; set; } = "";
    public int? MixSampleRate { get; set; }
    public int? MixChannels { get; set; }
    public int? MixBits { get; set; }
    /// <summary>Shared-mode support for 44.1, 48 and 96 kHz stereo float; null when not queried.</summary>
    public Dictionary<int, bool> RateSupport { get; set; } = new();
    public double? DefaultPeriodMs { get; set; }
    public double? MinimumPeriodMs { get; set; }
    public string? Error { get; set; }
    public string RatesText => RateSupport.Count == 0 ? "Sample rates not queried"
        : "Shared mode: " + string.Join("  ", RateSupport.OrderBy(k => k.Key).Select(k => $"{k.Key / 1000.0:0.#} kHz {(k.Value ? "yes" : "no")}"));
}

public sealed class AudioReport
{
    public List<AudioDevice> Outputs { get; set; } = new();
    public string? DefaultOutputId { get; set; }
    public List<string> Errors { get; set; } = new();
    public AudioDevice? Default => Outputs.FirstOrDefault(d => d.IsDefault);
}

public sealed record AudioTestResult(bool Ok, string Device, string Detail, double? OpenLatencyMs);

/// <summary>Audio output devices through WASAPI (Windows Core Audio): formats, rates, latency, a short test tone and device-change events.</summary>
public static class AudioDiagnostics
{
    public static readonly int[] TestRates = { 44100, 48000, 96000 };

    public static AudioReport Collect()
    {
        var r = new AudioReport();
        if (!OperatingSystem.IsWindows()) { r.Errors.Add("Audio diagnostics use Windows Core Audio (WASAPI)."); return r; }
        try { CollectWindows(r); } catch (Exception ex) { r.Errors.Add("WASAPI: " + ex.Message); }
        return r;
    }

    [SupportedOSPlatform("windows")]
    private static void CollectWindows(AudioReport r)
    {
        using var en = new MMDeviceEnumerator();
        string? defId = null;
        try { if (en.HasDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)) defId = en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia).ID; }
        catch (Exception ex) { r.Errors.Add("Default device: " + ex.Message); }
        r.DefaultOutputId = defId;
        foreach (var dev in en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
        {
            var d = new AudioDevice { Id = dev.ID, Name = dev.FriendlyName, IsDefault = dev.ID == defId, State = dev.State.ToString() };
            try
            {
                var client = dev.AudioClient;
                var mix = client.MixFormat;
                d.MixSampleRate = mix.SampleRate; d.MixChannels = mix.Channels; d.MixBits = mix.BitsPerSample;
                d.DefaultPeriodMs = client.DefaultDevicePeriod / 10000.0;
                d.MinimumPeriodMs = client.MinimumDevicePeriod / 10000.0;
                foreach (var rate in TestRates)
                {
                    var fmt = WaveFormat.CreateIeeeFloatWaveFormat(rate, 2);
                    d.RateSupport[rate] = client.IsFormatSupported(AudioClientShareMode.Shared, fmt, out WaveFormatExtensible? _) || rate == mix.SampleRate;
                }
            }
            catch (Exception ex) { d.Error = ex.Message; }
            finally { dev.Dispose(); }
            r.Outputs.Add(d);
        }
    }

    /// <summary>Plays a quiet 440 Hz tone for about half a second on the default output (or a chosen device).</summary>
    public static AudioTestResult PlayTestTone(string? deviceId = null)
    {
        if (!OperatingSystem.IsWindows()) return new(false, "none", "Needs Windows.", null);
        return PlayWindows(deviceId);
    }

    [SupportedOSPlatform("windows")]
    private static AudioTestResult PlayWindows(string? deviceId)
    {
        using var en = new MMDeviceEnumerator();
        MMDevice dev;
        try { dev = deviceId is null ? en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia) : en.GetDevice(deviceId); }
        catch (Exception ex) { return new(false, "none", "No output device: " + ex.Message, null); }
        using (dev)
        {
            try
            {
                var sw = Stopwatch.StartNew();
                using var output = new WasapiOut(dev, AudioClientShareMode.Shared, true, 50);
                var tone = new SineProvider(dev.AudioClient.MixFormat.SampleRate, 440, 0.15f, TimeSpan.FromMilliseconds(600));
                output.Init(tone);
                var opened = sw.Elapsed.TotalMilliseconds;
                output.Play();
                var end = DateTime.UtcNow.AddSeconds(2);
                while (output.PlaybackState == PlaybackState.Playing && DateTime.UtcNow < end) Thread.Sleep(20);
                return new(true, dev.FriendlyName, $"Played a 0.6 s 440 Hz tone at {tone.WaveFormat.SampleRate} Hz. Did you hear it?", opened);
            }
            catch (Exception ex) { return new(false, dev.FriendlyName, "Playback failed: " + ex.Message, null); }
        }
    }

    private sealed class SineProvider : ISampleProvider
    {
        private readonly double _step; private readonly float _amp; private long _left; private double _phase;
        public WaveFormat WaveFormat { get; }
        public SineProvider(int rate, double freq, float amp, TimeSpan length)
        {
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(rate, 2);
            _step = 2 * Math.PI * freq / rate; _amp = amp; _left = (long)(rate * length.TotalSeconds);
        }
        public int Read(float[] buffer, int offset, int count)
        {
            var frames = (int)Math.Min(count / 2, _left);
            for (var i = 0; i < frames; i++)
            {
                var s = (float)(Math.Sin(_phase) * _amp);
                buffer[offset + 2 * i] = s; buffer[offset + 2 * i + 1] = s;
                _phase += _step;
            }
            _left -= frames;
            return frames * 2;
        }
    }

    /// <summary>Raises <see cref="Changed"/> when Windows adds, removes or switches audio devices.</summary>
    [SupportedOSPlatform("windows")]
    public sealed class DeviceWatcher : IMMNotificationClient, IDisposable
    {
        private readonly MMDeviceEnumerator _en = new();
        public event Action<string>? Changed;
        public DeviceWatcher() => _en.RegisterEndpointNotificationCallback(this);
        public void OnDeviceStateChanged(string deviceId, DeviceState newState) => Changed?.Invoke($"Device state: {newState}");
        public void OnDeviceAdded(string pwstrDeviceId) => Changed?.Invoke("Audio device added");
        public void OnDeviceRemoved(string deviceId) => Changed?.Invoke("Audio device removed");
        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId) { if (flow == DataFlow.Render && role == Role.Multimedia) Changed?.Invoke("Default output changed"); }
        public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }
        public void Dispose() { try { _en.UnregisterEndpointNotificationCallback(this); } catch { } _en.Dispose(); }
    }
}
