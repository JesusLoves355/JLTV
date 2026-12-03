using System.Runtime.InteropServices;
using Avalonia.Threading;
using XboxPcX.Core.Infrastructure;

namespace XboxPcX.App.Services;

public enum PadButton { Up, Down, Left, Right, A, B, X, Y, LeftShoulder, RightShoulder, Start, Back }

/// <summary>
/// Xbox controller input through XInput (Windows). Polls at 60 Hz on the UI thread and raises one event per press,
/// with auto-repeat for the D-pad and left stick.
/// </summary>
public sealed class GamepadService : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct XInputGamepad
    {
        public ushort wButtons;
        public byte bLeftTrigger, bRightTrigger;
        public short sThumbLX, sThumbLY, sThumbRX, sThumbRY;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XInputState
    {
        public uint dwPacketNumber;
        public XInputGamepad Gamepad;
    }

    [DllImport("xinput1_4.dll", EntryPoint = "XInputGetState")]
    private static extern uint XInputGetState14(uint index, out XInputState state);

    [DllImport("xinput9_1_0.dll", EntryPoint = "XInputGetState")]
    private static extern uint XInputGetState910(uint index, out XInputState state);

    private static readonly (ushort Mask, PadButton Button)[] Map =
    {
        (0x0001, PadButton.Up), (0x0002, PadButton.Down), (0x0004, PadButton.Left), (0x0008, PadButton.Right),
        (0x0010, PadButton.Start), (0x0020, PadButton.Back), (0x0100, PadButton.LeftShoulder), (0x0200, PadButton.RightShoulder),
        (0x1000, PadButton.A), (0x2000, PadButton.B), (0x4000, PadButton.X), (0x8000, PadButton.Y),
    };

    private readonly DispatcherTimer _timer;
    private readonly Dictionary<PadButton, DateTime> _held = new();
    private bool _useLegacy;
    private bool _available = true;
    private int _skip;

    public event Action<PadButton>? Pressed;
    public event Action<bool>? ConnectionChanged;
    public bool Connected { get; private set; }
    public bool Enabled { get; set; } = true;

    public GamepadService()
    {
        // This constructor overload does not auto-start (the callback overload does).
        _timer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(16) };
        _timer.Tick += (_, _) => Poll();
        if (OperatingSystem.IsWindows()) _timer.Start();
    }

    private void Poll()
    {
        if (!Enabled || !_available) return;
        // While nothing is connected, look for a controller twice a second instead of every frame.
        if (!Connected && ++_skip % 30 != 0) return;
        XInputState state;
        uint result;
        try { result = _useLegacy ? XInputGetState910(0, out state) : XInputGetState14(0, out state); }
        catch (DllNotFoundException) when (!_useLegacy) { _useLegacy = true; return; }
        catch (Exception ex) { _available = false; Log.Warn("Controller", $"XInput unavailable ({ex.GetType().Name}); controller navigation is off. Keyboard and mouse still work."); return; }

        var connected = result == 0;
        if (connected != Connected)
        {
            Connected = connected;
            Log.Info("Controller", connected ? "Xbox controller connected" : "Xbox controller disconnected");
            ConnectionChanged?.Invoke(connected);
        }
        if (!connected) { _held.Clear(); return; }

        var down = new HashSet<PadButton>();
        foreach (var (mask, button) in Map) if ((state.Gamepad.wButtons & mask) != 0) down.Add(button);
        const short dead = 16000;
        if (state.Gamepad.sThumbLY > dead) down.Add(PadButton.Up);
        if (state.Gamepad.sThumbLY < -dead) down.Add(PadButton.Down);
        if (state.Gamepad.sThumbLX < -dead) down.Add(PadButton.Left);
        if (state.Gamepad.sThumbLX > dead) down.Add(PadButton.Right);

        var now = DateTime.UtcNow;
        foreach (var b in down)
        {
            if (!_held.TryGetValue(b, out var next)) { _held[b] = now.AddMilliseconds(400); Pressed?.Invoke(b); }
            else if (b <= PadButton.Right && now >= next) { _held[b] = now.AddMilliseconds(110); Pressed?.Invoke(b); }
        }
        foreach (var b in _held.Keys.Except(down).ToList()) _held.Remove(b);
    }

    public void Dispose() => _timer.Stop();
}
